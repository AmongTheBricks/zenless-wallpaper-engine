using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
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
    private long _applyGeneration;
    private CancellationTokenSource? _inFlightApplyCts;
    private ApplyScope _pendingScope = ApplyScope.Light;

    /// <summary>
    /// Characters whose artwork is incomplete. Read by the (not yet built)
    /// missing-artwork menu, which should list DisplayName plus each MissingArtwork name.
    /// </summary>
    internal IReadOnlyList<CharacterEntry> MissingArtworkCharacters => _missingArtworkCharacters;

    private const int WheelGestureGapMs = 250;
    private DateTime _lastWheelUtc = DateTime.MinValue;
    private bool _wheelGestureOwnedByMonitors;

    public SettingsWindow(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        Func<string, CancellationToken, IReadOnlyList<CharacterEntry>> rescanLibrary,
        Func<IReadOnlyList<MonitorInfo>> getMonitors,
        Func<AppConfig, ApplyScope, long, CancellationToken, Task<ApplyOutcome>> applyConfig,
        Func<AppConfig> getEffectiveConfig,
        Action<AppConfig> persistConfig)
    {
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

        _libraryPathForeground = new SolidColorBrush(
            ((SolidColorBrush)FindResource("Brush.Text.AltActive")).Color);
        LibraryPathBox.Foreground = _libraryPathForeground;

        LibraryPathBox.MouseEnter += (_, _) => UpdateLibraryPathForeground();
        LibraryPathBox.MouseLeave += (_, _) => UpdateLibraryPathForeground();
        LibraryPathBox.IsKeyboardFocusWithinChanged += (_, _) => UpdateLibraryPathForeground();

        RadiusSlider.Minimum = AppConfig.MinRadiusDips;
        RadiusSlider.Maximum = AppConfig.MaxRadiusDips;
        EdgeBlurSlider.Minimum = AppConfig.MinEdgeBlurDips;
        EdgeBlurSlider.Maximum = AppConfig.MaxEdgeBlurDips;
        TrailSpeedSlider.Minimum = AppConfig.MinTrailSpeed;
        TrailSpeedSlider.Maximum = AppConfig.MaxTrailSpeed;

        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
        UpdateData(config, characters, monitors);
    }

    public void UpdateData(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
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
                _config.RadiusDips,
                AppConfig.MinRadiusDips,
                AppConfig.MaxRadiusDips);
            RadiusValueText.Text = $"{RadiusSlider.Value:0} DIP";
            EdgeBlurSlider.Value = Math.Clamp(
                _config.EdgeBlurDips,
                AppConfig.MinEdgeBlurDips,
                AppConfig.MaxEdgeBlurDips);
            EdgeBlurValueText.Text = $"{EdgeBlurSlider.Value:0.#} DIP";
            TrailSpeedSlider.Value = Math.Clamp(
                _config.TrailSpeed,
                AppConfig.MinTrailSpeed,
                AppConfig.MaxTrailSpeed);
            TrailSpeedValueText.Text = $"{TrailSpeedSlider.Value:0.00}x";
            StartWithWindowsCheck.IsChecked = _config.StartWithWindows;
            StartMinimizedCheck.IsChecked = _config.StartMinimized;
            RebuildMonitorRows();
            UpdateLibraryCount();
            SetMonitorStatus("Ready.");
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
            if (!ConfigEquals(pending, _getEffectiveConfig()))
            {
                _persistConfig(pending);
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
        try
        {
            do
            {
                _commitAgain = false;
                var currentScope = _pendingScope;
                _pendingScope = ApplyScope.Light;

                var snapshot = _config.Clone();
                if (ConfigEquals(snapshot, _lastCommitted))
                {
                    break;
                }

                var generation = ++_applyGeneration;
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
                    outcome = await _applyConfig(
                        snapshot,
                        currentScope,
                        generation,
                        _inFlightApplyCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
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
                        // state and status untouched.
                        break;
                    }

                    var effective = _getEffectiveConfig().Clone();
                    var hasNewerChanges = !ConfigEquals(_config, snapshot);
                    _lastCommitted = effective.Clone();

                    if (hasNewerChanges)
                    {
                        // Keep the user's newer edits staged; the loop will apply them.
                        _commitAgain = true;
                    }
                    else
                    {
                        _config = effective.Clone();
                    }

                    SetMonitorStatus($"Applied at {DateTime.Now:HH:mm:ss}.");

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
                    refreshAfterLoop = false;

                    if (generation != _applyGeneration
                        || string.Equals(
                            outcome.Message,
                            "cancelled",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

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

    private static bool ConfigEquals(AppConfig left, AppConfig right)
    {
        if (!string.Equals(
                left.LibraryFolder ?? string.Empty,
                right.LibraryFolder ?? string.Empty,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (!left.RadiusDips.Equals(right.RadiusDips)
            || !left.EdgeBlurDips.Equals(right.EdgeBlurDips)
            || !left.TrailSpeed.Equals(right.TrailSpeed)
            || left.StartWithWindows != right.StartWithWindows
            || left.StartMinimized != right.StartMinimized)
        {
            return false;
        }

        if (left.Assignments.Count != right.Assignments.Count)
        {
            return false;
        }

        foreach (var pair in left.Assignments)
        {
            if (!right.Assignments.TryGetValue(pair.Key, out var value))
            {
                return false;
            }

            if (!string.Equals(pair.Value, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        var leftC6 = 0;
        foreach (var pair in left.C6Style)
        {
            if (pair.Value)
            {
                leftC6++;
            }
        }

        var rightC6 = 0;
        foreach (var pair in right.C6Style)
        {
            if (pair.Value)
            {
                rightC6++;
            }
        }

        if (leftC6 != rightC6)
        {
            return false;
        }

        foreach (var pair in left.C6Style)
        {
            if (!pair.Value)
            {
                continue;
            }

            if (!right.C6Style.TryGetValue(pair.Key, out var value) || !value)
            {
                return false;
            }
        }

        return true;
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

        // A change made while the rescan was running must not be discarded by
        // the refresh. Defer it to another commit, which will refresh again.
        if (!ConfigEquals(_config, effective))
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
            UpdateData(effective, characters, monitors);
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

        await Dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || !IsLoaded)
            {
                return;
            }

            _characters = scanned;
            UpdateLibraryCount();
            RebuildMonitorRows(selections);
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

                var c6Checked =
                    _config.C6Style.TryGetValue(monitor.DeviceName, out var c6Value) && c6Value;

                MonitorPanel.Children.Add(BuildMonitorRow(monitor, selected, c6Checked));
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
        bool c6Checked)
    {
        var rowBorder = new Border
        {
            Background = Solid(RowBackgrounds[_rows.Count % RowBackgrounds.Length]),
            BorderBrush = Solid("#FF00FF"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(0),
            Margin = new Thickness(0, 0, 8, 8),
            Width = 340,
        };

        var stack = new StackPanel();
        var tileContent = new Grid();
        tileContent.Children.Add(stack);

        var devicePanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
        };
        devicePanel.Children.Add(new TextBlock
        {
            Text = monitor.DisplayName,
            Foreground = Solid("#FFFFFF"),
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        devicePanel.Children.Add(new TextBlock
        {
            Text = $"Scale {monitor.ScaleLabel}  |  Work area {monitor.WorkArea.Width} x {monitor.WorkArea.Height}",
            Foreground = Solid("#00FF00"),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var deviceZone = new Border
        {
            Background = Solid("#9A5B00"),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = devicePanel,
        };
        stack.Children.Add(deviceZone);

        var resolution = new TextBlock
        {
            Text = monitor.ResolutionLabel,
            Foreground = Solid("#FF8000"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var resolutionZone = new Border
        {
            Background = Solid("#008080"),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = resolution,
        };
        stack.Children.Add(resolutionZone);

        if (monitor.IsPrimary)
        {
            var badge = new Border
            {
                Background = Solid("#3A1A00"),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0),
            };
            badge.Child = new TextBlock
            {
                Text = "PRIMARY",
                Foreground = Solid("#FFFFFF"),
                FontSize = 10,
                FontWeight = FontWeights.Bold,
            };
            tileContent.Children.Add(badge);
        }

        var picker = new CharacterPicker
        {
            MonitorTag = monitor.DeviceName,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        picker.SelectionChanged += Picker_SelectionChanged;
        var pickerZone = new Border
        {
            Background = Solid("#0050A0"),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(4),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = picker,
        };
        stack.Children.Add(pickerZone);

        var c6 = new CheckBox
        {
            Content = "C6",
            ToolTip = "C3 outside / C6 inside, with the mindscape backdrop",
            IsChecked = c6Checked,
            Tag = monitor.DeviceName,
            VerticalAlignment = VerticalAlignment.Center,
        };
        c6.Checked += C6_Changed;
        c6.Unchecked += C6_Changed;
        var c6Zone = new Border
        {
            Background = Solid("#9A009A"),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = c6,
        };
        stack.Children.Add(c6Zone);

        rowBorder.Child = tileContent;
        _rows.Add(new MonitorRow(monitor, picker, c6));

        picker.SetChoices(_characters, selectedCharacter);
        return rowBorder;
    }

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

    private void C6_Changed(object sender, RoutedEventArgs e)
    {
        if (_refreshing || sender is not CheckBox { Tag: string monitor } checkBox)
        {
            return;
        }

        if (checkBox.IsChecked == true)
        {
            _config.C6Style[monitor] = true;
        }
        else
        {
            _config.C6Style.Remove(monitor);
        }

        QueueCommit(ApplyScope.Light);
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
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

        RadiusValueText.Text = $"{e.NewValue:0} DIP";
        _config.RadiusDips = Math.Clamp(
            Math.Round(e.NewValue),
            AppConfig.MinRadiusDips,
            AppConfig.MaxRadiusDips);
        QueueCommit(ApplyScope.Light);
    }

    private void EdgeBlurSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || EdgeBlurValueText is null)
        {
            return;
        }

        EdgeBlurValueText.Text = $"{e.NewValue:0.#} DIP";
        _config.EdgeBlurDips = Math.Clamp(
            Math.Round(e.NewValue, 1),
            AppConfig.MinEdgeBlurDips,
            AppConfig.MaxEdgeBlurDips);
        QueueCommit(ApplyScope.Light);
    }

    private void TrailSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || TrailSpeedValueText is null)
        {
            return;
        }

        TrailSpeedValueText.Text = $"{e.NewValue:0.00}x";
        _config.TrailSpeed = Math.Clamp(
            Math.Round(e.NewValue, 2),
            AppConfig.MinTrailSpeed,
            AppConfig.MaxTrailSpeed);
        QueueCommit(ApplyScope.Light);
    }

    private void LibraryFixButton_Click(object sender, RoutedEventArgs e)
    {
        if (_missingArtworkCharacters.Count == 0)
        {
            return;
        }

        var window = new MissingArtworkWindow(_missingArtworkCharacters) { Owner = this };

        var blur = new BlurEffect { Radius = 0, KernelType = KernelType.Gaussian };
        MainSurface.Effect = blur;

        ModalScrim.Opacity = 0;
        ModalScrim.Visibility = Visibility.Visible;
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
            window.ShowDialog();
        }
        finally
        {
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            };
            fadeOut.Completed += (_, _) =>
            {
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

    private static readonly string[] RowBackgrounds =
    {
        "#5F0000",
        "#005F00",
        "#00005F",
        "#5F5F00",
        "#5F005F",
        "#005F5F",
        "#5F2F00",
        "#2F005F",
    };

    private static Brush Solid(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private sealed record MonitorRow(MonitorInfo Monitor, CharacterPicker Picker, CheckBox C6);
}
