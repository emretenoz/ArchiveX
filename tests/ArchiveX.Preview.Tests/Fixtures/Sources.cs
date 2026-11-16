using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Detection;

namespace ArchiveX.Preview.Tests.Fixtures;

/// <summary>Builds a <see cref="PreviewSource"/> for a loose file, for provider-level tests.</summary>
internal static class TestSources
{
    public static PreviewSource For(string path, StorageKind kind = StorageKind.Referenced)
    {
        var info = new FileInfo(path);
        var lastWrite = SafeFile.Truncate(info.LastWriteTimeUtc);
        return new PreviewSource
        {
            ItemId = Guid.NewGuid(),
            DisplayName = info.Name,
            Extension = Domain.Library.LibraryItem.ExtensionOf(info.Name),
            Path = path,
            LocationId = Guid.NewGuid(),
            Kind = kind,
            Length = info.Length,
            LastWriteUtc = lastWrite,
            CheckedUtc = DateTimeOffset.UtcNow,
            ContentIdentity = "test:" + path + "|" + info.Length + "|" + lastWrite.ToUnixTimeMilliseconds(),
        };
    }

    public static Task<FileTypeInfo> TypeOfAsync(PreviewSource source) =>
        new FileTypeDetector().DetectAsync(source.Path, source.Extension, TestContext.Current.CancellationToken);
}
