using System.Runtime.InteropServices;
using ArchiveX.Application.Preview;

namespace ArchiveX.Preview;

/// <summary>
/// Runs decoder work with a timeout and turns every decoder failure into a <see cref="PreviewException"/>.
/// Cancellation by the caller stays an <see cref="OperationCanceledException"/>.
/// </summary>
internal static class Guard
{
    public const int ErrorWrongPassword = unchecked((int)0x8007052B);
    private const int WincodecComponentNotFound = unchecked((int)0x88982F50);

    /// <summary>
    /// WINCODEC_ERR_COMPONENTINITIALIZEFAILURE: the codec is registered but cannot start (seen for WebP on Windows Server
    /// 2025 CI runners). A missing/unusable decoder, not a damaged file.
    /// </summary>
    private const int WincodecComponentInitializeFailure = unchecked((int)0x88982F8B);
    private const int OutOfMemory = unchecked((int)0x8007000E);

    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await work(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PreviewException(PreviewFailure.TimedOut, $"The operation did not finish within {timeout.TotalSeconds:0} s.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PreviewException)
        {
            throw Map(ex);
        }
    }

    public static PreviewException Map(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is PreviewException preview)
        {
            return preview;
        }

        if (SafeFile.IsIo(ex) && ex is not COMException)
        {
            return SafeFile.Unreadable(ex);
        }

        var reason = ex.HResult switch
        {
            WincodecComponentNotFound or WincodecComponentInitializeFailure => PreviewFailure.NotSupported,
            OutOfMemory => PreviewFailure.TooLarge,
            ErrorWrongPassword => PreviewFailure.PasswordRequired,
            // Media Foundation (FACILITY_MF, 0xC00Dxxxx). Compared as unsigned: with an int on one side and a uint mask on
            // the other both were widened to long and the test could never be true (audit AUD-009).
            var h when ((uint)h & 0xFFFF0000u) == 0xC00D0000u => PreviewFailure.NotSupported,
            _ when ex is OutOfMemoryException or InsufficientMemoryException => PreviewFailure.TooLarge,
            _ => PreviewFailure.Corrupt,
        };
        return new PreviewException(reason, $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}", ex);
    }
}
