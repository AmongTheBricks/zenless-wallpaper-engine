using System.Diagnostics;
using System.Windows.Threading;
using ZenlessWallpaper.Graphics;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Overlay;
using ZenlessWallpaper.Rendering;
using ZenlessWallpaper.Services;
using ZenlessWallpaper.Text;

namespace ZenlessWallpaper.Reveal;

/// <summary>
/// Owns one desktop-hosted DirectComposition overlay per assigned monitor.
/// A single virtual-screen spring drives every overlay, so a circle that
/// crosses a monitor boundary is drawn as two half-circles with an identical
/// physical radius in the same frame.
/// </summary>
internal sealed class RevealManager : IDisposable
{
    // Semi-implicit Euler is stable while dt < 0.8284 / omega. The worst case
    // after the TrailSpeed multiplier is omega = 20 * 1.5 = 30 with the dt
    // clamp below at 0.025 s, so dt * omega = 0.75 < 0.8284: still stable.
    private const double SpringOmega = 20.0;
    private const double MinOmega = 1.0;
    private const double MaxOmega = 30.0;
    private const double SettleDistancePixels = 0.3;
    private const double SettleVelocityPixels = 0.5;
    private const int MinRefreshHz = 24;
    private const int MaxRefreshHz = 240;
    private const int DefaultRefreshHz = 60;
    private const int FullscreenPausedRefreshHz = 4;
    private const double FullscreenPausedPresentSeconds = 0.25;
    private const double FullscreenPollSeconds = 1.0;
    private const double ResumeFadeSeconds = 0.18;
    private const double CharacterFadeSeconds = 0.22;

    // Physical reveal metrics: 1u = 1 cm. Pixels-per-unit comes from the
    // monitor's true diagonal pixel density, clamped to a sane range so a bad
    // diagonal falls back to a 96-DPI-like scale instead of a giant circle.
    internal const double CentimetersPerInch = 2.54;
    internal const double MinPixelsPerUnit = 5.0;
    internal const double MaxPixelsPerUnit = 400.0;

    // A monitor/character that keeps failing to build is retried at most every
    // few minutes instead of rebuilding D3D11 devices on every watchdog tick.
    private const int MaxConsecutiveApplyFailures = 3;
    private static readonly TimeSpan ApplyFailureBackoff = TimeSpan.FromMinutes(5);
    internal static bool IsApplyFailureBackoffReached(int consecutiveFailures) =>
        consecutiveFailures >= MaxConsecutiveApplyFailures;

    private readonly CursorService _cursorService = new();
    private readonly Func<WorkerWDiscovery> _discoverDesktop;
    private DispatcherTimer _timer = null!;
    private readonly Dispatcher _dispatcher;
    private readonly Thread _overlayThread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // All overlay state below belongs to the dedicated overlay STA thread.
    // Public/synchronous entry points marshal through _dispatcher.
    private bool _isVisible;

    // Owned decode caches. The overlay reads them through the static hooks so
    // background preloads (StaImageLoader) and synchronous fallbacks share the
    // same decoded images and rasterized text strips.
    private readonly ImageDecodeCache _imageCache = new();
    private readonly TextStripCache _textCache = new();

    // Async apply ordering. _epoch invalidates any in-flight preload whenever a
    // newer apply starts or the manager is disposed; _lastAsyncGeneration is
    // the generation of the most recently started ApplyAsync.
    private long _epoch;
    private long _lastAsyncGeneration;

    // Absolute wall clock for text scroll. Kept separate from the spring clock
    // so the clamped spring dt can never affect the scroll phase.
    private readonly Stopwatch _scrollClock = Stopwatch.StartNew();
    private double _scrollAnchorPx;
    private double _scrollAnchorSeconds;
    private double _scrollSpeedRefPxPerSec;

    private List<MonitorOverlay> _overlays = new();
    private readonly List<OverlayTransition> _transitions = new();

    // Reused tick scratch buffers: an idle tick must not allocate.
    private bool[] _intersecting = Array.Empty<bool>();
    private bool[] _needsCircle = Array.Empty<bool>();
    private bool[] _needsBase = Array.Empty<bool>();
    private float[] _revealOpacity = Array.Empty<float>();
    private bool[] _resumeFadePending = Array.Empty<bool>();
    private double[] _resumeFadeStartSeconds = Array.Empty<double>();
    private MonitorInfo[] _overlayMonitors = Array.Empty<MonitorInfo>();

    private readonly FullscreenService _fullscreenService = new();
    private bool[] _pausedByFullscreen = Array.Empty<bool>();
    private double[] _lastPausedPresentSeconds = Array.Empty<double>();
    private double _lastFullscreenCheckSeconds = double.NegativeInfinity;

    private int _resolvedRefreshHz = DefaultRefreshHz;
    private double _springOmega = SpringOmega;
    private bool _timerResolutionActive;

    private double _posX;
    private double _posY;
    private double _velX;
    private double _velY;
    private double _targetX;
    private double _targetY;
    private bool _settled = true;
    private double _lastTickSeconds;
    private IntPtr _progman;
    private IntPtr _defView;
    private IntPtr _defViewHost;
    private IntPtr _workerW;
    private int _zOrderFailStreak;
    private DateTime _lastZOrderRepairUtc = DateTime.MinValue;
    private DateTime _lastColdDiscoveryUtc = DateTime.MinValue;
    private DCompRevealOverlay? _lastFaultLoggedOverlay;
    private string? _lastTickError;
    private int _applyInFlight;
    private string? _applyFailureStateKey;
    private readonly Dictionary<string, ApplyFailureState> _applyFailures =
        new(StringComparer.OrdinalIgnoreCase);
    private int _disposeState;
    private volatile bool _disposed;
    private int _overlayCount;

    public RevealManager()
        : this(null)
    {
    }

    internal RevealManager(Func<WorkerWDiscovery>? discoverDesktop)
    {
        _discoverDesktop = discoverDesktop ?? (() => new WorkerWService().Discover());
        DCompRevealOverlay.ImageCache = _imageCache;
        DCompRevealOverlay.TextCache = _textCache;

        // DComp/D3D11 hosting, text rasterization and the render timer all live
        // on this dedicated STA thread. The WPF UI dispatcher must stay free so
        // settings clicks never queue behind a 240 Hz overlay tick.
        var ready = new TaskCompletionSource<Dispatcher>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _overlayThread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.UnhandledException += OnOverlayDispatcherUnhandledException;
                dispatcher.ShutdownStarted += (_, _) => DisposeOnOverlayThread();

                _timer = new DispatcherTimer(DispatcherPriority.Input, dispatcher)
                {
                    Interval = TimeSpan.FromSeconds(1.0 / DefaultRefreshHz),
                };
                _timer.Tick += OnTick;

                ready.TrySetResult(dispatcher);
                Dispatcher.Run();
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
                LogService.Exception("Reveal overlay host thread failed", exception);
            }
        })
        {
            Name = "RevealOverlayHost",
            IsBackground = true,
        };
        _overlayThread.SetApartmentState(ApartmentState.STA);
        _overlayThread.Start();

        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    public bool IsVisible => Volatile.Read(ref _isVisible);

    private bool IsOnOverlayThread => Thread.CurrentThread == _overlayThread;

    /// <summary>
    /// Runs <paramref name="action"/> on the overlay STA dispatcher and returns
    /// its result. Called from the overlay thread it runs inline.
    /// </summary>
    private T InvokeOnOverlay<T>(Func<T> action)
    {
        if (IsOnOverlayThread)
        {
            return action();
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            throw new InvalidOperationException("The reveal overlay dispatcher has shut down.");
        }

        return _dispatcher.Invoke(action, DispatcherPriority.Normal);
    }

    /// <summary>
    /// Queues <paramref name="action"/> on the overlay STA dispatcher. Normal
    /// priority keeps an apply ahead of the render timer so a 240 Hz tick can
    /// never starve a settings change.
    /// </summary>
    private Task<T> InvokeOnOverlayAsync<T>(Func<T> action, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(ct);
        }

        if (IsOnOverlayThread)
        {
            try
            {
                return Task.FromResult(action());
            }
            catch (OperationCanceledException exception)
            {
                return Task.FromCanceled<T>(CancellationTokenFor(exception, ct));
            }
            catch (Exception exception)
            {
                return Task.FromException<T>(exception);
            }
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return Task.FromCanceled<T>(new CancellationToken(canceled: true));
        }

        var completion = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        DispatcherOperation operation;
        try
        {
            operation = _dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(() =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        completion.TrySetCanceled(ct);
                        return;
                    }

                    try
                    {
                        completion.TrySetResult(action());
                    }
                    catch (OperationCanceledException exception)
                    {
                        if (exception.CancellationToken.IsCancellationRequested)
                        {
                            completion.TrySetCanceled(exception.CancellationToken);
                        }
                        else if (ct.IsCancellationRequested)
                        {
                            completion.TrySetCanceled(ct);
                        }
                        else
                        {
                            completion.TrySetCanceled();
                        }
                    }
                    catch (Exception exception)
                    {
                        completion.TrySetException(exception);
                    }
                }));
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
            return completion.Task;
        }

        if (ct.CanBeCanceled)
        {
            operation.Aborted += (_, _) => completion.TrySetCanceled();

            var registration = ct.Register(
                () =>
                {
                    var aborted = false;
                    try
                    {
                        aborted = operation.Abort();
                    }
                    catch
                    {
                        // An already-executing operation cannot be aborted.
                    }

                    // When Abort() returns false the queued delegate is already
                    // running (or finished) and owns the completion; canceling
                    // here would report Cancelled while ApplyCore still runs.
                    if (aborted)
                    {
                        completion.TrySetCanceled(ct);
                    }
                });

            _ = completion.Task.ContinueWith(
                _ => registration.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return completion.Task;
    }

    /// <summary>
    /// Picks a token for a cancelled task. <see cref="Task.FromCanceled{T}"/>
    /// requires an already-canceled token, so an exception token that is merely
    /// cancelable (or <paramref name="fallbackToken"/> that was never canceled)
    /// falls back to a synthetic canceled token.
    /// </summary>
    private static CancellationToken CancellationTokenFor(
        OperationCanceledException exception,
        CancellationToken fallbackToken)
    {
        if (exception.CancellationToken.IsCancellationRequested)
        {
            return exception.CancellationToken;
        }

        return fallbackToken.IsCancellationRequested
            ? fallbackToken
            : new CancellationToken(canceled: true);
    }

    private void OnOverlayDispatcherUnhandledException(
        object? sender,
        DispatcherUnhandledExceptionEventArgs args)
    {
        if (args.Exception is { } exception)
        {
            LogService.Exception("Reveal overlay dispatcher unhandled exception", exception);
            args.Handled = !LogService.IsFatal(exception);
            return;
        }

        LogService.Error("Reveal overlay dispatcher unhandled exception: unknown (null exception).");
        args.Handled = true;
    }

    private void DisposeOnOverlayThread()
    {
        if (_timer is not null)
        {
            StopTimer();
            _timer.Tick -= OnTick;
        }

        DisposeOverlays();
    }

    private void UpdateVisibility()
    {
        Volatile.Write(ref _overlayCount, _overlays.Count);
        Volatile.Write(ref _isVisible, _overlays.Count > 0);
    }

    /// <summary>
    /// True while an async apply is decoding/building overlays. The watchdog
    /// must not start a synchronous recovery apply during that window: it would
    /// bump the epoch and cancel the in-flight preload.
    /// </summary>
    internal bool IsApplyInFlight => Volatile.Read(ref _applyInFlight) > 0;

    /// <summary>
    /// Sets the shared scroll speed in 1080p reference px/s. The phase is
    /// rebased first, so changing the speed mid-run never makes the text jump.
    /// </summary>
    internal void SetScrollSpeed(double refPxPerSec)
    {
        var speed = double.IsFinite(refPxPerSec)
            ? Math.Clamp(refPxPerSec, 0.0, 600.0)
            : CharacterOverlayConfig.DefaultScrollSpeedRefPxPerSec;

        _scrollAnchorPx = CurrentScrollPhaseRefPx();
        _scrollAnchorSeconds = _scrollClock.Elapsed.TotalSeconds;
        _scrollSpeedRefPxPerSec = speed;

        foreach (var overlay in _overlays)
        {
            overlay.Overlay.SetScrollSpeed((float)speed);
        }
    }

    /// <summary>
    /// Absolute-time phase shared by every monitor. This is derived, never
    /// accumulated per frame, so 60 Hz and 144 Hz (and every monitor) agree at
    /// the same wall-clock instant and never drift.
    /// </summary>
    internal double CurrentScrollPhaseRefPx()
    {
        return _scrollAnchorPx
            + (_scrollClock.Elapsed.TotalSeconds - _scrollAnchorSeconds)
                * _scrollSpeedRefPxPerSec;
    }

    internal static bool CircleIntersectsMonitor(
        double centerScreenXPx,
        double centerScreenYPx,
        MonitorInfo? monitor,
        float radiusPx,
        float featherPx)
    {
        if (monitor is null)
        {
            return false;
        }

        var bounds = monitor.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return false;
        }

        var localX = centerScreenXPx - bounds.Left;
        var localY = centerScreenYPx - bounds.Top;
        var closestX = Math.Clamp(localX, 0.0, (double)bounds.Width);
        var closestY = Math.Clamp(localY, 0.0, (double)bounds.Height);
        var dx = localX - closestX;
        var dy = localY - closestY;
        var reach = (double)radiusPx + featherPx;
        return (dx * dx) + (dy * dy) <= reach * reach;
    }

    internal static double ResolvePixelsPerUnit(MonitorInfo? monitor, double diagonalInches)
    {
        if (monitor is null
            || monitor.Bounds.Width <= 0
            || monitor.Bounds.Height <= 0)
        {
            return AppConfig.DipsPerCm;
        }

        var safeInches = double.IsFinite(diagonalInches) && diagonalInches > 0
            ? Math.Clamp(
                diagonalInches,
                AppConfig.MinMonitorDiagonalInches,
                AppConfig.MaxMonitorDiagonalInches)
            : AppConfig.DefaultMonitorDiagonalInches;

        var width = (double)monitor.Bounds.Width;
        var height = (double)monitor.Bounds.Height;
        var diagonalPx = Math.Sqrt((width * width) + (height * height));
        var pixelsPerUnit = diagonalPx / (safeInches * CentimetersPerInch);
        if (!double.IsFinite(pixelsPerUnit) || pixelsPerUnit <= 0.0)
        {
            return AppConfig.DipsPerCm;
        }

        return Math.Clamp(pixelsPerUnit, MinPixelsPerUnit, MaxPixelsPerUnit);
    }

    /// <summary>
    /// Converts the physical-unit radius/feather for one monitor into true
    /// screen pixels. The radius always stays at least one pixel larger than
    /// the feather so the shader never divides by a zero-width edge.
    /// </summary>
    internal static (float RadiusPx, float FeatherPx) ResolveCircleMetrics(
        MonitorInfo? monitor,
        double radiusUnits,
        double edgeBlurUnits,
        double diagonalInches)
    {
        var pixelsPerUnit = ResolvePixelsPerUnit(monitor, diagonalInches);

        var safeRadiusUnits = double.IsFinite(radiusUnits)
            ? Math.Clamp(radiusUnits, AppConfig.MinRadiusUnits, AppConfig.MaxRadiusUnits)
            : AppConfig.DefaultRadiusUnits;
        var safeBlurUnits = double.IsFinite(edgeBlurUnits)
            ? Math.Clamp(edgeBlurUnits, AppConfig.MinEdgeBlurUnits, AppConfig.MaxEdgeBlurUnits)
            : AppConfig.DefaultEdgeBlurUnits;

        var featherPx = Math.Max(0f, (float)(safeBlurUnits * pixelsPerUnit));
        var radiusPx = Math.Max(0.5f, (float)(safeRadiusUnits * pixelsPerUnit));
        if (radiusPx <= featherPx)
        {
            radiusPx = featherPx + 1f;
        }

        return (radiusPx, featherPx);
    }

    /// <summary>
    /// Chooses the timer rate: the highest refresh among monitors the circle
    /// currently touches, otherwise the last value, otherwise the primary
    /// monitor (or 60 Hz). The timer never runs faster than 240 Hz.
    /// </summary>
    internal static int ResolveRefreshHz(
        IReadOnlyList<MonitorInfo> monitors,
        IReadOnlyList<bool> intersecting,
        int lastResolvedHz)
    {
        var highest = 0;
        if (monitors is not null && intersecting is not null)
        {
            var count = Math.Min(monitors.Count, intersecting.Count);
            for (var index = 0; index < count; index++)
            {
                if (!intersecting[index])
                {
                    continue;
                }

                var hz = (int)Math.Clamp(
                    monitors[index].RefreshHz,
                    (uint)MinRefreshHz,
                    (uint)MaxRefreshHz);
                if (hz > highest)
                {
                    highest = hz;
                }
            }
        }

        if (highest > 0)
        {
            return highest;
        }

        if (lastResolvedHz > 0)
        {
            return Math.Clamp(lastResolvedHz, MinRefreshHz, MaxRefreshHz);
        }

        if (monitors is not null)
        {
            foreach (var monitor in monitors)
            {
                if (monitor.IsPrimary)
                {
                    return (int)Math.Clamp(
                        monitor.RefreshHz,
                        (uint)MinRefreshHz,
                        (uint)MaxRefreshHz);
                }
            }

            if (monitors.Count > 0)
            {
                return (int)Math.Clamp(
                    monitors[0].RefreshHz,
                    (uint)MinRefreshHz,
                    (uint)MaxRefreshHz);
            }
        }

        return DefaultRefreshHz;
    }

    internal RevealApplyResult Apply(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return new RevealApplyResult(
                Cancelled: true,
                Success: false,
                BuiltCount: Volatile.Read(ref _overlayCount),
                ExpectedCount: 0,
                ErrorMessage: "The reveal manager was disposed.");
        }

        try
        {
            return InvokeOnOverlay(
                () =>
                {
                    // A synchronous apply supersedes any in-flight async preload.
                    Interlocked.Increment(ref _epoch);
                    return ApplyCore(
                        config.Clone(),
                        characters,
                        monitors,
                        PreloadedAssets.Empty);
                });
        }
        catch (Exception exception)
        {
            LogService.Exception("Reveal apply dispatch failed", exception);
            return new RevealApplyResult(
                Cancelled: false,
                Success: false,
                BuiltCount: Volatile.Read(ref _overlayCount),
                ExpectedCount: CountExpectedOverlays(config, characters, monitors),
                ErrorMessage: $"Reveal apply dispatch failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Number of monitors whose assignment resolves to a loaded character.
    /// This is the denominator of an apply's coverage.
    /// </summary>
    internal static int CountExpectedOverlays(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        if (config?.Assignments is null
            || characters is null
            || characters.Count == 0
            || monitors is null)
        {
            return 0;
        }

        var characterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var character in characters)
        {
            if (!string.IsNullOrWhiteSpace(character.Name))
            {
                characterNames.Add(character.Name);
            }
        }

        var count = 0;
        foreach (var monitor in monitors)
        {
            if (config.Assignments.TryGetValue(monitor.DeviceName, out var characterName)
                && !string.IsNullOrWhiteSpace(characterName)
                && characterNames.Contains(characterName))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Number of monitors with a non-blank assignment, regardless of whether the
    /// assigned character is currently loaded.
    /// </summary>
    internal static int CountNonBlankAssignments(
        AppConfig config,
        IReadOnlyList<MonitorInfo> monitors)
    {
        if (config?.Assignments is null || monitors is null)
        {
            return 0;
        }

        var count = 0;
        foreach (var monitor in monitors)
        {
            if (config.Assignments.TryGetValue(monitor.DeviceName, out var characterName)
                && !string.IsNullOrWhiteSpace(characterName))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// True when the config has at least one non-blank assignment for any
    /// monitor (including a monitor that is no longer attached).
    /// </summary>
    internal static bool HasNonBlankAssignment(AppConfig config)
    {
        if (config?.Assignments is null)
        {
            return false;
        }

        foreach (var characterName in config.Assignments.Values)
        {
            if (!string.IsNullOrWhiteSpace(characterName))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when an assigned character on any monitor has no live, non-faulted
    /// overlay. The watchdog uses this instead of a bare visibility check so a
    /// partially covered or evicted monitor is retried.
    /// </summary>
    internal bool NeedsRecovery(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return false;
        }

        try
        {
            return InvokeOnOverlay(() => NeedsRecoveryCore(config, characters, monitors));
        }
        catch (Exception exception)
        {
            LogService.Exception("Reveal recovery check dispatch failed", exception);
            return false;
        }
    }

    internal Task<bool> NeedsRecoveryAsync(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return Task.FromResult(false);
        }

        return InvokeOnOverlayAsync(
            () => NeedsRecoveryCore(config, characters, monitors),
            ct);
    }

    private bool NeedsRecoveryCore(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        if (config.Assignments is null
            || characters is null
            || characters.Count == 0
            || monitors is null)
        {
            return false;
        }

        var characterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var character in characters)
        {
            if (!string.IsNullOrWhiteSpace(character.Name))
            {
                characterNames.Add(character.Name);
            }
        }

        var live = new Dictionary<string, MonitorOverlay>(StringComparer.OrdinalIgnoreCase);
        foreach (var overlay in _overlays)
        {
            live[overlay.Monitor.DeviceName] = overlay;
        }

        foreach (var monitor in monitors)
        {
            if (!config.Assignments.TryGetValue(monitor.DeviceName, out var characterName)
                || string.IsNullOrWhiteSpace(characterName)
                || !characterNames.Contains(characterName))
            {
                continue;
            }

            if (!live.TryGetValue(monitor.DeviceName, out var overlay)
                || overlay.Overlay.Faulted
                || overlay.Overlay.Handle == IntPtr.Zero
                || !NativeMethods.IsWindow(overlay.Overlay.Handle))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Detects which monitors need their overlay rebuilt, using exactly the
    /// same rules as <see cref="ApplyCore"/>. Each change also carries the
    /// image paths a background preload should decode.
    /// </summary>
    internal RevealChangePlan PlanChanges(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        IReadOnlyDictionary<string, LiveOverlayDescriptor> live;
        try
        {
            live = InvokeOnOverlay(CaptureLiveOverlays);
        }
        catch (Exception exception)
        {
            LogService.Exception("Capturing live overlay state for planning failed", exception);
            live = new Dictionary<string, LiveOverlayDescriptor>(StringComparer.OrdinalIgnoreCase);
        }

        return PlanChanges(config, characters, monitors, live);
    }

    /// <summary>
    /// Pure planning over an immutable live-overlay snapshot. Runs on a worker
    /// thread during <see cref="ApplyAsync"/>, so TOML reads and File.Exists
    /// never block the UI or the overlay thread.
    /// </summary>
    internal RevealChangePlan PlanChanges(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        IReadOnlyDictionary<string, LiveOverlayDescriptor>? live)
    {
        var changes = new List<MonitorChangePlan>();
        if (characters is null || characters.Count == 0 || monitors is null)
        {
            return new RevealChangePlan(changes);
        }

        var characterMap = new Dictionary<string, CharacterEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var character in characters)
        {
            characterMap[character.Name] = character;
        }

        foreach (var monitor in monitors)
        {
            if (config.Assignments is null
                || !config.Assignments.TryGetValue(monitor.DeviceName, out var characterName)
                || string.IsNullOrWhiteSpace(characterName)
                || !characterMap.TryGetValue(characterName, out var character))
            {
                continue;
            }

            var frontLayer = config.GetFrontLayer(monitor.DeviceName);
            var backLayer = config.GetBackLayer(monitor.DeviceName);

            var previous = live?.GetValueOrDefault(monitor.DeviceName);
            if (IsMonitorUnchanged(previous, monitor, character, frontLayer, backLayer))
            {
                // The live overlay is reused as-is; nothing to decode.
                continue;
            }

            _ = CharacterOverlayConfig.TryLoad(
                character.FolderPath,
                character.Name,
                out var overlayConfig,
                out _);

            var wantsC6 = frontLayer == LayerVariant.C6 || backLayer == LayerVariant.C6;
            IReadOnlyList<string> imagePaths;
            if (CanUpdateLayersInPlace(previous, monitor, character))
            {
                // Same window/device/character: the c0/c3/background textures
                // are already resident. Only a not-yet-uploaded C6 sprite or
                // mindscape background needs decoding.
                var inPlacePaths = new List<string>(2);
                if (wantsC6 && previous is not null)
                {
                    if (!previous.HasC6Loaded)
                    {
                        var c6ImagePath = string.IsNullOrWhiteSpace(character.C6ImagePath)
                            ? null
                            : ImageDecoder.NormalizePath(character.C6ImagePath);
                        if (c6ImagePath is not null && File.Exists(c6ImagePath))
                        {
                            inPlacePaths.Add(c6ImagePath);
                        }
                    }

                    if (!previous.HasMindscapeLoaded && overlayConfig.Enabled)
                    {
                        var version = Math.Clamp(overlayConfig.BackgroundVersion, 1, 3);
                        var mindscapePath = DCompRevealOverlay.ResolveMindscapePath(
                            character.FolderPath,
                            version);
                        if (mindscapePath is not null)
                        {
                            inPlacePaths.Add(ImageDecoder.NormalizePath(mindscapePath));
                        }
                    }
                }

                imagePaths = inPlacePaths;
            }
            else
            {
                imagePaths = DCompRevealOverlay.ResolveAssetPaths(
                    new DCompRevealOverlay.AssetRequest(character, frontLayer, backLayer));
            }

            var textKey = DCompRevealOverlay.BuildTextKey(
                character.FolderPath,
                overlayConfig,
                overlayConfig.ScrollSpeedRefPxPerSec > 0.0);
            var height = Math.Max(1, monitor.Bounds.Height);
            var textScale = height / DCompRevealOverlay.TextReferenceHeightPx;
            if (!double.IsFinite(textScale) || textScale <= 0.0)
            {
                textScale = 1.0;
            }

            changes.Add(new MonitorChangePlan(
                monitor,
                character,
                frontLayer,
                backLayer,
                imagePaths,
                textKey,
                textScale));
        }

        return new RevealChangePlan(changes);
    }

    /// <summary>
    /// True when the live overlay can switch layers without rebuilding its
    /// window, device, composition tree or desktop hosting.
    /// </summary>
    private static bool CanUpdateLayersInPlace(
        LiveOverlayDescriptor? previous,
        MonitorInfo monitor,
        CharacterEntry character)
    {
        return previous is not null
            && previous.Monitor.Bounds == monitor.Bounds
            && previous.Monitor.AdapterLuid == monitor.AdapterLuid
            && SameCharacter(previous.Character, character)
            && !previous.Faulted;
    }

    private IReadOnlyDictionary<string, LiveOverlayDescriptor> CaptureLiveOverlays()
    {
        var live = new Dictionary<string, LiveOverlayDescriptor>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var overlay in _overlays)
        {
            live[overlay.Monitor.DeviceName] = new LiveOverlayDescriptor(
                overlay.Monitor,
                overlay.Character,
                overlay.FrontLayer,
                overlay.BackLayer,
                overlay.Overlay.Faulted,
                overlay.Overlay.HasC6Loaded,
                overlay.Overlay.HasMindscapeLoaded);
        }

        return live;
    }

    /// <summary>
    /// Preloads every image the pending changes need on the dedicated STA
    /// decoder thread, then applies on the dedicated overlay STA thread.
    /// Cancellation/disposal is reported through
    /// <see cref="RevealApplyResult.Cancelled"/>; the overlay count from
    /// <see cref="ApplyCore"/> is not the success signal.
    /// </summary>
    internal async Task<RevealApplyResult> ApplyAsync(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        long generation,
        CancellationToken ct)
    {
        Interlocked.Increment(ref _applyInFlight);
        try
        {
            return await ApplyAsyncCore(config, characters, monitors, generation, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _applyInFlight);
        }
    }

    private async Task<RevealApplyResult> ApplyAsyncCore(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        long generation,
        CancellationToken ct)
    {
        if (_disposed)
        {
            return new RevealApplyResult(
                Cancelled: true,
                Success: false,
                BuiltCount: Volatile.Read(ref _overlayCount),
                ExpectedCount: CountExpectedOverlays(config, characters, monitors),
                ErrorMessage: "The reveal manager was disposed.");
        }

        var configSnapshot = config.Clone();
        var epoch = Interlocked.Increment(ref _epoch);
        Interlocked.Exchange(ref _lastAsyncGeneration, generation);

        if (ct.IsCancellationRequested)
        {
            return CancelledResult(configSnapshot, characters, monitors, "Superseded by a newer apply.");
        }

        IReadOnlyDictionary<string, LiveOverlayDescriptor> live;
        try
        {
            live = await InvokeOnOverlayAsync(CaptureLiveOverlays, ct);
        }
        catch (OperationCanceledException)
        {
            return CancelledResult(configSnapshot, characters, monitors, "Superseded by a newer apply.");
        }
        catch (Exception exception)
        {
            LogService.Exception("Capturing live overlay state failed", exception);
            return new RevealApplyResult(
                Cancelled: false,
                Success: false,
                BuiltCount: Volatile.Read(ref _overlayCount),
                ExpectedCount: CountExpectedOverlays(configSnapshot, characters, monitors),
                ErrorMessage: $"Reveal apply failed: {exception.Message}");
        }

        RevealChangePlan plan;
        try
        {
            // TOML reads and File.Exists probes run off the UI and overlay
            // threads; only the immutable descriptor snapshot crosses back.
            plan = await Task.Run(
                () => PlanChanges(configSnapshot, characters, monitors, live),
                ct);
        }
        catch (OperationCanceledException)
        {
            return CancelledResult(configSnapshot, characters, monitors, "Superseded by a newer apply.");
        }
        catch (Exception exception)
        {
            LogService.Exception("Planning the reveal apply failed", exception);
            return new RevealApplyResult(
                Cancelled: false,
                Success: false,
                BuiltCount: Volatile.Read(ref _overlayCount),
                ExpectedCount: CountExpectedOverlays(configSnapshot, characters, monitors),
                ErrorMessage: $"Reveal apply failed: {exception.Message}");
        }

        // Union the paths across every changed monitor. DecodeManyAsync skips
        // paths that are already in the shared cache.
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in plan.Changes)
        {
            foreach (var path in change.ImagePaths)
            {
                if (seen.Add(path))
                {
                    paths.Add(path);
                }
            }
        }

        IReadOnlyDictionary<string, DecodedImage>? decoded = null;
        if (paths.Count > 0)
        {
            try
            {
                decoded = await StaImageLoader.Shared.DecodeManyAsync(paths, _imageCache, ct);
            }
            catch (OperationCanceledException)
            {
                return CancelledResult(configSnapshot, characters, monitors, "Superseded by a newer apply.");
            }
        }

        if (_disposed
            || epoch != Interlocked.Read(ref _epoch)
            || generation != Interlocked.Read(ref _lastAsyncGeneration)
            || ct.IsCancellationRequested)
        {
            // A newer apply (or shutdown) won; never touch the overlays.
            return CancelledResult(configSnapshot, characters, monitors, "Superseded by a newer apply.");
        }

        var preloaded = decoded is null
            ? PreloadedAssets.Empty
            : PreloadedAssets.FromImages(decoded);

        try
        {
            return await InvokeOnOverlayAsync(
                () =>
                {
                    // Re-check on the owner thread: a newer apply may have
                    // started while this continuation was queued, and a cancel
                    // that arrived too late to abort the queued operation must
                    // still never reach ApplyCore.
                    if (_disposed
                        || epoch != Interlocked.Read(ref _epoch)
                        || ct.IsCancellationRequested)
                    {
                        return CancelledResult(
                            configSnapshot,
                            characters,
                            monitors,
                            "Superseded by a newer apply.");
                    }

                    // Always run the core, even when no character/C6 changed, so
                    // slider-only edits still rebuild metrics/render state.
                    return ApplyCore(configSnapshot, characters, monitors, preloaded);
                },
                ct);
        }
        catch (OperationCanceledException)
        {
            return CancelledResult(configSnapshot, characters, monitors, "Superseded by a newer apply.");
        }
    }

    private RevealApplyResult CancelledResult(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        string message)
    {
        return new RevealApplyResult(
            Cancelled: true,
            Success: false,
            BuiltCount: Volatile.Read(ref _overlayCount),
            ExpectedCount: CountExpectedOverlays(config, characters, monitors),
            ErrorMessage: message);
    }

    internal RevealApplyResult ApplyCore(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        PreloadedAssets preloaded)
    {
        if (_disposed)
        {
            DisposeOverlays();
            StopTimer();
            return new RevealApplyResult(
                Cancelled: true,
                Success: false,
                BuiltCount: 0,
                ExpectedCount: 0,
                ErrorMessage: "The reveal manager was disposed.");
        }

        // Failure streaks only carry over while the same config, characters and
        // monitors are being applied; any change starts from a clean slate.
        ResetFailureStreaksIfInputsChanged(config, characters, monitors);

        var expectedCount = CountExpectedOverlays(config, characters, monitors);
        if (expectedCount == 0)
        {
            var assignmentCount = CountNonBlankAssignments(config, monitors);
            var assignmentsExist = assignmentCount > 0
                || ((monitors is null || monitors.Count == 0)
                    && HasNonBlankAssignment(config));

            if (!assignmentsExist)
            {
                // Intentional "turn the reveal off" signal: the user cleared
                // every monitor assignment.
                StopTimer();
                DisposeOverlays();
                LogService.Info("Reveal overlays cleared (no monitor assignments).");
                return new RevealApplyResult(
                    Cancelled: false,
                    Success: true,
                    BuiltCount: 0,
                    ExpectedCount: 0,
                    ErrorMessage: null);
            }

            // Assignments exist but nothing resolved (characters failed to load
            // or no monitors were enumerated). Keep whatever overlays are live
            // instead of tearing them down and reporting a false success.
            var unresolvedMessage = monitors is null || monitors.Count == 0
                ? "No monitors were enumerated; preserving the existing reveal overlays."
                : $"None of the {assignmentCount} monitor assignment(s) resolved to a loaded " +
                    "character; preserving the existing reveal overlays.";

            LogService.Warn(unresolvedMessage);

            if (_overlays.Count > 0 && !_timer.IsEnabled)
            {
                StartTimer();
            }

            return new RevealApplyResult(
                Cancelled: false,
                Success: false,
                BuiltCount: _overlays.Count,
                ExpectedCount: 0,
                ErrorMessage: unresolvedMessage);
        }

        WorkerWDiscovery discovery;
        try
        {
            discovery = _discoverDesktop();
        }
        catch (Exception exception)
        {
            LogService.Exception("Desktop discovery failed during reveal apply", exception);
            return new RevealApplyResult(
                Cancelled: false,
                Success: false,
                BuiltCount: _overlays.Count,
                ExpectedCount: expectedCount,
                ErrorMessage: $"Desktop discovery failed: {exception.Message}");
        }

        if (!discovery.HostingFeasible || discovery.DefViewChild == IntPtr.Zero)
        {
            LogService.Warn(
                "Desktop hosting is unavailable; DComp overlays were not created. " +
                "The real-wallpaper base remains visible.");

            // HostInDesktop needs the DefView child for both the sibling and
            // WorkerW paths; building without it would fault every overlay.
            var hostError = discovery.DefViewChild == IntPtr.Zero
                ? "SHELLDLL_DefView was not found; the overlay could not be attached below the desktop icons."
                : "Desktop hosting is unavailable; the overlay could not be attached below the desktop icons.";

            return new RevealApplyResult(
                Cancelled: false,
                Success: false,
                BuiltCount: _overlays.Count,
                ExpectedCount: expectedCount,
                ErrorMessage: hostError);
        }

        var trailSpeed = double.IsFinite(config.TrailSpeed)
            ? config.TrailSpeed
            : AppConfig.DefaultTrailSpeed;
        _springOmega = Math.Clamp(SpringOmega * trailSpeed, MinOmega, MaxOmega);

        _cursorService.TryGetPosition(out var cursorX, out var cursorY);
        _posX = _targetX = cursorX;
        _posY = _targetY = cursorY;
        _velX = 0.0;
        _velY = 0.0;
        _settled = true;
        _lastTickSeconds = _clock.Elapsed.TotalSeconds;

        var characterMap = new Dictionary<string, CharacterEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var character in characters)
        {
            characterMap[character.Name] = character;
        }

        // The shared layout lives at the library root, but nested libraries can
        // use different overlay.shared.toml files, so resolve it per character
        // (cached by parent directory) instead of reusing characters[0]'s copy.
        var sharedCache = new Dictionary<string, CharacterOverlayConfig.SharedOverlayConfig>(
            StringComparer.OrdinalIgnoreCase);

        CharacterOverlayConfig.SharedOverlayConfig ResolveCharacterShared(
            CharacterEntry character)
        {
            string key;
            try
            {
                key = Path.GetDirectoryName(character.FolderPath) ?? character.FolderPath;
            }
            catch (Exception exception) when (
                exception is ArgumentException
                    or NotSupportedException
                    or PathTooLongException)
            {
                key = character.FolderPath;
            }

            if (string.IsNullOrEmpty(key))
            {
                key = character.FolderPath;
            }

            if (sharedCache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var resolved = CharacterOverlayConfig.DefaultSharedConfig;
            if (CharacterOverlayConfig.TryLoadShared(
                    character.FolderPath,
                    out var sharedOverlay,
                    out _)
                && sharedOverlay is not null)
            {
                resolved = sharedOverlay;
            }

            sharedCache[key] = resolved;
            return resolved;
        }

        // Scroll speed is a single manager-wide value, so it follows the first
        // character's shared config; per-monitor text uses its own.
        var primaryShared = characters.Count > 0
            ? ResolveCharacterShared(characters[0])
            : CharacterOverlayConfig.DefaultSharedConfig;
        SetScrollSpeed(primaryShared.ScrollSpeedRefPxPerSec);

        var existing = new Dictionary<string, MonitorOverlay>(StringComparer.OrdinalIgnoreCase);
        foreach (var previous in _overlays)
        {
            existing[previous.Monitor.DeviceName] = previous;
        }

        var reused = new HashSet<MonitorOverlay>();
        var built = new List<MonitorOverlay>();
        var newTransitions = new List<OverlayTransition>();
        var revealMetrics = new List<string>();

        try
        {
            foreach (var monitor in monitors)
            {
                if (config.Assignments is null
                    || !config.Assignments.TryGetValue(monitor.DeviceName, out var characterName)
                    || string.IsNullOrWhiteSpace(characterName)
                    || !characterMap.TryGetValue(characterName, out var character))
                {
                    continue;
                }

                var frontLayer = config.GetFrontLayer(monitor.DeviceName);
                var backLayer = config.GetBackLayer(monitor.DeviceName);
                var characterShared = ResolveCharacterShared(character);
                var diagonalInches = config.GetMonitorDiagonalInches(monitor.DeviceName);
                var (radiusPx, featherPx) = ResolveCircleMetrics(
                    monitor,
                    config.RadiusUnits,
                    config.EdgeBlurUnits,
                    diagonalInches);
                revealMetrics.Add(
                    $"{monitor.DeviceName}:diag={diagonalInches:0.##}in," +
                    $"pxPerUnit={ResolvePixelsPerUnit(monitor, diagonalInches):0.#}," +
                    $"reveal={radiusPx:0.#}/{featherPx:0.#}px");

                var failureKey = BuildMonitorFailureKey(monitor, character, frontLayer, backLayer);
                var previous = existing.GetValueOrDefault(monitor.DeviceName);
                if (ShouldSkipForFailureBackoff(failureKey, monitor, character))
                {
                    // Keep whatever overlay is still live for this monitor while
                    // the failing rebuild is backed off, instead of disposing it.
                    // The kept overlay must still follow slider and monitor-size
                    // edits, otherwise those changes silently do nothing until
                    // the backoff expires.
                    if (previous is not null)
                    {
                        previous.Monitor = monitor;
                        previous.RadiusPx = radiusPx;
                        previous.FeatherPx = featherPx;
                        previous.Overlay.SetCircleMetrics(radiusPx, featherPx);

                        var intersecting = CircleIntersectsMonitor(
                            _posX,
                            _posY,
                            monitor,
                            radiusPx,
                            featherPx);

                        if (!previous.Overlay.Faulted)
                        {
                            var localX = (float)(_posX - monitor.Bounds.Left);
                            var localY = (float)(_posY - monitor.Bounds.Top);
                            if (previous.Overlay.Render(
                                    localX,
                                    localY,
                                    intersecting ? 1f : 0f,
                                    (float)CurrentScrollPhaseRefPx()))
                            {
                                previous.LastRenderedIntersecting = intersecting;
                            }
                        }

                        built.Add(previous);
                        reused.Add(previous);
                    }

                    continue;
                }

                var sameMonitor = previous is not null
                    && previous.Monitor.Bounds == monitor.Bounds
                    && previous.Monitor.AdapterLuid == monitor.AdapterLuid;

                if (sameMonitor && previous is not null)
                {
                    if (IsCharacterStateUnchanged(previous, character, frontLayer, backLayer))
                    {
                        // Unchanged monitor: reuse the live overlay as before.
                        // RefreshHz/HMonitor can change without affecting bounds or
                        // the character, so adopt the new info before the render so
                        // RefreshOverlayState -> ResolveRefreshHz picks it up.
                        previous.Monitor = monitor;
                        previous.RadiusPx = radiusPx;
                        previous.FeatherPx = featherPx;
                        previous.Overlay.SetScrollSpeed((float)_scrollSpeedRefPxPerSec);
                        previous.Overlay.SetCircleMetrics(radiusPx, featherPx);
                        RefreshSharedOverlay(previous, character, characterShared);
                        var intersecting = CircleIntersectsMonitor(
                            _posX,
                            _posY,
                            monitor,
                            radiusPx,
                            featherPx);
                        var localX = (float)(_posX - monitor.Bounds.Left);
                        var localY = (float)(_posY - monitor.Bounds.Top);
                        if (!previous.Overlay.Render(
                                localX,
                                localY,
                                intersecting ? 1f : 0f,
                                (float)CurrentScrollPhaseRefPx()))
                        {
                            // Render failed on the reused overlay: discard and rebuild fresh.
                            try { previous.Overlay.Dispose(); } catch { }
                            previous = null;
                        }
                        else
                        {
                            previous.LastRenderedIntersecting = intersecting;
                            built.Add(previous);
                            reused.Add(previous);
                            RecordApplySuccess(failureKey);
                            continue;
                        }
                    }
                    else if (SameCharacter(previous.Character, character)
                        && !previous.Overlay.Faulted)
                    {
                        // Same window/device/character, only the layer selection
                        // changed. Crossfade on the GPU from the live blended
                        // pixels and switch textures in place: no new HWND,
                        // D3D11 device, DComp tree or desktop discovery.
                        var capturedRadiusPx = previous.RadiusPx > 0f
                            ? previous.RadiusPx
                            : radiusPx;
                        var capturedFeatherPx = previous.FeatherPx > 0f
                            ? previous.FeatherPx
                            : featherPx;
                        var intersecting = CircleIntersectsMonitor(
                            _posX,
                            _posY,
                            monitor,
                            capturedRadiusPx,
                            capturedFeatherPx);
                        var localX = (float)(_posX - monitor.Bounds.Left);
                        var localY = (float)(_posY - monitor.Bounds.Top);
                        var scrollPhase = (float)CurrentScrollPhaseRefPx();

                        var captured = previous.Overlay.CaptureTransitionFrameOnGpu(
                            localX,
                            localY,
                            intersecting ? 1f : 0f,
                            scrollPhase);

                        if (!captured)
                        {
                            // Never keep a stale mid-fade blend when the GPU
                            // capture failed: show the new layers fully.
                            previous.Overlay.ClearTransitionFrame();
                        }

                        var layersSet = previous.Overlay.SetLayers(
                            character,
                            frontLayer,
                            backLayer,
                            preloaded);

                        var rendered = false;
                        if (layersSet)
                        {
                            previous.Overlay.SetScrollSpeed((float)_scrollSpeedRefPxPerSec);
                            previous.Overlay.SetCircleMetrics(radiusPx, featherPx);
                            RefreshSharedOverlay(previous, character, characterShared);
                            previous.RadiusPx = radiusPx;
                            previous.FeatherPx = featherPx;
                            intersecting = CircleIntersectsMonitor(
                                _posX,
                                _posY,
                                monitor,
                                radiusPx,
                                featherPx);
                            rendered = previous.Overlay.Render(
                                localX,
                                localY,
                                intersecting ? 1f : 0f,
                                scrollPhase);
                        }

                        if (rendered)
                        {
                            previous.Monitor = monitor;
                            previous.Character = character;
                            previous.FrontLayer = frontLayer;
                            previous.BackLayer = backLayer;
                            previous.LastRenderedIntersecting = intersecting;
                            built.Add(previous);
                            reused.Add(previous);
                            RecordApplySuccess(failureKey);

                            // Replace any fade already running on this overlay:
                            // the captured frame is the live blended image, so a
                            // rapid C0 -> C3 -> C6 sequence never snaps.
                            for (var index = _transitions.Count - 1; index >= 0; index--)
                            {
                                if (ReferenceEquals(_transitions[index].New, previous))
                                {
                                    _transitions.RemoveAt(index);
                                }
                            }

                            if (captured)
                            {
                                newTransitions.Add(new OverlayTransition
                                {
                                    New = previous,
                                    StartSeconds = _clock.Elapsed.TotalSeconds,
                                });
                            }

                            continue;
                        }

                        // The GPU capture or in-place switch failed; rebuild
                        // fresh below so the monitor never stays broken.
                        previous = null;
                    }
                    else
                    {
                        // A different character on the same bounds. Capture the
                        // old overlay's current frame and seed it into the new
                        // overlay, which then crossfades in-surface instead of
                        // stacking two desktop windows.
                        var capturedRadiusPx = previous.RadiusPx > 0f
                            ? previous.RadiusPx
                            : radiusPx;
                        var capturedFeatherPx = previous.FeatherPx > 0f
                            ? previous.FeatherPx
                            : featherPx;
                        var intersecting = CircleIntersectsMonitor(
                            _posX,
                            _posY,
                            monitor,
                            capturedRadiusPx,
                            capturedFeatherPx);
                        var localX = (float)(_posX - monitor.Bounds.Left);
                        var localY = (float)(_posY - monitor.Bounds.Top);
                        var scrollPhase = (float)CurrentScrollPhaseRefPx();
                        var previousFrame = previous.Overlay.CaptureFrame(
                            localX,
                            localY,
                            intersecting ? 1f : 0f,
                            scrollPhase);

                        var crossfade = new DCompRevealOverlay();
                        try
                        {
                            if (!crossfade.Ensure(
                                    monitor,
                                    character,
                                    config.RadiusUnits,
                                    frontLayer,
                                    backLayer,
                                    preloaded,
                                    diagonalInches,
                                    config.EdgeBlurUnits))
                            {
                                LogService.Warn(
                                    $"DComp crossfade overlay creation failed on {monitor.DeviceName} " +
                                    $"({character.Name}); rebuilding without a fade.");
                                crossfade.Dispose();
                                previous = null;
                            }
                            else
                            {
                                crossfade.SetScrollSpeed((float)_scrollSpeedRefPxPerSec);
                                crossfade.SetCircleMetrics(radiusPx, featherPx);
                                intersecting = CircleIntersectsMonitor(
                                    _posX,
                                    _posY,
                                    monitor,
                                    radiusPx,
                                    featherPx);

                                // When the capture uploads, the new overlay
                                // starts at blend 0 and shows the old frame.
                                var seeded = previousFrame is { } frame
                                    && crossfade.SetTransitionFrame(frame);
                                var rendered = crossfade.Render(
                                    localX,
                                    localY,
                                    intersecting ? 1f : 0f,
                                    scrollPhase);

                                if (!rendered || !crossfade.HostInDesktop(discovery, monitor))
                                {
                                    LogService.Warn(
                                        $"DComp crossfade overlay hosting failed on {monitor.DeviceName} " +
                                        $"({character.Name}); rebuilding without a fade.");
                                    crossfade.Dispose();
                                    previous = null;
                                }
                                else
                                {
                                    var crossfadeOverlay = new MonitorOverlay(monitor, character, crossfade)
                                    {
                                        FrontLayer = frontLayer,
                                        BackLayer = backLayer,
                                        LastRenderedIntersecting = intersecting,
                                        RadiusPx = radiusPx,
                                        FeatherPx = featherPx,
                                        AppliedSharedOverlay = characterShared,
                                    };
                                    built.Add(crossfadeOverlay);
                                    RecordApplySuccess(failureKey);

                                    if (seeded)
                                    {
                                        newTransitions.Add(new OverlayTransition
                                        {
                                            New = crossfadeOverlay,
                                            StartSeconds = _clock.Elapsed.TotalSeconds,
                                        });
                                    }

                                    continue;
                                }
                            }
                        }
                        catch (Exception exception)
                        {
                            LogService.Exception(
                                $"Creating a crossfade overlay on {monitor.DeviceName} failed",
                                exception);

                            // The crossfade never started: unwind the new
                            // overlay and let the fresh-creation path below
                            // own it while the final old-dispose loop cleans up.
                            crossfade.Dispose();
                            previous = null;
                        }
                    }
                }

                var overlay = new DCompRevealOverlay();
                try
                {
                    if (!overlay.Ensure(
                            monitor,
                            character,
                            config.RadiusUnits,
                            frontLayer,
                            backLayer,
                            preloaded,
                            diagonalInches,
                            config.EdgeBlurUnits))
                    {
                        LogService.Warn(
                            $"DComp overlay hosting failed on {monitor.DeviceName} " +
                            $"({character.Name}); leaving that monitor on the real wallpaper.");
                        RecordApplyFailure(failureKey, monitor, character);
                        overlay.Dispose();
                        continue;
                    }

                    overlay.SetScrollSpeed((float)_scrollSpeedRefPxPerSec);
                    overlay.SetCircleMetrics(radiusPx, featherPx);
                    var intersecting = CircleIntersectsMonitor(
                        _posX,
                        _posY,
                        monitor,
                        radiusPx,
                        featherPx);
                    var localX = (float)(_posX - monitor.Bounds.Left);
                    var localY = (float)(_posY - monitor.Bounds.Top);
                    var rendered = overlay.Render(
                        localX,
                        localY,
                        intersecting ? 1f : 0f,
                        (float)CurrentScrollPhaseRefPx());

                    // The first correct frame is already in the swap chain;
                    // only now is the window parented and shown.
                    if (!rendered || !overlay.HostInDesktop(discovery, monitor))
                    {
                        LogService.Warn(
                            $"DComp overlay hosting failed on {monitor.DeviceName} " +
                            $"({character.Name}); leaving that monitor on the real wallpaper.");
                        RecordApplyFailure(failureKey, monitor, character);
                        overlay.Dispose();
                        continue;
                    }

                    built.Add(new MonitorOverlay(monitor, character, overlay)
                    {
                        FrontLayer = frontLayer,
                        BackLayer = backLayer,
                        LastRenderedIntersecting = intersecting,
                        RadiusPx = radiusPx,
                        FeatherPx = featherPx,
                        AppliedSharedOverlay = characterShared,
                    });
                    RecordApplySuccess(failureKey);
                }
                catch (Exception exception)
                {
                    LogService.Exception(
                        $"Creating a DComp overlay on {monitor.DeviceName} failed",
                        exception);
                    RecordApplyFailure(failureKey, monitor, character);
                    overlay.Dispose();
                }
            }

            // A new apply supersedes any in-flight crossfade: snap the pending
            // fade to completion now that every in-place switch has captured
            // its blended frame. Doing this after the loop keeps rapid
            // C0 -> C3 -> C6 clicks crossfading from live pixels.
            CompleteTransitionsImmediately();

            if (built.Count == 0)
            {
                LogService.Warn(
                    $"Reveal apply produced no overlays for {expectedCount} assigned " +
                    "monitor(s); keeping the previous overlays until the watchdog retries.");
                if (_overlays.Count > 0 && !_timer.IsEnabled)
                {
                    StartTimer();
                }

                return new RevealApplyResult(
                    Cancelled: false,
                    Success: false,
                    BuiltCount: 0,
                    ExpectedCount: expectedCount,
                    ErrorMessage:
                        $"Reveal overlays were not built for any of the {expectedCount} assigned monitor(s).");
            }

            var old = _overlays;
            _overlays = built;
            UpdateVisibility();

            foreach (var previous in old)
            {
                if (reused.Contains(previous))
                {
                    continue;
                }

                try
                {
                    previous.Overlay.Dispose();
                }
                catch (Exception exception)
                {
                    LogService.Exception("Disposing the previous DComp overlay failed", exception);
                }
            }

            try
            {
                // Every overlay was reused in place, so the discovery from the
                // start of this apply is still the current desktop stack.
                var fresh = reused.Count == built.Count ? discovery : _discoverDesktop();
                _progman = fresh.Progman;
                _defView = fresh.DefViewChild;
                _defViewHost = fresh.DefViewHost;
                _workerW = fresh.WorkerW;

                var expectedHost = DCompRevealOverlay.ResolveExpectedHost(
                    _progman,
                    _workerW,
                    _defViewHost);

                if (expectedHost != IntPtr.Zero
                    && _defView != IntPtr.Zero)
                {
                    foreach (var overlay in _overlays)
                    {
                        if (!DCompRevealOverlay.IsInDesktopStack(
                                overlay.Overlay.Handle,
                                _progman,
                                _defView,
                                _workerW,
                                _defViewHost))
                        {
                            overlay.Overlay.RehostUnderDefView(expectedHost, _defView);
                        }
                    }
                }

                PushWorkerWToBottomIfNeeded();
            }
            catch (Exception exception)
            {
                LogService.Exception("Reveal z-order verification failed", exception);
            }

            RefreshOverlayState();

            if (newTransitions.Count > 0)
            {
                foreach (var tr in newTransitions)
                {
                    // Sample after hosting and z-order repair so the fade starts
                    // from the first tick the new overlay is actually visible.
                    tr.StartSeconds = _clock.Elapsed.TotalSeconds;
                    _transitions.Add(tr);
                }

                // Make sure the transition renders at the active cadence even if
                // the circle is outside every monitor.
                ApplyActiveRefreshInterval();
            }

            StartTimer();

            LogService.Info(
                $"DComp desktop overlays applied: {_overlays.Count} monitor(s), " +
                $"radius={config.RadiusUnits:0.#}u, edgeBlur={config.EdgeBlurUnits:0.##}u, " +
                $"omega={_springOmega:0.##}, " +
                $"reused={reused.Count}, fading={newTransitions.Count}, " +
                $"refresh={_resolvedRefreshHz}Hz; " +
                $"monitors=[{string.Join(" | ", revealMetrics)}].");

            var coverageWarning = _overlays.Count < expectedCount
                ? $"Reveal overlays cover {_overlays.Count} of {expectedCount} assigned monitor(s)."
                : null;
            if (coverageWarning is not null)
            {
                LogService.Warn(coverageWarning);
            }

            return new RevealApplyResult(
                Cancelled: false,
                Success: true,
                BuiltCount: _overlays.Count,
                ExpectedCount: expectedCount,
                ErrorMessage: coverageWarning);
        }
        catch (Exception exception)
        {
            foreach (var orphan in built)
            {
                if (_overlays.Contains(orphan))
                {
                    continue;
                }

                try
                {
                    orphan.Overlay.Dispose();
                }
                catch (Exception disposeException)
                {
                    LogService.Exception("Disposing a partially built DComp overlay failed", disposeException);
                }
            }

            LogService.Exception("Reveal apply failed; keeping the previous overlays", exception);

            if (_overlays.Count > 0 && !_timer.IsEnabled)
            {
                StartTimer();
            }

            return new RevealApplyResult(
                Cancelled: false,
                Success: false,
                BuiltCount: _overlays.Count,
                ExpectedCount: expectedCount,
                ErrorMessage: $"Reveal apply failed: {exception.Message}");
        }
    }

    internal bool EnsureDesktopZOrder()
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return false;
        }

        try
        {
            return InvokeOnOverlay(EnsureDesktopZOrderCore);
        }
        catch (Exception exception)
        {
            LogService.Exception("Desktop z-order check dispatch failed", exception);
            return false;
        }
    }

    internal Task<bool> EnsureDesktopZOrderAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return Task.FromResult(false);
        }

        return InvokeOnOverlayAsync(EnsureDesktopZOrderCore, ct);
    }

    private bool EnsureDesktopZOrderCore()
    {
        if (_overlays.Count == 0)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        var progmanOk = _progman != IntPtr.Zero && NativeMethods.IsWindow(_progman);
        var defViewOk = _defView != IntPtr.Zero && NativeMethods.IsWindow(_defView);
        var workerWOk = _workerW != IntPtr.Zero && NativeMethods.IsWindow(_workerW);

        // A WorkerW handle that died must not make the whole stack look broken
        // while DefView is still valid: the Progman fallback checks the part of
        // the stack that still exists.
        if (!workerWOk)
        {
            _workerW = IntPtr.Zero;
        }

        var needDiscovery = !progmanOk
            || !defViewOk
            || _workerW == IntPtr.Zero;

        if (needDiscovery)
        {
            // Discover sends WM_SPAWN_WORKER whenever WorkerW is missing, so a
            // 2 s watchdog tick must not call it every time. A dead Progman or
            // DefView cannot be verified without discovery; the healthy Progman
            // fallback re-checks at a slow cadence so a WorkerW Explorer spawns
            // later is still picked up.
            if (now - _lastColdDiscoveryUtc < TimeSpan.FromSeconds(30))
            {
                if (!progmanOk || !defViewOk)
                {
                    return false;
                }
            }
            else
            {
                _lastColdDiscoveryUtc = now;

                // In the healthy Progman fallback a full Discover() would send
                // WM_SPAWN_WORKER again, making Explorer reshuffle the desktop
                // every 30 s. Only run it once a top-level WorkerW actually
                // exists; otherwise the cached fallback stack stands.
                if (_workerW == IntPtr.Zero
                    && progmanOk
                    && defViewOk
                    && !NativeMethods.IsWindow(NativeMethods.FindWindow("WorkerW", null)))
                {
                    return false;
                }

                try
                {
                    var cold = _discoverDesktop();
                    _progman = cold.Progman;
                    _defView = cold.DefViewChild;
                    _defViewHost = cold.DefViewHost;
                    _workerW = cold.WorkerW;

                    progmanOk = _progman != IntPtr.Zero && NativeMethods.IsWindow(_progman);
                    defViewOk = _defView != IntPtr.Zero && NativeMethods.IsWindow(_defView);
                    workerWOk = _workerW != IntPtr.Zero && NativeMethods.IsWindow(_workerW);
                    if (!workerWOk)
                    {
                        _workerW = IntPtr.Zero;
                    }

                    if (!progmanOk || !defViewOk)
                    {
                        return false;
                    }
                }
                catch (Exception exception)
                {
                    LogService.Warn(
                        $"Desktop z-order cold discovery failed: " +
                        $"{exception.GetType().Name}: {exception.Message}");
                    return false;
                }
            }
        }

        // Only the active overlays live in the desktop stack now; the outgoing
        // overlay of a transition is disposed as soon as the new one hosts.
        var all = _overlays;

        // Steady-state validation is pure Win32: no discovery, no spawn, no
        // SetParent/SetWindowPos and no rendering. This is the path taken on
        // every watchdog tick while the desktop is healthy, including the
        // Progman fallback where WorkerW is legitimately absent.
        var allInStack = true;
        foreach (var overlay in all)
        {
            if (!DCompRevealOverlay.IsInDesktopStack(
                    overlay.Overlay.Handle,
                    _progman,
                    _defView,
                    _workerW,
                    _defViewHost))
            {
                allInStack = false;
                break;
            }
        }

        if (allInStack)
        {
            _zOrderFailStreak = 0;
            return false;
        }

        _zOrderFailStreak++;
        if (_zOrderFailStreak < 3
            || now - _lastZOrderRepairUtc < TimeSpan.FromSeconds(30))
        {
            return false;
        }

        // Every repair attempt consumes the cadence budget, including the paths
        // below that bail out early, so a permanently failing discovery cannot
        // spin every watchdog tick.
        _lastZOrderRepairUtc = now;
        _lastColdDiscoveryUtc = now;

        var cachedHost = DCompRevealOverlay.ResolveExpectedHost(
            _progman,
            _workerW,
            _defViewHost);

        if (_workerW == IntPtr.Zero)
        {
            // Progman fallback: repair with the cached handles. No discovery,
            // no spawn message and no repeated "WorkerW discovered" log.
            var rehosted = 0;
            foreach (var overlay in all)
            {
                if (!DCompRevealOverlay.IsInDesktopStack(
                        overlay.Overlay.Handle,
                        _progman,
                        _defView,
                        IntPtr.Zero,
                        _defViewHost)
                    && overlay.Overlay.RehostUnderDefView(cachedHost, _defView))
                {
                    rehosted++;
                }
            }

            _zOrderFailStreak = 0;
            if (rehosted > 0)
            {
                LogService.Warn(
                    $"Desktop z-order repaired (Progman fallback): overlays={_overlays.Count}, " +
                    $"rehosted={rehosted}, progman=0x{_progman.ToInt64():X}, " +
                    $"defView=0x{_defView.ToInt64():X}.");
            }

            return rehosted > 0;
        }

        try
        {
            var discovery = _discoverDesktop();
            if (!discovery.HostingFeasible)
            {
                LogService.Warn(
                    "Desktop z-order repair skipped: desktop hosting is not feasible.");
                return false;
            }

            var discoveryHost = DCompRevealOverlay.ResolveExpectedHost(
                discovery.Progman,
                discovery.WorkerW,
                discovery.DefViewHost);

            var rehosted = 0;
            foreach (var overlay in all)
            {
                if (!DCompRevealOverlay.IsInDesktopStack(
                        overlay.Overlay.Handle,
                        discovery.Progman,
                        discovery.DefViewChild,
                        discovery.WorkerW,
                        discovery.DefViewHost))
                {
                    if (overlay.Overlay.RehostUnderDefView(
                            discoveryHost,
                            discovery.DefViewChild))
                    {
                        rehosted++;
                    }
                }
            }

            _progman = discovery.Progman;
            _defView = discovery.DefViewChild;
            _defViewHost = discovery.DefViewHost;
            _workerW = discovery.WorkerW;

            PushWorkerWToBottomIfNeeded();

            _zOrderFailStreak = 0;
            LogService.Warn(
                $"Desktop z-order repaired: overlays={_overlays.Count}, rehosted={rehosted}, " +
                $"progman=0x{_progman.ToInt64():X}, defView=0x{_defView.ToInt64():X}, " +
                $"host=0x{discoveryHost.ToInt64():X}, workerW=0x{_workerW.ToInt64():X}.");
            return true;
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"Desktop z-order repair failed: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        // Invalidate any in-flight async preload before tearing overlays down.
        Interlocked.Increment(ref _epoch);
        _disposed = true;

        try
        {
            if (IsOnOverlayThread)
            {
                DisposeOnOverlayThread();
                _dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                return;
            }

            _dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            _overlayThread.Join(TimeSpan.FromSeconds(2));
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"Reveal overlay host shutdown failed: " +
                $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || (_overlays.Count == 0 && _transitions.Count == 0))
        {
            return;
        }

        try
        {
            if (_cursorService.TryGetPosition(out var cursorX, out var cursorY))
            {
                if (Math.Abs(cursorX - _targetX) > 0.0001
                    || Math.Abs(cursorY - _targetY) > 0.0001)
                {
                    _targetX = cursorX;
                    _targetY = cursorY;
                    _settled = false;
                }
            }

            var now = _clock.Elapsed.TotalSeconds;
            // Upper bound 0.025 s: with the fastest spring (omega = 30) the
            // semi-implicit Euler step stays at dt * omega = 0.75 < 0.8284.
            var dt = Math.Clamp(now - _lastTickSeconds, 0.001, 0.025);
            _lastTickSeconds = now;

            // Compute the scroll phase once per tick from absolute elapsed time
            // and hand the same value to every monitor.
            var scrollPhase = (float)CurrentScrollPhaseRefPx();
            var scrolling = _scrollSpeedRefPxPerSec > 0.0;

            var moved = false;
            if (!_settled)
            {
                var omega = _springOmega;
                var ax = (omega * omega * (_targetX - _posX)) - (2.0 * omega * _velX);
                var ay = (omega * omega * (_targetY - _posY)) - (2.0 * omega * _velY);
                _velX += ax * dt;
                _velY += ay * dt;
                _posX += _velX * dt;
                _posY += _velY * dt;
                moved = true;

                var dx = _targetX - _posX;
                var dy = _targetY - _posY;
                var distance = Math.Sqrt((dx * dx) + (dy * dy));
                var speed = Math.Sqrt((_velX * _velX) + (_velY * _velY));
                if (distance <= SettleDistancePixels && speed <= SettleVelocityPixels)
                {
                    _posX = _targetX;
                    _posY = _targetY;
                    _velX = 0.0;
                    _velY = 0.0;
                    _settled = true;
                }
            }

            EnsureTickBuffers(_overlays.Count);
            PruneTransitions();
            UpdateFullscreenPauses(false);
            var anyNeeded = false;

            for (var index = 0; index < _overlays.Count; index++)
            {
                var overlay = _overlays[index];
                if (_pausedByFullscreen[index])
                {
                    _intersecting[index] = false;
                    _needsCircle[index] = false;
                }
                else
                {
                    _intersecting[index] = CircleIntersectsMonitor(
                        _posX,
                        _posY,
                        overlay.Monitor,
                        overlay.RadiusPx,
                        overlay.FeatherPx);
                    _needsCircle[index] = _intersecting[index]
                        && (moved || overlay.LastRenderedIntersecting != true);

                    if (_resumeFadePending[index])
                    {
                        if (_intersecting[index])
                        {
                            if (double.IsNegativeInfinity(_resumeFadeStartSeconds[index]))
                            {
                                _resumeFadeStartSeconds[index] = now;
                            }

                            var t = Math.Clamp(
                                (_clock.Elapsed.TotalSeconds - _resumeFadeStartSeconds[index]) / ResumeFadeSeconds,
                                0.0,
                                1.0);
                            var eased = t * t * (3.0 - 2.0 * t); // smoothstep
                            _revealOpacity[index] = (float)eased;
                            _needsCircle[index] = true;          // keep rendering through the fade
                            if (t >= 1.0)
                            {
                                _resumeFadePending[index] = false;
                                _revealOpacity[index] = 1f;
                            }
                        }
                        else
                        {
                            // Circle is not on this monitor yet: restart the fade when it enters.
                            _revealOpacity[index] = 0f;
                            _resumeFadeStartSeconds[index] = double.NegativeInfinity;
                        }
                    }
                    else
                    {
                        _revealOpacity[index] = 1f;
                    }
                }

                _needsBase[index] = !_intersecting[index]
                    && overlay.LastRenderedIntersecting != false;

                // The incoming overlay of a crossfade must present every tick
                // (and base-render) until the fade completes.
                if (FindTransitionForNew(overlay) is not null)
                {
                    _needsCircle[index] = _intersecting[index]
                        && !_pausedByFullscreen[index];
                    _needsBase[index] = true;
                }

                // Scrolling forces a frame every tick on visible monitors.
                // Fullscreen-paused overlays are deliberately excluded.
                if (scrolling && !_pausedByFullscreen[index])
                {
                    if (_intersecting[index])
                    {
                        _needsCircle[index] = true;
                    }
                    else
                    {
                        _needsBase[index] = true;
                    }
                }

                if (_needsCircle[index] || _needsBase[index])
                {
                    anyNeeded = true;
                }
            }

            var allPaused = _overlays.Count > 0;
            for (var index = 0; index < _overlays.Count; index++)
            {
                if (!_pausedByFullscreen[index])
                {
                    allPaused = false;
                    break;
                }
            }

            if (allPaused && _transitions.Count == 0)
            {
                ApplyRefreshInterval(FullscreenPausedRefreshHz);
            }
            else
            {
                ApplyActiveRefreshInterval();
            }

            if (_transitions.Count > 0)
            {
                anyNeeded = true;
            }

            if (!moved && !anyNeeded)
            {
                _lastTickError = null;
                EvictFaultedOverlays();
                return;
            }

            var completed = new List<OverlayTransition>();
            for (var index = 0; index < _overlays.Count; index++)
            {
                if (!_needsCircle[index] && !_needsBase[index])
                {
                    continue;
                }

                var overlay = _overlays[index];
                var localX = (float)(_posX - overlay.Monitor.Bounds.Left);
                var localY = (float)(_posY - overlay.Monitor.Bounds.Top);
                var opacity = _needsCircle[index] ? _revealOpacity[index] : 0f;

                // The shader samples the transition blend from the constant
                // buffer, so it must be uploaded before the draw.
                var transition = FindTransitionForNew(overlay);
                var blend = 1f;
                var transitionProgress = 1f;
                if (transition is not null)
                {
                    transitionProgress = (float)Math.Clamp(
                        (_clock.Elapsed.TotalSeconds - transition.StartSeconds) / CharacterFadeSeconds,
                        0.0,
                        1.0);
                    blend = SmoothStep01(transitionProgress);
                    overlay.Overlay.SetTransitionBlend(blend);
                }

                var rendered = overlay.Overlay.Render(
                    localX,
                    localY,
                    opacity,
                    scrollPhase);
                if (rendered)
                {
                    overlay.LastRenderedIntersecting = _needsCircle[index];
                }

                if (transition is not null && transitionProgress >= 1f)
                {
                    completed.Add(transition);
                }
            }

            foreach (var transition in completed)
            {
                CompleteTransition(transition);
                _transitions.Remove(transition);
            }

            _lastTickError = null;
            EvictFaultedOverlays();
        }
        catch (Exception exception)
        {
            LogTickFailureOnce(exception);
            EvictFaultedOverlays();
        }
    }

    /// <summary>
    /// Removes every overlay that latched a device/render fault. Items are
    /// collected first so the collection is never mutated while enumerating.
    /// Runs on the overlay STA thread alongside Apply, so no extra locking is needed.
    /// </summary>
    private int EvictFaultedOverlays()
    {
        if (_overlays.Count == 0)
        {
            return 0;
        }

        List<MonitorOverlay>? evicted = null;
        for (var index = 0; index < _overlays.Count; index++)
        {
            var candidate = _overlays[index];
            if (!candidate.Overlay.Faulted)
            {
                continue;
            }

            (evicted ??= new List<MonitorOverlay>()).Add(candidate);
        }

        if (evicted is null)
        {
            return 0;
        }

        foreach (var overlay in evicted)
        {
            LogService.Warn(
                $"Evicting faulted DComp overlay on {overlay.Monitor.DeviceName}: " +
                "the overlay reported a device/render fault.");
            _overlays.Remove(overlay);

            if (ReferenceEquals(_lastFaultLoggedOverlay, overlay.Overlay))
            {
                _lastFaultLoggedOverlay = null;
            }

            try
            {
                overlay.Overlay.Dispose();
            }
            catch (Exception exception)
            {
                LogService.Exception(
                    $"Disposing the faulted DComp overlay on {overlay.Monitor.DeviceName} failed",
                    exception);
            }
        }

        UpdateVisibility();
        RefreshOverlayState();
        PruneTransitions();

        if (_overlays.Count == 0 && _transitions.Count == 0)
        {
            StopTimer();
            _lastFaultLoggedOverlay = null;
            _lastTickError = null;
            LogService.Info(
                "Reveal overlays cleared: no healthy DComp overlay remains after fault eviction.");
        }

        return evicted.Count;
    }

    /// <summary>
    /// Once-per-overlay logging for tick failures. An overlay that is already
    /// faulted is logged only the first time it is seen, so the 240 Hz tick
    /// cannot flood the log; unrelated failures are deduplicated by signature.
    /// </summary>
    private void LogTickFailureOnce(Exception exception)
    {
        MonitorOverlay? faulted = null;
        foreach (var overlay in _overlays)
        {
            if (overlay.Overlay.Faulted)
            {
                faulted = overlay;
                break;
            }
        }

        if (faulted is not null)
        {
            if (ReferenceEquals(_lastFaultLoggedOverlay, faulted.Overlay))
            {
                return;
            }

            _lastFaultLoggedOverlay = faulted.Overlay;
            LogService.Warn(
                $"DComp reveal overlay faulted on {faulted.Monitor.DeviceName}: " +
                $"{exception.GetType().Name}: {exception.Message}");
            return;
        }

        var signature = $"{exception.GetType().Name}: {exception.Message}";
        if (string.Equals(_lastTickError, signature, StringComparison.Ordinal))
        {
            return;
        }

        _lastTickError = signature;
        LogService.Warn($"DComp reveal manager update failed: {signature}");
    }

    private void RefreshOverlayState()
    {
        var count = _overlays.Count;
        if (_overlayMonitors.Length != count)
        {
            _overlayMonitors = new MonitorInfo[count];
        }

        EnsureTickBuffers(count);
        for (var index = 0; index < count; index++)
        {
            _revealOpacity[index] = 1f;
            _resumeFadePending[index] = false;
            _resumeFadeStartSeconds[index] = double.NegativeInfinity;
            _pausedByFullscreen[index] = false;
        }

        for (var index = 0; index < count; index++)
        {
            var monitor = _overlays[index].Monitor;
            _overlayMonitors[index] = monitor;
            _intersecting[index] = CircleIntersectsMonitor(
                _posX,
                _posY,
                monitor,
                _overlays[index].RadiusPx,
                _overlays[index].FeatherPx);
        }

        ApplyRefreshInterval(
            ResolveRefreshHz(_overlayMonitors, _intersecting, _resolvedRefreshHz));

        UpdateFullscreenPauses(true);
    }

    private void UpdateFullscreenPauses(bool force)
    {
        EnsureTickBuffers(_overlays.Count);

        var now = _clock.Elapsed.TotalSeconds;
        if (!force && now - _lastFullscreenCheckSeconds < FullscreenPollSeconds)
        {
            return;
        }

        _lastFullscreenCheckSeconds = now;

        for (var index = 0; index < _overlays.Count; index++)
        {
            var monitor = _overlays[index].Monitor;
            var paused = false;
            string? trigger = null;
            try
            {
                paused = _fullscreenService.IsFullscreenOn(monitor, out trigger);
            }
            catch (Exception ex)
            {
                LogService.Warn(
                    $"Fullscreen detection failed on {monitor.DeviceName}: {ex.GetType().Name}");
            }

            if (paused == _pausedByFullscreen[index])
            {
                continue;
            }

            _pausedByFullscreen[index] = paused;
            if (paused)
            {
                _resumeFadePending[index] = false;
                _resumeFadeStartSeconds[index] = double.NegativeInfinity;
                _revealOpacity[index] = 0f;
                LogService.Info(
                    $"Reveal paused on {monitor.DeviceName}: fullscreen window " +
                    $"({trigger ?? "unknown trigger"}).");
            }
            else
            {
                _resumeFadePending[index] = true;
                _resumeFadeStartSeconds[index] = double.NegativeInfinity;
                LogService.Info($"Reveal resumed on {monitor.DeviceName}.");
            }
        }
    }

    private void EnsureTickBuffers(int count)
    {
        if (_intersecting.Length >= count)
        {
            return;
        }

        _intersecting = new bool[count];
        _needsCircle = new bool[count];
        _needsBase = new bool[count];
        _pausedByFullscreen = new bool[count];
        _revealOpacity = new float[count];
        _resumeFadePending = new bool[count];
        _resumeFadeStartSeconds = new double[count];
        Array.Fill(_revealOpacity, 1f);
        Array.Fill(_resumeFadeStartSeconds, double.NegativeInfinity);
    }

    private void ApplyRefreshInterval(int refreshHz)
    {
        if (refreshHz == _resolvedRefreshHz)
        {
            return;
        }

        _resolvedRefreshHz = refreshHz;
        _timer.Interval = TimeSpan.FromSeconds(1.0 / refreshHz);
    }

    private void ApplyActiveRefreshInterval()
    {
        ApplyRefreshInterval(
            ResolveRefreshHz(_overlayMonitors, _intersecting, _resolvedRefreshHz));
    }

    private void StartTimer()
    {
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }

        if (_timerResolutionActive)
        {
            return;
        }

        try
        {
            if (NativeMethods.TimeBeginPeriod(1) == 0)
            {
                _timerResolutionActive = true;
            }
        }
        catch
        {
            // winmm is best-effort; the dispatcher timer still runs.
        }
    }

    private void StopTimer()
    {
        _timer.Stop();

        if (!_timerResolutionActive)
        {
            return;
        }

        try
        {
            NativeMethods.TimeEndPeriod(1);
        }
        catch
        {
            // Same.
        }

        _timerResolutionActive = false;
    }

    private void PushWorkerWToBottomIfNeeded()
    {
        if (_workerW == IntPtr.Zero)
        {
            return;
        }

        // GW_HWNDNEXT == 0 means WorkerW is already the bottom-most sibling.
        if (NativeMethods.GetWindow(_workerW, NativeMethods.GW_HWNDNEXT) == IntPtr.Zero)
        {
            return;
        }

        PushWorkerWToBottom();
    }

    private void PushWorkerWToBottom()
    {
        if (_workerW == IntPtr.Zero)
        {
            return;
        }

        var pushed = NativeMethods.SetWindowPos(
            _workerW,
            new IntPtr(1), // HWND_BOTTOM
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        LogService.Info(
            $"WorkerW pushed to bottom: ok={pushed}, workerW=0x{_workerW.ToInt64():X}, " +
            $"overlays={_overlays.Count}.");
    }

    /// <summary>
    /// Applies a changed shared ("Background letters") layout to a live overlay
    /// in place. Pure offset moves only reposition the existing strips;
    /// anything else (family, size, gap, scroll) rebuilds the text overlay from
    /// the shared config already resolved for this apply.
    /// </summary>
    private static void RefreshSharedOverlay(
        MonitorOverlay previous,
        CharacterEntry character,
        CharacterOverlayConfig.SharedOverlayConfig effectiveShared)
    {
        var applied = previous.AppliedSharedOverlay;
        if (Equals(applied, effectiveShared))
        {
            return;
        }

        var offsetsOnly = applied is not null
            && (applied with
            {
                NameOffsetY = effectiveShared.NameOffsetY,
                FactionOffsetY = effectiveShared.FactionOffsetY,
            }) == effectiveShared;

        if (offsetsOnly)
        {
            previous.Overlay.SetTextOffsets(
                (float)effectiveShared.NameOffsetY,
                (float)effectiveShared.FactionOffsetY);
        }
        else
        {
            previous.Overlay.RefreshTextOverlay(character, effectiveShared);
        }

        previous.AppliedSharedOverlay = effectiveShared;
    }

    internal static bool SameCharacter(CharacterEntry left, CharacterEntry right)
    {
        return string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.BaseImagePath, right.BaseImagePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.RevealImagePath, right.RevealImagePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.C6ImagePath, right.C6ImagePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.FolderPath, right.FolderPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the character and C6 state match the live overlay, so no
    /// rebuild (and no crossfade) is required. Shared by change detection and
    /// the apply core so the two cannot drift.
    /// </summary>
    internal static bool IsCharacterStateUnchanged(
        MonitorOverlay previous,
        CharacterEntry character,
        LayerVariant frontLayer,
        LayerVariant backLayer)
    {
        return SameCharacter(previous.Character, character)
            && previous.FrontLayer == frontLayer
            && previous.BackLayer == backLayer;
    }

    /// <summary>
    /// True when the monitor's overlay can be reused as-is: same bounds and an
    /// identical character/layer state.
    /// </summary>
    private static bool IsMonitorUnchanged(
        LiveOverlayDescriptor? previous,
        MonitorInfo monitor,
        CharacterEntry character,
        LayerVariant frontLayer,
        LayerVariant backLayer)
    {
        return previous is not null
            && previous.Monitor.Bounds == monitor.Bounds
            && previous.Monitor.AdapterLuid == monitor.AdapterLuid
            && SameCharacter(previous.Character, character)
            && previous.FrontLayer == frontLayer
            && previous.BackLayer == backLayer;
    }

    private static string BuildMonitorFailureKey(
        MonitorInfo monitor,
        CharacterEntry character,
        LayerVariant frontLayer,
        LayerVariant backLayer)
    {
        return string.Join(
            '|',
            monitor.DeviceName,
            monitor.AdapterLuid.ToString("X", System.Globalization.CultureInfo.InvariantCulture),
            character.Name,
            ((int)frontLayer).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ((int)backLayer).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// True when this monitor/character pair already failed the maximum number
    /// of consecutive builds and the backoff window has not elapsed. The retry
    /// after the window refreshes the attempt timestamp so it is rate-limited
    /// too.
    /// </summary>
    private bool ShouldSkipForFailureBackoff(
        string failureKey,
        MonitorInfo monitor,
        CharacterEntry character)
    {
        if (!_applyFailures.TryGetValue(failureKey, out var state)
            || !IsApplyFailureBackoffReached(state.ConsecutiveFailures))
        {
            return false;
        }

        var now = DateTime.UtcNow;
        if (now - state.LastAttemptUtc < ApplyFailureBackoff)
        {
            if (!state.SkipLogged)
            {
                state.SkipLogged = true;
                LogService.Warn(
                    $"Skipping DComp overlay rebuild on {monitor.DeviceName} " +
                    $"({character.Name}): {state.ConsecutiveFailures} consecutive failures; " +
                    $"next retry in at most {ApplyFailureBackoff.TotalMinutes:0} minute(s).");
            }

            return true;
        }

        state.LastAttemptUtc = now;
        state.SkipLogged = false;
        return false;
    }

    private void RecordApplyFailure(
        string failureKey,
        MonitorInfo monitor,
        CharacterEntry character)
    {
        if (!_applyFailures.TryGetValue(failureKey, out var state))
        {
            state = new ApplyFailureState();
            _applyFailures[failureKey] = state;
        }

        state.ConsecutiveFailures++;
        state.LastAttemptUtc = DateTime.UtcNow;
        state.SkipLogged = false;

        if (IsApplyFailureBackoffReached(state.ConsecutiveFailures))
        {
            LogService.Warn(
                $"DComp overlay build on {monitor.DeviceName} ({character.Name}) failed " +
                $"{state.ConsecutiveFailures} times in a row; backing off for " +
                $"{ApplyFailureBackoff.TotalMinutes:0} minute(s) between attempts.");
        }
    }

    private void RecordApplySuccess(string failureKey)
    {
        if (_applyFailures.Remove(failureKey))
        {
            LogService.Info(
                $"DComp overlay build recovered; failure streak cleared for '{failureKey}'.");
        }
    }

    /// <summary>
    /// Clears the per-monitor failure streaks whenever the config, the loaded
    /// characters or the monitor set changes, so a fixed assignment is retried
    /// immediately instead of waiting out an old backoff.
    /// </summary>
    private void ResetFailureStreaksIfInputsChanged(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        var key = BuildFailureStateKey(config, characters, monitors);
        if (string.Equals(key, _applyFailureStateKey, StringComparison.Ordinal))
        {
            return;
        }

        _applyFailureStateKey = key;
        if (_applyFailures.Count > 0)
        {
            _applyFailures.Clear();
        }
    }

    private static string BuildFailureStateKey(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(MonitorService.Signature(monitors ?? Array.Empty<MonitorInfo>()));

        if (config?.Assignments is not null)
        {
            foreach (var assignment in config.Assignments
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append("|a:").Append(assignment.Key).Append('=').Append(assignment.Value);
            }
        }

        if (config?.FrontLayers is not null)
        {
            foreach (var layer in config.FrontLayers
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append("|f:").Append(layer.Key).Append('=').Append((int)layer.Value);
            }
        }

        if (config?.BackLayers is not null)
        {
            foreach (var layer in config.BackLayers
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append("|b:").Append(layer.Key).Append('=').Append((int)layer.Value);
            }
        }

        if (characters is not null)
        {
            foreach (var character in characters
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append("|k:")
                    .Append(character.Name)
                    .Append('=')
                    .Append(character.BaseImagePath)
                    .Append(';')
                    .Append(character.RevealImagePath)
                    .Append(';')
                    .Append(character.C6ImagePath);
            }
        }

        return builder.ToString();
    }

    private void DisposeOverlays()
    {
        CompleteTransitionsImmediately();

        foreach (var overlay in _overlays)
        {
            try
            {
                overlay.Overlay.Dispose();
            }
            catch (Exception exception)
            {
                LogService.Exception("Disposing DComp desktop overlay failed", exception);
            }
        }

        _overlays.Clear();
        _progman = IntPtr.Zero;
        _defView = IntPtr.Zero;
        _defViewHost = IntPtr.Zero;
        _workerW = IntPtr.Zero;
        UpdateVisibility();
    }

    private static float SmoothStep01(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private void CompleteTransition(OverlayTransition transition)
    {
        transition.New.Overlay.SetTransitionBlend(1f);
        transition.New.Overlay.ClearTransitionFrame();
    }

    private void CompleteTransitionsImmediately()
    {
        if (_transitions.Count == 0)
        {
            return;
        }

        foreach (var transition in _transitions.ToArray())
        {
            CompleteTransition(transition);
        }

        _transitions.Clear();
    }

    private OverlayTransition? FindTransitionForNew(MonitorOverlay overlay)
    {
        foreach (var transition in _transitions)
        {
            if (ReferenceEquals(transition.New, overlay))
            {
                return transition;
            }
        }

        return null;
    }

    private void PruneTransitions()
    {
        for (var index = _transitions.Count - 1; index >= 0; index--)
        {
            var transition = _transitions[index];
            if (_overlays.Contains(transition.New))
            {
                continue;
            }

            // The overlay is gone; disposing it (in the apply/eviction path)
            // already released the transition texture, so just drop the entry.
            _transitions.RemoveAt(index);
        }
    }

    private sealed class OverlayTransition
    {
        public required MonitorOverlay New { get; init; }

        public double StartSeconds { get; set; }
    }

    private sealed class ApplyFailureState
    {
        public int ConsecutiveFailures { get; set; }

        public DateTime LastAttemptUtc { get; set; }

        public bool SkipLogged { get; set; }
    }

    /// <summary>
    /// Immutable, thread-safe snapshot of one live overlay. Planning runs on a
    /// worker thread and must never touch WPF/D3D objects.
    /// </summary>
    internal sealed record LiveOverlayDescriptor(
        MonitorInfo Monitor,
        CharacterEntry Character,
        LayerVariant FrontLayer,
        LayerVariant BackLayer,
        bool Faulted,
        bool HasC6Loaded,
        bool HasMindscapeLoaded);

    internal sealed class MonitorOverlay
    {
        public MonitorOverlay(MonitorInfo monitor, CharacterEntry character, DCompRevealOverlay overlay)
        {
            Monitor = monitor;
            Character = character;
            Overlay = overlay;
        }

        public MonitorInfo Monitor { get; set; }

        public CharacterEntry Character { get; set; }

        public LayerVariant FrontLayer { get; set; }

        public LayerVariant BackLayer { get; set; }

        public DCompRevealOverlay Overlay { get; }

        /// <summary>
        /// Shared text-layout values currently baked into <see cref="Overlay"/>.
        /// Null until the first apply records them.
        /// </summary>
        public CharacterOverlayConfig.SharedOverlayConfig? AppliedSharedOverlay { get; set; }

        /// <summary>Physical radius used for the last render of this monitor.</summary>
        public float RadiusPx { get; set; }

        /// <summary>Physical feather width used for the last render of this monitor.</summary>
        public float FeatherPx { get; set; }

        public bool? LastRenderedIntersecting { get; set; }
    }
}
