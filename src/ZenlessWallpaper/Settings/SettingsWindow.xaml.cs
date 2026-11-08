using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Services;
using WinForms = System.Windows.Forms;

namespace ZenlessWallpaper.Settings;

public partial class SettingsWindow : Window
{
    private const string NoneLabel = "None";

    private readonly Func<string, CancellationToken, IReadOnlyList<CharacterEntry>> _rescanLibrary;
    private readonly Func<IReadOnlyList<MonitorInfo>> _getMonitors;
    private readonly Func<AppConfig, Task> _saveAndApply;
    private readonly Func<AppConfig> _getEffectiveConfig;
    private readonly List<MonitorRow> _rows = new();

    private AppConfig _config = new();
    private IReadOnlyList<CharacterEntry> _characters = Array.Empty<CharacterEntry>();
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    private CancellationTokenSource? _scanCts;
    private bool _scanRunning;
    private bool _allowClose;
    private bool _refreshing;

    public SettingsWindow(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors,
        Func<string, CancellationToken, IReadOnlyList<CharacterEntry>> rescanLibrary,
        Func<IReadOnlyList<MonitorInfo>> getMonitors,
        Func<AppConfig, Task> saveAndApply,
        Func<AppConfig> getEffectiveConfig)
    {
        _rescanLibrary = rescanLibrary;
        _getMonitors = getMonitors;
        _saveAndApply = saveAndApply;
        _getEffectiveConfig = getEffectiveConfig;

        InitializeComponent();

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

    private bool CharactersUnavailable => _characters is null || _characters.Count == 0;

    public void UpdateData(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        _config = config.Clone();
        _characters = characters;
        _monitors = monitors;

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
            RebuildMonitorRows();
            UpdateLibraryCount();
            SetStatus("Ready.");
        }
        finally
        {
            _refreshing = false;
        }
    }

    public void CloseForExit()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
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
                await RunRescanAsync();
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Folder browser failed", exception);
            SetStatus("Could not open the folder browser. See the log for details.");
        }
        finally
        {
            if (!_scanRunning)
            {
                RescanButton.IsEnabled = true;
            }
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
            SetStatus("Could not rescan the library. See the log for details.");
        }
        finally
        {
            if (!_scanRunning)
            {
                RescanButton.IsEnabled = true;
            }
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
            SetStatus("Choose a library folder first.");
            return;
        }

        if (!Directory.Exists(path))
        {
            _characters = Array.Empty<CharacterEntry>();
            UpdateLibraryCount();
            SetStatus("That library folder does not exist.");
            return;
        }

        var selections = CaptureSelections();
        SetStatus("Scanning library...");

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
            SetStatus(
                _characters.Count > 0
                    ? $"Rescan complete: {_characters.Count} character(s)."
                    : "No folder containing image003.png and image004.png was found.");
        });
    }

    private Dictionary<string, string?> CaptureSelections()
    {
        var selections = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _rows)
        {
            selections[row.Monitor.DeviceName] = row.Combo.SelectedItem as string;
        }

        return selections;
    }

    private void RebuildMonitorRows(IReadOnlyDictionary<string, string?>? selectionOverrides = null)
    {
        MonitorPanel.Children.Clear();
        _rows.Clear();

        if (_monitors.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "No monitors were detected.",
                Foreground = (Brush)FindResource("MutedBrush"),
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

            MonitorPanel.Children.Add(BuildMonitorRow(monitor, selected));
        }
    }

    private Border BuildMonitorRow(MonitorInfo monitor, string? selectedCharacter)
    {
        var rowBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x21, 0x26, 0x2F)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(214) });

        var devicePanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        devicePanel.Children.Add(new TextBlock
        {
            Text = monitor.DeviceName,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        devicePanel.Children.Add(new TextBlock
        {
            Text = $"Scale {monitor.ScaleLabel}  |  Work area {monitor.WorkArea.Width} x {monitor.WorkArea.Height}",
            Foreground = (Brush)FindResource("MutedBrush"),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(devicePanel, 0);
        grid.Children.Add(devicePanel);

        var resolution = new TextBlock
        {
            Text = monitor.ResolutionLabel,
            Foreground = (Brush)FindResource("MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(resolution, 1);
        grid.Children.Add(resolution);

        if (monitor.IsPrimary)
        {
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x3B, 0x34, 0x20)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2, 6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            badge.Child = new TextBlock
            {
                Text = "PRIMARY",
                Foreground = (Brush)FindResource("AccentBrush"),
                FontSize = 10,
                FontWeight = FontWeights.Bold,
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        var choices = BuildChoices(selectedCharacter);
        var combo = new ComboBox
        {
            Style = (Style)FindResource("DarkComboBox"),
            ItemsSource = choices,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Tag = monitor,
        };

        var initial = choices.FirstOrDefault(choice =>
            string.Equals(
                choice,
                string.IsNullOrWhiteSpace(selectedCharacter) ? NoneLabel : selectedCharacter,
                StringComparison.OrdinalIgnoreCase));
        combo.SelectedItem = initial ?? NoneLabel;

        Grid.SetColumn(combo, 3);
        grid.Children.Add(combo);

        rowBorder.Child = grid;
        _rows.Add(new MonitorRow(monitor, combo));
        return rowBorder;
    }

    private List<string> BuildChoices(string? extra)
    {
        var choices = new List<string> { NoneLabel };

        foreach (var character in _characters
                     .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!choices.Contains(character.Name, StringComparer.OrdinalIgnoreCase))
            {
                choices.Add(character.Name);
            }
        }

        if (!string.IsNullOrWhiteSpace(extra)
            && !string.Equals(extra, NoneLabel, StringComparison.OrdinalIgnoreCase)
            && !choices.Contains(extra, StringComparer.OrdinalIgnoreCase))
        {
            choices.Add(extra);
        }

        return choices;
    }

    private void UpdateLibraryCount()
    {
        LibraryCountText.Text = _characters.Count == 1
            ? "1 character"
            : $"{_characters.Count} characters";

        if (_characters.Count == 0 && string.IsNullOrWhiteSpace(LibraryPathBox.Text))
        {
            LibraryCountText.Text = "0 characters - choose a library folder.";
        }
    }

    private void RadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || RadiusValueText is null)
        {
            return;
        }

        RadiusValueText.Text = $"{e.NewValue:0} DIP";
    }

    private void EdgeBlurSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || EdgeBlurValueText is null)
        {
            return;
        }

        EdgeBlurValueText.Text = $"{e.NewValue:0.#} DIP";
    }

    private void TrailSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_refreshing || TrailSpeedValueText is null)
        {
            return;
        }

        TrailSpeedValueText.Text = $"{e.NewValue:0.00}x";
    }

    private async void SaveApplyButton_Click(object sender, RoutedEventArgs e)
    {
        try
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
                    SetStatus("The library path is not valid.");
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
                    SetStatus("The selected library folder does not exist.");
                    return;
                }
            }

            var effectiveLibrary = string.IsNullOrWhiteSpace(libraryPath)
                ? _config.LibraryFolder
                : libraryPath;

            IReadOnlyList<CharacterEntry>? scannedLibrary = null;
            if (!string.IsNullOrWhiteSpace(effectiveLibrary)
                && Directory.Exists(effectiveLibrary))
            {
                scannedLibrary = await Task.Run(
                    () => _rescanLibrary(effectiveLibrary, CancellationToken.None));
                if (scannedLibrary.Count == 0)
                {
                    SetStatus(
                        "Library folder contains no character images - " +
                        "assignments left unchanged.");
                    return;
                }
            }

            var updated = _config.Clone();
            updated.Version = AppConfig.CurrentVersion;
            if (!string.IsNullOrWhiteSpace(effectiveLibrary))
            {
                updated.LibraryFolder = effectiveLibrary;
            }

            updated.RadiusDips = Math.Round(RadiusSlider.Value);
            updated.EdgeBlurDips = Math.Round(EdgeBlurSlider.Value, 1);
            updated.TrailSpeed = Math.Round(TrailSpeedSlider.Value, 2);
            updated.StartWithWindows = StartWithWindowsCheck.IsChecked == true;

            if (!CharactersUnavailable)
            {
                foreach (var row in _rows)
                {
                    var selected = row.Combo.SelectedItem as string;
                    updated.Assignments[row.Monitor.DeviceName] =
                        string.IsNullOrWhiteSpace(selected)
                        || string.Equals(selected, NoneLabel, StringComparison.OrdinalIgnoreCase)
                            ? null
                            : selected;
                }
            }

            var refreshedCharacters = _characters;
            var latestMonitors = _monitors;
            string? errorText = null;

            try
            {
                await _saveAndApply(updated);

                var currentMonitors = _getMonitors();
                if (currentMonitors.Count > 0)
                {
                    latestMonitors = currentMonitors;
                }

                if (!string.IsNullOrWhiteSpace(effectiveLibrary)
                    && Directory.Exists(effectiveLibrary))
                {
                    var rescan = scannedLibrary ?? await Task.Run(
                        () => _rescanLibrary(effectiveLibrary, CancellationToken.None));
                    if (rescan.Count >= 1)
                    {
                        refreshedCharacters = rescan;
                    }
                }
            }
            catch (Exception exception)
            {
                errorText = "Could not save settings. See the log for details.";
                LogService.Exception("Save & Apply failed", exception);
            }
            finally
            {
                var effective = _getEffectiveConfig();
                _config = effective.Clone();
                UpdateData(effective, refreshedCharacters, latestMonitors);
                if (errorText is not null)
                {
                    SetStatus(errorText);
                }
            }

            if (errorText is null)
            {
                SetStatus($"Applied at {DateTime.Now:HH:mm:ss}. Close hides to tray.");
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Save & Apply failed", exception);
            SetStatus("Could not save settings. See the log for details.");
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
    }

    private sealed record MonitorRow(MonitorInfo Monitor, ComboBox Combo);
}
