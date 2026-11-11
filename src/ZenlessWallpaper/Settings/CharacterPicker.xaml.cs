using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ZenlessWallpaper.Models;
using WinForms = System.Windows.Forms;

namespace ZenlessWallpaper.Settings;

internal enum PickerRowKind
{
    None,
    Folder,
    Character,
}

internal sealed class PickerFolder
{
    public string Name { get; set; } = string.Empty;

    public string FullPath { get; set; } = string.Empty;

    public IReadOnlyList<string> Segments { get; set; } = Array.Empty<string>();

    public List<PickerFolder> Folders { get; } = new();

    public List<PickerEntry> Entries { get; } = new();

    public PickerFolder? Parent { get; set; }
}

internal sealed record PickerEntry(
    string? Name,
    string DisplayName,
    bool HasImages,
    bool IsMissing,
    IReadOnlyList<string> FolderSegments)
{
    public string DisplayLabel => Name is null
        ? "None"
        : IsMissing
            ? DisplayName + " · missing"
            : HasImages
                ? DisplayName
                : DisplayName + " · no image";

    public string ToolTipText
    {
        get
        {
            if (Name is null)
            {
                return "No character";
            }

            var path = FolderSegments.Count == 0
                ? "Library root"
                : string.Join(" / ", FolderSegments);
            var status = IsMissing
                ? "Missing from the current library"
                : HasImages
                    ? "image-c0.png and image-c3.png found"
                    : "No image-c0.png / image-c3.png";
            return path + "\n" + status;
        }
    }
}

internal sealed record PickerListRow(
    PickerRowKind Kind,
    string Title,
    string Subtitle,
    PickerFolder? Folder,
    PickerEntry? Entry,
    bool IsCommitted = false);

internal static class CharacterTreeBuilder
{
    internal static PickerFolder Build(
        IReadOnlyList<CharacterEntry>? characters,
        string? selectedName)
    {
        var root = new PickerFolder();
        var deduped = new Dictionary<string, CharacterEntry>(StringComparer.Ordinal);

        if (characters is not null)
        {
            foreach (var character in characters)
            {
                if (character is null || string.IsNullOrWhiteSpace(character.Name))
                {
                    continue;
                }

                if (deduped.TryGetValue(character.Name, out var existing))
                {
                    deduped[character.Name] = PreferEntry(existing, character);
                }
                else
                {
                    deduped[character.Name] = character;
                }
            }
        }

        foreach (var character in deduped.Values)
        {
            var node = EnsureFolder(root, character.FolderSegments);
            node.Entries.Add(new PickerEntry(
                character.Name,
                character.DisplayName,
                character.HasImages,
                IsMissing: false,
                character.FolderSegments ?? Array.Empty<string>()));
        }

        var missing = default(string);
        if (!string.IsNullOrWhiteSpace(selectedName)
            && !string.Equals(selectedName, "None", StringComparison.OrdinalIgnoreCase)
            && !deduped.ContainsKey(selectedName))
        {
            missing = selectedName;
        }

        SortFolder(root);

        if (missing is not null)
        {
            root.Entries.Add(new PickerEntry(
                missing,
                missing,
                HasImages: false,
                IsMissing: true,
                Array.Empty<string>()));
            SortEntries(root);
        }

        return root;
    }

    private static CharacterEntry PreferEntry(CharacterEntry left, CharacterEntry right)
    {
        if (left.HasImages != right.HasImages)
        {
            return left.HasImages ? left : right;
        }

        var leftFolders = string.Join(" / ", left.FolderSegments ?? Array.Empty<string>());
        var rightFolders = string.Join(" / ", right.FolderSegments ?? Array.Empty<string>());
        var byFolder = StringComparer.OrdinalIgnoreCase.Compare(leftFolders, rightFolders);
        if (byFolder != 0)
        {
            return byFolder < 0 ? left : right;
        }

        var byName = StringComparer.Ordinal.Compare(left.DisplayName, right.DisplayName);
        if (byName != 0)
        {
            return byName < 0 ? left : right;
        }

        return StringComparer.Ordinal.Compare(left.FolderPath, right.FolderPath) <= 0
            ? left
            : right;
    }

    private static PickerFolder EnsureFolder(PickerFolder root, IReadOnlyList<string>? segments)
    {
        var node = root;
        if (segments is null)
        {
            return node;
        }

        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment))
            {
                continue;
            }

            var child = node.Folders.FirstOrDefault(folder =>
                string.Equals(folder.Name, segment, StringComparison.OrdinalIgnoreCase));
            if (child is null)
            {
                var path = node.Segments
                    .Concat(new[] { segment })
                    .ToArray();
                child = new PickerFolder
                {
                    Name = segment,
                    FullPath = string.Join(" / ", path),
                    Segments = path,
                    Parent = node,
                };
                node.Folders.Add(child);
            }

            node = child;
        }

        return node;
    }

    private static void SortFolder(PickerFolder folder)
    {
        folder.Folders.Sort((left, right) =>
        {
            var byName = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return byName != 0 ? byName : StringComparer.Ordinal.Compare(left.Name, right.Name);
        });

        SortEntries(folder);

        foreach (var child in folder.Folders)
        {
            SortFolder(child);
        }
    }

    private static void SortEntries(PickerFolder folder)
    {
        folder.Entries.Sort((left, right) =>
        {
            var byLabel = StringComparer.OrdinalIgnoreCase.Compare(left.DisplayLabel, right.DisplayLabel);
            return byLabel != 0
                ? byLabel
                : StringComparer.Ordinal.Compare(left.Name ?? string.Empty, right.Name ?? string.Empty);
        });
    }
}

public sealed class CharacterSelectionChangedEventArgs : EventArgs
{
    public CharacterSelectionChangedEventArgs(string? name)
    {
        Name = name;
    }

    public string? Name { get; }
}

public partial class CharacterPicker : UserControl
{
    private const double NotchPixels = 56;
    private const double EaseFactor = 0.35;
    private const double MaxPerTick = 24;
    private const double SettleEpsilon = 0.75;

    private readonly DispatcherTimer _scrollTimer;

    private IReadOnlyList<CharacterEntry> _characters = Array.Empty<CharacterEntry>();
    private PickerFolder _root;
    private PickerFolder _current;
    private PickerEntry? _selectedEntry;
    private string? _selectedName;
    private double _scrollTarget;
    private double _scrollCurrent;
    private bool _scrollTimerRunning;

    public CharacterPicker()
    {
        InitializeComponent();

        _root = CharacterTreeBuilder.Build(Array.Empty<CharacterEntry>(), null);
        _current = _root;

        _scrollTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(15),
        };
        _scrollTimer.Tick += ScrollTimer_Tick;

        PopupControl.PlacementTarget = Toggle;
        PopupControl.CustomPopupPlacementCallback = PlacePopup;

        UpdateToggleText();
    }

    public string? SelectedName => _selectedName;

    public string SelectedPathLabel => _selectedEntry is null
        ? string.Empty
        : PathLabel(_selectedEntry.FolderSegments);

    public object? MonitorTag { get; set; }

    public event EventHandler<CharacterSelectionChangedEventArgs>? SelectionChanged;

    internal bool IsPopupOpen => PopupControl.IsOpen;

    public void SetChoices(IEnumerable<CharacterEntry> characters, string? assignedName)
    {
        _characters = characters?.ToList() ?? new List<CharacterEntry>();
        _selectedName = NormalizeName(assignedName);
        _root = CharacterTreeBuilder.Build(_characters, _selectedName);
        _selectedEntry = FindEntry(_root, _selectedName);

        if (_selectedEntry is null && _selectedName is not null)
        {
            _selectedEntry = AddMissingEntry(_selectedName);
        }

        UpdateToggleText();

        if (PopupControl.IsOpen)
        {
            Navigate(ResolveCommittedFolder(), focus: false);
        }
    }

    public void SetSelectedSilently(string? name)
    {
        _selectedName = NormalizeName(name);

        if (_selectedName is null)
        {
            _root.Entries.RemoveAll(entry => entry.IsMissing);
            _selectedEntry = null;

            if (PopupControl.IsOpen)
            {
                RebuildRows();
            }
        }
        else
        {
            _selectedEntry = FindEntry(_root, _selectedName);

            if (_selectedEntry is null)
            {
                _selectedEntry = AddMissingEntry(_selectedName);
            }
        }

        UpdateToggleText();
    }

    public void Open()
    {
        if (!IsLoaded)
        {
            return;
        }

        PrepareOpen();
        Toggle.IsChecked = true;
        PopupControl.IsOpen = true;
    }

    public void ClosePopup()
    {
        StopScrollAndSync();

        if (PopupControl.IsOpen)
        {
            PopupControl.IsOpen = false;
        }

        Toggle.IsChecked = false;
    }

    private void PrepareOpen()
    {
        StopScrollAndSync();
        Navigate(ResolveCommittedFolder(), focus: false);
    }

    private void Navigate(PickerFolder? folder, bool focus)
    {
        _current = folder ?? _root;
        StopScrollAndSync();
        RebuildBreadcrumbs();
        RebuildRows();

        var committed = ItemList.Items
            .OfType<PickerListRow>()
            .FirstOrDefault(row => row.IsCommitted);

        if (committed is not null)
        {
            ItemList.SelectedItem = committed;
            ItemList.ScrollIntoView(committed);
        }
        else
        {
            ItemList.SelectedIndex = -1;
        }

        if (focus)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusList));
        }
    }

    private void FocusList()
    {
        if (PopupControl.IsOpen && ItemList.IsVisible)
        {
            ItemList.Focus();
        }
    }

    private void RebuildRows()
    {
        var rows = new List<PickerListRow>
        {
            new(
                PickerRowKind.None,
                "None",
                "No character",
                Folder: null,
                Entry: null,
                IsCommitted: _selectedName is null),
        };

        if (ReferenceEquals(_current, _root))
        {
            foreach (var missing in _root.Entries.Where(entry => entry.IsMissing))
            {
                rows.Add(CreateEntryRow(missing));
            }
        }

        foreach (var folder in _current.Folders)
        {
            rows.Add(new PickerListRow(
                PickerRowKind.Folder,
                folder.Name,
                DescribeFolder(folder),
                folder,
                Entry: null));
        }

        foreach (var entry in _current.Entries)
        {
            if (entry.IsMissing && ReferenceEquals(_current, _root))
            {
                continue;
            }

            rows.Add(CreateEntryRow(entry));
        }

        ItemList.ItemsSource = rows;
        EmptyHint.Visibility = _characters.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HintText.Text = _characters.Count == 0
            ? "Library is empty · choose a folder in Settings"
            : "Wheel to scroll · Enter to choose · Esc to close";
    }

    private PickerListRow CreateEntryRow(PickerEntry entry)
    {
        var committed = _selectedName is not null
                        && string.Equals(entry.Name, _selectedName, StringComparison.Ordinal);

        return new PickerListRow(
            PickerRowKind.Character,
            entry.DisplayLabel,
            entry.IsMissing ? "Missing character" : PathLabel(entry.FolderSegments),
            Folder: null,
            entry,
            committed);
    }

    private void RebuildBreadcrumbs()
    {
        BackButton.IsEnabled = _current.Parent is not null;
        BreadcrumbPanel.Children.Clear();

        var chain = new List<PickerFolder>();
        for (var node = _current; node is not null; node = node.Parent)
        {
            chain.Add(node);
        }

        chain.Reverse();

        foreach (var folder in chain)
        {
            var chip = new Button
            {
                Content = string.IsNullOrEmpty(folder.Name) ? "Library" : folder.Name,
                Style = (Style)FindResource("BreadcrumbChip"),
                Tag = folder,
                Margin = new Thickness(0, 0, 2, 0),
            };

            if (ReferenceEquals(folder, _current))
            {
                chip.FontWeight = FontWeights.SemiBold;
                chip.Foreground = Solid("#FF00FF");
            }

            chip.Click += BreadcrumbChip_Click;
            BreadcrumbPanel.Children.Add(chip);

            if (!ReferenceEquals(folder, _current))
            {
                BreadcrumbPanel.Children.Add(new TextBlock
                {
                    Text = "›",
                    Foreground = Solid("#00FF00"),
                    FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 2, 0),
                });
            }
        }

        Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() => BreadcrumbScroller.ScrollToHorizontalOffset(
                BreadcrumbScroller.ScrollableWidth)));
    }

    private void UpdateToggleText()
    {
        if (SelectionText is null || PathText is null)
        {
            return;
        }

        if (_selectedEntry is null)
        {
            SelectionText.Text = "None";
            PathText.Text = string.Empty;
            PathText.ToolTip = null;
            Toggle.ToolTip = "No character";
            AutomationProperties.SetName(Toggle, "Character for monitor: None");
            return;
        }

        var path = PathLabel(_selectedEntry.FolderSegments);
        SelectionText.Text = _selectedEntry.DisplayLabel;
        PathText.Text = path;
        PathText.ToolTip = _selectedEntry.ToolTipText;
        Toggle.ToolTip = _selectedEntry.ToolTipText;
        AutomationProperties.SetName(
            Toggle,
            "Character for monitor: " + _selectedEntry.DisplayLabel + ", " + path);
    }

    private PickerEntry AddMissingEntry(string name)
    {
        var existing = _root.Entries.FirstOrDefault(entry =>
            entry.IsMissing && string.Equals(entry.Name, name, StringComparison.Ordinal));
        if (existing is not null)
        {
            return existing;
        }

        var entry = new PickerEntry(
            name,
            name,
            HasImages: false,
            IsMissing: true,
            Array.Empty<string>());
        _root.Entries.Add(entry);
        SortRootEntries();

        if (PopupControl.IsOpen)
        {
            RebuildRows();
        }

        return entry;
    }

    private void SortRootEntries()
    {
        _root.Entries.Sort((left, right) =>
        {
            var byLabel = StringComparer.OrdinalIgnoreCase.Compare(left.DisplayLabel, right.DisplayLabel);
            return byLabel != 0
                ? byLabel
                : StringComparer.Ordinal.Compare(left.Name ?? string.Empty, right.Name ?? string.Empty);
        });
    }

    private PickerFolder ResolveCommittedFolder()
    {
        if (_selectedEntry is null)
        {
            return _root;
        }

        return FindFolder(_root, _selectedEntry.FolderSegments) ?? _root;
    }

    private static PickerFolder? FindFolder(PickerFolder root, IReadOnlyList<string>? segments)
    {
        if (segments is null || segments.Count == 0)
        {
            return root;
        }

        var node = root;
        foreach (var segment in segments)
        {
            var child = node.Folders.FirstOrDefault(folder =>
                string.Equals(folder.Name, segment, StringComparison.OrdinalIgnoreCase));
            if (child is null)
            {
                return null;
            }

            node = child;
        }

        return node;
    }

    private static PickerEntry? FindEntry(PickerFolder folder, string? name)
    {
        if (name is null)
        {
            return null;
        }

        foreach (var entry in folder.Entries)
        {
            if (string.Equals(entry.Name, name, StringComparison.Ordinal))
            {
                return entry;
            }
        }

        foreach (var child in folder.Folders)
        {
            var found = FindEntry(child, name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string? NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var trimmed = name.Trim();
        return string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    private static string DescribeFolder(PickerFolder folder)
    {
        var characters = folder.Entries.Count(entry => !entry.IsMissing);
        var folders = folder.Folders.Count;
        if (characters == 0 && folders == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (characters > 0)
        {
            parts.Add(characters == 1 ? "1 character" : $"{characters} characters");
        }
        if (folders > 0)
        {
            parts.Add(folders == 1 ? "1 folder" : $"{folders} folders");
        }
        return string.Join(" · ", parts);
    }

    private static string PathLabel(IReadOnlyList<string>? segments)
    {
        if (segments is null || segments.Count == 0)
        {
            return "Library root";
        }

        return string.Join(" / ", segments);
    }

    private void CommitSelection(string? name)
    {
        SetSelectedSilently(name);
        ClosePopup();
        Toggle.Focus();
        SelectionChanged?.Invoke(this, new CharacterSelectionChangedEventArgs(_selectedName));
    }

    private void ActivateRow(PickerListRow row)
    {
        switch (row.Kind)
        {
            case PickerRowKind.None:
                CommitSelection(null);
                break;
            case PickerRowKind.Folder when row.Folder is not null:
                Navigate(row.Folder, focus: true);
                break;
            case PickerRowKind.Character when row.Entry is not null:
                CommitSelection(row.Entry.Name);
                break;
        }
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (Toggle.IsChecked == true)
        {
            PrepareOpen();
            PopupControl.IsOpen = true;
        }
        else
        {
            PopupControl.IsOpen = false;
        }
    }

    private void Toggle_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space or Key.Down)
        {
            if (!PopupControl.IsOpen)
            {
                PrepareOpen();
                Toggle.IsChecked = true;
                PopupControl.IsOpen = true;
            }
            else if (e.Key is Key.Enter or Key.Space)
            {
                ClosePopup();
            }

            e.Handled = true;
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current.Parent is { } parent)
        {
            Navigate(parent, focus: true);
        }
    }

    private void NoneButton_Click(object sender, RoutedEventArgs e)
    {
        CommitSelection(null);
    }

    private void BreadcrumbChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PickerFolder folder })
        {
            Navigate(folder, focus: true);
        }
    }

    private void ItemList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        StopScrollAndSync();
    }

    private void ItemList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(ItemList, source) is ListBoxItem
            {
                DataContext: PickerListRow row,
            })
        {
            ActivateRow(row);
            e.Handled = true;
        }
    }

    private void ItemList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        StopScrollAndSync();
    }

    private void ItemList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                if (ItemList.SelectedItem is PickerListRow row)
                {
                    ActivateRow(row);
                    e.Handled = true;
                }

                break;
            case Key.Right:
                if (ItemList.SelectedItem is PickerListRow { Kind: PickerRowKind.Folder, Folder: { } folder })
                {
                    Navigate(folder, focus: true);
                    e.Handled = true;
                }

                break;
            case Key.Left:
            case Key.Back:
                if (_current.Parent is { } parent)
                {
                    Navigate(parent, focus: true);
                    e.Handled = true;
                }

                break;
            case Key.Escape:
                ClosePopup();
                Toggle.Focus();
                e.Handled = true;
                break;
            case Key.Up:
            case Key.Down:
            case Key.PageUp:
            case Key.PageDown:
            case Key.Home:
            case Key.End:
                StopScrollAndSync();
                break;
        }
    }

    private void PopupContent_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ClosePopup();
            Toggle.Focus();
            e.Handled = true;
        }
    }

    private void Popup_Opened(object? sender, EventArgs e)
    {
        StopScrollAndSync();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!PopupControl.IsOpen)
            {
                return;
            }

            var committed = ItemList.Items
                .OfType<PickerListRow>()
                .FirstOrDefault(row => row.IsCommitted);
            if (committed is not null)
            {
                ItemList.SelectedItem = committed;
                ItemList.ScrollIntoView(committed);
            }
            else if (ItemList.Items.Count > 0)
            {
                ItemList.SelectedIndex = 0;
            }

            FocusList();
        }));
    }

    private void Popup_Closed(object? sender, EventArgs e)
    {
        StopScrollAndSync();
        Toggle.IsChecked = false;
    }

    private void CharacterPicker_Unloaded(object sender, RoutedEventArgs e)
    {
        StopScrollAndSync();
        ClosePopup();
    }

    private void PopupContent_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;

        if (!PopupControl.IsOpen)
        {
            return;
        }

        var viewer = GetScrollViewer();
        if (viewer is null || !viewer.IsLoaded || viewer.ScrollableHeight <= 0)
        {
            return;
        }

        if (!_scrollTimerRunning)
        {
            _scrollCurrent = viewer.VerticalOffset;
            _scrollTarget = _scrollCurrent;
        }

        var pixels = -(e.Delta / 120.0) * NotchPixels;
        _scrollTarget = Math.Clamp(
            _scrollTarget + pixels,
            _scrollCurrent - 200,
            _scrollCurrent + 200);
        _scrollTarget = Math.Clamp(_scrollTarget, 0, viewer.ScrollableHeight);

        if (!_scrollTimer.IsEnabled)
        {
            _scrollTimer.Start();
            _scrollTimerRunning = true;
        }
    }

    private void ScrollTimer_Tick(object? sender, EventArgs e)
    {
        var viewer = GetScrollViewer();
        if (viewer is null || !PopupControl.IsOpen)
        {
            StopScrollAndSync();
            return;
        }

        _scrollTarget = Math.Clamp(_scrollTarget, 0, viewer.ScrollableHeight);

        var delta = Math.Clamp(
            (_scrollTarget - _scrollCurrent) * EaseFactor,
            -MaxPerTick,
            MaxPerTick);
        _scrollCurrent += delta;
        viewer.ScrollToVerticalOffset(_scrollCurrent);

        if (Math.Abs(_scrollTarget - _scrollCurrent) <= SettleEpsilon)
        {
            _scrollCurrent = _scrollTarget;
            viewer.ScrollToVerticalOffset(_scrollCurrent);
            _scrollTimer.Stop();
            _scrollTimerRunning = false;
        }
    }

    private void StopScrollAndSync()
    {
        _scrollTimer.Stop();
        _scrollTimerRunning = false;

        var viewer = GetScrollViewer();
        if (viewer is not null && viewer.IsLoaded)
        {
            _scrollCurrent = viewer.VerticalOffset;
            _scrollTarget = _scrollCurrent;
        }
        else
        {
            _scrollCurrent = 0;
            _scrollTarget = 0;
        }
    }

    private ScrollViewer? GetScrollViewer()
    {
        return ItemList.Template?.FindName("PART_ScrollViewer", ItemList) as ScrollViewer;
    }

    private static Brush Solid(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private CustomPopupPlacement[] PlacePopup(Size popupSize, Size targetSize, Point offset)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(Toggle);
            var targetTopLeft = Toggle.PointToScreen(new Point(0, 0));
            var screen = WinForms.Screen.FromPoint(
                new System.Drawing.Point((int)targetTopLeft.X, (int)targetTopLeft.Y));
            var workArea = screen.WorkingArea;

            var targetHeight = targetSize.Height * dpi.DpiScaleY;
            var popupHeight = popupSize.Height * dpi.DpiScaleY;
            var popupWidth = popupSize.Width * dpi.DpiScaleX;

            var fitsBelow = targetTopLeft.Y + targetHeight + popupHeight <= workArea.Bottom;
            var fitsAbove = targetTopLeft.Y - popupHeight >= workArea.Top;
            var y = fitsBelow || !fitsAbove
                ? targetHeight + 2
                : -(popupHeight + 2);

            var left = targetTopLeft.X;
            if (left + popupWidth > workArea.Right)
            {
                left = workArea.Right - popupWidth;
            }

            if (left < workArea.Left)
            {
                left = workArea.Left;
            }

            var x = left - targetTopLeft.X;

            var chosen = new CustomPopupPlacement(
                new Point(x / dpi.DpiScaleX, y / dpi.DpiScaleY),
                PopupPrimaryAxis.None);
            var alternate = new CustomPopupPlacement(
                new Point(
                    x / dpi.DpiScaleX,
                    (fitsBelow || !fitsAbove
                        ? -(popupHeight + 2)
                        : targetHeight + 2) / dpi.DpiScaleY),
                PopupPrimaryAxis.None);

            return new[] { chosen, alternate };
        }
        catch
        {
            return new[]
            {
                new CustomPopupPlacement(
                    new Point(0, targetSize.Height + 2),
                    PopupPrimaryAxis.None),
            };
        }
    }
}
