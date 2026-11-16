using System.Globalization;
using ArchiveX.Application.Abstractions;
using Serilog;
using Serilog.Events;

namespace ArchiveX.Infrastructure.Logging;

/// <summary>
/// Serilog configuration. Logs contain operational metadata only:
/// never document contents, and never secrets.
/// </summary>
public static class LoggingSetup
{
    public const string LogFilePrefix = "archivex-";

    public static Serilog.Core.Logger CreateLogger(IAppPaths paths, LogEventLevel minimumLevel = LogEventLevel.Information)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Directory.CreateDirectory(paths.LogsDirectory);

        return new LoggerConfiguration()
            .MinimumLevel.Is(minimumLevel)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("App", "ArchiveX")
            .WriteTo.File(
                path: Path.Combine(paths.LogsDirectory, LogFilePrefix + ".log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 20 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}",
                formatProvider: CultureInfo.InvariantCulture)
            .CreateLogger();
    }
}
