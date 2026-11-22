using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Storage;
using ArchiveX.Application.Versioning;
using ArchiveX.Indexing;
using ArchiveX.Infrastructure;
using ArchiveX.Infrastructure.Logging;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Preview;
using ArchiveX.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Serilog;

namespace ArchiveX.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private readonly IHost _host;
    private MainWindow? _window;

    public App()
    {
        var paths = AppPaths.FromEnvironment();
        paths.EnsureDirectories();

        // One process per data folder (audit AUD-003): a second launch shows the first window and exits here, before it
        // creates a log file, opens the database or "recovers" the session that is still running.
        try
        {
            SingleInstance.EnsureFirstOrExit(paths);
        }
        catch (ArchiveX.Application.Security.UnsafePathException ex)
        {
            using var fatal = LoggingSetup.CreateLogger(paths);
            fatal.Fatal(ex, "ArchiveX cannot make sure it is the only copy using this data folder");
            throw;
        }

        var logger = LoggingSetup.CreateLogger(paths);
        Log.Logger = logger;
        RegisterCrashHandlers();
        Log.Information("ArchiveX {Version} ({FileVersion}, {Package}) bootstrapping. Data root: {Root}",
            AppInfo.InformationalVersion, AppInfo.FileVersion, AppInfo.Package?.FullName ?? "unpackaged", paths.Root);

        try
        {
            _host = BuildHost(paths, logger);

            // Language must be chosen before any XAML resources are loaded.
            var settings = _host.Services.GetRequiredService<ISettingsService>();
            StartupLanguage = settings.Current.Language;
            _host.Services.GetRequiredService<StartupState>().Language = StartupLanguage;
            LanguageSetup.Apply(StartupLanguage);
            Log.Information("Startup language preference: {Language}", StartupLanguage);

            InitializeComponent();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application construction failed");
            Log.CloseAndFlush();
            throw;
        }
    }

    private static IHost BuildHost(AppPaths paths, Serilog.Core.Logger logger)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Services.AddSerilog(logger, dispose: true);
        builder.Services.AddSingleton(new ArchiveX.Application.Diagnostics.ApplicationInfo(AppInfo.Version));
        builder.Services
            .AddArchiveXInfrastructure(paths)
            .AddArchiveXApplication()
            .AddArchiveXStorage()
            .AddArchiveXIndexing()
            .AddArchiveXPreview()
            .AddArchiveXDiagnostics();

        builder.Services.AddSingleton<ILocalizer, ResourceLocalizer>();
        builder.Services.AddSingleton<ThemeService>();
        builder.Services.AddSingleton<WindowContext>();
        builder.Services.AddSingleton(new StartupState());
        builder.Services.AddSingleton(AppFactsReader.Read());
        // Phase 11 seams for ArchiveX.Presentation (ADR-081). The dispatcher is created lazily by the first page, on the UI thread.
        builder.Services.AddSingleton<IUiDispatcher, WinUiDispatcher>();
        builder.Services.AddSingleton<UiaAnnouncer>(); // Phase 18 (ADR-138): screen-reader notifications
        builder.Services.AddSingleton<IAnnouncer>(sp => sp.GetRequiredService<UiaAnnouncer>());
        builder.Services.AddSingleton<IImageFactory, XamlImageFactory>();
        builder.Services.AddSingleton<IIncrementalCollectionFactory, XamlIncrementalCollectionFactory>();
        builder.Services.AddSingleton<ShellNavigator>();
        builder.Services.AddSingleton<INavigationService>(sp => sp.GetRequiredService<ShellNavigator>());
        builder.Services.AddArchiveXPresentation();
        builder.Services.AddSingleton<MainWindow>();

        return builder.Build();
    }

    public static IServiceProvider Services => ((App)Current)._host.Services;

    /// <summary>Language in effect for this process; changes apply after restart.</summary>
    public static LanguagePreference StartupLanguage { get; private set; }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Phase 11: report any database connection opened on the UI thread (it would block the window).
        ArchiveX.Application.Abstractions.UiThreadGuard.IsUiThread = static () => Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() is not null;
        ArchiveX.Application.Abstractions.UiThreadGuard.Violation += static (_, v) =>
        {
            if (ArchiveX.Application.Abstractions.UiThreadGuard.Count <= 20)
            {
                Log.Warning("A {Operation} was opened on the UI thread (it blocks the window). Stack: {Stack}", v.Operation, v.StackTrace);
            }
        };

        try
        {
            await _host.StartAsync();

            // Data written by a newer ArchiveX (format or schema this build does not know) is never opened or
            // modified: not even a scheduled restore runs (ADR-056).
            var compatibility = CheckDataCompatibility();

            // A restore the user confirmed in the previous session is applied before anything opens the database
            // (the current database is preserved, never deleted).
            if (compatibility)
            {
                ApplyScheduledRestore();
            }

            // Create/migrate the library database before any page queries it. Failures do not throw:
            // the database reports State = Failed and the UI explains it instead of crashing.
            var database = _host.Services.GetRequiredService<ILibraryDatabase>();
            await database.InitializeAsync();
            if (database.State == DatabaseState.Ready)
            {
                _host.Services.GetRequiredService<DataCompatibilityService>().RecordOpened(AppInfo.SemanticVersion, database.SchemaVersion);
                await RecoverInterruptedImportsAsync();
                await StartJobsAsync();
                VerifyRestoredCatalogInBackground();
            }

            _window = _host.Services.GetRequiredService<MainWindow>();
            _window.Closed += OnMainWindowClosed;
            _window.Activate();
            SingleInstance.ActivationRequested += OnActivationRequested;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            await Log.CloseAndFlushAsync();
            throw;
        }
    }

    /// <summary>Another launch for the same data folder asked this instance to come forward (raised on a pool thread).</summary>
    private void OnActivationRequested(object? sender, EventArgs e)
    {
        var window = _window;
        window?.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                window.Activate();
                SingleInstance.BringToFront(WinRT.Interop.WindowNative.GetWindowHandle(window));
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
            {
                Log.Debug(ex, "The window could not be brought forward (it is closing)");
            }
        });
    }

    /// <summary>Returns false (and keeps the database closed) when the data belongs to a newer ArchiveX.</summary>
    private bool CheckDataCompatibility()
    {
        var database = _host.Services.GetRequiredService<ArchiveX.Infrastructure.Persistence.LibraryDatabase>();
        var result = _host.Services.GetRequiredService<DataCompatibilityService>().Check(AppInfo.SemanticVersion, database.SupportedSchemaVersion);
        if (!result.CanOpen)
        {
            database.RefuseToOpen(result.Explanation);
        }

        return result.CanOpen;
    }

    private void ApplyScheduledRestore()
    {
        try
        {
            var paths = _host.Services.GetRequiredService<ArchiveX.Application.Abstractions.IAppPaths>();
            var clock = _host.Services.GetRequiredService<ArchiveX.Application.Abstractions.IClock>();
            var logger = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Restore");
            var outcome = ArchiveX.Infrastructure.Persistence.DatabaseRestorer.ApplyPendingRestore(paths, clock.UtcNow, logger);
            _host.Services.GetRequiredService<StartupState>().Restore = outcome;
            if (outcome is { KeepDatabaseClosed: true })
            {
                // Phase 10: an interrupted restore left the original database outside its place; never create an empty one.
                _host.Services.GetRequiredService<ArchiveX.Infrastructure.Persistence.LibraryDatabase>().RefuseToOpen(outcome.Message, DatabaseFailureKind.Storage);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log.Error(ex, "A scheduled database restore could not be read or applied; the current database was kept");
        }
    }

    /// <summary>
    /// Starts the persistent job engine (after import recovery, so no import is running): reconciles jobs left running by
    /// a crash, resumes what is safe to resume, and queues routine maintenance (cache trim, quick database check,
    /// incremental vault verification) at maintenance priority.
    /// </summary>
    private async Task StartJobsAsync()
    {
        // Phase 17: before any job runs (a resumed classifier run starts over), finish interrupted plugin removals, delete staging
        // leftovers and pending label runs. Registry and folders only: no plugin code is loaded or started here.
        try
        {
            var actions = await _host.Services.GetRequiredService<ArchiveX.Application.Plugins.PluginService>().RecoverAsync();
            Log.Information("Plugin recovery: {Actions} action(s)", actions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException)
        {
            Log.Warning(ex, "Plugin recovery could not finish; it is tried again at the next start");
        }

        try
        {
            await _host.Services.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>().StartAsync();
            if (_host.Services.GetRequiredService<ILibraryDatabase>().PreviousSessionEndedUnexpectedly)
            {
                await _host.Services.GetRequiredService<ArchiveX.Application.Activity.IActivityLog>().RecordAsync(
                    new ArchiveX.Application.Activity.NewActivity(ArchiveX.Domain.Jobs.ActivityCategory.Recovery, ArchiveX.Domain.Jobs.ActivityResult.Warning,
                        "recovery.unclean-shutdown", "The previous session ended unexpectedly. The library database passed its start-up check; interrupted work was reconciled."));
            }

            var restore = _host.Services.GetRequiredService<StartupState>().Restore;
            if (restore is not null)
            {
                await _host.Services.GetRequiredService<ArchiveX.Application.Activity.IActivityLog>().RecordAsync(
                    new ArchiveX.Application.Activity.NewActivity(ArchiveX.Domain.Jobs.ActivityCategory.Recovery,
                        restore.Succeeded ? ArchiveX.Domain.Jobs.ActivityResult.Succeeded : ArchiveX.Domain.Jobs.ActivityResult.Failed,
                        restore.Succeeded ? "recovery.restore.applied" : "recovery.restore.failed", restore.Message)
                    {
                        Arguments = [restore.BackupFileName],
                    });
            }

            // Phase 12: while content indexing is on, scans and imports queue an incremental extraction.
            var content = _host.Services.GetRequiredService<ArchiveX.Application.Search.ContentIndexCoordinator>();
            content.QueueFailed += (_, ex) => Log.Warning(ex, "Content indexing could not be queued; it is tried again after the next scan or start");
            content.Start();

            // Phase 13: media analysis (on by default) follows scans and imports, and catches up with the library at start-up.
            var media = _host.Services.GetRequiredService<ArchiveX.Application.Media.MediaAnalysisCoordinator>();
            media.QueueFailed += (_, ex) => Log.Warning(ex, "Media analysis could not be queued; it is tried again after the next scan or start");
            media.Start();
            await _host.Services.GetRequiredService<ArchiveX.Application.Media.MediaAnalysisService>().QueueIfEnabledAsync();

            // Phase 15: storage monitoring (drive arrivals and removals, share reachability, bounded checks with back-off).
            _host.Services.GetRequiredService<ArchiveX.Application.Sources.StorageMonitor>().Start();

            // Phase 14: close or resume automation runs left by the previous session, follow scans and imports, catch up on
            // triggers missed while closed, then start folder watching (opt-in) and scheduled scans (only while ArchiveX runs).
            var automation = _host.Services.GetRequiredService<ArchiveX.Application.Automation.AutomationService>();
            await automation.ReconcileRunsAsync();
            _host.Services.GetRequiredService<ArchiveX.Application.Automation.AutomationCoordinator>().Start();
            var caughtUp = await automation.CatchUpTriggersAsync();
            Log.Information("Automation: {Count} triggered run(s) caught up", caughtUp);
            _host.Services.GetRequiredService<ArchiveX.Application.Automation.AutomationMonitor>().Start();
            // Phase 16: an import left "applying" becomes resumable; received files whose bytes were verified are verified again,
            // finalized and recorded (nothing unverified is moved). No socket is opened here: LAN receiving is always user-started.
            try
            {
                var imports = await _host.Services.GetRequiredService<ArchiveX.Application.Sync.MetadataImportService>().RecoverInterruptedAsync();
                var transfers = await _host.Services.GetRequiredService<ArchiveX.Application.Sync.ILanSyncService>().RecoverAsync();
                Log.Information("Device sync recovery: {Imports} import(s), {Transfers} transfer step(s) reconciled", imports, transfers);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException)
            {
                Log.Warning(ex, "Device sync recovery could not finish; it is tried again at the next start");
            }

            var queued = await _host.Services.GetRequiredService<ArchiveX.Application.Integrity.MaintenancePlanner>().PlanAsync();
            Log.Information("Maintenance planned: {Queued} job(s) queued", queued);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException)
        {
            Log.Error(ex, "The job engine could not start; background tasks will be retried at the next start");
        }
    }

    /// <summary>
    /// Phase 10: after a restore, compare the restored catalog with the vault and referenced folders (presence only, read-only)
    /// so the Recovery page can say what was and was not recovered. Runs off the UI thread; failures are only logged.
    /// </summary>
    private void VerifyRestoredCatalogInBackground()
    {
        if (_host.Services.GetRequiredService<StartupState>().Restore is not { Succeeded: true })
        {
            return;
        }

        var health = _host.Services.GetRequiredService<IDatabaseHealth>();
        _ = Task.Run(async () =>
        {
            try
            {
                await health.VerifyRestoredCatalogAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException)
            {
                Log.Warning(ex, "The restored catalog could not be compared with storage");
            }
        });
    }

    /// <summary>Cleans up imports interrupted by a previous crash before any new import can start.</summary>
    private async Task RecoverInterruptedImportsAsync()
    {
        try
        {
            var report = await _host.Services.GetRequiredService<IImportRecovery>().RecoverAsync();
            _host.Services.GetRequiredService<StartupState>().Recovery = report;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException)
        {
            Log.Error(ex, "Import recovery failed; it will be retried at the next start");
        }
    }

    private async void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        SingleInstance.ActivationRequested -= OnActivationRequested;
        try
        {
            await _host.Services.GetRequiredService<ArchiveX.Application.Sources.StorageMonitor>().StopAsync();
            await _host.Services.GetRequiredService<ArchiveX.Application.Automation.AutomationMonitor>().StopAsync();

            // Phase 17: end every plugin host now (they would also die with the job object when ArchiveX exits).
            _host.Services.GetRequiredService<ArchiveX.Application.Plugins.PluginService>().StopAll();

            // Graceful stop first: running jobs save a checkpoint and are recorded as interrupted (resumed at next start).
            var scheduler = _host.Services.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>();
            using (var jobsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                await scheduler.StopAsync(jobsTimeout.Token);
            }

            // Phase 10: background work has stopped; record the clean end so the next start skips the deep database check.
            // If a job did not stop in time it may still be writing when the process ends: the session is then left marked
            // open, and the next start runs the check, exactly as after a crash.
            if (scheduler.ExecutingCount == 0)
            {
                _host.Services.GetRequiredService<ILibraryDatabase>().MarkSessionClosed();
            }
            else
            {
                Log.Warning("{Count} job(s) were still running at shutdown; the session is not marked as cleanly closed", scheduler.ExecutingCount);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _host.StopAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Host shutdown did not complete cleanly");
        }
        finally
        {
            Log.Information("ArchiveX stopped");
            try
            {
                _host.Dispose();
            }
            catch (Exception ex)
            {
                // This handler is async void on the UI thread: an exception escaping it is stowed and fail-fasts the
                // process (0xC000027B) after an otherwise clean shutdown. Record it instead. The host owns (and has just
                // disposed) the Serilog logger, so write to a fresh one.
                using var fallback = LoggingSetup.CreateLogger(AppPaths.FromEnvironment());
                fallback.Error(ex, "Disposing services failed during shutdown");
            }

            await Log.CloseAndFlushAsync();
        }
    }

    private void RegisterCrashHandlers()
    {
        UnhandledException += (_, e) =>
        {
            // A failed file or database operation that a page did not catch (most handlers are async void) must not end the
            // process: the operation itself failed cleanly (catalog writes are transactions), and ending the process would
            // also interrupt every running job. Anything else is a defect and still terminates, with the details logged.
            if (e.Exception is IOException or UnauthorizedAccessException or System.Data.Common.DbException or OperationCanceledException)
            {
                Log.Error(e.Exception, "An operation failed and the page did not handle the error; ArchiveX keeps running: {Message}", e.Message);
                e.Handled = true;
                return;
            }

            Log.Fatal(e.Exception, "Unhandled UI exception: {Message}", e.Message);
            Log.CloseAndFlush();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception (terminating: {Terminating})", e.IsTerminating);
            Log.CloseAndFlush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };
    }
}

internal static class LanguageSetup
{
    public static string? ToTag(LanguagePreference preference) => preference switch
    {
        LanguagePreference.English => "en-US",
        LanguagePreference.Turkish => "tr-TR",
        _ => null,
    };

    public static void Apply(LanguagePreference preference)
    {
        var tag = ToTag(preference);
        if (tag is null)
        {
            if (AppInfo.Package is null)
            {
                // "System", unpackaged: leave MRT's default language resolution untouched.
                // (Assigning an empty override is rejected with E_INVALIDARG in unpackaged apps.)
                return;
            }

            // "System", packaged: Windows stores PrimaryLanguageOverride in the package's settings, so an earlier explicit
            // choice would otherwise survive the switch back to "System" (found in Phase 7 installation tests). Follow the
            // Windows display language explicitly, exactly like the unpackaged build does.
            tag = string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "tr", StringComparison.OrdinalIgnoreCase) ? "tr-TR" : "en-US";
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = tag;
            return;
        }

        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = tag;
        var culture = CultureInfo.GetCultureInfo(tag);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }
}
