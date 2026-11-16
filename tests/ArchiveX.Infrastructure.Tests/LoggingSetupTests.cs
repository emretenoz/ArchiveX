using ArchiveX.Infrastructure.Logging;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests;

public class LoggingSetupTests
{
    [Fact]
    public void Logger_writes_to_logs_directory_with_invariant_formatting()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Path);

        using (var logger = LoggingSetup.CreateLogger(paths))
        {
            logger.Information("Test value {Value}", 1234.5);
        }

        var file = Assert.Single(Directory.GetFiles(paths.LogsDirectory, LoggingSetup.LogFilePrefix + "*.log"));
        var text = File.ReadAllText(file);
        Assert.Contains("[INF]", text, StringComparison.Ordinal);
        Assert.Contains("1234.5", text, StringComparison.Ordinal);
    }
}
