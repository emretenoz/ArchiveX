using ArchiveX.Application.Abstractions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Dashboard shell. Library statistics are deliberately not shown until the catalog
/// database exists (Phase 2): ArchiveX never displays estimated or fabricated numbers.
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    public DashboardViewModel(IAppPaths paths)
    {
        DataDirectory = paths.Root;
        LogsDirectory = paths.LogsDirectory;
    }

    public string DataDirectory { get; }

    public string LogsDirectory { get; }

    public string Version { get; } = AppInfo.Version;
}
