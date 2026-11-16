namespace ArchiveX.Integration.Tests;

internal static class RepositoryLayout
{
    /// <summary>Walks up from the test binaries to the directory containing ArchiveX.sln.</summary>
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ArchiveX.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (ArchiveX.sln) not found.");
    }
}
