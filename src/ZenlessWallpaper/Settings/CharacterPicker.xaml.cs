using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ZenlessWallpaper.Models;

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
    IReadOnlyList<string> FolderSegments,
    IReadOnlyList<string>? MissingArtwork = null)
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
            string status;
            if (IsMissing)
            {
                status = "Missing from the current library";
            }
            else if (!HasImages)
            {
                status = "No character artwork (image-c0 / image-c3 / image-c6) found";
            }
            else if (MissingArtwork is { Count: > 0 })
            {
                status = "Character artwork found; missing " +
                    string.Join(", ", MissingArtwork);
            }
            else
            {
                status = "Character artwork found (image-c0, image-c3, image-c6)";
            }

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
    bool IsCommitted = false)
{
    public bool IsMissing => Entry?.IsMissing ?? false;

    public bool HasImages => Entry?.HasImages ?? true;

    public bool HasIncompleteArtwork => !IsMissing && HasImages && (Entry?.MissingArtwork is { Count: > 0 });

    public string StatusLabel => IsMissing
        ? "Missing"
        : !HasImages
            ? "No image"
            : HasIncompleteArtwork
                ? "Incomplete artwork set"
                : string.Empty;
}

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
                character.FolderSegments ?? Array.Empty<string>(),
                character.MissingArtwork));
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

    internal static PickerFolder? FindFolder(
        PickerFolder root,
        IReadOnlyList<string>? segments)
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

    internal static PickerEntry? FindEntry(PickerFolder folder, string? name)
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

    internal static string? NormalizeName(string? name)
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

    internal static string DescribeFolder(PickerFolder folder)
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

    internal static string PathLabel(IReadOnlyList<string>? segments)
    {
        if (segments is null || segments.Count == 0)
        {
            return "Library root";
        }

        return string.Join(" / ", segments);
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

/// <summary>
/// Inline character pill. It only shows the current selection; choosing a
/// character happens in the modal <see cref="CharacterBrowserWindow"/>, shown
/// through <see cref="ModalHost"/> so the host can dim and blur itself.
/// </summary>
public partial class CharacterPicker : UserControl
{
    public static readonly DependencyProperty HasAssignedCharacterProperty = DependencyProperty.Register(
        nameof(HasAssignedCharacter),
        typeof(bool),
        typeof(CharacterPicker),
        new PropertyMetadata(false));

    private IReadOnlyList<CharacterEntry> _characters = Array.Empty<CharacterEntry>();
    private PickerFolder _root;
    private PickerEntry? _selectedEntry;
    private string? _selectedName;
    private CharacterBrowserWindow? _activeBrowser;

    public CharacterPicker()
    {
        InitializeComponent();

        _root = CharacterTreeBuilder.Build(Array.Empty<CharacterEntry>(), null);

        UpdateToggleText();
    }

    /// <summary>True while a real character (not "None") owns this picker.</summary>
    public bool HasAssignedCharacter => (bool)GetValue(HasAssignedCharacterProperty);

    public string? SelectedName => _selectedName;

    public string SelectedPathLabel => _selectedEntry is null
        ? string.Empty
        : CharacterTreeBuilder.PathLabel(_selectedEntry.FolderSegments);

    public object? MonitorTag { get; set; }

    /// <summary>Shown in the browser header subtitle ("Display 1 · 24 characters").</summary>
    public string MonitorDisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Host-supplied modal presenter. The settings window dims/blurs itself and
    /// then calls <see cref="Window.ShowDialog"/>; returning null means the user
    /// dismissed the dialog. Falls back to a plain ShowDialog when unset.
    /// </summary>
    internal Func<Window, bool?>? ModalHost { get; set; }

    public event EventHandler<CharacterSelectionChangedEventArgs>? SelectionChanged;

    internal bool IsPopupOpen => _activeBrowser is not null;

    public void SetChoices(IEnumerable<CharacterEntry> characters, string? assignedName)
    {
        _characters = characters?.ToList() ?? new List<CharacterEntry>();
        _selectedName = CharacterTreeBuilder.NormalizeName(assignedName);
        _root = CharacterTreeBuilder.Build(_characters, _selectedName);
        _selectedEntry = CharacterTreeBuilder.FindEntry(_root, _selectedName);

        if (_selectedEntry is null && _selectedName is not null)
        {
            _selectedEntry = AddMissingEntry(_selectedName);
        }

        UpdateToggleText();
    }

    public void SetSelectedSilently(string? name)
    {
        _selectedName = CharacterTreeBuilder.NormalizeName(name);

        if (_selectedName is null)
        {
            _root.Entries.RemoveAll(entry => entry.IsMissing);
            _selectedEntry = null;
        }
        else
        {
            _selectedEntry = CharacterTreeBuilder.FindEntry(_root, _selectedName);

            if (_selectedEntry is null)
            {
                _selectedEntry = AddMissingEntry(_selectedName);
            }
        }

        UpdateToggleText();
    }

    public void Open()
    {
        if (!IsLoaded || _activeBrowser is not null)
        {
            return;
        }

        var browser = new CharacterBrowserWindow(
            _root,
            _characters.Count,
            _selectedName,
            MonitorDisplayName);

        browser.SelectionCommitted += (_, e) => CommitSelection(e.Name);

        try
        {
            _activeBrowser = browser;
            Toggle.IsChecked = true;

            if (ModalHost is { } host)
            {
                host(browser);
            }
            else
            {
                browser.ShowDialog();
            }
        }
        finally
        {
            _activeBrowser = null;
            ClearToggleSelection();

            // WPF can hand focus back to the toggle asynchronously after
            // ShowDialog returns (owner activation). Clear it once more, but only
            // while no other browser has opened in the meantime.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_activeBrowser is null)
                {
                    ClearToggleSelection();
                }
            }));
        }
    }

    public void ClosePopup()
    {
        if (_activeBrowser is { } browser)
        {
            _activeBrowser = null;
            browser.Close();
        }

        ClearToggleSelection();
    }

    /// <summary>
    /// Drops the toggle's own checked/hover ring once the browser closes. Focus
    /// is deliberately not returned to the toggle: the accent ring would stay
    /// lit even though the modal is gone.
    /// </summary>
    private void ClearToggleSelection()
    {
        Toggle.IsChecked = false;

        if (Toggle.IsKeyboardFocusWithin)
        {
            Keyboard.ClearFocus();
        }

        if (FocusManager.GetFocusScope(Toggle) is { } scope
            && Equals(FocusManager.GetFocusedElement(scope), Toggle))
        {
            FocusManager.SetFocusedElement(scope, null);
        }
    }

    private void UpdateToggleText()
    {
        if (SelectionText is null || PathText is null)
        {
            return;
        }

        SetValue(HasAssignedCharacterProperty, _selectedEntry is not null);

        if (_selectedEntry is null)
        {
            SelectionText.Text = "None";
            PathText.Text = string.Empty;
            PathText.Visibility = Visibility.Collapsed;
            PathText.ToolTip = null;
            Toggle.ToolTip = "No character";
            AutomationProperties.SetName(Toggle, "Character for monitor: None");
            UpdateStatusBadge(null);
            return;
        }

        var path = CharacterTreeBuilder.PathLabel(_selectedEntry.FolderSegments);
        SelectionText.Text = _selectedEntry.DisplayName;
        PathText.Text = path;
        PathText.Visibility = string.IsNullOrEmpty(path)
            ? Visibility.Collapsed
            : Visibility.Visible;
        PathText.ToolTip = _selectedEntry.ToolTipText;
        Toggle.ToolTip = _selectedEntry.ToolTipText;
        AutomationProperties.SetName(
            Toggle,
            "Character for monitor: " + _selectedEntry.DisplayName + ", " + path);
        UpdateStatusBadge(_selectedEntry);
    }

    /// <summary>Drives the "Missing" / "No image" chip beside the selected name.</summary>
    private void UpdateStatusBadge(PickerEntry? entry)
    {
        if (CharacterStatusBadge is null || CharacterStatusBadgeText is null)
        {
            return;
        }

        if (entry is null || (!entry.IsMissing && entry.HasImages))
        {
            CharacterStatusBadge.Visibility = Visibility.Collapsed;
            return;
        }

        CharacterStatusBadge.Visibility = Visibility.Visible;

        if (entry.IsMissing)
        {
            CharacterStatusBadgeText.Text = "Missing";
            CharacterStatusBadge.BorderBrush = Resource("Brush.Accent3.Highlight");
            CharacterStatusBadge.Background = Solid(0x26, 0xC0, 0x1C, 0x00);
            CharacterStatusBadgeText.Foreground = Resource("Brush.Accent3.Highlight");
        }
        else
        {
            CharacterStatusBadgeText.Text = "No image";
            CharacterStatusBadge.BorderBrush = Resource("Brush.Accent1");
            CharacterStatusBadge.Background = Solid(0x20, 0xF7, 0xAA, 0x32);
            CharacterStatusBadgeText.Foreground = Resource("Brush.Accent1");
        }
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

    private void CommitSelection(string? name)
    {
        var previous = _selectedName;
        SetSelectedSilently(name);

        if (!string.Equals(previous, _selectedName, StringComparison.Ordinal))
        {
            SelectionChanged?.Invoke(this, new CharacterSelectionChangedEventArgs(_selectedName));
        }
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        // Re-entry is impossible while the modal is up (the owner is disabled),
        // but keep the checked visual stable if an Activate ever loops.
        if (_activeBrowser is not null)
        {
            Toggle.IsChecked = true;
            return;
        }

        Open();
    }

    private void Toggle_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space or Key.Down)
        {
            e.Handled = true;
            Open();
        }
    }

    private void CharacterPicker_Unloaded(object sender, RoutedEventArgs e)
    {
        ClosePopup();
    }

    private Brush Resource(string key) => (Brush)FindResource(key);

    private static SolidColorBrush Solid(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
