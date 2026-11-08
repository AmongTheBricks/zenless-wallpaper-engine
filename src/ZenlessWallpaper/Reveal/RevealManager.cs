using System.Diagnostics;
using System.Windows.Threading;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Rendering;
using ZenlessWallpaper.Services;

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

    private readonly CursorService _cursorService = new();
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private List<MonitorOverlay> _overlays = new();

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
    private float _radiusPx;
    private float _featherPx;
    private float _globalScale = 1.0f;
    private IntPtr _progman;
    private IntPtr _defView;
    private IntPtr _workerW;
    private int _zOrderFailStreak;
    private DateTime _lastZOrderRepairUtc = DateTime.MinValue;
    private DCompRevealOverlay? _lastFaultLoggedOverlay;
    private string? _lastTickError;
    private bool _disposed;

    public RevealManager()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromSeconds(1.0 / DefaultRefreshHz),
        };
        _timer.Tick += OnTick;
    }

    public bool IsVisible => _overlays.Count > 0;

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

    internal static float ResolveGlobalScale(IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors is null || monitors.Count == 0)
        {
            return 1.0f;
        }

        MonitorInfo? primary = null;
        foreach (var monitor in monitors)
        {
            if (monitor.IsPrimary)
            {
                primary = monitor;
                break;
            }
        }

        var chosen = primary ?? monitors[0];
        var scale = chosen is null ? 1.0 : chosen.DpiX / 96.0;
        if (!double.IsFinite(scale) || scale <= 0.0)
        {
            scale = 1.0;
        }

        return (float)Math.Clamp(scale, 0.5, 4.0);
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

    internal bool Apply(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        if (_disposed)
        {
            DisposeOverlays();
            StopTimer();
            return false;
        }

        var hasAssignments = false;
        if (config.Assignments is not null)
        {
            foreach (var pair in config.Assignments)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value))
                {
                    hasAssignments = true;
                    break;
                }
            }
        }

        if (!hasAssignments || characters is null || characters.Count == 0)
        {
            // Intentional "turn the reveal off" signal (for example, the
            // wallpaper-failure path passes an empty character array).
            StopTimer();
            DisposeOverlays();
            LogService.Info("Reveal overlays cleared (no assignments or no characters).");
            return false;
        }

        WorkerWDiscovery discovery;
        try
        {
            discovery = new WorkerWService().Discover();
        }
        catch (Exception exception)
        {
            LogService.Exception("Desktop discovery failed during reveal apply", exception);
            return _overlays.Count > 0;
        }

        if (!discovery.HostingFeasible)
        {
            LogService.Warn(
                "Desktop hosting is unavailable; DComp overlays were not created. " +
                "The real-wallpaper base remains visible.");
            return _overlays.Count > 0;
        }

        _globalScale = ResolveGlobalScale(monitors);
        var trailSpeed = double.IsFinite(config.TrailSpeed)
            ? config.TrailSpeed
            : AppConfig.DefaultTrailSpeed;
        _springOmega = Math.Clamp(SpringOmega * trailSpeed, MinOmega, MaxOmega);
        _radiusPx = Math.Max(0.5f, (float)(config.RadiusDips * _globalScale));
        _featherPx = (float)(config.EdgeBlurDips * _globalScale);
        if (_radiusPx <= _featherPx)
        {
            _radiusPx = _featherPx + 1f;
        }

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

        var built = new List<MonitorOverlay>();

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

                var overlay = new DCompRevealOverlay();
                try
                {
                    if (!overlay.Ensure(monitor, character, config.RadiusDips))
                    {
                        LogService.Warn(
                            $"DComp overlay hosting failed on {monitor.DeviceName} " +
                            $"({character.Name}); leaving that monitor on the real wallpaper.");
                        overlay.Dispose();
                        continue;
                    }

                    overlay.SetCircleMetrics(_radiusPx, _featherPx);
                    var intersecting = CircleIntersectsMonitor(
                        _posX,
                        _posY,
                        monitor,
                        _radiusPx,
                        _featherPx);
                    var localX = (float)(_posX - monitor.Bounds.Left);
                    var localY = (float)(_posY - monitor.Bounds.Top);
                    var rendered = overlay.Render(localX, localY, intersecting ? 1f : 0f);

                    // The first correct frame is already in the swap chain;
                    // only now is the window parented and shown.
                    if (!rendered || !overlay.HostInDesktop(discovery, monitor))
                    {
                        LogService.Warn(
                            $"DComp overlay hosting failed on {monitor.DeviceName} " +
                            $"({character.Name}); leaving that monitor on the real wallpaper.");
                        overlay.Dispose();
                        continue;
                    }

                    built.Add(new MonitorOverlay(monitor, character, overlay)
                    {
                        LastRenderedIntersecting = intersecting,
                    });
                }
                catch (Exception exception)
                {
                    LogService.Exception(
                        $"Creating a DComp overlay on {monitor.DeviceName} failed",
                        exception);
                    overlay.Dispose();
                }
            }

            if (built.Count == 0)
            {
                LogService.Warn(
                    "Reveal apply produced no overlays (assignments resolve to no loaded " +
                    "characters); keeping the previous overlays.");
                return _overlays.Count > 0;
            }

            var old = _overlays;
            _overlays = built;

            foreach (var previous in old)
            {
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
                var fresh = new WorkerWService().Discover();
                _progman = fresh.Progman;
                _defView = fresh.DefViewChild;
                _workerW = fresh.WorkerW;

                if (_progman != IntPtr.Zero
                    && _defView != IntPtr.Zero
                    && _workerW != IntPtr.Zero)
                {
                    foreach (var overlay in _overlays)
                    {
                        if (!overlay.Overlay.IsInDesktopStack(_progman, _defView, _workerW))
                        {
                            overlay.Overlay.RehostUnderDefView(_progman, _defView);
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

            StartTimer();

            LogService.Info(
                $"DComp desktop overlays applied: {_overlays.Count} monitor(s), " +
                $"radius={_radiusPx:0.#} px, feather={_featherPx:0.#} px, " +
                $"edgeBlur={config.EdgeBlurDips:0.#} DIP, " +
                $"scale={_globalScale:0.##}, omega={_springOmega:0.##}, " +
                $"refresh={_resolvedRefreshHz}Hz.");

            return _overlays.Count > 0;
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

            return _overlays.Count > 0;
        }
    }

    internal bool EnsureDesktopZOrder()
    {
        if (_overlays.Count == 0)
        {
            return false;
        }

        if (_progman == IntPtr.Zero
            || _defView == IntPtr.Zero
            || _workerW == IntPtr.Zero
            || !NativeMethods.IsWindow(_progman)
            || !NativeMethods.IsWindow(_defView)
            || !NativeMethods.IsWindow(_workerW))
        {
            // Cold path: exactly one discovery. Discover itself only sends
            // WM_SPAWN_WORKER when no usable host exists at all.
            try
            {
                var cold = new WorkerWService().Discover();
                _progman = cold.Progman;
                _defView = cold.DefViewChild;
                _workerW = cold.WorkerW;
                if (!cold.HostingFeasible)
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

        // Steady-state validation is pure Win32: no discovery, no spawn, no
        // SetParent/SetWindowPos and no rendering. This is the path taken on
        // every watchdog tick while the desktop is healthy.
        var allInStack = true;
        foreach (var overlay in _overlays)
        {
            if (!overlay.Overlay.IsInDesktopStack(_progman, _defView, _workerW))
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
        var now = DateTime.UtcNow;
        if (_zOrderFailStreak < 3
            || now - _lastZOrderRepairUtc < TimeSpan.FromSeconds(30))
        {
            return false;
        }

        try
        {
            var discovery = new WorkerWService().Discover();
            if (!discovery.HostingFeasible)
            {
                LogService.Warn(
                    "Desktop z-order repair skipped: desktop hosting is not feasible.");
                return false;
            }

            var rehosted = 0;
            foreach (var overlay in _overlays)
            {
                if (!overlay.Overlay.IsInDesktopStack(
                        discovery.Progman,
                        discovery.DefViewChild,
                        discovery.WorkerW))
                {
                    if (overlay.Overlay.RehostUnderDefView(
                            discovery.Progman,
                            discovery.DefViewChild))
                    {
                        rehosted++;
                    }
                }
            }

            _progman = discovery.Progman;
            _defView = discovery.DefViewChild;
            _workerW = discovery.WorkerW;

            PushWorkerWToBottomIfNeeded();

            _lastZOrderRepairUtc = now;
            _zOrderFailStreak = 0;
            LogService.Warn(
                $"Desktop z-order repaired: overlays={_overlays.Count}, rehosted={rehosted}, " +
                $"progman=0x{_progman.ToInt64():X}, defView=0x{_defView.ToInt64():X}, " +
                $"workerW=0x{_workerW.ToInt64():X}.");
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
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopTimer();
        _timer.Tick -= OnTick;
        DisposeOverlays();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || _overlays.Count == 0)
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
                        _radiusPx,
                        _featherPx);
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

            if (allPaused)
            {
                ApplyRefreshInterval(FullscreenPausedRefreshHz);
            }
            else
            {
                ApplyRefreshInterval(
                    ResolveRefreshHz(_overlayMonitors, _intersecting, _resolvedRefreshHz));
            }

            if (!moved && !anyNeeded)
            {
                _lastTickError = null;
                EvictFaultedOverlays();
                return;
            }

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
                var rendered = overlay.Overlay.Render(
                    localX,
                    localY,
                    opacity);
                if (rendered)
                {
                    overlay.LastRenderedIntersecting = _needsCircle[index];
                }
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
    /// Runs on the UI thread alongside Apply, so no extra locking is needed.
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

        RefreshOverlayState();

        if (_overlays.Count == 0)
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
                _radiusPx,
                _featherPx);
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
            try
            {
                paused = _fullscreenService.IsFullscreenOn(monitor, out _);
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
                LogService.Info($"Reveal paused on {monitor.DeviceName}: fullscreen window.");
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

    private void DisposeOverlays()
    {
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
        _workerW = IntPtr.Zero;
    }

    private sealed class MonitorOverlay
    {
        public MonitorOverlay(MonitorInfo monitor, CharacterEntry character, DCompRevealOverlay overlay)
        {
            Monitor = monitor;
            Character = character;
            Overlay = overlay;
        }

        public MonitorInfo Monitor { get; }

        public CharacterEntry Character { get; }

        public DCompRevealOverlay Overlay { get; }

        public bool? LastRenderedIntersecting { get; set; }
    }
}
