namespace ArchiveX.Tests.Support;

/// <summary>
/// Disposable, isolated directory under %TEMP%\ArchiveX.Tests. Tests must only create
/// and destroy files inside such a directory, never in real user locations.
/// </summary>
public sealed class TestDirectory : IDisposable
{
    private static readonly string BaseRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ArchiveX.Tests");

    public TestDirectory()
    {
        Path = System.IO.Path.Combine(BaseRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        // Defensive: only ever delete inside the dedicated test root.
        var full = System.IO.Path.GetFullPath(Path);
        if (!full.StartsWith(System.IO.Path.GetFullPath(BaseRoot), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing to delete '{full}' outside the test root.");
        }

        try
        {
            // Managed blobs are read-only by design; clear the flag (inside the test root only) so cleanup works. Links are
            // never entered: a junction created by a security test must not lead this loop to files outside the test root.
            foreach (var file in Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                var attributes = File.GetAttributes(file);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }

            Directory.Delete(full, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a lingering handle must not fail the test.
        }
    }
}
