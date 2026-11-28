using System.Security.Cryptography;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Thumbnails;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Preview.Tests.Fixtures;

/// <summary>A real library (SQLite, vault, preview engine) in an isolated directory, with synthetic files only.</summary>
internal sealed class PreviewHost : IDisposable
{
    internal PreviewHost(TestLibrary library) => Library = library;

    public TestLibrary Library { get; }

    public IPreviewService Preview => Library.Get<IPreviewService>();

    public IThumbnailService Thumbnails => Library.Get<IThumbnailService>();

    public ThumbnailService ThumbnailEngine => (ThumbnailService)Library.Get<IThumbnailService>();

    public ThumbnailCache Cache => Library.Get<ThumbnailCache>();

    public IPreviewSourceResolver Resolver => Library.Get<IPreviewSourceResolver>();

    public IItemMetadataStore Metadata => Library.Get<IItemMetadataStore>();

    public string FilesRoot => Library.Directory.Combine("files");

    public static async Task<PreviewHost> CreateAsync(PreviewLimits? limits = null, TestDirectory? directory = null, Action<IServiceCollection>? configure = null)
    {
        void Configure(IServiceCollection services)
        {
            services.AddArchiveXStorage().AddArchiveXPreview();
            if (limits is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(limits));
            }

            configure?.Invoke(services);
        }

        var library = directory is null
            ? await TestLibrary.CreateAsync(Configure)
            : await TestLibrary.CreateAsync(directory, Configure);
        return new PreviewHost(library);
    }

    /// <summary>Writes a file under the test folder and catalogs it as a referenced item with its real size and time.</summary>
    public async Task<LibraryItem> AddReferencedFileAsync(string name, byte[] content)
    {
        var path = Synthetic.Write(Path.Combine(FilesRoot, name), content);
        return await CatalogReferencedAsync(name, path);
    }

    public Task<LibraryItem> CatalogReferencedAsync(string name, string path)
    {
        var info = new FileInfo(path);
        Library.Clock.UtcNow = Library.Clock.UtcNow.AddSeconds(1);
        return Library.Catalog.AddItemAsync(
            new NewLibraryItem(name, info.Length),
            new NewReferencedLocation(path, info.Length)
            {
                LastWriteUtc = DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()),
            });
    }

    /// <summary>Imports a generated file into the managed vault through the real importer.</summary>
    public async Task<LibraryItem> ImportManagedAsync(string name, byte[] content)
    {
        var path = Synthetic.Write(Library.Directory.Combine("import", name), content);
        var result = await Library.Get<IManagedImporter>().ImportAsync(new ImportRequest(path));
        return result.Item;
    }

    /// <summary>SHA-256, size, timestamps and attributes of every file under <paramref name="root"/>.</summary>
    public static SortedDictionary<string, string> Snapshot(string root)
    {
        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(root))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            var info = new FileInfo(file);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            result[file] = $"{Convert.ToHexString(SHA256.HashData(stream))}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{info.CreationTimeUtc.Ticks}|{info.Attributes}";
        }

        return result;
    }

    /// <summary>True when the file can be opened exclusively, i.e. no handle (from ArchiveX or anyone) is open on it.</summary>
    public static bool IsUnlocked(string path)
    {
        try
        {
            // Share mode None fails while any other handle (with any access) is open on the file.
            using var exclusive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void Dispose() => Library.Dispose();
}
