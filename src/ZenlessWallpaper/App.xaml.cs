using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using ZenlessWallpaper.Diagnostics;
using ZenlessWallpaper.Graphics;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Reveal;
using ZenlessWallpaper.Services;
using ZenlessWallpaper.Settings;
using ZenlessWallpaper.Tray;

namespace ZenlessWallpaper;

public partial class App : Application
{
    private const string MutexName = @"Local\ZenlessWallpaper.SingleInstance";
    private static readonly TimeSpan WatchdogDebounce = TimeSpan.FromSeconds(2);

    private static int _shutdownState;

    private readonly SemaphoreSlim _applyGate = new(1, 1);

    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private bool _isExiting;

    private ConfigService? _configService;
    private LibraryService? _libraryService;
    private MonitorService? _monitorService;
    private RevealManager? _revealManager;
    private WatchdogService? _watchdog;
    private TrayIcon? _trayIcon;
    private SettingsWindow? _settingsWindow;

    private AppConfig _config = new();
    private IReadOnlyList<CharacterEntry> _characters = Array.Empty<CharacterEntry>();
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    private string _monitorSignature = string.Empty;
    private DateTime _lastApplyUtc = DateTime.MinValue;
    private DateTime _lastWatchdogRebuildUtc = DateTime.MinValue;
    private DateTime _lastRevealRetry = DateTime.UtcNow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        LogService.Initialize();

        var options = ParseOptions(e.Args);

        if (options.FixNvidiaOverlay)
        {
            var result = NvidiaProfileService.Register();
            LogService.Info($"NVIDIA profile helper: {result.Message}");
            if (!options.Quiet)
            {
                MessageBox.Show(result.Message, "Zenless Wallpaper", MessageBoxButton.OK,
                    result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            Shutdown(result.Success ? 0 : 1);
            return;
        }

        if (options.Diagnostics)
        {
            var exitCode = DiagnosticsService.Run(
                options.LibraryPath,
                new ConfigService(),
                new LibraryService(),
                new MonitorService());
            LogService.Info($"Diagnostics mode finished with exit code {exitCode}.");
            Shutdown(exitCode);
            return;
        }

        if (options.WallpaperMap)
        {
            var exitCode = DiagnosticsService.RunWallpaperMap(new MonitorService());
            LogService.Info($"Wallpaper map mode finished with exit code {exitCode}.");
            Shutdown(exitCode);
            return;
        }

        if (options.GpuProbe)
        {
            var exitCode = GpuProbeService.Run();
            LogService.Info($"GPU probe finished with exit code {exitCode}.");
            Shutdown(exitCode);
            return;
        }

        if (options.DCompProbe)
        {
            var exitCode = DCompProbeService.Run();
            LogService.Info($"DComp probe finished with exit code {exitCode}.");
            Shutdown(exitCode);
            return;
        }

        if (options.ProgmanProbe)
        {
            var exitCode = ProgmanProbeService.Run();
            LogService.Info($"Progman probe finished with exit code {exitCode}.");
            Shutdown(exitCode);
            return;
        }

        if (options.TextProbe)
        {
            var exitCode = TextOverlayProbe.Run(options.LibraryPath);
            LogService.Info($"Text overlay probe finished with exit code {exitCode}.");
            Shutdown(exitCode);
            return;
        }

        LogService.RegisterGlobalExceptionHandlers(Dispatcher);

        try
        {
            _instanceMutex = new Mutex(
                initiallyOwned: true,
                MutexName,
                out var createdNew);
            _ownsMutex = createdNew;

            if (!createdNew)
            {
                LogService.Info("A second GUI instance was started; exiting.");
                MessageBox.Show(
                    "Zenless Wallpaper is already running. Use the tray icon to open settings.",
                    "Zenless Wallpaper",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                DisposeMutex();
                Shutdown(0);
                return;
            }

            InitializeGui(options.LibraryPath);
        }
        catch (Exception exception)
        {
            LogService.Exception("Startup failed", exception);
            MessageBox.Show(
                "Zenless Wallpaper could not start. See the log for details:\n" + LogService.LogPath,
                "Zenless Wallpaper",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            ExitApplication();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ShutdownCore();
        base.OnExit(e);
    }

    private void InitializeGui(string? libraryArgument)
    {
        _configService = new ConfigService();
        _libraryService = new LibraryService();
        _monitorService = new MonitorService();
        _revealManager = new RevealManager();

        _config = _configService.Load();
        _monitors = _monitorService.GetMonitors();
        _monitorSignature = MonitorService.Signature(_monitors);
        _characters = ResolveCharacters(libraryArgument, persist: true);

        LogStartupSummary();

        StartupService.Reconcile(_config.StartWithWindows);
        ApplyWallpaperAndReveal();

        _watchdog = new WatchdogService(OnWatchdogTick);
        _watchdog.Start();

        _trayIcon = new TrayIcon(OpenSettings, Reload, FixNvidiaOverlay, ExitApplication);

        if (_config.StartMinimized)
        {
            LogService.Info("Starting minimized to tray.");
        }
        else
        {
            LogService.Info("Opening settings window on startup.");
            Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(OpenSettings));
        }
    }

    private IReadOnlyList<CharacterEntry> ResolveCharacters(string? libraryArgument, bool persist)
    {
        if (_libraryService is null)
        {
            return Array.Empty<CharacterEntry>();
        }

        var resolution = _libraryService.Resolve(libraryArgument, _config.LibraryFolder);
        LogService.Info(
            $"Library resolution: source={resolution.Source}, path={resolution.Path ?? "(none)"}, persist={resolution.ShouldPersist}.");

        if (persist
            && resolution.ShouldPersist
            && resolution.Path is not null
            && !string.Equals(_config.LibraryFolder, resolution.Path, StringComparison.OrdinalIgnoreCase))
        {
            _config.LibraryFolder = resolution.Path;
            try
            {
                _configService?.Save(_config);
            }
            catch (Exception exception)
            {
                LogService.Exception("Could not persist the resolved library path", exception);
            }
        }

        return resolution.Path is null
            ? Array.Empty<CharacterEntry>()
            : _libraryService.Scan(resolution.Path);
    }

    /// <summary>
    /// Applies the DirectComposition overlay for the current characters and
    /// monitors. The Windows wallpaper is never modified by this app, so the
    /// user's image, position and background color stay exactly as set.
    /// </summary>
    private bool ApplyWallpaperAndReveal()
    {
        _lastApplyUtc = DateTime.UtcNow;

        var revealed = _revealManager?.Apply(_config, _characters, _monitors) ?? false;
        if (!revealed
            && HasAssignedCharacter(_config)
            && _characters.Count > 0)
        {
            LogService.Warn("Reveal overlays absent after apply.");
        }

        LogService.Info(
            $"Reveal apply result: revealed={revealed}, " +
            $"characters={_characters.Count}, monitors={_monitors.Count}.");

        return revealed;
    }

    private bool OnWatchdogTick()
    {
        if (_isExiting
            || _monitorService is null
            || _revealManager is null)
        {
            return false;
        }

        var monitors = _monitorService.GetMonitors();
        if (monitors.Count == 0 && _monitors.Count > 0)
        {
            // A transient empty enumeration (for example during a desktop
            // switch) must not disturb the current overlays.
            return false;
        }

        var signature = MonitorService.Signature(monitors);
        var monitorChanged = !string.Equals(signature, _monitorSignature, StringComparison.Ordinal);
        var now = DateTime.UtcNow;
        var rebuilt = false;

        if (monitorChanged
            && now - _lastWatchdogRebuildUtc >= WatchdogDebounce
            && now - _lastApplyUtc >= WatchdogDebounce)
        {
            _lastWatchdogRebuildUtc = now;
            _monitors = monitors;
            _monitorSignature = signature;

            LogService.Info(
                $"Watchdog reapply: monitorChanged={monitorChanged}, " +
                $"monitors={monitors.Count}.");

            ApplyWallpaperAndReveal();
            rebuilt = true;
        }

        if (_revealManager.EnsureDesktopZOrder())
        {
            LogService.Warn("Desktop z-order repaired (DefView above / WorkerW bottom re-asserted).");
        }

        if (!_revealManager.IsVisible
            && HasAssignedCharacter(_config)
            && _characters.Count > 0
            && (now - _lastRevealRetry) >= TimeSpan.FromSeconds(15))
        {
            LogService.Warn("No reveal overlays; retrying Apply.");
            _lastRevealRetry = now;
            if (_revealManager.Apply(_config, _characters, _monitors))
            {
                LogService.Info("Reveal overlays recovered.");
            }

            rebuilt = true;
        }

        return rebuilt;
    }

    private static bool HasAssignedCharacter(AppConfig config)
    {
        if (config.Assignments is null)
        {
            return false;
        }

        foreach (var pair in config.Assignments)
        {
            if (!string.IsNullOrWhiteSpace(pair.Value))
            {
                return true;
            }
        }

        return false;
    }

    private void OpenSettings()
    {
        if (_isExiting)
        {
            return;
        }

        try
        {
            if (_monitorService is not null)
            {
                _monitors = _monitorService.GetMonitors();
                _monitorSignature = MonitorService.Signature(_monitors);
            }

            if (_settingsWindow is null)
            {
                _settingsWindow = new SettingsWindow(
                    _config,
                    _characters,
                    _monitors,
                    ScanLibrary,
                    GetMonitors,
                    ApplySettingsAsync,
                    GetEffectiveConfigSnapshot,
                    PersistConfigSnapshot);
                _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            }
            else
            {
                _settingsWindow.UpdateData(_config, _characters, _monitors);
            }

            _settingsWindow.Show();
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }

            _settingsWindow.Activate();
        }
        catch (Exception exception)
        {
            LogService.Exception("Opening settings failed", exception);
        }
    }

    private IReadOnlyList<CharacterEntry> ScanLibrary(string path, CancellationToken ct)
    {
        return _libraryService?.Scan(path, ct) ?? Array.Empty<CharacterEntry>();
    }

    private IReadOnlyList<MonitorInfo> GetMonitors()
    {
        return _monitorService?.GetMonitors() ?? Array.Empty<MonitorInfo>();
    }

    internal AppConfig GetEffectiveConfigSnapshot()
    {
        return _config.Clone();
    }

    private void PersistConfigSnapshot(AppConfig config)
    {
        try
        {
            var candidate = config.Clone();
            candidate.Normalize();
            candidate.Version = AppConfig.CurrentVersion;
            _configService?.Save(candidate);
        }
        catch (Exception exception)
        {
            LogService.Exception("Saving pending settings on exit failed", exception);
        }
    }

    private async Task<ApplyOutcome> ApplySettingsAsync(
        AppConfig updated,
        ApplyScope scope,
        long generation,
        CancellationToken cancellationToken)
    {
        if (_isExiting || cancellationToken.IsCancellationRequested)
        {
            return new ApplyOutcome(false, "cancelled");
        }

        try
        {
            await _applyGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new ApplyOutcome(false, "cancelled");
        }

        try
        {
            var candidate = updated.Clone();
            candidate.Normalize();
            candidate.Version = AppConfig.CurrentVersion;

            // Persist first: a failed save must leave both the in-memory
            // config and the file at the previous generation.
            if (cancellationToken.IsCancellationRequested)
            {
                return new ApplyOutcome(false, "cancelled");
            }

            _configService?.Save(candidate);

            // _config is intentionally not assigned yet: the async reveal apply
            // may be superseded, and a stale apply must not become the live
            // config. It is committed only after the apply succeeds.
            if (scope == ApplyScope.Full)
            {
                StartupService.Reconcile(candidate.StartWithWindows);

                var libraryFolder = candidate.LibraryFolder;
                _characters = libraryFolder is null
                    ? Array.Empty<CharacterEntry>()
                    : await Task.Run(() => ScanLibrary(libraryFolder, CancellationToken.None));

                if (_monitorService is not null)
                {
                    _monitors = _monitorService.GetMonitors();
                    _monitorSignature = MonitorService.Signature(_monitors);
                }
            }

            var applied = await ApplyWallpaperAndRevealAsync(
                candidate,
                generation,
                cancellationToken);

            if (applied)
            {
                _config = candidate.Clone();
                _config.Normalize();
                LogStartupSummary();
                return new ApplyOutcome(true, null);
            }

            // Superseded, cancelled or disposed: leave _config untouched.
            return new ApplyOutcome(false, "cancelled");
        }
        catch (OperationCanceledException)
        {
            return new ApplyOutcome(false, "cancelled");
        }
        catch (Exception exception)
        {
            LogService.Exception("Apply settings failed", exception);
            return new ApplyOutcome(false, exception.Message);
        }
        finally
        {
            _applyGate.Release();
        }
    }

    private async Task<bool> ApplyWallpaperAndRevealAsync(
        AppConfig config,
        long generation,
        CancellationToken ct)
    {
        var applied = _revealManager is not null
            && await _revealManager.ApplyAsync(config, _characters, _monitors, generation, ct);
        _lastApplyUtc = DateTime.UtcNow;
        LogService.Info(
            $"Reveal async apply result: applied={applied}, " +
            $"characters={_characters.Count}, monitors={_monitors.Count}.");
        return applied;
    }

    private void FixNvidiaOverlay()
    {
        try
        {
            var processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                LogService.Warn(
                    "NVIDIA overlay helper could not start: the executable path is unavailable.");
                return;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = processPath,
                UseShellExecute = true,
                Verb = "runas",
                Arguments = "--fix-nvidia-overlay",
            };

            Process.Start(startInfo);
            LogService.Info("Requested the elevated NVIDIA overlay profile helper.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            // UAC was cancelled (ERROR_CANCELLED = 1223) or elevation is blocked.
            LogService.Info(
                $"NVIDIA overlay helper elevation was cancelled or unavailable: {exception.Message}");
        }
        catch (Exception exception)
        {
            LogService.Exception("Starting the NVIDIA overlay helper failed", exception);
        }
    }

    private void Reload()
    {
        if (_isExiting)
        {
            return;
        }

        try
        {
            LogService.Info("Reload requested from tray.");
            _config = _configService?.Load() ?? new AppConfig();
            _characters = ResolveCharacters(libraryArgument: null, persist: true);

            if (_monitorService is not null)
            {
                _monitors = _monitorService.GetMonitors();
                _monitorSignature = MonitorService.Signature(_monitors);
            }

            StartupService.Reconcile(_config.StartWithWindows);
            LogStartupSummary();
            ApplyWallpaperAndReveal();

            if (_settingsWindow is { IsVisible: true })
            {
                _settingsWindow.UpdateData(_config, _characters, _monitors);
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Reload failed", exception);
        }
    }

    private void ExitApplication()
    {
        ShutdownCore();
        Shutdown(0);
    }

    internal void RequestExit()
    {
        ExitApplication();
    }

    /// <summary>
    /// Single idempotent teardown path. The first caller performs the work; any
    /// later call is a silent no-op and never throws.
    /// </summary>
    private void ShutdownCore()
    {
        if (Interlocked.Exchange(ref _shutdownState, 1) != 0)
        {
            return;
        }

        _isExiting = true;
        LogService.Info("Exit requested.");

        try
        {
            _watchdog?.Dispose();
        }
        catch (Exception exception)
        {
            LogService.Exception("Watchdog dispose failed", exception);
        }

        try
        {
            _trayIcon?.Dispose();
        }
        catch (Exception exception)
        {
            LogService.Exception("Tray dispose failed", exception);
        }

        try
        {
            _settingsWindow?.CloseForExit();
        }
        catch (Exception exception)
        {
            LogService.Exception("Settings close failed", exception);
        }

        try
        {
            StaImageLoader.Shared.Dispose();
        }
        catch (Exception exception)
        {
            LogService.Exception("Image loader dispose failed", exception);
        }

        try
        {
            _revealManager?.Dispose();
        }
        catch (Exception exception)
        {
            LogService.Exception("Reveal dispose failed", exception);
        }

        try
        {
            LogService.Info("Application exited.");
        }
        catch (Exception exception)
        {
            LogService.Exception("Final log write failed", exception);
        }

        try
        {
            LogService.Shutdown();
        }
        catch (Exception exception)
        {
            LogService.Exception("Log shutdown failed", exception);
        }

        try
        {
            DisposeMutex();
        }
        catch (Exception exception)
        {
            LogService.Exception("Mutex dispose failed", exception);
        }
    }

    private void DisposeMutex()
    {
        if (_instanceMutex is null)
        {
            return;
        }

        try
        {
            if (_ownsMutex)
            {
                _instanceMutex.ReleaseMutex();
                _ownsMutex = false;
            }
        }
        catch (ApplicationException exception)
        {
            LogService.Exception("Mutex release failed", exception);
        }
        finally
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
    }

    private void LogStartupSummary()
    {
        LogService.Info(
            $"Startup summary: config={_configService?.ConfigPath ?? "(none)"}, " +
            $"library={_config.LibraryFolder ?? "(none)"}, characters={_characters.Count}, " +
            $"monitors={_monitors.Count}, radius={_config.RadiusDips:0.#}, " +
            $"startWithWindows={_config.StartWithWindows}, assignments={_config.Assignments.Count}.");

        foreach (var monitor in _monitors)
        {
            LogService.Info($"Monitor: {monitor}");
        }
    }

    private static StartupOptions ParseOptions(IReadOnlyList<string> args)
    {
        var diagnostics = false;
        var wallpaperMap = false;
        var gpuProbe = false;
        var dcompProbe = false;
        var progmanProbe = false;
        var textProbe = false;
        var fixNvidiaOverlay = false;
        var quiet = false;
        string? libraryPath = null;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            if (string.Equals(argument, "--diagnostics", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics = true;
                continue;
            }

            if (string.Equals(argument, "--wallpaper-map", StringComparison.OrdinalIgnoreCase))
            {
                wallpaperMap = true;
                continue;
            }

            if (string.Equals(argument, "--gpu-probe", StringComparison.OrdinalIgnoreCase))
            {
                gpuProbe = true;
                continue;
            }

            if (string.Equals(argument, "--dcomp-probe", StringComparison.OrdinalIgnoreCase))
            {
                dcompProbe = true;
                continue;
            }

            if (string.Equals(argument, "--progman-probe", StringComparison.OrdinalIgnoreCase))
            {
                progmanProbe = true;
                continue;
            }

            if (string.Equals(argument, "--text-probe", StringComparison.OrdinalIgnoreCase))
            {
                textProbe = true;
                continue;
            }

            if (string.Equals(argument, "--fix-nvidia-overlay", StringComparison.OrdinalIgnoreCase))
            {
                fixNvidiaOverlay = true;
                continue;
            }

            if (string.Equals(argument, "--quiet", StringComparison.OrdinalIgnoreCase))
            {
                quiet = true;
                continue;
            }

            if (string.Equals(argument, "--library", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 < args.Count)
                {
                    libraryPath = args[++index];
                }

                continue;
            }

            const string libraryPrefix = "--library=";
            if (argument.StartsWith(libraryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                libraryPath = argument[libraryPrefix.Length..];
            }
        }

        if (string.IsNullOrWhiteSpace(libraryPath))
        {
            libraryPath = null;
        }
        else
        {
            libraryPath = libraryPath.Trim().Trim('"');
        }

        return new StartupOptions(
            diagnostics,
            wallpaperMap,
            gpuProbe,
            dcompProbe,
            progmanProbe,
            textProbe,
            fixNvidiaOverlay,
            quiet,
            libraryPath);
    }

    private readonly record struct StartupOptions(
        bool Diagnostics,
        bool WallpaperMap,
        bool GpuProbe,
        bool DCompProbe,
        bool ProgmanProbe,
        bool TextProbe,
        bool FixNvidiaOverlay,
        bool Quiet,
        string? LibraryPath);
}
