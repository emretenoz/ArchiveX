using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ArchiveX.Preview.Media;

/// <summary>
/// Video poster frames decoded by the Media Foundation Source Reader from the stream ArchiveX opened (Phase 13.2). Unlike the shell
/// thumbnail, it needs no file name, so vault copies (named by their hash) get a poster too. Runs inside the decoder worker like every
/// other decoder. Bounded: one stream only, at most <see cref="MaxSamplesPerSeek"/> samples per position, frame size checked against
/// the image limits before any pixel is copied, software decoding only (no GPU), the caller's time limit.
/// </summary>
internal static class VideoFrames
{
    /// <summary>Samples read after a seek before giving up on that position (stream ticks and gaps return no sample).</summary>
    public const int MaxSamplesPerSeek = 30;

    /// <summary>Largest frame edge accepted from the decoder.</summary>
    public const int MaxFrameEdge = 16384;

    /// <summary>A frame darker than this mean luma (0–255) is replaced by a later one when there is one (fade-ins, black leaders).</summary>
    private const double DarkFrameLuma = 16;

    private const uint FirstVideoStream = 0xFFFFFFFC;
    private const uint AllStreams = 0xFFFFFFFE;
    private const uint MediaSourceStream = 0xFFFFFFFF;
    private const uint ReaderError = 0x1;
    private const uint ReaderEndOfStream = 0x2;
    private const int MfVersion = 0x00020070;
    private const int MfStartupLite = 1;
    private const ushort VtI8 = 20;
    private const ushort VtUi8 = 21;

    private static readonly Guid IidAttributes = new("2cd2d921-c447-44a7-a13c-4adabfc247e3");
    private static readonly Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid DisableDxva = new("aa456cfd-3943-4a1e-a77d-1838c0ea2e35");
    private static readonly Guid ByteStreamContentType = new("fc358289-3cb6-460c-a424-b6681260375a");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid VideoFormatRgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid PixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid VideoRotation = new("c380465d-2271-428c-9b83-ecea3b4a85c1");
    private static readonly Guid PresentationDuration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

    private static readonly Lazy<int> Started = new(() => MFStartup(MfVersion, MfStartupLite), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>A frame from about 10 % into the video (at most 30 s), oriented and downsampled to <paramref name="maxEdge"/>.</summary>
    public static async Task<RasterImage> ReadPosterAsync(PreviewSource source, FileTypeInfo type, int maxEdge, long maxPixels, PreviewLimits limits,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(limits);
        var frame = await Task.Run(() => Read(source, type.MimeType, limits, ct), ct).WaitAsync(ct).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        return await ScaleAsync(frame, maxEdge, maxPixels, ct).ConfigureAwait(false);
    }

    /// <summary>Positions tried in order: 10 % (≤ 30 s), then the middle when the first is dark; the start when the length is unknown.</summary>
    internal static long[] Positions(long duration100ns)
    {
        if (duration100ns <= 0)
        {
            return [0];
        }

        var first = Math.Min(duration100ns / 10, TimeSpan.FromSeconds(30).Ticks);
        return [first, duration100ns / 2];
    }

    internal readonly record struct Frame(int Width, int Height, byte[] Pixels, int Rotation, double AspectRatio);

    private static unsafe Frame Read(PreviewSource source, string? mimeType, PreviewLimits limits, CancellationToken ct)
    {
        Check(Started.Value);
        using var file = SafeFile.OpenRead(source, sequential: false);
        using var stream = file.AsRandomAccessStream();
        var unknown = WinRT.MarshalInterface<IRandomAccessStream>.FromManaged(stream);
        nint byteStream = 0, attributes = 0, reader = 0, wanted = 0, current = 0;
        try
        {
            Check(MFCreateMFByteStreamOnStreamEx(unknown, out byteStream));
            if (!string.IsNullOrEmpty(mimeType) && Marshal.QueryInterface(byteStream, in IidAttributes, out var streamAttributes) == 0)
            {
                // Tells the source resolver the container: a vault copy has no extension to go by.
                fixed (char* mime = mimeType)
                {
                    _ = Attr.SetString(streamAttributes, ByteStreamContentType, mime);
                }

                Marshal.Release(streamAttributes);
            }

            Check(MFCreateAttributes(out attributes, 2));
            Check(Attr.SetUInt32(attributes, EnableVideoProcessing, 1));
            Check(Attr.SetUInt32(attributes, DisableDxva, 1));
            Check(MFCreateSourceReaderFromByteStream(byteStream, attributes, out reader));
            ct.ThrowIfCancellationRequested();

            Check(Reader.SetStreamSelection(reader, AllStreams, 0));
            if (Reader.SetStreamSelection(reader, FirstVideoStream, 1) < 0)
            {
                throw new PreviewException(PreviewFailure.NotSupported, "The file has no video track.");
            }

            Check(MFCreateMediaType(out wanted));
            Check(Attr.SetGuid(wanted, MajorType, MediaTypeVideo));
            Check(Attr.SetGuid(wanted, SubType, VideoFormatRgb32));
            var hr = Reader.SetCurrentMediaType(reader, FirstVideoStream, wanted);
            if (hr < 0)
            {
                throw new PreviewException(PreviewFailure.NotSupported, "Windows cannot decode this video's frames on this PC.");
            }

            Check(Reader.GetCurrentMediaType(reader, FirstVideoStream, out current));
            Check(Attr.GetUInt64(current, FrameSize, out var size));
            var width = (int)(size >> 32);
            var height = (int)(size & 0xFFFFFFFF);
            if (width <= 0 || height <= 0 || width > MaxFrameEdge || height > MaxFrameEdge || (long)width * height > limits.MaxImageSourcePixels)
            {
                throw new PreviewException(PreviewFailure.TooLarge, "The video declares a frame size outside the limits.");
            }

            var stride = Attr.GetUInt32(current, DefaultStride, out var s) >= 0 ? unchecked((int)s) : width * 4;
            if (Math.Abs((long)stride) < (long)width * 4 || Math.Abs((long)stride) > (long)width * 4 + 4096)
            {
                stride = width * 4;
            }

            var rotation = Attr.GetUInt32(current, VideoRotation, out var r) >= 0 && r is 90 or 180 or 270 ? (int)r : 0;
            var aspect = 1.0;
            if (Attr.GetUInt64(current, PixelAspectRatio, out var par) >= 0)
            {
                var n = (double)(par >> 32);
                var d = (double)(par & 0xFFFFFFFF);
                aspect = n > 0 && d > 0 && n / d is >= 0.25 and <= 4 ? n / d : 1.0;
            }

            var positions = Positions(Duration(reader));
            Frame? dark = null;
            for (var p = 0; p < positions.Length; p++)
            {
                ct.ThrowIfCancellationRequested();
                if (positions[p] > 0 || p > 0)
                {
                    Seek(reader, positions[p]);
                }

                if (ReadOne(reader, width, height, stride, ct) is not { } pixels)
                {
                    continue;
                }

                var frame = new Frame(width, height, pixels, rotation, aspect);
                if (p + 1 < positions.Length && MeanLuma(pixels) < DarkFrameLuma)
                {
                    dark ??= frame;
                    continue;
                }

                return frame;
            }

            return dark ?? throw new PreviewException(PreviewFailure.NotSupported, "No video frame could be decoded.");
        }
        catch (COMException ex)
        {
            throw Guard.Map(ex);
        }
        finally
        {
            Release(current);
            Release(wanted);
            Release(reader);
            Release(attributes);
            Release(byteStream);
            Release(unknown);
        }
    }

    private static byte[]? ReadOne(nint reader, int width, int height, int stride, CancellationToken ct)
    {
        for (var i = 0; i < MaxSamplesPerSeek; i++)
        {
            ct.ThrowIfCancellationRequested();
            Check(Reader.ReadSample(reader, FirstVideoStream, 0, out _, out var flags, out _, out var sample));
            if ((flags & ReaderError) != 0)
            {
                Release(sample);
                throw new PreviewException(PreviewFailure.Corrupt, "The video stream could not be decoded.");
            }

            if (sample == 0)
            {
                if ((flags & ReaderEndOfStream) != 0)
                {
                    return null;
                }

                continue; // stream tick or gap
            }

            nint buffer = 0;
            try
            {
                Check(Sample.ConvertToContiguousBuffer(sample, out buffer));
                return CopyPixels(buffer, width, height, stride);
            }
            finally
            {
                Release(buffer);
                Release(sample);
            }
        }

        return null;
    }

    private static unsafe byte[] CopyPixels(nint buffer, int width, int height, int stride)
    {
        Check(Buffer.Lock(buffer, out var data, out _, out var length));
        try
        {
            var rowBytes = width * 4;
            var pitch = Math.Abs(stride);
            if ((long)pitch * (height - 1) + rowBytes > length)
            {
                throw new PreviewException(PreviewFailure.Corrupt, "The decoder returned a frame smaller than its declared size.");
            }

            var pixels = new byte[rowBytes * height];
            for (var y = 0; y < height; y++)
            {
                // A negative stride means the rows are stored bottom-up.
                var row = stride < 0 ? height - 1 - y : y;
                new ReadOnlySpan<byte>(data + ((long)row * pitch), rowBytes).CopyTo(pixels.AsSpan(y * rowBytes, rowBytes));
            }

            for (var i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 0xFF; // RGB32 leaves the fourth byte undefined
            }

            return pixels;
        }
        finally
        {
            _ = Buffer.Unlock(buffer);
        }
    }

    internal static double MeanLuma(ReadOnlySpan<byte> bgra)
    {
        if (bgra.Length < 4)
        {
            return 0;
        }

        long sum = 0;
        var count = 0;
        var step = Math.Max(4, bgra.Length / 4 / 4096 * 4); // at most ~4,096 samples
        for (var i = 0; i + 2 < bgra.Length; i += step)
        {
            sum += (bgra[i] * 29) + (bgra[i + 1] * 150) + (bgra[i + 2] * 77);
            count++;
        }

        return sum / 256.0 / count;
    }

    private static unsafe long Duration(nint reader)
    {
        var value = stackalloc byte[24]; // PROPVARIANT (x64)
        new Span<byte>(value, 24).Clear();
        if (Reader.GetPresentationAttribute(reader, MediaSourceStream, PresentationDuration, value) < 0)
        {
            return 0;
        }

        var vt = *(ushort*)value;
        var duration = vt == VtUi8 ? *(long*)(value + 8) : 0;
        return duration is > 0 and < 10L * 365 * 24 * 3600 * 10_000_000 ? duration : 0;
    }

    private static unsafe void Seek(nint reader, long position)
    {
        var value = stackalloc byte[24];
        new Span<byte>(value, 24).Clear();
        *(ushort*)value = VtI8;
        *(long*)(value + 8) = position;
        var format = Guid.Empty; // 100-ns units
        _ = Reader.SetCurrentPosition(reader, &format, value); // a stream that cannot seek is read from where it is
    }

    /// <summary>Applies the pixel aspect ratio and rotation, then downsamples with WIC (Fant).</summary>
    private static async Task<RasterImage> ScaleAsync(Frame frame, int maxEdge, long maxPixels, CancellationToken ct)
    {
        var displayWidth = frame.Width * frame.AspectRatio;
        double height = frame.Height;
        var turned = frame.Rotation is 90 or 270;
        var (shownWidth, shownHeight) = turned ? (height, displayWidth) : (displayWidth, height);
        var scale = Math.Min(1.0, Math.Min(maxEdge / Math.Max(shownWidth, shownHeight), Math.Sqrt(maxPixels / (shownWidth * shownHeight))));

        using var memory = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.BmpEncoderId, memory).AsTask(ct).ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)frame.Width, (uint)frame.Height, 96, 96, frame.Pixels);
        encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Round(displayWidth * scale));
        encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(height * scale));
        encoder.BitmapTransform.Rotation = frame.Rotation switch
        {
            90 => BitmapRotation.Clockwise90Degrees,
            180 => BitmapRotation.Clockwise180Degrees,
            270 => BitmapRotation.Clockwise270Degrees,
            _ => BitmapRotation.None,
        };
        await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
        memory.Seek(0);
        var decoder = await WicImaging.CreateDecoderAsync(memory, ct).ConfigureAwait(false);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(ct).ConfigureAwait(false);
        return WicImaging.ToRaster(bitmap);
    }

    private static void Check(int hr)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
    }

    private static void Release(nint p)
    {
        if (p != 0)
        {
            Marshal.Release(p);
        }
    }

    // ---------------------------------------------------------------- COM vtable calls (Media Foundation interfaces)

    private static unsafe nint Slot(nint obj, int index) => (*(nint**)obj)[index];

    /// <summary>IMFAttributes (also the base of IMFMediaType and IMFSample).</summary>
    private static unsafe class Attr
    {
        public static int GetUInt32(nint o, in Guid key, out uint value)
        {
            fixed (Guid* k = &key)
            fixed (uint* v = &value)
            {
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Slot(o, 7))(o, k, v);
            }
        }

        public static int GetUInt64(nint o, in Guid key, out ulong value)
        {
            fixed (Guid* k = &key)
            fixed (ulong* v = &value)
            {
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)Slot(o, 8))(o, k, v);
            }
        }

        public static int SetUInt32(nint o, in Guid key, uint value)
        {
            fixed (Guid* k = &key)
            {
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Slot(o, 21))(o, k, value);
            }
        }

        public static int SetGuid(nint o, in Guid key, in Guid value)
        {
            fixed (Guid* k = &key)
            fixed (Guid* v = &value)
            {
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(o, 24))(o, k, v);
            }
        }

        public static int SetString(nint o, in Guid key, char* value)
        {
            fixed (Guid* k = &key)
            {
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, char*, int>)Slot(o, 25))(o, k, value);
            }
        }
    }

    /// <summary>IMFSourceReader.</summary>
    private static unsafe class Reader
    {
        public static int SetStreamSelection(nint o, uint stream, int selected) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, int, int>)Slot(o, 4))(o, stream, selected);

        public static int GetCurrentMediaType(nint o, uint stream, out nint type)
        {
            fixed (nint* t = &type)
            {
                return ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(o, 6))(o, stream, t);
            }
        }

        public static int SetCurrentMediaType(nint o, uint stream, nint type) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, uint*, nint, int>)Slot(o, 7))(o, stream, null, type);

        public static int SetCurrentPosition(nint o, Guid* format, byte* position) =>
            ((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, int>)Slot(o, 8))(o, format, position);

        public static int ReadSample(nint o, uint stream, uint control, out uint actual, out uint flags, out long timestamp, out nint sample)
        {
            fixed (uint* a = &actual)
            fixed (uint* f = &flags)
            fixed (long* t = &timestamp)
            fixed (nint* s = &sample)
            {
                return ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint*, uint*, long*, nint*, int>)Slot(o, 9))(o, stream, control, a, f, t, s);
            }
        }

        public static int GetPresentationAttribute(nint o, uint stream, in Guid key, byte* value)
        {
            fixed (Guid* k = &key)
            {
                return ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, byte*, int>)Slot(o, 12))(o, stream, k, value);
            }
        }
    }

    /// <summary>IMFSample (after the 30 IMFAttributes methods).</summary>
    private static unsafe class Sample
    {
        public static int ConvertToContiguousBuffer(nint o, out nint buffer)
        {
            fixed (nint* b = &buffer)
            {
                return ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(o, 41))(o, b);
            }
        }
    }

    /// <summary>IMFMediaBuffer.</summary>
    private static unsafe class Buffer
    {
        public static int Lock(nint o, out byte* data, out uint max, out uint length)
        {
            fixed (byte** d = &data)
            fixed (uint* m = &max)
            fixed (uint* l = &length)
            {
                return ((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Slot(o, 3))(o, d, m, l);
            }
        }

        public static int Unlock(nint o) => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(o, 4))(o);
    }

#pragma warning disable SYSLIB1054 // plain P/Invoke keeps this file free of source-generated marshalling
    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(int version, int flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMFByteStreamOnStreamEx(nint unknownStream, out nint byteStream);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out nint attributes, uint initialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out nint mediaType);

    [DllImport("mfreadwrite.dll", ExactSpelling = true)]
    private static extern int MFCreateSourceReaderFromByteStream(nint byteStream, nint attributes, out nint reader);
#pragma warning restore SYSLIB1054
}
