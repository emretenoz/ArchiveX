using System.Reflection;
using System.Runtime.InteropServices;
using ArchiveX.Application.Versioning;

namespace ArchiveX.App.Services;

/// <summary>Version and build facts of this ArchiveX process (About section, startup log, data compatibility).</summary>
internal static class AppInfo
{
    /// <summary>Full informational version, e.g. <c>0.1.0-preview+3f2a1b4c</c> (commit added by the release script / CI).</summary>
    public static string InformationalVersion { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    public static AppVersion SemanticVersion { get; } =
        AppVersion.TryParse(InformationalVersion, out var parsed) ? parsed : AppVersion.Create(0, 0, 0);

    /// <summary>Display version without build metadata, e.g. <c>0.1.0-preview</c>.</summary>
    public static string Version => SemanticVersion.ToDisplayString();

    /// <summary>Commit the binaries were built from, when the build recorded one.</summary>
    public static string? Commit => SemanticVersion.Build;

    public static string FileVersion { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? "0.0.0.0";

    public static string Configuration { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "unknown";

    public static string Runtime => $"{RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})";

    public static string OperatingSystem => RuntimeInformation.OSDescription;

    public static string WindowsAppRuntime
    {
        get
        {
            try
            {
                var reported = Microsoft.Windows.ApplicationModel.WindowsAppRuntime.RuntimeInfo.AsString;
                if (!string.IsNullOrWhiteSpace(reported))
                {
                    return reported;
                }
            }
            catch (Exception ex) when (ex is COMException or TypeLoadException or InvalidOperationException)
            {
                // Fall through to the file version below.
            }

            // Self-contained deployment (ADR-054): RuntimeInfo is empty, so report the bundled runtime's file version.
            var runtime = Path.Combine(AppContext.BaseDirectory, "Microsoft.WindowsAppRuntime.dll");
            var version = File.Exists(runtime) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(runtime).ProductVersion : null;
            return string.IsNullOrWhiteSpace(version) ? "unknown" : version + " (self-contained)";
        }
    }

    /// <summary>MSIX identity when running from an installed package; null for the unpackaged development build.</summary>
    public static PackageFacts? Package { get; } = ReadPackage();

    private static PackageFacts? ReadPackage()
    {
        try
        {
            var package = Windows.ApplicationModel.Package.Current;
            var v = package.Id.Version;
            return new PackageFacts(package.Id.FullName, package.Id.FamilyName, $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}",
                package.InstalledPath, package.SignatureKind.ToString());
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            // APPMODEL_ERROR_NO_PACKAGE: unpackaged process.
            return null;
        }
    }
}


internal static class AppFactsReader
{
    /// <summary>The facts view models show (ArchiveX.Presentation has no access to the Windows App SDK runtime).</summary>
    public static AppFacts Read() => new(
        AppInfo.Version, AppInfo.FileVersion, AppInfo.Configuration, AppInfo.Commit,
        $"{AppInfo.Runtime} · Windows App SDK {AppInfo.WindowsAppRuntime}", AppInfo.OperatingSystem, AppInfo.Package);
}
