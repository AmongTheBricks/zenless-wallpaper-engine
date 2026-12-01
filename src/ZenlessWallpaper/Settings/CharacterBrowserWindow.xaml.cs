using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ZenlessWallpaper.Controls;
using ShapePath = System.Windows.Shapes.Path;

namespace ZenlessWallpaper.Settings;

/// <summary>
/// Modal character browser. The picker toggle opens this window instead of an
/// anchored popup, so the owner window is disabled while a character is chosen
/// and the folder trail/back navigation can live in a stable, centered surface.
/// </summary>
public partial class CharacterBrowserWindow : Window
{
    private readonly PickerFolder _root;
    private readonly int _totalCharacters;
    private string? _committedName;
    private PickerFolder _current;
    private PickerListRow? _pressedRow;

    internal CharacterBrowserWindow(
        PickerFolder root,
        int totalCharacters,
        string? selectedName,
        string monitorDisplayName)
    {
        InitializeComponent();

        _root = root ?? throw new ArgumentNullException(nameof(root));
        _totalCharacters = totalCharacters;
        _committedName = CharacterTreeBuilder.NormalizeName(selectedName);
        _current = ResolveCommittedFolder();

        UpdateHeaderSubtitle(monitorDisplayName);
        Navigate(_current, focus: false);

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusList));
    }

    /// <summary>
    /// Raised as soon as the user activates a row: null for "None", otherwise
    /// the committed character name. The window stays open so a selection can be
    /// made live; closing it keeps whatever was last committed.
    /// </summary>
    public event EventHandler<CharacterSelectionChangedEventArgs>? SelectionCommitted;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        CloseWithResult(false);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        NavigateUp();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var viewer = GetScrollViewer();
        if (viewer is not null && viewer.IsLoaded)
        {
            SmoothScroll.Stop(viewer);
        }

        if (BreadcrumbScroller.IsLoaded)
        {
            SmoothScroll.Stop(BreadcrumbScroller);
        }

        base.OnClosing(e);
    }

    private void Navigate(PickerFolder? folder, bool focus)
    {
        _pressedRow = null;
        _current = folder ?? _root;

        var viewer = GetScrollViewer();
        if (viewer is not null && viewer.IsLoaded)
        {
            SmoothScroll.Stop(viewer);
        }

        RebuildBreadcrumbs();
        RebuildRows();
        SelectInitialRow();

        if (focus)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusList));
        }
    }

    /// <summary>Goes to the parent folder and re-selects the child folder we came from.</summary>
    private void NavigateUp()
    {
        if (_current.Parent is not { } parent)
        {
            return;
        }

        var exited = _current;
        Navigate(parent, focus: true);
        SelectFolderRow(exited);
    }

    private void SelectInitialRow()
    {
        var committed = ItemList.Items
            .OfType<PickerListRow>()
            .FirstOrDefault(row => row.IsCommitted);

        if (committed is not null)
        {
            ItemList.SelectedItem = committed;
            ItemList.ScrollIntoView(committed);
            return;
        }

        // Nothing in this folder is committed: leave the list unselected rather
        // than defaulting to row 0, which is always the "None" row.
        ItemList.SelectedIndex = -1;
    }

    private void SelectFolderRow(PickerFolder folder)
    {
        var row = ItemList.Items
            .OfType<PickerListRow>()
            .FirstOrDefault(candidate =>
                candidate.Kind == PickerRowKind.Folder
                && ReferenceEquals(candidate.Folder, folder));

        if (row is null)
        {
            return;
        }

        ItemList.SelectedItem = row;
        ItemList.ScrollIntoView(row);
    }

    private void FocusList()
    {
        if (ItemList.IsVisible)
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
                IsCommitted: _committedName is null),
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
                CharacterTreeBuilder.DescribeFolder(folder),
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
        EmptyHint.Visibility = _totalCharacters == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        HintText.Text = _totalCharacters == 0
            ? "Library is empty · choose a folder in Settings"
            : ReferenceEquals(_current, _root)
                ? "Enter to choose · Right into folder · Esc to close"
                : "Enter to choose · Left/Backspace back · Esc to close";
    }

    private PickerListRow CreateEntryRow(PickerEntry entry)
    {
        var committed = _committedName is not null
                        && string.Equals(entry.Name, _committedName, StringComparison.Ordinal);

        return new PickerListRow(
            PickerRowKind.Character,
            entry.DisplayName,
            entry.IsMissing
                ? "Missing character"
                : CharacterTreeBuilder.PathLabel(entry.FolderSegments),
            Folder: null,
            entry,
            committed);
    }

    private void UpdateHeaderSubtitle(string monitorDisplayName)
    {
        var count = _totalCharacters;
        if (count == 0)
        {
            HeaderSubtitleText.Text = "Library is empty";
            return;
        }

        var characters = count == 1 ? "1 character" : $"{count} characters";
        HeaderSubtitleText.Text = string.IsNullOrWhiteSpace(monitorDisplayName)
            ? characters + " in library"
            : monitorDisplayName + " · " + characters;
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
            var active = ReferenceEquals(folder, _current);
            var chip = new Button
            {
                Content = string.IsNullOrEmpty(folder.Name) ? "Library" : folder.Name,
                Style = (Style)FindResource(active ? "BreadcrumbChipActive" : "BreadcrumbChip"),
                Tag = folder,
            };

            chip.Click += BreadcrumbChip_Click;
            BreadcrumbPanel.Children.Add(chip);

            if (!active)
            {
                BreadcrumbPanel.Children.Add(CreateBreadcrumbSeparator());
            }
        }

        Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() => BreadcrumbScroller.ScrollToHorizontalOffset(
                BreadcrumbScroller.ScrollableWidth)));
    }

    /// <summary>Rounded right-pointing triangle separator between folder crumbs.</summary>
    private ShapePath CreateBreadcrumbSeparator() => new()
    {
        Data = Geometry.Parse("M 0,0 L 0,6.8 L 4.4,3.4 Z"),
        Fill = (Brush)FindResource("Brush.Text.Passive"),
        Stroke = (Brush)FindResource("Brush.Text.Passive"),
        StrokeThickness = 2.0,
        StrokeLineJoin = PenLineJoin.Round,
        Margin = new Thickness(4, 0, 6, 0),
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
    };

    private void BreadcrumbChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PickerFolder folder })
        {
            Navigate(folder, focus: true);
        }
    }

    private void ActivateRow(PickerListRow row)
    {
        switch (row.Kind)
        {
            case PickerRowKind.None:
                _committedName = null;
                ItemList.SelectedItem = row;
                SelectionCommitted?.Invoke(this, new CharacterSelectionChangedEventArgs(null));
                break;
            case PickerRowKind.Folder when row.Folder is not null:
                Navigate(row.Folder, focus: true);
                break;
            case PickerRowKind.Character when row.Entry is not null:
                _committedName = row.Entry.Name;
                ItemList.SelectedItem = row;
                SelectionCommitted?.Invoke(
                    this,
                    new CharacterSelectionChangedEventArgs(row.Entry.Name));
                break;
        }
    }

    private void CloseWithResult(bool? result)
    {
        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            // Only reachable when the window was not shown as a dialog.
            Close();
        }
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
                if (_current.Parent is not null)
                {
                    NavigateUp();
                    e.Handled = true;
                }

                break;
            case Key.Escape:
                CloseWithResult(false);
                e.Handled = true;
                break;
            case Key.Up:
            case Key.Down:
            case Key.PageUp:
            case Key.PageDown:
            case Key.Home:
            case Key.End:
                // Let the list move the selection, but stop a wheel glide first so
                // the two inputs cannot fight over the scroll offset.
                StopScroll();
                break;
        }
    }

    private void ItemList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        StopScroll();

        if (e.ChangedButton == MouseButton.Left
            && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(ItemList, source) is ListBoxItem
            {
                DataContext: PickerListRow row,
            })
        {
            _pressedRow = row;
        }
        else
        {
            _pressedRow = null;
        }
    }

    private void ItemList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var pressed = _pressedRow;
        _pressedRow = null;

        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(ItemList, source) is ListBoxItem
            {
                DataContext: PickerListRow row,
            })
        {
            // A mouse-up over a different row than the one pressed (or one whose
            // press we never saw, e.g. after navigation rebuilt the list) must not
            // activate anything.
            if (!ReferenceEquals(row, pressed))
            {
                return;
            }

            ActivateRow(row);
            e.Handled = true;
        }
    }

    private void ItemList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        StopScroll();
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;

        if (BreadcrumbScroller.IsMouseOver && BreadcrumbScroller.ScrollableWidth > 0)
        {
            SmoothScroll.ScrollByHorizontal(BreadcrumbScroller, -e.Delta);
            return;
        }

        var viewer = GetScrollViewer();
        if (viewer is null || !viewer.IsLoaded || viewer.ScrollableHeight <= 0)
        {
            return;
        }

        SmoothScroll.ScrollBy(viewer, -e.Delta);
    }

    private void StopScroll()
    {
        var viewer = GetScrollViewer();
        if (viewer is not null && viewer.IsLoaded)
        {
            SmoothScroll.Stop(viewer);
        }
    }

    private ScrollViewer? GetScrollViewer()
    {
        return ItemList.Template?.FindName("PART_ScrollViewer", ItemList) as ScrollViewer;
    }

    private PickerFolder ResolveCommittedFolder()
    {
        if (_committedName is null)
        {
            return _root;
        }

        var entry = CharacterTreeBuilder.FindEntry(_root, _committedName);
        return entry is null
            ? _root
            : CharacterTreeBuilder.FindFolder(_root, entry.FolderSegments) ?? _root;
    }
}
