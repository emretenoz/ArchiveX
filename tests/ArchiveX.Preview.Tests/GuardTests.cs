using System.Runtime.InteropServices;
using ArchiveX.Application.Preview;

namespace ArchiveX.Preview.Tests;

/// <summary>Decoder failures must name the real cause: a missing or unusable codec is "not supported", never "corrupt".</summary>
public sealed class GuardTests
{
    [Theory]
    [InlineData(unchecked((int)0x88982F50), PreviewFailure.NotSupported)] // WINCODEC_ERR_COMPONENTNOTFOUND
    [InlineData(unchecked((int)0x88982F8B), PreviewFailure.NotSupported)] // WINCODEC_ERR_COMPONENTINITIALIZEFAILURE (CI runner WebP)
    [InlineData(unchecked((int)0x8007000E), PreviewFailure.TooLarge)]
    [InlineData(unchecked((int)0x8007052B), PreviewFailure.PasswordRequired)]
    [InlineData(unchecked((int)0x88982F61), PreviewFailure.Corrupt)] // WINCODEC_ERR_BADHEADER
    [InlineData(unchecked((int)0xC00D36C4), PreviewFailure.NotSupported)] // MF_E_UNSUPPORTED_BYTESTREAM_TYPE (audit AUD-009)
    [InlineData(unchecked((int)0xC00D5212), PreviewFailure.NotSupported)] // MF_E_TOPO_CODEC_NOT_FOUND
    public void Maps_decoder_hresults(int hresult, PreviewFailure expected)
    {
        // Same exception the WinRT projection raises for a failing decoder call.
        var mapped = Guard.Map(Marshal.GetExceptionForHR(hresult)!);

        Assert.Equal(expected, mapped.Reason);
    }
}
