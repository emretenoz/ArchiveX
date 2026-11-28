using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Pdf;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Preview.Isolation;

/// <summary>
/// The request loop of the decoder worker process (Phase 13.1). Reads framed requests from the parent on one anonymous pipe and
/// writes framed responses to the other, one request at a time. Each request names an operation from the closed
/// <see cref="WorkerOperation"/> set and carries a file handle duplicated into this process by ArchiveX; the worker never opens a
/// path itself (shell calls compare the path with the handle first). Decoder failures become typed error responses; a protocol
/// violation by the parent ends the process. The loop ends when the parent closes the pipe (or dies).
/// </summary>
public static class MediaWorkerServer
{
    /// <summary>
    /// Test hosts only (never the shipped worker): handles operations outside the production set. Returns false to fall back to
    /// the normal "unknown operation" answer.
    /// </summary>
    public delegate Task<bool> ExtensionHandler(ushort operation, uint requestId, byte[] payload, Stream output);

    public static async Task<int> RunAsync(Stream input, Stream output, ExtensionHandler? extension = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        // Check #2: a decoder crash is detected when the worker's pipe closes, i.e. when the process has ended. Windows Error
        // Reporting keeps a crashed process alive while it builds the report — measured 2.6–8.5 s, and up to 41 s under load, which
        // outlasted the analysis deadline and turned "damaged" into "timed out". Queued reports without the heap let it end sooner.
        // This only affects this process's own crash reports (no system or user setting is changed); failure to set it is harmless.
        _ = NativeMethods.WerSetFlags(NativeMethods.WerQueue | NativeMethods.WerNoHeap);

        await WorkerProtocol.WriteFrameAsync(output, (ushort)WorkerOperation.Hello, 0, WorkerProtocol.EncodeHello(Environment.ProcessId), CancellationToken.None)
            .ConfigureAwait(false);
        while (true)
        {
            (ushort Operation, uint RequestId, byte[] Payload)? frame;
            try
            {
                frame = await WorkerProtocol.ReadFrameAsync(input, WorkerProtocol.MaxRequestBytes, CancellationToken.None).ConfigureAwait(false);
            }
            catch (WorkerProtocolException)
            {
                return 3; // the parent broke the protocol: stop
            }

            if (frame is not { } f)
            {
                return 0; // the parent closed the pipe
            }

            if (extension is not null && await extension(f.Operation, f.RequestId, f.Payload, output).ConfigureAwait(false))
            {
                continue;
            }

            byte[] answer;
            ushort answerOperation;
            try
            {
                if (!Enum.IsDefined((WorkerOperation)f.Operation) || (WorkerOperation)f.Operation == WorkerOperation.Hello)
                {
                    // Refused before the payload is even looked at.
                    throw new PreviewException(PreviewFailure.NotSupported, "Unknown operation.");
                }

                var request = WorkerProtocol.DecodeRequest(f.Payload);
                var response = await ExecuteAsync((WorkerOperation)f.Operation, request).ConfigureAwait(false);
                answer = WorkerProtocol.EncodeResponse(response);
                answerOperation = (ushort)(f.Operation | WorkerProtocol.ResponseFlag);
                if (answer.Length > WorkerProtocol.MaxResponseBytes)
                {
                    answer = WorkerProtocol.EncodeError(PreviewFailure.TooLarge, "The result is larger than the transfer limit.");
                    answerOperation = WorkerProtocol.ErrorResponse;
                }
            }
            catch (WorkerProtocolException)
            {
                return 3;
            }
            catch (PreviewException ex)
            {
                answer = WorkerProtocol.EncodeError(ex.Reason, ex.Message);
                answerOperation = WorkerProtocol.ErrorResponse;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var mapped = Guard.Map(ex);
                answer = WorkerProtocol.EncodeError(mapped.Reason, mapped.Message);
                answerOperation = WorkerProtocol.ErrorResponse;
            }

            await WorkerProtocol.WriteFrameAsync(output, answerOperation, f.RequestId, answer, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task<WorkerResponse> ExecuteAsync(WorkerOperation operation, WorkerRequest request)
    {
        if (!Enum.IsDefined(operation) || operation == WorkerOperation.Hello)
        {
            throw new PreviewException(PreviewFailure.NotSupported, "Unknown operation.");
        }

        using var handle = new SafeFileHandle((nint)request.Handle, ownsHandle: true);
        if (request.Handle == 0 || handle.IsInvalid)
        {
            throw new PreviewException(PreviewFailure.Unreadable, "No file handle was passed.");
        }

        var source = new PreviewSource
        {
            ItemId = Guid.Empty,
            DisplayName = string.Empty,
            Extension = request.Extension,
            Path = request.Path,
            LocationId = Guid.Empty,
            Kind = (StorageKind)request.StorageKind,
            Length = request.Length,
            LastWriteUtc = DateTimeOffset.FromUnixTimeMilliseconds(request.LastWriteMs),
            CheckedUtc = DateTimeOffset.UtcNow,
            ContentIdentity = "worker",
            FileHandle = handle,
        };
        var type = new FileTypeInfo((ContentFormat)request.Format, (ContentCategory)request.Category, DetectionBasis.Signature, request.MimeType)
        {
            ExtensionMismatch = request.ExtensionMismatch,
        };
        var limits = request.ToLimits();
        var ct = CancellationToken.None; // the parent enforces deadlines by ending the process; internal timeouts still apply
        switch (operation)
        {
            case WorkerOperation.ImageFacts:
                return WorkerResponse.Of(await new ImagePreviewProvider(limits).ExtractFactsAsync(source, type, ct).ConfigureAwait(false));
            case WorkerOperation.ImageOpen:
            {
                await using var session = (IImagePreviewSession)await new ImagePreviewProvider(limits).OpenAsync(source, type, PreviewOptions.Default, ct).ConfigureAwait(false);
                return WorkerResponse.Of(new ImageOpenResult(session.Facts, session.PixelWidth, session.PixelHeight, session.CanAnimate), Image(session.Image));
            }

            case WorkerOperation.ImageThumbnail:
                return WorkerResponse.Of(new EmptyResult(), Image(await new ImagePreviewProvider(limits).CreateThumbnailAsync(source, type, request.MaxEdge, ct).ConfigureAwait(false)));
            case WorkerOperation.AnimationFrames:
            {
                if (type.Format != ContentFormat.Gif)
                {
                    throw new PreviewException(PreviewFailure.NotSupported, "Only GIF animations are played.");
                }

                var frames = await Guard.RunAsync(c => GifAnimation.ReadAsync(source, limits, WorkerProtocol.MaxAnimationPixels, c), limits.OperationTimeout, ct)
                    .ConfigureAwait(false);
                return WorkerResponse.Of(new AnimationResult(frames[0].Width, frames[0].Height, frames.Count),
                    frames.Select(f => new WorkerImage(f.Width, f.Height, f.DelayMs, f.Pixels)).ToArray());
            }

            case WorkerOperation.MediaFacts:
                return WorkerResponse.Of(await new MediaPreviewProvider(limits).ExtractFactsAsync(source, type, ct).ConfigureAwait(false));
            case WorkerOperation.MediaOpen:
            {
                await using var session = (IMediaPreviewSession)await new MediaPreviewProvider(limits).OpenAsync(source, type, PreviewOptions.Default, ct).ConfigureAwait(false);
                return session.Poster is { } poster
                    ? WorkerResponse.Of(new MediaOpenResult(session.Facts, session.IsPlayable), Image(poster))
                    : WorkerResponse.Of(new MediaOpenResult(session.Facts, session.IsPlayable));
            }

            case WorkerOperation.MediaThumbnail:
                return WorkerResponse.Of(new EmptyResult(), Image(await new MediaPreviewProvider(limits).CreateThumbnailAsync(source, type, request.MaxEdge, ct).ConfigureAwait(false)));
            case WorkerOperation.Analyze:
                var analyzer = new MediaAnalyzer(limits) { FileTimeout = TimeSpan.FromMilliseconds(request.OperationTimeoutMs) };
                return WorkerResponse.Of(await analyzer.AnalyzeAsync(source, type, ct).ConfigureAwait(false));
            case WorkerOperation.PdfOpen:
            {
                var options = PreviewOptions.Default with { Password = request.Password.Length > 0 ? request.Password : null };
                await using var session = (IPdfPreviewSession)await new PdfPreviewProvider(limits).OpenAsync(source, type, options, ct).ConfigureAwait(false);
                var count = Math.Min(session.PageCount, WorkerProtocol.MaxPdfPageSizes);
                var widths = new double[count];
                var heights = new double[count];
                for (var i = 0; i < count; i++)
                {
                    (widths[i], heights[i]) = session.GetPageSize(i);
                }

                return WorkerResponse.Of(new PdfOpenResult(session.PageCount, widths, heights));
            }

            case WorkerOperation.PdfRender:
            {
                var options = PreviewOptions.Default with { Password = request.Password.Length > 0 ? request.Password : null };
                await using var session = (IPdfPreviewSession)await new PdfPreviewProvider(limits).OpenAsync(source, type, options, ct).ConfigureAwait(false);
                if (request.PageIndex >= session.PageCount || !(request.Scale > 0))
                {
                    throw new PreviewException(PreviewFailure.NotSupported, "The page does not exist.");
                }

                return WorkerResponse.Of(new EmptyResult(), Image(await session.RenderPageAsync(request.PageIndex, request.Scale, ct).ConfigureAwait(false)));
            }

            case WorkerOperation.PdfThumbnail:
                return WorkerResponse.Of(new EmptyResult(), Image(await new PdfPreviewProvider(limits).CreateThumbnailAsync(source, type, request.MaxEdge, ct).ConfigureAwait(false)));
            default:
                throw new PreviewException(PreviewFailure.NotSupported, "Unknown operation.");
        }
    }

    private static WorkerImage Image(RasterImage image) => new(image.Width, image.Height, 0, image.Pixels.ToArray());
}
