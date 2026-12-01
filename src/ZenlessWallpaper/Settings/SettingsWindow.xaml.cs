using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using ZenlessWallpaper.Controls;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Services;
using ZenlessWallpaper.Themes;
using WinForms = System.Windows.Forms;
using Shape = System.Windows.Shapes.Shape;

namespace ZenlessWallpaper.Settings;

public partial class SettingsWindow : Window
{
    private readonly Func<string, CancellationToken, IReadOnlyList<CharacterEntry>> _rescanLibrary;
    private readonly Func<IReadOnlyList<MonitorInfo>> _getMonitors;
    private readonly Func<AppConfig, ApplyScope, long, CancellationToken, Task<ApplyOutcome>> _applyConfig;
    private readonly Func<AppConfig> _getEffectiveConfig;
    private readonly Action<AppConfig> _persistConfig;
    private readonly List<MonitorRow> _rows = new();
    private readonly DispatcherTimer _commitTimer;
    private readonly CancellationTokenSource _commitCts = new();
    private readonly SolidColorBrush _libraryPathForeground;

    private AppConfig _config = new();
    private AppConfig _lastCommitted = new();
    private IReadOnlyList<CharacterEntry> _characters = Array.Empty<CharacterEntry>();
    private int _artworkComplete;
    private int _artworkTotal;
    private IReadOnlyList<CharacterEntry> _missingArtworkCharacters = Array.Empty<CharacterEntry>();
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    private CancellationTokenSource? _scanCts;
    private bool _scanRunning;
    private bool _allowClose;
    private bool _fixPressActive;
    private bool _refreshing;
    private bool _commitRunning;
    private bool _commitAgain;
    private bool _diskMayBeStale;
    private long _applyGeneration;
    private int _modalGeneration;
    private CancellationTokenSource? _inFlightApplyCts;
    private ApplyScope _pendingScope = ApplyScope.Light;
    private DateTime _lastAppliedAt = DateTime.Now;

    private readonly SharedOverlayStoreCallbacks? _sharedStore;
    private readonly List<FontFamilyChoice> _fontChoices;
    private readonly ObservableCollection<FontFamilyChoice> _fontFilteredChoices = new();
    private readonly List<SharedNumericBinding> _sharedBindings = new();

    private SharedOverlaySettings _sharedSettings = SharedOverlaySettings.Default;
    private SharedOverlaySettings? _lastCommittedShared;
    private SharedOverlayLoadStatus _sharedStatus = SharedOverlayLoadStatus.Unavailable;
    private bool _sharedDirty;
    private bool _sharedDiskMayBeStale;
    private string? _sharedLibraryFolder;
    private bool _sharedAvailable;
    private bool _syncingSharedBox;
    private bool _syncingSharedFont;
    private bool _fontDropDownCancelled;
    private bool _fontHighlightedByArrow;
    private bool _closingForEmptyFontFilter;
    private string _fontFilterText = string.Empty;

    /// <summary>
    /// Characters whose artwork is incomplete. Read by the (not yet built)
    /// missing-artwork menu, which should list DisplayName plus each MissingArtwork name.
    /// </summary>
    internal IReadOnlyList<CharacterEntry> MissingArtworkCharacters => _missingArtworkCharacters;

    private const int WheelGestureGapMs = 250;
    private DateTime _lastWheelUtc = DateTime.MinValue;
    private bool _wheelGestureOwnedByMonitors;

    private static readonly DependencyPropertyDescriptor FontDropDownOpenDescriptor =
        DependencyPropertyDescriptor.FromProperty(Popup.IsOpenProperty, typeof(Popup))!;

    public SettingsWindow(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        Func<string, CancellationToken, IReadOnlyList<CharacterEntry>> rescanLibrary,
        Func<IReadOnlyList<MonitorInfo>> getMonitors,
        Func<AppConfig, ApplyScope, long, CancellationToken, Task<ApplyOutcome>> applyConfig,
        Func<AppConfig> getEffectiveConfig,
        Action<AppConfig> persistConfig)
        : this(
            config,
            characters,
            monitors,
            rescanLibrary,
            getMonitors,
            applyConfig,
            getEffectiveConfig,
            persistConfig,
            sharedStore: null)
    {
    }

    public SettingsWindow(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        Func<string, CancellationToken, IReadOnlyList<CharacterEntry>> rescanLibrary,
        Func<IReadOnlyList<MonitorInfo>> getMonitors,
        Func<AppConfig, ApplyScope, long, CancellationToken, Task<ApplyOutcome>> applyConfig,
        Func<AppConfig> getEffectiveConfig,
        Action<AppConfig> persistConfig,
        SharedOverlayStoreCallbacks? sharedStore = null)
    {
        _sharedStore = sharedStore;
        _rescanLibrary = rescanLibrary;
        _getMonitors = getMonitors;
        _applyConfig = applyConfig;
        _getEffectiveConfig = getEffectiveConfig;
        _persistConfig = persistConfig;

        _commitTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        _commitTimer.Tick += CommitTimer_Tick;

        InitializeComponent();

        _fontChoices = LoadFontChoices();
        FontFamilyList.ItemsSource = _fontFilteredChoices;
        ResetFontFilter();
        BuildSharedBindings();

        // Popup raises Closed only after its fade-out, so a pixel glide would keep
        // moving the list while it is closing. Stop the glide the moment the popup
        // starts to close.
        FontDropDownOpenDescriptor.AddValueChanged(FontFamilyPopup, OnFontDropDownOpenChanged);

        // Clicking anywhere in the window outside the picker dismisses the list.
        PreviewMouseDown += OnWindowPreviewMouseDown;
        Deactivated += (_, _) => CloseFontFamilyPopup();

        _libraryPathForeground = new SolidColorBrush(
            ((SolidColorBrush)FindResource("Brush.Text.AltActive")).Color);
        LibraryPathBox.Foreground = _libraryPathForeground;

        LibraryPathBox.MouseEnter += (_, _) => UpdateLibraryPathForeground();
        LibraryPathBox.MouseLeave += (_, _) => UpdateLibraryPathForeground();
        LibraryPathBox.IsKeyboardFocusWithinChanged += (_, _) => UpdateLibraryPathForeground();

        RadiusSlider.Minimum = AppConfig.MinRadiusUnits;
        RadiusSlider.Maximum = AppConfig.MaxRadiusUnits;
        EdgeBlurSlider.Minimum = AppConfig.MinEdgeBlurUnits;
        EdgeBlurSlider.Maximum = AppConfig.MaxEdgeBlurUnits;
        TrailSpeedSlider.Minimum = AppConfig.MinTrailSpeed;
        TrailSpeedSlider.Maximum = AppConfig.MaxTrailSpeed;

        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
        UpdateData(config, characters, monitors);
    }

    public void UpdateData(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        SharedOverlayLoadResult? preloadedShared = null)
    {
        _config = config.Clone();
        _characters = characters ?? Array.Empty<CharacterEntry>();
        _monitors = monitors ?? Array.Empty<MonitorInfo>();
        _lastCommitted = _config.Clone();
        _pendingScope = ApplyScope.Light;

        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            LibraryPathBox.Text = _config.LibraryFolder ?? string.Empty;
            RadiusSlider.Value = Math.Clamp(
                _config.RadiusUnits,
                AppConfig.MinRadiusUnits,
                AppConfig.MaxRadiusUnits);
            RadiusValueText.Text = FormatRadiusUnits(RadiusSlider.Value);
            EdgeBlurSlider.Value = Math.Clamp(
                _config.EdgeBlurUnits,
                AppConfig.MinEdgeBlurUnits,
                AppConfig.MaxEdgeBlurUnits);
            EdgeBlurValueText.Text = FormatEdgeBlurUnits(EdgeBlurSlider.Value);
            TrailSpeedSlider.Value = Math.Clamp(
                _config.TrailSpeed,
                AppConfig.MinTrailSpeed,
                AppConfig.MaxTrailSpeed);
            TrailSpeedValueText.Text = FormatTrailSpeed(TrailSpeedSlider.Value);
            StartWithWindowsCheck.IsChecked = _config.StartWithWindows;
            StartMinimizedCheck.IsChecked = _config.StartMinimized;
            var preservePendingShared = preloadedShared is null
                && _sharedDirty
                && string.Equals(
                    _sharedLibraryFolder,
                    _config.LibraryFolder,
                    StringComparison.OrdinalIgnoreCase);
            ApplySharedLoadResult(
                ResolveSharedLoadResult(preloadedShared),
                preservePendingShared);
            RebuildMonitorRows();
            UpdateLibraryCount();
            SetMonitorStatus($"Applied at {_lastAppliedAt:HH:mm:ss}.");
            if (string.IsNullOrEmpty(LibraryStatusText.Text))
            {
                SetLibraryStatus("Scan completed");
            }
        }
        finally
        {
            _refreshing = wasRefreshing;
        }
    }

    public void CloseForExit()
    {
        FlushPendingConfig();

        try
        {
            _commitCts.Cancel();
        }
        catch
        {
            // Cancellation is best-effort.
        }

        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var hadPendingCommit = _commitTimer.IsEnabled;
        _commitTimer.Stop();

        foreach (var row in _rows)
        {
            try
            {
                row.Picker.ClosePopup();
            }
            catch
            {
                // A closed popup is not an error during teardown.
            }
        }

        if (!_allowClose)
        {
            e.Cancel = true;

            if (hadPendingCommit)
            {
                FlushPendingConfig();
            }

            // Defer shutdown until after this Closing event returns.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (Application.Current is App app)
                {
                    app.RequestExit();
                }
            }));

            return;
        }

        base.OnClosing(e);
    }

    private async Task FlushPendingCommitAsync()
    {
        try
        {
            await CommitNowAsync(_pendingScope);
        }
        catch (Exception exception)
        {
            LogService.Exception("Flushing pending settings failed", exception);
        }
    }

    private void FlushPendingConfig()
    {
        try
        {
            _commitTimer.Stop();

            if (_refreshing)
            {
                return;
            }

            var pending = _config.Clone();
            if (_diskMayBeStale || !ConfigEquals(pending, _getEffectiveConfig()))
            {
                _persistConfig(pending);
                _diskMayBeStale = false;
            }

            if (_sharedStore is not null
                && _sharedAvailable
                && (_sharedDirty || _sharedDiskMayBeStale))
            {
                PersistSharedNow(_sharedSettings);
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Flushing pending settings on exit failed", exception);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var enabled = 1;
            _ = NativeMethods.DwmSetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
                ref enabled,
                sizeof(int));
        }
        catch
        {
            // A dark title bar is cosmetic; the app remains fully usable.
        }
    }

    private async void CommitTimer_Tick(object? sender, EventArgs e)
    {
        _commitTimer.Stop();
        await CommitNowAsync(_pendingScope);
    }

    private void QueueCommit(ApplyScope scope)
    {
        if (_refreshing)
        {
            return;
        }

        if (scope == ApplyScope.Full)
        {
            _pendingScope = ApplyScope.Full;
        }

        if (_commitRunning && !_commitCts.IsCancellationRequested)
        {
            // The user changed something else while an apply is in flight:
            // abort the obsolete decode/apply-gate wait right away instead of
            // letting it finish before the new state is considered.
            try
            {
                _inFlightApplyCts?.Cancel();
            }
            catch
            {
                // Cancelling a superseded apply is best-effort.
            }
        }

        _commitTimer.Stop();
        _commitTimer.Start();
    }

    private async Task CommitNowAsync(ApplyScope scope)
    {
        _commitTimer.Stop();

        if (scope == ApplyScope.Full)
        {
            _pendingScope = ApplyScope.Full;
        }

        if (_commitRunning)
        {
            _commitAgain = true;
            return;
        }

        _commitRunning = true;
        var refreshAfterLoop = false;

        void RestorePendingAfterCancel(ApplyScope currentScope)
        {
            // A superseded/cancelled apply must not silently drop the newer
            // state. Restore the scope and re-arm the loop when the live config
            // still differs from what was actually committed.
            if (currentScope == ApplyScope.Full)
            {
                _pendingScope = ApplyScope.Full;
            }

            if (!ConfigEquals(_config, _lastCommitted)
                || HasNewerSharedChanges(_lastCommittedShared ?? SharedOverlaySettings.Default))
            {
                _commitAgain = true;
            }
        }

        try
        {
            do
            {
                _commitAgain = false;
                var currentScope = _pendingScope;
                _pendingScope = ApplyScope.Light;

                var snapshot = _config.Clone();
                var sharedSnapshot = _sharedSettings.Normalize();
                var configChanged = !ConfigEquals(snapshot, _lastCommitted);
                var sharedChanged = _sharedStore is not null
                    && _sharedAvailable
                    && _sharedDirty
                    && !Equals(sharedSnapshot, _lastCommittedShared);

                if (!configChanged && !sharedChanged)
                {
                    if (_diskMayBeStale)
                    {
                        _persistConfig(snapshot);
                        _diskMayBeStale = false;
                    }

                    if (_sharedDiskMayBeStale)
                    {
                        PersistSharedNow(sharedSnapshot);
                    }

                    break;
                }

                var generation = ++_applyGeneration;
                _diskMayBeStale = true;
                SharedOverlayWriteRequest? sharedWrite = null;
                if (sharedChanged && !string.IsNullOrWhiteSpace(_sharedLibraryFolder))
                {
                    sharedWrite = new SharedOverlayWriteRequest(
                        _sharedLibraryFolder,
                        sharedSnapshot);
                    _sharedDiskMayBeStale = true;
                }

                try
                {
                    _inFlightApplyCts?.Cancel();
                }
                catch
                {
                    // Cancelling a superseded apply is best-effort.
                }

                _inFlightApplyCts?.Dispose();
                _inFlightApplyCts = CancellationTokenSource.CreateLinkedTokenSource(_commitCts.Token);

                ApplyOutcome outcome;
                try
                {
                    outcome = _sharedStore is not null
                        ? await _sharedStore.Apply(
                            snapshot,
                            sharedWrite,
                            currentScope,
                            generation,
                            _inFlightApplyCts.Token)
                        : await _applyConfig(
                            snapshot,
                            currentScope,
                            generation,
                            _inFlightApplyCts.Token);
                }
                catch (OperationCanceledException)
                {
                    if (_commitCts.IsCancellationRequested)
                    {
                        break;
                    }

                    RestorePendingAfterCancel(currentScope);
                    continue;
                }
                catch (Exception exception)
                {
                    LogService.Exception("Apply settings failed", exception);
                    outcome = new ApplyOutcome(false, exception.Message);
                }

                if (outcome.Success)
                {
                    if (generation != _applyGeneration)
                    {
                        // A newer apply superseded this one; leave committed
                        // state and status untouched, but keep the loop alive.
                        if (_commitCts.IsCancellationRequested)
                        {
                            break;
                        }

                        RestorePendingAfterCancel(currentScope);
                        continue;
                    }

                    var effective = _getEffectiveConfig().Clone();
                    var hasNewerChanges = !ConfigEquals(_config, snapshot)
                        || HasNewerSharedChanges(sharedSnapshot);
                    _lastCommitted = effective.Clone();
                    _diskMayBeStale = false;

                    if (sharedWrite is not null)
                    {
                        _lastCommittedShared = sharedSnapshot;
                        _sharedDirty = HasNewerSharedChanges(sharedSnapshot);
                        _sharedDiskMayBeStale = false;
                    }

                    if (hasNewerChanges)
                    {
                        // Keep the user's newer edits staged; the loop will apply them.
                        _commitAgain = true;
                    }
                    else
                    {
                        _config = effective.Clone();
                    }

                    var appliedAt = DateTime.Now;
                    _lastAppliedAt = appliedAt;
                    var appliedStatus = string.IsNullOrWhiteSpace(outcome.Message)
                        ? $"Applied at {appliedAt:HH:mm:ss}."
                        : $"Applied with warnings at {appliedAt:HH:mm:ss}: {outcome.Message}";
                    SetMonitorStatus(appliedStatus);

                    if (currentScope == ApplyScope.Full)
                    {
                        if (_commitAgain)
                        {
                            refreshAfterLoop = true;
                        }
                        else
                        {
                            await RefreshAfterFullCommitAsync();
                            _lastCommitted = _getEffectiveConfig().Clone();
                        }
                    }
                }
                else
                {
                    if (generation != _applyGeneration
                        || string.Equals(
                            outcome.Message,
                            "cancelled",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        if (_commitCts.IsCancellationRequested)
                        {
                            break;
                        }

                        RestorePendingAfterCancel(currentScope);
                        continue;
                    }

                    refreshAfterLoop = false;
                    SetMonitorStatus("Apply failed: " + (outcome.Message ?? "unknown error"));
                }
            }
            while (_commitAgain);

            if (refreshAfterLoop)
            {
                await RefreshAfterFullCommitAsync();
                _lastCommitted = _getEffectiveConfig().Clone();
            }
        }
        finally
        {
            _commitRunning = false;
        }
    }

    internal static bool ConfigEquals(AppConfig left, AppConfig right)
    {
        if (!string.Equals(
                left.LibraryFolder ?? string.Empty,
                right.LibraryFolder ?? string.Empty,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (!left.RadiusUnits.Equals(right.RadiusUnits)
            || !left.EdgeBlurUnits.Equals(right.EdgeBlurUnits)
            || !left.TrailSpeed.Equals(right.TrailSpeed)
            || left.StartWithWindows != right.StartWithWindows
            || left.StartMinimized != right.StartMinimized)
        {
            return false;
        }

        if (!MonitorDiagonalsEqual(
                left.MonitorDiagonalInches,
                right.MonitorDiagonalInches))
        {
            return false;
        }

        if (!MonitorSizeUnitsEqual(
                left.MonitorSizeUnits,
                right.MonitorSizeUnits))
        {
            return false;
        }

        var leftAssignments = CanonicalAssignments(left.Assignments);
        var rightAssignments = CanonicalAssignments(right.Assignments);
        if (leftAssignments.Count != rightAssignments.Count)
        {
            return false;
        }

        foreach (var pair in leftAssignments)
        {
            if (!rightAssignments.TryGetValue(pair.Key, out var value)
                || !string.Equals(pair.Value, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return LayerDictionariesEqual(
                left.FrontLayers,
                right.FrontLayers,
                AppConfig.DefaultFrontLayer)
            && LayerDictionariesEqual(
                left.BackLayers,
                right.BackLayers,
                AppConfig.DefaultBackLayer);
    }

    /// <summary>
    /// Canonical assignment map: null or whitespace values mean "None", so an
    /// absent key and an explicit null compare equal. Keys and values are
    /// trimmed and keys compare case-insensitively.
    /// </summary>
    private static Dictionary<string, string> CanonicalAssignments(
        IReadOnlyDictionary<string, string?>? source)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (source is null)
        {
            return map;
        }

        foreach (var pair in source)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)
                || string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            map[pair.Key.Trim()] = pair.Value.Trim();
        }

        return map;
    }

    /// <summary>
    /// Canonical comparison of a monitor-to-layer map: entries equal to the
    /// layer's default are ignored, so an absent key and an explicit default
    /// are the same state.
    /// </summary>
    internal static bool LayerDictionariesEqual(
        IReadOnlyDictionary<string, LayerVariant>? left,
        IReadOnlyDictionary<string, LayerVariant>? right,
        LayerVariant defaultValue)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return CountNonDefaultLayers(left, defaultValue)
                == CountNonDefaultLayers(right, defaultValue);
        }

        if (CountNonDefaultLayers(left, defaultValue)
            != CountNonDefaultLayers(right, defaultValue))
        {
            return false;
        }

        foreach (var pair in left)
        {
            if (pair.Value == defaultValue)
            {
                continue;
            }

            if (!right.TryGetValue(pair.Key, out var value) || value != pair.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static int CountNonDefaultLayers(
        IReadOnlyDictionary<string, LayerVariant>? layers,
        LayerVariant defaultValue)
    {
        if (layers is null)
        {
            return 0;
        }

        var count = 0;
        foreach (var pair in layers)
        {
            if (pair.Value != defaultValue)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Canonical comparison of a monitor-to-diagonal map: a missing key and the
    /// default diagonal (27in) are the same state. Keys are trimmed and compared
    /// case-insensitively.
    /// </summary>
    internal static bool MonitorDiagonalsEqual(
        IReadOnlyDictionary<string, double>? left,
        IReadOnlyDictionary<string, double>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        var leftMap = CanonicalDiagonals(left);
        var rightMap = CanonicalDiagonals(right);
        if (leftMap.Count != rightMap.Count)
        {
            return false;
        }

        foreach (var pair in leftMap)
        {
            if (!rightMap.TryGetValue(pair.Key, out var value)
                || Math.Abs(value - pair.Value) > 1e-9)
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, double> CanonicalDiagonals(
        IReadOnlyDictionary<string, double>? source)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (source is null)
        {
            return map;
        }

        foreach (var pair in source)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)
                || !double.IsFinite(pair.Value)
                || pair.Value <= 0)
            {
                continue;
            }

            var canonical = Math.Clamp(
                Math.Round(pair.Value, 2),
                AppConfig.MinMonitorDiagonalInches,
                AppConfig.MaxMonitorDiagonalInches);
            if (AppConfig.IsDefaultDiagonal(canonical))
            {
                continue;
            }

            map[pair.Key.Trim()] = canonical;
        }

        return map;
    }

    /// <summary>
    /// Canonical comparison of a monitor-to-unit map: a missing key and the
    /// default unit (inches) are the same state. Keys are trimmed and compared
    /// case-insensitively.
    /// </summary>
    internal static bool MonitorSizeUnitsEqual(
        IReadOnlyDictionary<string, SizeUnit>? left,
        IReadOnlyDictionary<string, SizeUnit>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        var leftMap = CanonicalSizeUnits(left);
        var rightMap = CanonicalSizeUnits(right);
        if (leftMap.Count != rightMap.Count)
        {
            return false;
        }

        foreach (var pair in leftMap)
        {
            if (!rightMap.TryGetValue(pair.Key, out var value) || value != pair.Value)
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, SizeUnit> CanonicalSizeUnits(
        IReadOnlyDictionary<string, SizeUnit>? source)
    {
        var map = new Dictionary<string, SizeUnit>(StringComparer.OrdinalIgnoreCase);
        if (source is null)
        {
            return map;
        }

        foreach (var pair in source)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)
                || !Enum.IsDefined(pair.Value)
                || pair.Value == AppConfig.DefaultMonitorSizeUnit)
            {
                continue;
            }

            map[pair.Key.Trim()] = pair.Value;
        }

        return map;
    }

    private async Task CommitPathAsync()
    {
        string? libraryPath = null;
        var rawPath = LibraryPathBox.Text.Trim();
        if (rawPath.Length > 0)
        {
            try
            {
                libraryPath = Path.GetFullPath(rawPath.Trim('"'));
            }
            catch (Exception exception) when (
                exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                SetLibraryStatus("The library path is not valid.");
                RevertLibraryPath();
                return;
            }

            if (!Directory.Exists(libraryPath))
            {
                System.Windows.MessageBox.Show(
                    this,
                    "The selected library folder does not exist.",
                    "Zenless Wallpaper",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                SetLibraryStatus("The selected library folder does not exist.");
                RevertLibraryPath();
                return;
            }
        }

        var effective = _getEffectiveConfig();
        if (string.Equals(
                effective.LibraryFolder ?? string.Empty,
                libraryPath ?? string.Empty,
                StringComparison.OrdinalIgnoreCase))
        {
            LibraryPathBox.Text = effective.LibraryFolder ?? string.Empty;
            return;
        }

        if (_sharedStore is not null
            && _sharedAvailable
            && _sharedDirty
            && !string.IsNullOrWhiteSpace(_sharedLibraryFolder))
        {
            // The sidecar belongs to the old library: write pending edits there
            // before the library switch makes that folder unreachable.
            PersistSharedNow(_sharedSettings);
        }

        _config.LibraryFolder = libraryPath;
        await CommitNowAsync(ApplyScope.Full);
    }

    private void RevertLibraryPath()
    {
        var effective = _getEffectiveConfig();
        _config.LibraryFolder = effective.LibraryFolder;
        LibraryPathBox.Text = effective.LibraryFolder ?? string.Empty;
    }

    private async Task RefreshAfterFullCommitAsync()
    {
        var effective = _getEffectiveConfig().Clone();
        var characters = _characters;
        var library = effective.LibraryFolder;

        if (!string.IsNullOrWhiteSpace(library) && Directory.Exists(library))
        {
            try
            {
                characters = await Task.Run(
                    () => _rescanLibrary(library, CancellationToken.None));
            }
            catch (Exception exception)
            {
                LogService.Exception("Library rescan after apply failed", exception);
            }
        }
        else if (string.IsNullOrWhiteSpace(library))
        {
            characters = Array.Empty<CharacterEntry>();
        }

        SharedOverlayLoadResult? sharedResult = null;
        if (_sharedStore is not null)
        {
            var sharedLibrary = library;
            try
            {
                sharedResult = await Task.Run(
                    () => _sharedStore.Load(sharedLibrary));
            }
            catch (Exception exception)
            {
                LogService.Exception(
                    "Reloading the shared overlay settings after apply failed",
                    exception);
            }
        }

        // A change made while the rescan was running must not be discarded by
        // the refresh. Defer it to another commit, which will refresh again.
        if (!ConfigEquals(_config, effective)
            || (_sharedStore is not null
                && (_sharedDirty
                    || HasNewerSharedChanges(
                        _lastCommittedShared ?? SharedOverlaySettings.Default))))
        {
            _pendingScope = ApplyScope.Full;
            _commitTimer.Stop();
            _commitTimer.Start();
            return;
        }

        var monitors = _getMonitors();
        if (monitors.Count == 0)
        {
            monitors = _monitors;
        }

        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            UpdateData(effective, characters, monitors, sharedResult);
        }
        finally
        {
            _refreshing = wasRefreshing;
        }
    }

    private async void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var dialog = new WinForms.FolderBrowserDialog
            {
                Description = "Select the folder that contains the character folders",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false,
            };

            var current = LibraryPathBox.Text.Trim();
            if (Directory.Exists(current))
            {
                dialog.SelectedPath = current;
            }

            if (dialog.ShowDialog() == WinForms.DialogResult.OK)
            {
                LibraryPathBox.Text = dialog.SelectedPath;
                await CommitPathAsync();
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Folder browser failed", exception);
            SetLibraryStatus("Could not open the folder browser. See the log for details.");
        }
    }

    private async void RescanButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await RunRescanAsync();
        }
        catch (Exception exception)
        {
            LogService.Exception("Library rescan failed", exception);
            SetLibraryStatus("Could not rescan the library. See the log for details.");
        }
        finally
        {
            if (!_scanRunning)
            {
                RescanButton.IsEnabled = true;
            }
        }
    }

    private async void LibraryPathBox_LostFocus(object sender, RoutedEventArgs e)
    {
        await CommitPathSafelyAsync();
    }

    private async void LibraryPathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await CommitPathSafelyAsync();
    }

    private void UpdateLibraryPathForeground()
    {
        var isActive = LibraryPathBox.IsMouseOver || LibraryPathBox.IsKeyboardFocusWithin;
        var target = ((SolidColorBrush)FindResource(
            isActive ? "Brush.Text.Active" : "Brush.Text.AltActive")).Color;

        var from = _libraryPathForeground.Color;
        if (from == target)
        {
            return;
        }

        // Set the base value first so the animation ends exactly on `target`.
        _libraryPathForeground.Color = target;
        _libraryPathForeground.BeginAnimation(
            SolidColorBrush.ColorProperty,
            new ColorAnimation(from, target, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
    }

    private async Task CommitPathSafelyAsync()
    {
        try
        {
            await CommitPathAsync();
        }
        catch (Exception exception)
        {
            LogService.Exception("Library path apply failed", exception);
            SetLibraryStatus("Could not apply the library path. See the log for details.");
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        FontDropDownOpenDescriptor.RemoveValueChanged(FontFamilyPopup, OnFontDropDownOpenChanged);

        try
        {
            _scanCts?.Cancel();
        }
        catch
        {
            // Cancellation is best-effort.
        }
    }

    private async Task RunRescanAsync()
    {
        // Ignore overlapping invokes while a scan is in flight.
        if (_scanRunning)
        {
            return;
        }

        try
        {
            _scanCts?.Cancel();
        }
        catch
        {
            // Cancellation is best-effort.
        }

        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        _scanRunning = true;
        RescanButton.IsEnabled = false;

        try
        {
            await RescanLibraryAsync(LibraryPathBox.Text.Trim(), cts.Token);
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                _scanRunning = false;
                _scanCts = null;
            }

            cts.Dispose();
            RescanButton.IsEnabled = true;
        }
    }

    private async Task RescanLibraryAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            _characters = Array.Empty<CharacterEntry>();
            UpdateLibraryCount();
            SetLibraryStatus("Choose a library folder first.");
            return;
        }

        if (!Directory.Exists(path))
        {
            _characters = Array.Empty<CharacterEntry>();
            UpdateLibraryCount();
            SetLibraryStatus("That library folder does not exist.");
            return;
        }

        var selections = CaptureSelections();
        SetLibraryStatus("Scanning library...");

        IReadOnlyList<CharacterEntry> scanned;
        try
        {
            scanned = await Task.Run(() => _rescanLibrary(path, ct), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        SharedOverlayLoadResult? sharedResult = null;
        if (_sharedStore is not null && !_sharedDirty)
        {
            try
            {
                sharedResult = await Task.Run(
                    () => _sharedStore.Load(path),
                    ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                LogService.Exception(
                    "Reloading the shared overlay settings after rescan failed",
                    exception);
            }
        }

        await Dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || !IsLoaded)
            {
                return;
            }

            _characters = scanned;
            UpdateLibraryCount();
            RebuildMonitorRows(selections);
            if (sharedResult is not null && !_sharedDirty)
            {
                var wasRefreshing = _refreshing;
                _refreshing = true;
                try
                {
                    ApplySharedLoadResult(sharedResult);
                }
                finally
                {
                    _refreshing = wasRefreshing;
                }
            }

            SetLibraryStatus(
                _characters.Count > 0
                    ? "Rescan completed"
                    : "No folder containing image-c0.png and image-c3.png was found.");
        });
    }

    private Dictionary<string, string?> CaptureSelections()
    {
        var selections = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _rows)
        {
            selections[row.Monitor.DeviceName] = row.Picker.SelectedName;
        }

        return selections;
    }

    private void RebuildMonitorRows(IReadOnlyDictionary<string, string?>? selectionOverrides = null)
    {
        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            MonitorPanel.Children.Clear();
            _rows.Clear();

            if (_monitors.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = "No monitors were detected.",
                    Foreground = Solid("#808080"),
                    Margin = new Thickness(2, 6, 2, 6),
                };
                MonitorPanel.Children.Add(empty);
                return;
            }

            foreach (var monitor in _monitors)
            {
                string? selected;
                if (selectionOverrides is not null
                    && selectionOverrides.TryGetValue(monitor.DeviceName, out var overrideValue))
                {
                    selected = overrideValue;
                }
                else if (_config.Assignments.TryGetValue(monitor.DeviceName, out var configured))
                {
                    selected = configured;
                }
                else
                {
                    selected = null;
                }

                var frontLayer = _config.GetFrontLayer(monitor.DeviceName);
                var backLayer = _config.GetBackLayer(monitor.DeviceName);

                if (MonitorPanel.Children.Count > 0)
                {
                    MonitorPanel.Children.Add(new Border
                    {
                        Width = 6,
                        CornerRadius = new CornerRadius(3),
                        Background = (Brush)FindResource("Brush.SeparationBar"),
                        VerticalAlignment = VerticalAlignment.Stretch,
                        Margin = new Thickness(0, 8, 8, 8),
                        IsHitTestVisible = false,
                    });
                }

                MonitorPanel.Children.Add(BuildMonitorRow(monitor, selected, frontLayer, backLayer));
            }
        }
        finally
        {
            _refreshing = wasRefreshing;
        }
    }

    private Border BuildMonitorRow(
        MonitorInfo monitor,
        string? selectedCharacter,
        LayerVariant frontLayer,
        LayerVariant backLayer)
    {
        var rowBorder = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = null,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(0),
            Margin = new Thickness(0, 0, 8, 0),
            Width = 340,
        };

        var rowIndex = _rows.Count;

        var stack = new StackPanel();
        var tileContent = new Grid();
        tileContent.Children.Add(stack);

        var devicePanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
        };
        var nameText = new TextBlock
        {
            Text = monitor.DisplayName,
            ToolTip = monitor.DisplayName,
            Foreground = Solid("#FFFFFF"),
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (monitor.IsPrimary)
        {
            var headerGrid = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            headerGrid.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(
                new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(nameText, 0);
            headerGrid.Children.Add(nameText);

            var primaryText = new TextBlock
            {
                Text = "PRIMARY",
                Foreground = (Brush)FindResource("Brush.Text.AltPassive"),
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 1, 0, 0),
                IsHitTestVisible = false,
            };
            Grid.SetColumn(primaryText, 1);
            headerGrid.Children.Add(primaryText);

            devicePanel.Children.Add(headerGrid);
        }
        else
        {
            devicePanel.Children.Add(nameText);
        }

        devicePanel.Children.Add(new TextBlock
        {
            Text = monitor.ResolutionLabel,
            Foreground = (Brush)FindResource("Brush.Text.Passive2"),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
        });

        var sizeUnit = _config.GetMonitorSizeUnit(monitor.DeviceName);
        var sizeBox = new TextBox
        {
            Style = (Style)FindResource("SlantedSegmentTextBoxStyle"),
            Height = 34,
            Padding = new Thickness(14, 0, 22, 0),
            FontSize = 12,
            MaxLength = 10,
            VerticalContentAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Left,
            ToolTip = "Monitor diagonal size (5\u2013120 in / 12.7\u2013304.8 cm). "
                + "Used to match reveal circle physical size across monitors.",
        };
        ThickCaret.SetWidth(sizeBox, 2);

        var initialInches = _config.GetMonitorDiagonalInches(monitor.DeviceName);
        var sizeState = new SizeBoxState(monitor.DeviceName, sizeUnit, sizeBox, initialInches);
        sizeBox.Text = FormatDiagonal(initialInches, sizeUnit);
        sizeState.LastFormattedText = sizeBox.Text;

        sizeBox.GotFocus += (_, _) =>
            sizeState.PreEditInches = _config.GetMonitorDiagonalInches(sizeState.DeviceName);
        sizeBox.TextChanged += (_, _) => ApplySizeBoxText(sizeState);
        sizeBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitSizeBox(sizeState, commitImmediately: true);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelSizeBoxEdit(sizeState);
            }
        };
        sizeBox.LostFocus += (_, _) =>
            CommitSizeBox(sizeState, commitImmediately: false);

        var sizeGroupName = $"SizeUnit_{rowIndex}_{monitor.DeviceName}";
        var inchesRadio = new RadioButton
        {
            Content = "in",
            ToolTip = "Enter monitor diagonal in inches",
            Style = (Style)FindResource("LayerSegmentRadioStyle"),
            GroupName = sizeGroupName,
            IsChecked = sizeUnit == SizeUnit.Inches,
            Tag = new SizeUnitRadioTag(sizeState, SizeUnit.Inches),
        };
        inchesRadio.Checked += SizeUnit_Checked;

        var centimetersRadio = new RadioButton
        {
            Content = "cm",
            ToolTip = "Enter monitor diagonal in centimetres",
            Style = (Style)FindResource("LayerSegmentRadioStyle"),
            GroupName = sizeGroupName,
            IsChecked = sizeUnit == SizeUnit.Centimeters,
            Tag = new SizeUnitRadioTag(sizeState, SizeUnit.Centimeters),
        };
        centimetersRadio.Checked += SizeUnit_Checked;

        inchesRadio.Padding = new Thickness(2, 0, 0, 0);

        var sizePill = BuildSlantedPillShell(
            new[]
            {
                new PillSlot(
                    sizeBox,
                    new GridLength(72),
                    ApplySegmentPadding: false,
                    ExtraGapAfter: 4.0),
                new PillSlot(
                    inchesRadio,
                    new GridLength(60),
                    ApplySegmentPadding: false),
                new PillSlot(centimetersRadio, new GridLength(56)),
            },
            new Thickness(0));

        devicePanel.Children.Add(
            BuildLabeledPillRow("Size", null, sizePill, new Thickness(0, 6, 0, 0)));
        devicePanel.Children.Add(new TextBlock
        {
            Text = "Used later for reveal settings",
            Foreground = (Brush)FindResource("Brush.Text.AltPassive2"),
            FontSize = 11,
            Margin = new Thickness(16, 4, 4, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        var deviceZone = new Border
        {
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = devicePanel,
        };
        stack.Children.Add(deviceZone);

        var picker = new CharacterPicker
        {
            MonitorTag = monitor.DeviceName,
            MonitorDisplayName = monitor.DisplayName,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        picker.SelectionChanged += Picker_SelectionChanged;
        picker.ModalHost = ShowOwnedModal;

        var pickerContent = new StackPanel();
        pickerContent.Children.Add(new TextBlock
        {
            Text = "Character",
            Foreground = (Brush)FindResource("Brush.Text.Passive2"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, 0, 0, 6),
        });
        pickerContent.Children.Add(picker);

        var pickerZone = new Border
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = pickerContent,
        };
        stack.Children.Add(pickerZone);

        var layerSegments = new[]
        {
            new PillSegment<LayerVariant>("C0", LayerVariant.C0, null),
            new PillSegment<LayerVariant>("C3", LayerVariant.C3, null),
            new PillSegment<LayerVariant>("C6", LayerVariant.C6, null),
        };

        // One unified pill shell per row, shared with the size box + unit toggle.
        // The slanted seam math lives in BuildSlantedPillShell so both stay
        // pixel-identical.
        var frontPill = BuildSegmentedPill(
            layerSegments,
            frontLayer,
            $"Front_{rowIndex}_{monitor.DeviceName}",
            new Thickness(0),
            layer => new LayerRadioTag(monitor.DeviceName, layer),
            FrontLayer_Checked);

        var backPill = BuildSegmentedPill(
            layerSegments,
            backLayer,
            $"Back_{rowIndex}_{monitor.DeviceName}",
            new Thickness(0),
            layer => new LayerRadioTag(monitor.DeviceName, layer),
            BackLayer_Checked);

        var layerTitle = new TextBlock
        {
            Text = "Layer selection",
            Foreground = (Brush)FindResource("Brush.Text.Passive2"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(2, 0, 0, 8),
        };
        var layerContent = new StackPanel();
        layerContent.Children.Add(layerTitle);
        layerContent.Children.Add(BuildLabeledPillRow(
            "Front",
            "Base layer shown outside the cursor circle",
            frontPill,
            new Thickness(0),
            new GridLength(192)));
        layerContent.Children.Add(BuildLabeledPillRow(
            "Back",
            "Reveal layer shown inside the cursor circle",
            backPill,
            new Thickness(0, 6, 0, 0),
            new GridLength(192)));

        var layerZone = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = null,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = layerContent,
        };
        stack.Children.Add(layerZone);

        rowBorder.Child = tileContent;
        _rows.Add(new MonitorRow(monitor, picker, sizeBox, sizeState));

        picker.SetChoices(_characters, selectedCharacter);
        return rowBorder;
    }

    /// <summary>
    /// Builds a label + pill row on a shared extended Fill1 backdrop: the backdrop
    /// spans both columns at 34px so the label sits on the same bar the pill caps
    /// off on the right. Optionally carries a tooltip (and a transparent background
    /// so the exposed bar is hoverable) and a fixed absolute pill width.
    /// </summary>
    private Grid BuildLabeledPillRow(
        string labelText,
        string? toolTip,
        FrameworkElement foregroundPill,
        Thickness rowMargin,
        GridLength? pillWidth = null)
    {
        var row = new Grid
        {
            Margin = rowMargin,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
        };
        row.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (toolTip is not null)
        {
            row.ToolTip = toolTip;
            row.Background = Brushes.Transparent;
        }

        var backdrop = new Grid
        {
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
        };
        backdrop.Children.Add(BuildShellLayer("Brush.Black", 0));
        backdrop.Children.Add(BuildShellLayer("Brush.Fill1.Gradient", 2));
        backdrop.Children.Add(BuildShellLayer("Brush.Fill1", 3));
        Grid.SetColumn(backdrop, 0);
        Grid.SetColumnSpan(backdrop, 2);
        row.Children.Add(backdrop);

        var label = new TextBlock
        {
            Text = labelText,
            Foreground = (Brush)FindResource("Brush.Text.Active"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 14, 0),
            IsHitTestVisible = false,
        };
        Grid.SetColumn(label, 0);
        row.Children.Add(label);

        if (pillWidth is { IsAbsolute: true } pw)
        {
            foregroundPill.Width = pw.Value;
        }

        foregroundPill.HorizontalAlignment = HorizontalAlignment.Right;
        foregroundPill.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(foregroundPill, 1);
        row.Children.Add(foregroundPill);

        return row;
    }

    /// <summary>
    /// Builds the concentric slanted pill shell shared by the C0|C3|C6 layer
    /// rows and the unified size box + in|cm toggle: 2px black -> 1px highlight
    /// gradient -> 2px border -> 1px black inner groove, with full-height slots
    /// whose PressEffectLayer (Inset=2) paints over the grey border while
    /// SegmentShape.InnerMargin pulls the visible 22px track back inside the
    /// border rings. Layout rounding and pixel snapping stay off, matching
    /// LibraryFixButtonStyle, so the concentric 1px/2px rings stay even at
    /// 125%/150% DPI.
    /// </summary>
    private Grid BuildSlantedPillShell(IReadOnlyList<PillSlot> slots, Thickness margin)
    {
        var shell = new Grid
        {
            Height = 34,
            Margin = margin,
            ClipToBounds = false,
            UseLayoutRounding = false,
            SnapsToDevicePixels = false,
        };
        shell.Children.Add(BuildShellLayer("Brush.Black", 0));
        shell.Children.Add(BuildShellLayer("Brush.Border1.Gradient", 2));
        shell.Children.Add(BuildShellLayer("Brush.Border1", 3));
        shell.Children.Add(BuildShellLayer("Brush.Black", 5));

        var track = new Grid
        {
            Height = 34,
            Margin = new Thickness(0),
        };

        // Shell-height seam math. A segment cell must reach seamOverlap past its
        // column so the inset-2 slanted edges (shifted insetShift horizontally by
        // the 2px inset) still leave the same collinear 2px diagonal seam the flat
        // 22px track had. The inner 22px box pulls back by the difference so its
        // SegmentEdge0 geometry stays flush with the shell rings.
        var slant34 = 34.0 * SlantedEdgeGeometry.SlantSlope;
        var insetShift = 2.0 / Math.Cos(
            SlantedEdgeGeometry.SlantAngleDegrees * Math.PI / 180.0);
        const double halfGap = 1.0;
        var seamOverlap = (slant34 / 2.0) + insetShift - halfGap;
        const double trackInset = 6.0;
        var trackOverlap = ((34.0 - (2.0 * trackInset)) * SlantedEdgeGeometry.SlantSlope / 2.0)
            - halfGap;
        var innerPullback = seamOverlap - trackOverlap;

        for (var column = 0; column < slots.Count; column++)
        {
            var slot = slots[column];
            var slotColumn = track.ColumnDefinitions.Count;
            track.ColumnDefinitions.Add(
                new ColumnDefinition { Width = slot.Width });
            if (slot.ExtraGapAfter > 0 && column < slots.Count - 1)
            {
                track.ColumnDefinitions.Add(
                    new ColumnDefinition { Width = new GridLength(slot.ExtraGapAfter) });
            }

            var spec = PillSegmentSpecAt(
                column,
                slots.Count,
                seamOverlap,
                trackInset,
                innerPullback);
            slot.Control.Margin = spec.Margin;
            SegmentShape.SetSide(slot.Control, spec.Side);
            SegmentShape.SetInnerMargin(slot.Control, spec.InnerMargin);
            if (slot.ApplySegmentPadding)
            {
                slot.Control.Padding = spec.Padding;
            }

            slot.Control.HorizontalAlignment = HorizontalAlignment.Stretch;
            slot.Control.VerticalAlignment = VerticalAlignment.Stretch;

            Grid.SetColumn(slot.Control, slotColumn);
            track.Children.Add(slot.Control);
        }

        shell.Children.Add(track);
        return shell;
    }

    /// <summary>
    /// Builds an equal-width segmented pill out of <see cref="RadioButton"/>s,
    /// reusing the shared slanted shell so both the layer rows and the size-unit
    /// toggle stay pixel-identical.
    /// </summary>
    private Grid BuildSegmentedPill<T>(
        IReadOnlyList<PillSegment<T>> segments,
        T current,
        string groupName,
        Thickness margin,
        Func<T, object> tagFactory,
        RoutedEventHandler checkedHandler)
    {
        var slots = new List<PillSlot>(segments.Count);
        for (var column = 0; column < segments.Count; column++)
        {
            var segment = segments[column];
            var radio = new RadioButton
            {
                Content = segment.Label,
                ToolTip = segment.ToolTip,
                Style = (Style)FindResource("LayerSegmentRadioStyle"),
                GroupName = groupName,
                IsChecked = EqualityComparer<T>.Default.Equals(segment.Value, current),
                Tag = tagFactory(segment.Value),
            };
            radio.Checked += checkedHandler;

            slots.Add(new PillSlot(
                radio,
                new GridLength(1, GridUnitType.Star)));
        }

        return BuildSlantedPillShell(slots, margin);
    }

    private static PillSegmentSpec PillSegmentSpecAt(
        int column,
        int count,
        double seamOverlap,
        double trackInset,
        double innerPullback)
    {
        if (column == 0)
        {
            return new PillSegmentSpec(
                "Right",
                new Thickness(0, 0, -seamOverlap, 0),
                new Thickness(trackInset, trackInset, innerPullback, trackInset),
                new Thickness(2, 0, 8, 0));
        }

        if (column == count - 1)
        {
            return new PillSegmentSpec(
                "Left",
                new Thickness(-seamOverlap, 0, 0, 0),
                new Thickness(innerPullback, trackInset, trackInset, trackInset),
                new Thickness(8, 0, 2, 0));
        }

        return new PillSegmentSpec(
            "Both",
            new Thickness(-seamOverlap, 0, -seamOverlap, 0),
            new Thickness(innerPullback, trackInset, innerPullback, trackInset),
            new Thickness(0));
    }

    private Border BuildShellLayer(string brushKey, double inset)
    {
        var layer = new Border
        {
            Background = (Brush)FindResource(brushKey),
            Margin = new Thickness(inset),
            IsHitTestVisible = false,
        };
        layer.SetBinding(Border.CornerRadiusProperty, new Binding(nameof(Border.ActualHeight))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.Self),
            Converter = (IValueConverter)FindResource("PillRadiusConverter"),
        });
        return layer;
    }

    /// <summary>
    /// Applies a live edit of a monitor size box. Never rewrites the box text
    /// (that would fight the caret) and only commits a parseable, in-range value.
    /// </summary>
    private void ApplySizeBoxText(SizeBoxState state)
    {
        if (_refreshing || string.IsNullOrWhiteSpace(state.DeviceName))
        {
            return;
        }

        if (!TryParseDiagonal(
                state.Box.Text,
                state.Unit,
                allowTrailingDecimal: false,
                out var inches)
            || inches < AppConfig.MinMonitorDiagonalInches
            || inches > AppConfig.MaxMonitorDiagonalInches)
        {
            return;
        }

        var previousInches = _config.GetMonitorDiagonalInches(state.DeviceName);
        _config.SetMonitorDiagonalInches(state.DeviceName, inches);
        if (_config.GetMonitorDiagonalInches(state.DeviceName).Equals(previousInches))
        {
            return;
        }

        QueueCommit(ApplyScope.Light);
    }

    /// <summary>
    /// Finalizes a monitor size box: formats the stored value in the active unit
    /// (reverting an invalid edit to the pre-edit diagonal) and commits it
    /// immediately or on the normal debounce. Text that already equals the last
    /// formatted value and matches the pre-edit diagonal is a no-op so rounding
    /// (for example 68.58 cm / 80 cm) cannot drift the stored inches or cancel an
    /// in-flight apply.
    /// </summary>
    private void CommitSizeBox(SizeBoxState state, bool commitImmediately)
    {
        if (_refreshing || string.IsNullOrWhiteSpace(state.DeviceName))
        {
            return;
        }

        var currentStored = _config.GetMonitorDiagonalInches(state.DeviceName);
        if (string.Equals(state.Box.Text, state.LastFormattedText, StringComparison.Ordinal)
            && currentStored.Equals(state.PreEditInches))
        {
            return;
        }

        if (TryParseDiagonal(
                state.Box.Text,
                state.Unit,
                allowTrailingDecimal: true,
                out var inches)
            && inches >= AppConfig.MinMonitorDiagonalInches
            && inches <= AppConfig.MaxMonitorDiagonalInches)
        {
            _config.SetMonitorDiagonalInches(state.DeviceName, inches);
            state.PreEditInches = _config.GetMonitorDiagonalInches(state.DeviceName);
        }
        else
        {
            _config.SetMonitorDiagonalInches(state.DeviceName, state.PreEditInches);
        }

        var storedInches = _config.GetMonitorDiagonalInches(state.DeviceName);
        var changed = !storedInches.Equals(currentStored);
        var formatted = FormatDiagonal(storedInches, state.Unit);

        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            if (!string.Equals(state.Box.Text, formatted, StringComparison.Ordinal))
            {
                state.Box.Text = formatted;
            }

            state.LastFormattedText = formatted;
        }
        finally
        {
            _refreshing = wasRefreshing;
        }

        if (!changed
            && (!commitImmediately || ConfigEquals(_config, _lastCommitted)))
        {
            // The text resolved to the value already stored: committing would
            // cancel an in-flight apply for a no-op.
            return;
        }

        if (commitImmediately)
        {
            _ = CommitNowAsync(ApplyScope.Light);
        }
        else
        {
            QueueCommit(ApplyScope.Light);
        }
    }

    private void CancelSizeBoxEdit(SizeBoxState state)
    {
        if (_refreshing || string.IsNullOrWhiteSpace(state.DeviceName))
        {
            return;
        }

        var currentStored = _config.GetMonitorDiagonalInches(state.DeviceName);
        _config.SetMonitorDiagonalInches(state.DeviceName, state.PreEditInches);
        var restoredInches = _config.GetMonitorDiagonalInches(state.DeviceName);
        var formatted = FormatDiagonal(restoredInches, state.Unit);

        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            if (!string.Equals(state.Box.Text, formatted, StringComparison.Ordinal))
            {
                state.Box.Text = formatted;
            }

            state.LastFormattedText = formatted;
        }
        finally
        {
            _refreshing = wasRefreshing;
        }

        if (!restoredInches.Equals(currentStored))
        {
            QueueCommit(ApplyScope.Light);
        }
    }

    /// <summary>
    /// Switches a monitor's size unit without losing an in-progress edit: the
    /// typed value is parsed under the old unit first, then the stored diagonal
    /// is reformatted in the new unit.
    /// </summary>
    private void SizeUnit_Checked(object sender, RoutedEventArgs e)
    {
        if (_refreshing || sender is not RadioButton { Tag: SizeUnitRadioTag tag })
        {
            return;
        }

        var state = tag.State;
        var newUnit = tag.Unit;
        var oldUnit = state.Unit;
        if (newUnit == oldUnit
            || string.IsNullOrWhiteSpace(state.DeviceName))
        {
            return;
        }

        if (!string.Equals(state.Box.Text, state.LastFormattedText, StringComparison.Ordinal))
        {
            if (TryParseDiagonal(
                    state.Box.Text,
                    oldUnit,
                    allowTrailingDecimal: true,
                    out var typedInches)
                && typedInches >= AppConfig.MinMonitorDiagonalInches
                && typedInches <= AppConfig.MaxMonitorDiagonalInches)
            {
                _config.SetMonitorDiagonalInches(state.DeviceName, typedInches);
            }
            else
            {
                _config.SetMonitorDiagonalInches(state.DeviceName, state.PreEditInches);
            }
        }

        state.Unit = newUnit;
        _config.SetMonitorSizeUnit(state.DeviceName, newUnit);

        var storedInches = _config.GetMonitorDiagonalInches(state.DeviceName);
        state.PreEditInches = storedInches;
        var formatted = FormatDiagonal(storedInches, newUnit);

        var wasRefreshing = _refreshing;
        _refreshing = true;
        try
        {
            state.Box.Text = formatted;
        }
        finally
        {
            _refreshing = wasRefreshing;
        }

        state.LastFormattedText = formatted;
        QueueCommit(ApplyScope.Light);
    }

    internal static bool TryParseDiagonal(
        string? rawText,
        SizeUnit defaultUnit,
        bool allowTrailingDecimal,
        out double inches)
    {
        inches = 0;
        var text = rawText?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // An explicit suffix always wins over the active display unit. Inch
        // suffixes are 27", 27”, 27″, or 27 in; centimetres are 27 cm.
        var unit = defaultUnit;
        if (text.EndsWith("\"", StringComparison.Ordinal)
            || text.EndsWith("\u201D", StringComparison.Ordinal)
            || text.EndsWith("\u2033", StringComparison.Ordinal))
        {
            text = text[..^1].Trim();
            unit = SizeUnit.Inches;
        }
        else if (text.EndsWith("cm", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^2].Trim();
            unit = SizeUnit.Centimeters;
        }
        else if (text.EndsWith("in", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^2].Trim();
            unit = SizeUnit.Inches;
        }

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.EndsWith(".", StringComparison.Ordinal)
            || text.EndsWith(",", StringComparison.Ordinal))
        {
            if (!allowTrailingDecimal)
            {
                return false;
            }

            text = text[..^1];
        }

        var hasComma = text.Contains(',');
        var hasDot = text.Contains('.');
        if (hasComma && hasDot)
        {
            return false;
        }

        if (hasComma)
        {
            text = text.Replace(',', '.');
        }

        if (string.IsNullOrEmpty(text)
            || !double.TryParse(
                text,
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var parsed))
        {
            return false;
        }

        if (unit == SizeUnit.Centimeters)
        {
            parsed /= AppConfig.CmPerInch;
        }

        if (!double.IsFinite(parsed) || parsed <= 0.0)
        {
            return false;
        }

        inches = parsed;
        return true;
    }

    internal static bool TryParseDiagonalInches(
        string? rawText,
        bool allowTrailingDecimal,
        out double inches) =>
        TryParseDiagonal(rawText, SizeUnit.Inches, allowTrailingDecimal, out inches);

    internal static string FormatDiagonal(double inches, SizeUnit unit)
    {
        if (unit == SizeUnit.Centimeters)
        {
            var centimetres = Math.Round(inches * AppConfig.CmPerInch, 2);
            return centimetres.ToString("0.##", CultureInfo.InvariantCulture);
        }

        return FormatDiagonalInches(inches);
    }

    internal static string FormatDiagonalInches(double inches) =>
        inches.ToString("0.##", CultureInfo.InvariantCulture);

    private void Picker_SelectionChanged(object? sender, CharacterSelectionChangedEventArgs e)
    {
        if (_refreshing || sender is not CharacterPicker picker)
        {
            return;
        }

        if (picker.MonitorTag is not string monitor || string.IsNullOrWhiteSpace(monitor))
        {
            return;
        }

        _config.Assignments[monitor] = string.IsNullOrWhiteSpace(e.Name) ? null : e.Name;
        QueueCommit(ApplyScope.Light);
    }

    /// <summary>
    /// Shows a window as an owned modal: the font list is dismissed first, then
    /// MainSurface is blurred behind a dimming scrim while the dialog runs. The
    /// effect and scrim are torn down on the fade-out's Completed callback.
    /// </summary>
    internal bool? ShowOwnedModal(Window dialog)
    {
        CloseFontFamilyPopup();
        dialog.Owner = this;

        var generation = ++_modalGeneration;

        var blur = new BlurEffect { Radius = 0, KernelType = KernelType.Gaussian };
        MainSurface.Effect = blur;

        ModalScrim.Opacity = 0;
        ModalScrim.Visibility = Visibility.Visible;
        ModalScrim.IsHitTestVisible = true;
        ModalScrim.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });

        blur.BeginAnimation(
            BlurEffect.RadiusProperty,
            new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });

        try
        {
            return dialog.ShowDialog();
        }
        finally
        {
            // Stop swallowing input immediately: the scrim stays visible for the
            // fade-out but must not eat the first click after the dialog closes.
            ModalScrim.IsHitTestVisible = false;

            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            };
            fadeOut.Completed += (_, _) =>
            {
                // A newer modal owns the scrim now; leave its animation alone.
                if (generation != _modalGeneration)
                {
                    return;
                }

                ModalScrim.BeginAnimation(UIElement.OpacityProperty, null);
                ModalScrim.Opacity = 1;
                ModalScrim.Visibility = Visibility.Collapsed;
                MainSurface.Effect = null;
            };

            ModalScrim.BeginAnimation(UIElement.OpacityProperty, fadeOut);
            blur.BeginAnimation(
                BlurEffect.RadiusProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
                });
        }
    }

    private void FrontLayer_Checked(object sender, RoutedEventArgs e)
    {
        if (_refreshing || sender is not RadioButton { Tag: LayerRadioTag tag })
        {
            return;
        }

        _config.SetFrontLayer(tag.Monitor, tag.Layer);
        QueueCommit(ApplyScope.Light);
    }

    private void BackLayer_Checked(object sender, RoutedEventArgs e)
    {
        if (_refreshing || sender is not RadioButton { Tag: LayerRadioTag tag })
        {
            return;
        }

        _config.SetBackLayer(tag.Monitor, tag.Layer);
        QueueCommit(ApplyScope.Light);
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (FontFamilyPopup.IsOpen)
        {
            if (FontFamilyList.Template?.FindName("DropDownScroll", FontFamilyList) is ScrollViewer dropDownScroll
                && dropDownScroll.ScrollableHeight > 0)
            {
                // The font list is a sibling Popup (its own HWND), so wheel events
                // raised while it is open still cross into this window; hit-test in
                // viewer coordinates.
                var pos = e.GetPosition(dropDownScroll);
                var overDropDown = pos.X >= 0
                    && pos.Y >= 0
                    && pos.X <= dropDownScroll.ActualWidth
                    && pos.Y <= dropDownScroll.ActualHeight;

                if (overDropDown)
                {
                    // Pixel scrolling keeps the dropdown's wheel glide identical
                    // to PageScroll/MonitorScroll instead of stepping item-by-item.
                    SmoothScroll.ScrollBy(dropDownScroll, -e.Delta);
                }
            }

            // The open dropdown owns the wheel: never let it leak to PageScroll/MonitorScroll.
            e.Handled = true;
            return;
        }

        var now = DateTime.UtcNow;

        if ((now - _lastWheelUtc).TotalMilliseconds > WheelGestureGapMs)
        {
            const double epsilon = 0.5;
            var atLeftEnd = MonitorScroll.HorizontalOffset <= epsilon;
            var atRightEnd = MonitorScroll.HorizontalOffset >= MonitorScroll.ScrollableWidth - epsilon;
            var atEndForDirection = e.Delta > 0 ? atLeftEnd : atRightEnd;

            // Only a stroke that starts over the monitors, and is not already at the
            // matching end, is owned by the monitor scroller. A stroke that starts at
            // the end (or outside) belongs to the page.
            _wheelGestureOwnedByMonitors = MonitorScroll.IsMouseOver && !atEndForDirection;
        }

        _lastWheelUtc = now;

        if (!_wheelGestureOwnedByMonitors)
        {
            SmoothScroll.ScrollBy(PageScroll, -e.Delta);
            e.Handled = true;
        }
    }

    private void MonitorScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (FontFamilyPopup.IsOpen)
        {
            e.Handled = true;
            return;
        }

        if (sender is not ScrollViewer scrollViewer)
        {
            return;
        }

        SmoothScroll.ScrollByHorizontal(scrollViewer, -e.Delta);
        e.Handled = true;
    }

    private void StartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
        {
            return;
        }

        _config.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        QueueCommit(ApplyScope.Full);
    }

    private void StartMinimized_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshing)
        {
            return;
        }

        _config.StartMinimized = StartMinimizedCheck.IsChecked == true;
        QueueCommit(ApplyScope.Light);
    }

    private void UpdateLibraryCount()
    {
        var coverage = LibraryService.CountArtworkCoverage(_characters);
        _artworkComplete = coverage.Complete;
        _artworkTotal = coverage.Total;
        _missingArtworkCharacters = _characters
            .Where(entry => entry.HasSidecar && !entry.IsArtworkComplete)
            .ToList();

        var hasIssues = _missingArtworkCharacters.Count > 0;
        LibraryFixButton.Style = (Style)FindResource(hasIssues ? "LibraryFixButtonStyle" : "LibraryOkButtonStyle");
        LibraryFixButton.Content = hasIssues ? "FIX" : "OK";
        LibraryFixButton.IsHitTestVisible = hasIssues;
        LibraryFixButton.Cursor = hasIssues ? Cursors.Hand : null;

        if (_artworkTotal == 0)
        {
            LibraryCompleteText.Text = string.Empty;
            LibraryCompleteText.Visibility = Visibility.Collapsed;
            LibraryCountSlash.Visibility = Visibility.Collapsed;
            LibraryTotalNumberText.Text = string.Empty;
            LibraryTotalLabelText.Text = string.IsNullOrWhiteSpace(LibraryPathBox.Text)
                ? "0 characters - choose a library folder."
                : "0 characters";
            return;
        }

        LibraryCompleteText.Visibility = Visibility.Visible;
        LibraryCountSlash.Visibility = Visibility.Visible;
        LibraryCompleteText.Text = _artworkComplete.ToString();
        LibraryTotalNumberText.Text = _artworkTotal == 1 ? "1" : _artworkTotal.ToString();
        LibraryTotalLabelText.Text = _artworkTotal == 1 ? "CHARACTER" : "CHARACTERS";
    }

    private void RadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || RadiusValueText is null)
        {
            return;
        }

        RadiusValueText.Text = FormatRadiusUnits(e.NewValue);
        _config.RadiusUnits = Math.Clamp(
            Math.Round(e.NewValue, 1),
            AppConfig.MinRadiusUnits,
            AppConfig.MaxRadiusUnits);
        QueueCommit(ApplyScope.Light);
    }

    private void EdgeBlurSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || EdgeBlurValueText is null)
        {
            return;
        }

        EdgeBlurValueText.Text = FormatEdgeBlurUnits(e.NewValue);
        _config.EdgeBlurUnits = Math.Clamp(
            Math.Round(e.NewValue, 2),
            AppConfig.MinEdgeBlurUnits,
            AppConfig.MaxEdgeBlurUnits);
        QueueCommit(ApplyScope.Light);
    }

    private void TrailSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || TrailSpeedValueText is null)
        {
            return;
        }

        TrailSpeedValueText.Text = FormatTrailSpeed(e.NewValue);
        _config.TrailSpeed = Math.Clamp(
            Math.Round(e.NewValue, 2),
            AppConfig.MinTrailSpeed,
            AppConfig.MaxTrailSpeed);
        QueueCommit(ApplyScope.Light);
    }

    private static string FormatRadiusUnits(double value) => value.ToString("0.#");

    private static string FormatEdgeBlurUnits(double value) => value.ToString("0.##");

    private static string FormatTrailSpeed(double value) => $"{value:0.00}\u00D7";

    private static List<FontFamilyChoice> LoadFontChoices()
    {
        var choices = new List<FontFamilyChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var family in Fonts.SystemFontFamilies)
            {
                var name = family.Source;
                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                {
                    continue;
                }

                choices.Add(new FontFamilyChoice(name, family));
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Enumerating system font families failed", exception);
        }

        choices.Sort(
            (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return choices;
    }

    private void BuildSharedBindings()
    {
        _sharedBindings.Add(new SharedNumericBinding(
            NameFontSizeBox,
            NameFontSizeSlider,
            settings => settings.NameFontSize,
            (settings, value) => settings with { NameFontSize = value },
            defaultMinimum: 40,
            defaultMaximum: 800,
            hardMinimum: SharedOverlaySettings.MinFontSize,
            hardMaximum: SharedOverlaySettings.MaxFontSize,
            step: 1));
        _sharedBindings.Add(new SharedNumericBinding(
            FactionFontSizeBox,
            FactionFontSizeSlider,
            settings => settings.FactionFontSize,
            (settings, value) => settings with { FactionFontSize = value },
            defaultMinimum: 40,
            defaultMaximum: 1000,
            hardMinimum: SharedOverlaySettings.MinFontSize,
            hardMaximum: SharedOverlaySettings.MaxFontSize,
            step: 1));
        _sharedBindings.Add(new SharedNumericBinding(
            LetterGapBox,
            LetterGapSlider,
            settings => settings.LetterGap,
            (settings, value) => settings with { LetterGap = value },
            defaultMinimum: -40,
            defaultMaximum: 20,
            hardMinimum: SharedOverlaySettings.MinLetterGap,
            hardMaximum: SharedOverlaySettings.MaxLetterGap,
            step: 0.5));
        _sharedBindings.Add(new SharedNumericBinding(
            NameOffsetYBox,
            NameOffsetYSlider,
            settings => settings.NameOffsetY,
            (settings, value) => settings with { NameOffsetY = value },
            defaultMinimum: -200,
            defaultMaximum: 200,
            hardMinimum: SharedOverlaySettings.MinOffsetY,
            hardMaximum: SharedOverlaySettings.MaxOffsetY,
            step: 1));
        _sharedBindings.Add(new SharedNumericBinding(
            FactionOffsetYBox,
            FactionOffsetYSlider,
            settings => settings.FactionOffsetY,
            (settings, value) => settings with { FactionOffsetY = value },
            defaultMinimum: -200,
            defaultMaximum: 200,
            hardMinimum: SharedOverlaySettings.MinOffsetY,
            hardMaximum: SharedOverlaySettings.MaxOffsetY,
            step: 1));

        foreach (var binding in _sharedBindings)
        {
            var captured = binding;
            captured.Box.PreviewMouseLeftButtonDown +=
                (_, e) => SelectAllOnFirstClick(captured.Box, e);
            captured.Box.GotKeyboardFocus += (_, _) => captured.Box.SelectAll();
            captured.Box.KeyDown += (_, e) => SharedValueBox_KeyDown(captured, e);
            captured.Box.LostFocus +=
                (_, _) => CommitSharedValueBox(captured, commitImmediately: false);
        }
    }

    private static void SelectAllOnFirstClick(TextBox box, MouseButtonEventArgs e)
    {
        if (box.IsKeyboardFocusWithin)
        {
            return;
        }

        box.Focus();
        box.SelectAll();
        e.Handled = true;
    }

    private SharedNumericBinding? FindSharedBinding(Slider slider)
    {
        foreach (var binding in _sharedBindings)
        {
            if (ReferenceEquals(binding.Slider, slider))
            {
                return binding;
            }
        }

        return null;
    }

    private void NameFontSizeSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e) =>
        SharedSlider_ValueChanged(sender as Slider, e.NewValue);

    private void FactionFontSizeSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e) =>
        SharedSlider_ValueChanged(sender as Slider, e.NewValue);

    private void LetterGapSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e) =>
        SharedSlider_ValueChanged(sender as Slider, e.NewValue);

    private void NameOffsetYSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e) =>
        SharedSlider_ValueChanged(sender as Slider, e.NewValue);

    private void FactionOffsetYSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e) =>
        SharedSlider_ValueChanged(sender as Slider, e.NewValue);

    private void SharedSlider_ValueChanged(Slider? slider, double newValue)
    {
        if (_refreshing
            || _syncingSharedBox
            || slider is null
            || _sharedStore is null
            || !_sharedAvailable)
        {
            return;
        }

        var binding = FindSharedBinding(slider);
        if (binding is null)
        {
            return;
        }

        var snapped = binding.Step > 0
            ? Math.Round(newValue / binding.Step) * binding.Step
            : newValue;
        SetSharedValue(binding, snapped, commitImmediately: false);
    }

    private void SharedValueBox_KeyDown(SharedNumericBinding binding, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitSharedValueBox(binding, commitImmediately: true);
            MoveFocusOut(binding.Box);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            RevertSharedValueBox(binding);
            MoveFocusOut(binding.Box);
        }
    }

    private void CommitSharedValueBox(
        SharedNumericBinding binding,
        bool commitImmediately)
    {
        if (_refreshing || _sharedStore is null || !_sharedAvailable)
        {
            return;
        }

        if (!TryParseSharedNumber(binding.Box.Text, out var parsed))
        {
            RevertSharedValueBox(binding);
            return;
        }

        var current = binding.Get(_sharedSettings);
        var clamped = Math.Clamp(parsed, binding.HardMinimum, binding.HardMaximum);
        if (AreClose(clamped, current))
        {
            // Canonicalise the text (for example "40." -> "40") without a write.
            _syncingSharedBox = true;
            try
            {
                binding.Box.Text = FormatSharedValue(current);
            }
            finally
            {
                _syncingSharedBox = false;
            }

            return;
        }

        SetSharedValue(binding, clamped, commitImmediately);
    }

    private void RevertSharedValueBox(SharedNumericBinding binding)
    {
        _syncingSharedBox = true;
        try
        {
            binding.Box.Text = FormatSharedValue(binding.Get(_sharedSettings));
        }
        finally
        {
            _syncingSharedBox = false;
        }
    }

    private void SetSharedValue(
        SharedNumericBinding binding,
        double value,
        bool commitImmediately)
    {
        var clamped = Math.Clamp(value, binding.HardMinimum, binding.HardMaximum);
        WidenSharedSliderRange(binding, clamped);

        _syncingSharedBox = true;
        try
        {
            if (!AreClose(binding.Slider.Value, clamped))
            {
                binding.Slider.Value = clamped;
            }

            var text = FormatSharedValue(clamped);
            if (!string.Equals(binding.Box.Text, text, StringComparison.Ordinal))
            {
                binding.Box.Text = text;
            }
        }
        finally
        {
            _syncingSharedBox = false;
        }

        var changed = !AreClose(binding.Get(_sharedSettings), clamped);
        _sharedSettings = binding.Set(_sharedSettings, clamped);
        if (!changed)
        {
            return;
        }

        _sharedDirty = true;
        if (commitImmediately)
        {
            _ = CommitNowAsync(ApplyScope.Light);
        }
        else
        {
            QueueCommit(ApplyScope.Light);
        }
    }

    private static void WidenSharedSliderRange(
        SharedNumericBinding binding,
        double value)
    {
        var minimum = Math.Max(
            binding.HardMinimum,
            Math.Min(binding.DefaultMinimum, Math.Floor(value)));
        var maximum = Math.Min(
            binding.HardMaximum,
            Math.Max(binding.DefaultMaximum, Math.Ceiling(value)));

        if (minimum > maximum)
        {
            minimum = binding.HardMinimum;
            maximum = binding.HardMaximum;
        }

        binding.Slider.Minimum = minimum;
        binding.Slider.Maximum = maximum;
    }

    private static bool TryParseSharedNumber(string? text, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return double.TryParse(
                text.Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value)
            && double.IsFinite(value);
    }

    private static string FormatSharedValue(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool AreClose(double left, double right) =>
        Math.Abs(left - right) < 1e-9;

    private void FontFamilyDropDownButton_Click(object sender, RoutedEventArgs e)
    {
        if (FontFamilyPopup.IsOpen)
        {
            FontFamilyPopup.IsOpen = false;
            return;
        }

        // Opening the picker by hand always shows every installed family. Focus
        // first so GotKeyboardFocus/ShowFontFamilyListOnFocus cannot immediately
        // re-narrow the list to uncommitted text before the reset runs.
        FontFamilyBox.Focus();
        _fontHighlightedByArrow = false;
        ResetFontFilter();
        _fontDropDownCancelled = false;
        FontFamilyPopup.IsOpen = true;
        SelectCommittedFontChoiceInFilteredList(scrollIntoView: true);
    }

    private void FontFamilyBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        ShowFontFamilyListOnFocus();

    private void FontFamilyBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking an already-focused box does not raise GotKeyboardFocus, so a
        // click that lands in the closed box after the list was dismissed must
        // reopen it. Never mark the event handled: the TextBox still needs it to
        // place its own caret.
        if (!FontFamilyBox.IsKeyboardFocusWithin)
        {
            return;
        }

        ShowFontFamilyListOnFocus();
    }

    /// <summary>
    /// Shows the font list as soon as the box is focused, filtered by whatever is
    /// currently typed. Clicking into the already-committed value first shows every
    /// family, since the user is browsing rather than narrowing the list to the one
    /// font that is already selected.
    /// </summary>
    private void ShowFontFamilyListOnFocus()
    {
        if (_refreshing || _syncingSharedFont || FontFamilyPopup.IsOpen)
        {
            return;
        }

        var text = (FontFamilyBox.Text ?? string.Empty).Trim();
        _fontHighlightedByArrow = false;
        if (text.Length == 0
            || string.Equals(text, _sharedSettings.FontFamily, StringComparison.OrdinalIgnoreCase))
        {
            ResetFontFilter();
        }
        else
        {
            ApplyFontFilter(text);
        }

        if (_fontFilteredChoices.Count == 0)
        {
            return;
        }

        _fontDropDownCancelled = false;
        FontFamilyPopup.IsOpen = true;
        SelectCommittedFontChoiceInFilteredList(scrollIntoView: true);
    }

    private void FontFamilyBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_refreshing || _syncingSharedFont)
        {
            return;
        }

        var text = FontFamilyBox.Text ?? string.Empty;
        _fontHighlightedByArrow = false;
        ApplyFontFilter(text.Trim());

        if (!FontFamilyBox.IsKeyboardFocusWithin)
        {
            return;
        }

        if (_fontFilteredChoices.Count > 0)
        {
            if (!FontFamilyPopup.IsOpen)
            {
                // Typing narrows the list and reveals it under the box. The list
                // lives in its own popup, so rebuilding it never touches the edited
                // text or the caret (unlike an editable ComboBox, which clears its
                // text when the selected item leaves the filtered view).
                FontFamilyList.SelectedItem = null;
                _fontDropDownCancelled = false;
                FontFamilyPopup.IsOpen = true;
            }

            return;
        }

        if (FontFamilyPopup.IsOpen)
        {
            // Nothing matches the query. Hide the list without letting Closed treat
            // this as a commit/revert: the user is still typing and must keep the
            // query they typed (including erasing back to empty, which matches all).
            _closingForEmptyFontFilter = true;
            FontFamilyPopup.IsOpen = false;
        }
    }

    private void FontFamilyList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(FontFamilyList, (DependencyObject)e.OriginalSource)
            is not ListBoxItem { DataContext: FontFamilyChoice choice })
        {
            return;
        }

        _fontHighlightedByArrow = false;
        _fontDropDownCancelled = false;
        FontFamilyList.SelectedItem = choice;
        SetFontFamilyBoxText(choice.Name);
        FontFamilyBox.CaretIndex = FontFamilyBox.Text.Length;
        FontFamilyPopup.IsOpen = false;
        ApplySharedFontFamily(choice.Name);
    }

    private void FontFamilyPopup_Closed(object? sender, EventArgs e)
    {
        // Stop a glide that was still running when the popup closed, so it cannot
        // keep animating a hidden (or freshly reopened) list.
        StopFontDropDownGlide();

        // Only an arrow-key highlight counts as a pick. Opening the list to browse
        // must never silently replace the name the user typed. Capture the
        // highlighted row before the flag is cleared or ResetFontFilter rebuilds
        // the list: the rebuild re-selects the committed family, which would
        // otherwise discard the pick before it is read below.
        var highlightedChoice = _fontHighlightedByArrow
            ? FontFamilyList.SelectedItem as FontFamilyChoice
            : null;
        _fontHighlightedByArrow = false;

        if (_closingForEmptyFontFilter)
        {
            // Closed because the typed query matched nothing: keep the text and the
            // filter exactly as typed so the user can keep editing.
            _closingForEmptyFontFilter = false;
            return;
        }

        ResetFontFilter();

        if (_fontDropDownCancelled)
        {
            _fontDropDownCancelled = false;
            return;
        }

        if (_refreshing || _syncingSharedFont)
        {
            return;
        }

        if (highlightedChoice is not null)
        {
            SetFontFamilyBoxText(highlightedChoice.Name);
            ApplySharedFontFamily(highlightedChoice.Name);

            // ResetFontFilter() above already re-selected the previously committed
            // family, so restore the picked row to keep the list in sync with the
            // name that was just applied.
            FontFamilyList.SelectedItem = highlightedChoice;
        }
        else
        {
            // The user may have typed a family name without highlighting a row.
            CommitFontFamilyText();
        }
    }

    private void FontFamilyList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (FontFamilyList.Template?.FindName("DropDownScroll", FontFamilyList) is ScrollViewer dropDownScroll
            && dropDownScroll.ScrollableHeight > 0)
        {
            // Pixel scrolling keeps the list's wheel glide identical to
            // PageScroll/MonitorScroll instead of stepping item-by-item.
            SmoothScroll.ScrollBy(dropDownScroll, -e.Delta);
        }

        e.Handled = true;
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Sliders are deliberately not focusable (see ZzzSliderStyle) so dragging one
        // never lights up the parameter row's focus accent ring. If a text box held
        // focus, clear it here so its commit still runs instead of lingering behind
        // the drag. Keyboard focus and WPF logical focus are cleared separately: the
        // shared value boxes commit on LostFocus (logical focus), so clearing only
        // keyboard focus would leave their pending text uncommitted. The event is
        // left unhandled so the slider still receives this mouse-down and starts
        // dragging on the first click.
        if (e.ChangedButton == MouseButton.Left
            && e.OriginalSource is DependencyObject source
            && FindAncestor<Slider>(source) is not null)
        {
            var focusScope = FocusManager.GetFocusScope(this);
            var hasKeyboard = Keyboard.FocusedElement is DependencyObject focused && focused is not Slider;
            var hasLogical = FocusManager.GetFocusedElement(focusScope) is DependencyObject logicalFocused
                && logicalFocused is not Slider;
            if (hasKeyboard || hasLogical)
            {
                Keyboard.ClearFocus();
                FocusManager.SetFocusedElement(focusScope, null);
            }
        }

        // Clicks inside the popup never reach the window (separate HWND); clicks
        // on the text box itself keep the list open for editing.
        if (FontFamilyPopup.IsOpen && !FontFamilyPickerRoot.IsMouseOver)
        {
            CloseFontFamilyPopup();
        }
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        for (DependencyObject? current = source; current is not null;)
        {
            if (current is T match)
            {
                return match;
            }

            // Text content (e.g. a Run) lives in the logical tree, not the visual one.
            current = current is ContentElement
                ? LogicalTreeHelper.GetParent(current)
                : VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void CloseFontFamilyPopup()
    {
        if (FontFamilyPopup.IsOpen)
        {
            FontFamilyPopup.IsOpen = false;
        }
    }

    private void StopFontDropDownGlide()
    {
        if (FontFamilyList.Template?.FindName("DropDownScroll", FontFamilyList) is ScrollViewer dropDownScroll)
        {
            SmoothScroll.Stop(dropDownScroll);
        }
    }

    private void OnFontDropDownOpenChanged(object? sender, EventArgs e)
    {
        if (FontFamilyPopup.IsOpen)
        {
            _closingForEmptyFontFilter = false;
            return;
        }

        StopFontDropDownGlide();
    }

    private void FontFamilyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                _fontDropDownCancelled = false;
                CommitFontFamilyHighlightedOrTyped();
                FontFamilyPopup.IsOpen = false;
                MoveFocusOut(FontFamilyBox);
                break;

            case Key.Escape:
                e.Handled = true;
                _fontDropDownCancelled = true;
                SyncFontFamilyBox();
                FontFamilyPopup.IsOpen = false;
                MoveFocusOut(FontFamilyBox);
                break;

            case Key.Down:
            case Key.Up:
                e.Handled = true;
                NavigateFontFamilyList(e.Key == Key.Down ? 1 : -1);
                break;
        }
    }

    private void FontFamilyBox_LostKeyboardFocus(
        object sender,
        KeyboardFocusChangedEventArgs e)
    {
        if (_refreshing || _syncingSharedFont)
        {
            return;
        }

        if (FontFamilyPopup.IsOpen)
        {
            // The popup's Closed handler commits the highlight or the typed name.
            FontFamilyPopup.IsOpen = false;
            return;
        }

        CommitFontFamilyText();
    }

    private void CommitFontFamilyHighlightedOrTyped()
    {
        if (FontFamilyPopup.IsOpen
            && _fontHighlightedByArrow
            && FontFamilyList.SelectedItem is FontFamilyChoice highlighted)
        {
            SetFontFamilyBoxText(highlighted.Name);
            ApplySharedFontFamily(highlighted.Name);
            return;
        }

        // Enter without an arrow-key highlight commits the first row matching the
        // typed query, mirroring what the filtered list shows at the top.
        var text = (FontFamilyBox.Text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            // Blank input is not a font name: revert to the committed family.
            SyncFontFamilyBox();
            return;
        }

        if (_sharedStore is null || !_sharedAvailable)
        {
            return;
        }

        FontFamilyChoice? exact = null;
        FontFamilyChoice? prefix = null;
        foreach (var choice in _fontChoices)
        {
            if (string.Equals(choice.Name, text, StringComparison.OrdinalIgnoreCase))
            {
                exact = choice;
                break;
            }

            if (prefix is null
                && choice.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase))
            {
                prefix = choice;
            }
        }

        var match = exact ?? prefix;
        if (match is null)
        {
            // No installed family starts with the text: treat it as a custom name
            // so hand-written families keep working (and show the Missing badge).
            ApplySharedFontFamily(text);
            return;
        }

        SetFontFamilyBoxText(match.Name);
        ApplySharedFontFamily(match.Name);
    }

    private void NavigateFontFamilyList(int delta)
    {
        if (!FontFamilyPopup.IsOpen)
        {
            ResetFontFilter();
            SelectCommittedFontChoiceInFilteredList();
            FontFamilyPopup.IsOpen = true;
        }

        if (_fontFilteredChoices.Count == 0)
        {
            return;
        }

        _fontHighlightedByArrow = true;

        var index = FontFamilyList.SelectedIndex;
        if (delta > 0)
        {
            index = index < 0 ? 0 : Math.Min(index + 1, _fontFilteredChoices.Count - 1);
        }
        else
        {
            index = index < 0 ? _fontFilteredChoices.Count - 1 : Math.Max(index - 1, 0);
        }

        FontFamilyList.SelectedIndex = index;
        FontFamilyList.ScrollIntoView(FontFamilyList.SelectedItem);
    }

    private void ApplyFontFilter(string query)
    {
        query ??= string.Empty;
        if (string.Equals(_fontFilterText, query, StringComparison.Ordinal))
        {
            return;
        }

        _fontFilterText = query;
        RebuildFontFilter();
    }

    private void ResetFontFilter()
    {
        _fontFilterText = string.Empty;
        RebuildFontFilter();
    }

    private void RebuildFontFilter()
    {
        var highlighted = FontFamilyList.SelectedItem as FontFamilyChoice;

        _fontFilteredChoices.Clear();
        foreach (var choice in _fontChoices)
        {
            if (_fontFilterText.Length == 0
                || choice.Name.StartsWith(_fontFilterText, StringComparison.OrdinalIgnoreCase))
            {
                _fontFilteredChoices.Add(choice);
            }
        }

        if (_fontHighlightedByArrow
            && highlighted is not null
            && _fontFilteredChoices.Contains(highlighted))
        {
            // An arrow-key highlight outranks the committed family while the user
            // steps through the rows: re-selecting the committed one would yank
            // the highlight back mid-navigation.
            FontFamilyList.SelectedItem = highlighted;
        }
        else
        {
            _fontHighlightedByArrow = false;
            FontFamilyList.SelectedItem = FindCommittedFontChoice(_fontFilteredChoices);
        }
    }

    /// <summary>
    /// Finds the choice whose name matches the committed shared font family,
    /// ignoring case, or null when that family is absent from the source.
    /// </summary>
    private FontFamilyChoice? FindCommittedFontChoice(IEnumerable<FontFamilyChoice> source)
    {
        foreach (var choice in source)
        {
            if (string.Equals(
                    choice.Name,
                    _sharedSettings.FontFamily,
                    StringComparison.OrdinalIgnoreCase))
            {
                return choice;
            }
        }

        return null;
    }

    /// <summary>
    /// Keeps the committed family highlighted (yellow-green pill, black text)
    /// whenever it is visible in the filtered list, so the picker opens on the
    /// current value instead of an empty selection.
    /// </summary>
    private void SelectCommittedFontChoiceInFilteredList(bool scrollIntoView = false)
    {
        var match = FindCommittedFontChoice(_fontFilteredChoices);
        FontFamilyList.SelectedItem = match;

        if (scrollIntoView && match is not null && FontFamilyPopup.IsOpen)
        {
            FontFamilyList.ScrollIntoView(match);
        }
    }

    /// <summary>
    /// Writes the text box without letting the change filter the list or count as
    /// a user edit. Used when committing a highlighted family or reverting.
    /// </summary>
    private void SetFontFamilyBoxText(string text)
    {
        if (string.Equals(FontFamilyBox.Text, text, StringComparison.Ordinal))
        {
            return;
        }

        _syncingSharedFont = true;
        try
        {
            FontFamilyBox.Text = text;

            // A programmatic write leaves the caret at index 0; keep it at the end
            // so the value reads naturally after a pick or revert.
            FontFamilyBox.CaretIndex = FontFamilyBox.Text.Length;
        }
        finally
        {
            _syncingSharedFont = false;
        }
    }

    private void CommitFontFamilyText()
    {
        if (_sharedStore is null || !_sharedAvailable)
        {
            return;
        }

        var text = (FontFamilyBox.Text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            SyncFontFamilyBox();
            return;
        }

        ApplySharedFontFamily(text);
    }

    private void ApplySharedFontFamily(string fontFamily)
    {
        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            return;
        }

        var name = fontFamily.Trim();
        var changed = !string.Equals(
            _sharedSettings.FontFamily,
            name,
            StringComparison.Ordinal);
        _sharedSettings = _sharedSettings with { FontFamily = name };
        UpdateFontMissingBadge(name);

        if (!changed)
        {
            return;
        }

        _sharedDirty = true;
        QueueCommit(ApplyScope.Light);
    }

    private void SyncFontFamilyBox()
    {
        _fontHighlightedByArrow = false;
        ResetFontFilter();

        var name = _sharedSettings.FontFamily;
        FontFamilyChoice? match = null;
        foreach (var choice in _fontChoices)
        {
            if (string.Equals(choice.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                match = choice;
                break;
            }
        }

        FontFamilyList.SelectedItem = match;
        SetFontFamilyBoxText(match?.Name ?? name);
        UpdateFontMissingBadge(name);
    }

    private void UpdateFontMissingBadge(string fontFamily)
    {
        FontMissingBadge.Visibility = IsFontFamilyInstalled(fontFamily)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private bool IsFontFamilyInstalled(string fontFamily)
    {
        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            return false;
        }

        var name = fontFamily.Trim();
        foreach (var choice in _fontChoices)
        {
            if (string.Equals(choice.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void MoveFocusOut(UIElement element)
    {
        if (!element.IsKeyboardFocusWithin)
        {
            return;
        }

        Keyboard.ClearFocus();
    }

    private SharedOverlayLoadResult? ResolveSharedLoadResult(
        SharedOverlayLoadResult? preloadedShared)
    {
        if (_sharedStore is null)
        {
            return null;
        }

        if (preloadedShared is not null)
        {
            return preloadedShared;
        }

        try
        {
            return _sharedStore.Load(_config.LibraryFolder);
        }
        catch (Exception exception)
        {
            LogService.Exception("Loading the shared overlay settings failed", exception);
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.IoError,
                null,
                null,
                SharedOverlaySettings.Default,
                exception.Message);
        }
    }

    private void ApplySharedLoadResult(
        SharedOverlayLoadResult? result,
        bool preservePendingShared = false)
    {
        if (result is null)
        {
            _sharedStatus = SharedOverlayLoadStatus.Unavailable;
            _sharedSettings = SharedOverlaySettings.Default;
            _lastCommittedShared = _sharedSettings;
            _sharedLibraryFolder = _config.LibraryFolder;
            _sharedAvailable = false;
            _sharedDirty = false;
            _sharedDiskMayBeStale = false;
            BackgroundLettersPanel.IsEnabled = false;
            SetSharedStatusText("Background letters settings are unavailable.");
            PopulateSharedControls();
            return;
        }

        var loadedSettings = result.Settings.Normalize();
        var loadedAvailable = result.Status is SharedOverlayLoadStatus.MissingFile
            or SharedOverlayLoadStatus.Loaded
            or SharedOverlayLoadStatus.InvalidToml;

        _sharedStatus = result.Status;
        _lastCommittedShared = loadedSettings;
        _sharedLibraryFolder = string.IsNullOrWhiteSpace(result.LibraryFolder)
            ? _config.LibraryFolder
            : result.LibraryFolder;
        _sharedAvailable = loadedAvailable;

        if (!preservePendingShared)
        {
            _sharedSettings = loadedSettings;
            _sharedDirty = false;
        }

        _sharedDiskMayBeStale = false;

        BackgroundLettersPanel.IsEnabled = _sharedAvailable;

        switch (_sharedStatus)
        {
            case SharedOverlayLoadStatus.Unavailable:
            case SharedOverlayLoadStatus.IoError:
                SetSharedStatusText(
                    result.Warning ?? "Background letters settings are unavailable.");
                break;

            case SharedOverlayLoadStatus.InvalidToml:
                SetSharedStatusText(
                    result.Warning
                    ?? "overlay.shared.toml is malformed; editing will replace it.");
                break;

            default:
                SetSharedStatusText(null);
                break;
        }

        PopulateSharedControls();
    }

    private void PopulateSharedControls()
    {
        foreach (var binding in _sharedBindings)
        {
            var value = Math.Clamp(
                binding.Get(_sharedSettings),
                binding.HardMinimum,
                binding.HardMaximum);
            WidenSharedSliderRange(binding, value);

            _syncingSharedBox = true;
            try
            {
                binding.Slider.Value = value;
                binding.Box.Text = FormatSharedValue(value);
            }
            finally
            {
                _syncingSharedBox = false;
            }
        }

        SyncFontFamilyBox();
    }

    private void SetSharedStatusText(string? text)
    {
        BackgroundLettersStatusText.Text = text ?? string.Empty;
        BackgroundLettersStatusText.Visibility = string.IsNullOrWhiteSpace(text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private bool HasNewerSharedChanges(SharedOverlaySettings committedSnapshot)
    {
        if (_sharedStore is null || !_sharedAvailable)
        {
            return false;
        }

        return !Equals(_sharedSettings.Normalize(), committedSnapshot);
    }

    private bool PersistSharedNow(SharedOverlaySettings settings)
    {
        if (_sharedStore is null
            || !_sharedAvailable
            || string.IsNullOrWhiteSpace(_sharedLibraryFolder))
        {
            return false;
        }

        var normalized = settings.Normalize();
        try
        {
            var save = _sharedStore.Persist(_sharedLibraryFolder, normalized);
            if (!save.Success)
            {
                LogService.Warn(
                    "Persisting the shared overlay settings failed: "
                    + (save.ErrorMessage ?? "unknown error"));
                return false;
            }

            _lastCommittedShared = normalized;
            _sharedDirty = HasNewerSharedChanges(normalized);
            _sharedDiskMayBeStale = false;
            return true;
        }
        catch (Exception exception)
        {
            LogService.Exception("Persisting the shared overlay settings failed", exception);
            return false;
        }
    }

    private void LibraryFixButton_Click(object sender, RoutedEventArgs e)
    {
        if (_missingArtworkCharacters.Count == 0)
        {
            return;
        }

        _ = ShowOwnedModal(new MissingArtworkWindow(_missingArtworkCharacters));
    }

    private void LibraryFixButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _fixPressActive = true;

        if (FindResource("Texture.Animated.Accent4To5") is AnimatedColorTexture texture)
        {
            texture.RestartAnimation();
        }
    }

    private void LibraryFixButton_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _fixPressActive = false;
    }

    private void LibraryFixButton_LostMouseCapture(object sender, MouseEventArgs e)
    {
        ResetFixButtonPress();
    }

    private void SettingsWindow_Deactivated(object? sender, EventArgs e)
    {
        ResetFixButtonPress();
    }

    private void ResetFixButtonPress()
    {
        if (!_fixPressActive)
        {
            return;
        }

        _fixPressActive = false;

        if (LibraryFixButton.Template?.FindName("PressFill", LibraryFixButton) is Border fill)
        {
            fill.BeginAnimation(UIElement.OpacityProperty, null);
            fill.Opacity = 0;
        }

        if (LibraryFixButton.Template?.FindName("PressPulse", LibraryFixButton) is Shape pulse)
        {
            pulse.BeginAnimation(Shape.StrokeThicknessProperty, null);
            pulse.StrokeThickness = 0;
        }

        if (LibraryFixButton.Template?.FindName("ButtonContentPressed", LibraryFixButton) is FrameworkElement pressed)
        {
            pressed.BeginAnimation(UIElement.OpacityProperty, null);
            pressed.Opacity = 0;
        }
    }

    private void MinimizeToTrayButton_Click(object sender, RoutedEventArgs e)
    {
        MinimizeToTray();
    }

    private void MinimizeToTray()
    {
        if (_allowClose)
        {
            return;
        }

        Hide();
        WindowState = WindowState.Normal;
    }

    private void SettingsWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && !_allowClose)
        {
            Hide();
            WindowState = WindowState.Normal;
        }
    }

    private void CloseApplicationButton_Click(object sender, RoutedEventArgs e)
    {
        // Full shutdown goes through App.OnExit -> ShutdownCore (tray/overlay cleanup,
        // pending config flush, log shutdown).
        Application.Current.Shutdown();
    }

    private void SetLibraryStatus(string text)
    {
        LibraryStatusText.Text = text;
        LibraryStatusTimestamp.Text = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        LogService.Info(text);
    }

    private void SetMonitorStatus(string text)
    {
        MonitorStatusText.Text = text;
        LogService.Info(text);
    }

    private static Brush Solid(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private sealed record MonitorRow(
        MonitorInfo Monitor,
        CharacterPicker Picker,
        TextBox SizeBox,
        SizeBoxState SizeState);

    /// <summary>
    /// One installed system font family, used as the editable font picker's
    /// items and as the "AaBb" preview source.
    /// </summary>
    public sealed record FontFamilyChoice(string Name, FontFamily PreviewFont);

    /// <summary>
    /// Binds one "Background letters" numeric row (text box + slider) to the
    /// matching <see cref="SharedOverlaySettings"/> property so load, slider and
    /// typed edits share a single code path.
    /// </summary>
    private sealed class SharedNumericBinding
    {
        public SharedNumericBinding(
            TextBox box,
            Slider slider,
            Func<SharedOverlaySettings, double> get,
            Func<SharedOverlaySettings, double, SharedOverlaySettings> set,
            double defaultMinimum,
            double defaultMaximum,
            double hardMinimum,
            double hardMaximum,
            double step)
        {
            Box = box;
            Slider = slider;
            Get = get;
            Set = set;
            DefaultMinimum = defaultMinimum;
            DefaultMaximum = defaultMaximum;
            HardMinimum = hardMinimum;
            HardMaximum = hardMaximum;
            Step = step;
        }

        public TextBox Box { get; }

        public Slider Slider { get; }

        public Func<SharedOverlaySettings, double> Get { get; }

        public Func<SharedOverlaySettings, double, SharedOverlaySettings> Set { get; }

        public double DefaultMinimum { get; }

        public double DefaultMaximum { get; }

        public double HardMinimum { get; }

        public double HardMaximum { get; }

        public double Step { get; }
    }

    /// <summary>
    /// Mutable per-row sizing state shared by the size box events and the
    /// in|cm toggle: the active display unit and the last text the row itself
    /// wrote into the box.
    /// </summary>
    private sealed class SizeBoxState
    {
        public SizeBoxState(string deviceName, SizeUnit unit, TextBox box, double preEditInches)
        {
            DeviceName = deviceName;
            Unit = unit;
            Box = box;
            PreEditInches = preEditInches;
            LastFormattedText = string.Empty;
        }

        public string DeviceName { get; }

        public TextBox Box { get; }

        public SizeUnit Unit { get; set; }

        public double PreEditInches { get; set; }

        public string LastFormattedText { get; set; }
    }

    private readonly record struct PillSegment<T>(
        string Label,
        T Value,
        string? ToolTip);

    private readonly record struct PillSegmentSpec(
        string Side,
        Thickness Margin,
        Thickness InnerMargin,
        Thickness Padding);

    /// <summary>
    /// One control laid out inside <see cref="BuildSlantedPillShell"/>: its column
    /// width, whether the shell should apply the slanted-segment text padding
    /// (radios) or leave the control's own padding alone (size box), and an
    /// optional fixed spacer column inserted after this slot.
    /// </summary>
    private readonly record struct PillSlot(
        Control Control,
        GridLength Width,
        bool ApplySegmentPadding = true,
        double ExtraGapAfter = 0.0);

    private readonly record struct LayerRadioTag(string Monitor, LayerVariant Layer);

    private readonly record struct SizeUnitRadioTag(SizeBoxState State, SizeUnit Unit);
}
