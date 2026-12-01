using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Services;
using ZenlessWallpaper.Settings;
using ShapePath = System.Windows.Shapes.Path;

namespace ZenlessWallpaper.Tests;

public sealed class CharacterPickerTests
{
    private static readonly FieldInfo BrowserCurrentField = typeof(CharacterBrowserWindow)
        .GetField("_current", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CharacterBrowserWindow).FullName, "_current");

    private static readonly FieldInfo BrowserCommittedNameField = typeof(CharacterBrowserWindow)
        .GetField("_committedName", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CharacterBrowserWindow).FullName, "_committedName");

    private static readonly FieldInfo BrowserPressedRowField = typeof(CharacterBrowserWindow)
        .GetField("_pressedRow", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(CharacterBrowserWindow).FullName, "_pressedRow");

    private static readonly MethodInfo MouseChangeMouseOverMethod = typeof(MouseDevice)
        .GetMethod("ChangeMouseOver", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(MouseDevice).FullName, "ChangeMouseOver");

    private static readonly MethodInfo PickerClearToggleSelectionMethod = typeof(CharacterPicker)
        .GetMethod("ClearToggleSelection", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(CharacterPicker).FullName, "ClearToggleSelection");

    private static readonly MethodInfo BrowserActivateRowMethod = typeof(CharacterBrowserWindow)
        .GetMethod("ActivateRow", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(typeof(CharacterBrowserWindow).FullName, "ActivateRow");

    private static CharacterEntry MakeCharacter(
        string name,
        bool hasImages = true,
        IReadOnlyList<string>? folderSegments = null,
        IReadOnlyList<string>? missingArtwork = null,
        string? displayName = null)
    {
        var segments = folderSegments ?? Array.Empty<string>();
        return new CharacterEntry(
            Name: name,
            BaseImagePath: hasImages ? $@"C:\lib\{name}\image-c0.png" : null,
            RevealImagePath: hasImages ? $@"C:\lib\{name}\image-c3.png" : null,
            FolderPath: $@"C:\lib\{name}",
            DisplayName: displayName ?? name,
            Faction: segments.Count > 0 ? segments[^1] : string.Empty,
            HasImages: hasImages)
        {
            C6ImagePath = hasImages && (missingArtwork is null || !missingArtwork.Contains("image-c6.png"))
                ? $@"C:\lib\{name}\image-c6.png"
                : null,
            FolderSegments = segments,
            HasBaseImage = hasImages && (missingArtwork is null || !missingArtwork.Contains("image-c0.png")),
            HasRevealImage = hasImages && (missingArtwork is null || !missingArtwork.Contains("image-c3.png")),
            HasC6Image = hasImages && (missingArtwork is null || !missingArtwork.Contains("image-c6.png")),
            MissingArtwork = missingArtwork ?? Array.Empty<string>(),
        };
    }

    private static MonitorInfo MakeMonitor(string deviceName, string friendlyName, bool isPrimary) =>
        new()
        {
            DeviceName = deviceName,
            FriendlyName = friendlyName,
            Bounds = new PixelRect(0, 0, 1920, 1080),
            WorkArea = new PixelRect(0, 0, 1920, 1080),
            DpiX = 96,
            DpiY = 96,
            IsPrimary = isPrimary,
        };

    private static void DrainDispatcherIdle()
    {
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
    }

    private static Window CreateOffscreenHostWindow(UIElement content)
    {
        var host = new Window
        {
            Content = content,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            Width = 420,
            Height = 140,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        host.Show();
        host.UpdateLayout();
        DrainDispatcherIdle();
        return host;
    }

    private static void ShowBrowserOffscreen(CharacterBrowserWindow browser)
    {
        browser.WindowStartupLocation = WindowStartupLocation.Manual;
        browser.Left = -10000;
        browser.Top = -10000;
        browser.ShowActivated = false;
        browser.ShowInTaskbar = false;
        browser.Show();
        browser.UpdateLayout();
        DrainDispatcherIdle();
    }

    private static KeyEventArgs RaisePreviewKeyDown(Visual root, UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(target)
            ?? PresentationSource.FromVisual(root)
            ?? throw new InvalidOperationException("Target has no PresentationSource.");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static MouseButtonEventArgs RaisePreviewMouseButton(
        UIElement target,
        RoutedEvent routedEvent,
        MouseButton button)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button)
        {
            RoutedEvent = routedEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static MouseWheelEventArgs RaisePreviewMouseWheel(UIElement target, int delta)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static ListBoxItem GetRealizedRowContainer(CharacterBrowserWindow browser, PickerListRow row)
    {
        browser.ItemList.ScrollIntoView(row);
        browser.UpdateLayout();
        DrainDispatcherIdle();
        return Assert.IsType<ListBoxItem>(
            browser.ItemList.ItemContainerGenerator.ContainerFromItem(row));
    }

    private static ScrollViewer GetListScrollViewer(CharacterBrowserWindow browser)
    {
        browser.ItemList.ApplyTemplate();
        return Assert.IsType<ScrollViewer>(
            browser.ItemList.Template.FindName("PART_ScrollViewer", browser.ItemList));
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        if (condition())
        {
            return;
        }

        var frame = new DispatcherFrame();
        var pollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(10),
        };
        var deadline = Environment.TickCount64 + timeoutMs;
        pollTimer.Tick += (_, _) =>
        {
            if (condition() || Environment.TickCount64 >= deadline)
            {
                frame.Continue = false;
            }
        };
        pollTimer.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            pollTimer.Stop();
        }
    }

    private static IEnumerable<T> FindVisualAndLogicalDescendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        var visited = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is T match && !ReferenceEquals(current, root))
            {
                yield return match;
            }

            if (current is Visual)
            {
                var count = VisualTreeHelper.GetChildrenCount(current);
                for (var i = count - 1; i >= 0; i--)
                {
                    stack.Push(VisualTreeHelper.GetChild(current, i));
                }
            }

            var logicalChildren = LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>().ToList();
            for (var i = logicalChildren.Count - 1; i >= 0; i--)
            {
                stack.Push(logicalChildren[i]);
            }
        }
    }

    private static bool TriggerConditionReferencesProperty(TriggerBase trigger, DependencyProperty property)
    {
        return trigger switch
        {
            Trigger single => ReferenceEquals(single.Property, property),
            MultiTrigger multi => multi.Conditions.Any(c => ReferenceEquals(c.Property, property)),
            _ => false,
        };
    }

    private static bool HasSetterForTargetAndProperty(TriggerBase trigger, string targetName, DependencyProperty property)
    {
        var setters = trigger switch
        {
            Trigger single => single.Setters,
            MultiTrigger multi => multi.Setters,
            DataTrigger data => data.Setters,
            MultiDataTrigger multiData => multiData.Setters,
            _ => null,
        };

        if (setters is null)
        {
            return false;
        }

        return setters.OfType<Setter>().Any(setter =>
            string.Equals(setter.TargetName, targetName, StringComparison.Ordinal)
            && ReferenceEquals(setter.Property, property));
    }

    private static ControlTemplate GetControlTemplate(Style style)
    {
        for (var current = style; current is not null; current = current.BasedOn)
        {
            var templateSetter = current.Setters
                .OfType<Setter>()
                .FirstOrDefault(s => ReferenceEquals(s.Property, Control.TemplateProperty));
            if (templateSetter?.Value is ControlTemplate template)
            {
                return template;
            }
        }

        throw new InvalidOperationException("Style does not define a ControlTemplate.");
    }

    private static void AssertTransparentBrush(Brush? brush, string description)
    {
        if (brush is null)
        {
            return;
        }

        var solid = Assert.IsType<SolidColorBrush>(brush);
        Assert.True(solid.Color.A == 0, $"{description} must be transparent but was {solid.Color}.");
    }

    private static PickerFolder GetCurrentFolder(CharacterBrowserWindow browser) =>
        (PickerFolder)(BrowserCurrentField.GetValue(browser)
            ?? throw new InvalidOperationException("CharacterBrowserWindow._current was null."));

    private static string? GetCommittedName(CharacterBrowserWindow browser) =>
        (string?)BrowserCommittedNameField.GetValue(browser);

    // 1. PickerListRow status badges

    [Fact]
    public void PickerListRow_CompleteArtwork_HasEmptyStatusAndNotIncomplete()
    {
        var entry = new PickerEntry(
            Name: "Ellen",
            DisplayName: "Ellen Joe",
            HasImages: true,
            IsMissing: false,
            FolderSegments: new[] { "Victoria Housekeeping" },
            MissingArtwork: Array.Empty<string>());

        var row = new PickerListRow(
            PickerRowKind.Character,
            entry.DisplayName,
            "Victoria Housekeeping",
            Folder: null,
            Entry: entry);

        Assert.False(row.IsMissing);
        Assert.True(row.HasImages);
        Assert.False(row.HasIncompleteArtwork);
        Assert.Equal(string.Empty, row.StatusLabel);
    }

    [Fact]
    public void PickerListRow_PartialArtwork_HasIncompleteArtworkAndExpectedStatus()
    {
        var entry = new PickerEntry(
            Name: "Anby",
            DisplayName: "Anby Demara",
            HasImages: true,
            IsMissing: false,
            FolderSegments: new[] { "Cunning Hares" },
            MissingArtwork: new[] { "image-c3.png" });

        var row = new PickerListRow(
            PickerRowKind.Character,
            entry.DisplayName,
            "Cunning Hares",
            Folder: null,
            Entry: entry);

        Assert.False(row.IsMissing);
        Assert.True(row.HasImages);
        Assert.True(row.HasIncompleteArtwork);
        Assert.Equal("Incomplete artwork set", row.StatusLabel);
    }

    [Fact]
    public void PickerListRow_NoImages_HasNoImageStatusAndNotIncomplete()
    {
        var entry = new PickerEntry(
            Name: "Corin",
            DisplayName: "Corin Wickes",
            HasImages: false,
            IsMissing: false,
            FolderSegments: new[] { "Victoria Housekeeping" },
            MissingArtwork: new[] { "image-c0.png", "image-c3.png", "image-c6.png" });

        var row = new PickerListRow(
            PickerRowKind.Character,
            entry.DisplayName,
            "Victoria Housekeeping",
            Folder: null,
            Entry: entry);

        Assert.False(row.IsMissing);
        Assert.False(row.HasImages);
        Assert.False(row.HasIncompleteArtwork);
        Assert.Equal("No image", row.StatusLabel);
    }

    [Fact]
    public void PickerListRow_MissingCharacter_HasMissingStatusAndNotIncomplete()
    {
        var entry = new PickerEntry(
            Name: "Ghost",
            DisplayName: "Ghost",
            HasImages: false,
            IsMissing: true,
            FolderSegments: Array.Empty<string>(),
            MissingArtwork: new[] { "image-c3.png" });

        var row = new PickerListRow(
            PickerRowKind.Character,
            entry.DisplayName,
            "Missing character",
            Folder: null,
            Entry: entry);

        Assert.True(row.IsMissing);
        Assert.False(row.HasIncompleteArtwork);
        Assert.Equal("Missing", row.StatusLabel);
    }

    [Fact]
    public void PickerListRow_FolderAndNoneRows_HaveEmptyStatusAndNotIncomplete()
    {
        var folder = new PickerFolder { Name = "Section 6", FullPath = "Section 6" };
        var folderRow = new PickerListRow(
            PickerRowKind.Folder,
            "Section 6",
            "2 characters",
            Folder: folder,
            Entry: null);

        var noneRow = new PickerListRow(
            PickerRowKind.None,
            "None",
            "No character",
            Folder: null,
            Entry: null,
            IsCommitted: true);

        Assert.False(folderRow.HasIncompleteArtwork);
        Assert.Equal(string.Empty, folderRow.StatusLabel);
        Assert.False(noneRow.HasIncompleteArtwork);
        Assert.Equal(string.Empty, noneRow.StatusLabel);
    }

    // 2. CharacterPicker state & Toggle visual/focus properties

    [Fact]
    public void CharacterPicker_SetChoicesAndSetSelectedSilently_UpdatesStatePathAndStatusBadge()
    {
        StaWpfHost.Run(() =>
        {
            var picker = new CharacterPicker();
            var selectionChangedCount = 0;
            picker.SelectionChanged += (_, _) => selectionChangedCount++;

            var choices = new[]
            {
                MakeCharacter(
                    "Ellen",
                    hasImages: true,
                    folderSegments: new[] { "Victoria Housekeeping" },
                    displayName: "Ellen Joe"),
                MakeCharacter(
                    "Anby",
                    hasImages: true,
                    folderSegments: new[] { "Cunning Hares" },
                    missingArtwork: new[] { "image-c3.png" },
                    displayName: "Anby Demara"),
                MakeCharacter(
                    "Corin",
                    hasImages: false,
                    folderSegments: new[] { "Victoria Housekeeping" },
                    displayName: "Corin Wickes"),
                MakeCharacter(
                    "Miyabi",
                    hasImages: true,
                    folderSegments: Array.Empty<string>(),
                    displayName: "Hoshimi Miyabi"),
            };

            picker.SetChoices(choices, null);
            Assert.Null(picker.SelectedName);
            Assert.False(picker.HasAssignedCharacter);
            Assert.Equal("None", picker.SelectionText.Text);
            Assert.Equal(string.Empty, picker.PathText.Text);
            Assert.Equal(Visibility.Collapsed, picker.PathText.Visibility);
            Assert.Equal(Visibility.Collapsed, picker.CharacterStatusBadge.Visibility);

            // Valid complete character inside a folder
            picker.SetSelectedSilently("Ellen");
            Assert.Equal("Ellen", picker.SelectedName);
            Assert.True(picker.HasAssignedCharacter);
            Assert.Equal("Ellen Joe", picker.SelectionText.Text);
            Assert.Equal("Victoria Housekeeping", picker.PathText.Text);
            Assert.Equal(Visibility.Visible, picker.PathText.Visibility);
            Assert.Equal(Visibility.Collapsed, picker.CharacterStatusBadge.Visibility);

            // Partial artwork collapses inline badge (complete/partial both valid on pill)
            picker.SetSelectedSilently("Anby");
            Assert.Equal("Anby", picker.SelectedName);
            Assert.True(picker.HasAssignedCharacter);
            Assert.Equal("Anby Demara", picker.SelectionText.Text);
            Assert.Equal("Cunning Hares", picker.PathText.Text);
            Assert.Equal(Visibility.Collapsed, picker.CharacterStatusBadge.Visibility);

            // Root-level valid character shows "Library root"
            picker.SetSelectedSilently("Miyabi");
            Assert.Equal("Miyabi", picker.SelectedName);
            Assert.Equal("Library root", picker.PathText.Text);
            Assert.Equal(Visibility.Visible, picker.PathText.Visibility);
            Assert.Equal(Visibility.Collapsed, picker.CharacterStatusBadge.Visibility);

            // No-image character displays "No image" badge
            picker.SetSelectedSilently("Corin");
            Assert.Equal("Corin", picker.SelectedName);
            Assert.True(picker.HasAssignedCharacter);
            Assert.Equal("Corin Wickes", picker.SelectionText.Text);
            Assert.Equal(Visibility.Visible, picker.CharacterStatusBadge.Visibility);
            Assert.Equal("No image", picker.CharacterStatusBadgeText.Text);

            // Missing character displays "Missing" badge
            picker.SetSelectedSilently("Ghost");
            Assert.Equal("Ghost", picker.SelectedName);
            Assert.True(picker.HasAssignedCharacter);
            Assert.Equal("Ghost", picker.SelectionText.Text);
            Assert.Equal("Library root", picker.PathText.Text);
            Assert.Equal(Visibility.Visible, picker.CharacterStatusBadge.Visibility);
            Assert.Equal("Missing", picker.CharacterStatusBadgeText.Text);

            // Clearing via "None" normalizes to null and collapses badge
            picker.SetSelectedSilently("None");
            Assert.Null(picker.SelectedName);
            Assert.False(picker.HasAssignedCharacter);
            Assert.Equal("None", picker.SelectionText.Text);
            Assert.Equal(Visibility.Collapsed, picker.PathText.Visibility);
            Assert.Equal(Visibility.Collapsed, picker.CharacterStatusBadge.Visibility);

            // SetChoices with missing initial assignment shows "Missing" badge
            picker.SetChoices(choices, "RemovedChar");
            Assert.Equal("RemovedChar", picker.SelectedName);
            Assert.True(picker.HasAssignedCharacter);
            Assert.Equal(Visibility.Visible, picker.CharacterStatusBadge.Visibility);
            Assert.Equal("Missing", picker.CharacterStatusBadgeText.Text);

            Assert.Equal(0, selectionChangedCount);
        });
    }

    [Fact]
    public void CharacterPicker_CaretTriangle_HasNoRenderTransformAndStaysStationary()
    {
        StaWpfHost.Run(() =>
        {
            var picker = new CharacterPicker();
            var host = CreateOffscreenHostWindow(picker);
            try
            {
                var caret = picker.CaretTriangle;
                Assert.True(caret.RenderTransform is null || caret.RenderTransform.Value.IsIdentity);
                Assert.True(caret.LayoutTransform is null || caret.LayoutTransform.Value.IsIdentity);

                Assert.NotNull(caret.Style);
                foreach (var trigger in caret.Style.Triggers)
                {
                    Assert.False(
                        HasSetterForTargetAndProperty(trigger, caret.Name, UIElement.RenderTransformProperty)
                        || (trigger is DataTrigger dt && dt.Setters.OfType<Setter>().Any(s =>
                            ReferenceEquals(s.Property, UIElement.RenderTransformProperty)
                            || ReferenceEquals(s.Property, FrameworkElement.LayoutTransformProperty))));
                }

                picker.Toggle.IsChecked = true;
                picker.Toggle.Focus();
                Keyboard.Focus(picker.Toggle);
                DrainDispatcherIdle();

                Assert.True(caret.RenderTransform is null || caret.RenderTransform.Value.IsIdentity);
                Assert.True(caret.LayoutTransform is null || caret.LayoutTransform.Value.IsIdentity);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void CharacterPicker_ClearToggleSelection_ClearsCheckedFocusAndFocusAccentRingOpacity()
    {
        StaWpfHost.Run(() =>
        {
            var picker = new CharacterPicker();
            var host = CreateOffscreenHostWindow(picker);
            try
            {
                picker.Toggle.ApplyTemplate();
                var focusAccentRing = Assert.IsType<Border>(
                    picker.Toggle.Template.FindName("FocusAccentRing", picker.Toggle));

                Assert.Equal(0.0, focusAccentRing.Opacity);

                picker.Toggle.IsChecked = true;
                picker.Toggle.Focus();
                Keyboard.Focus(picker.Toggle);
                DrainDispatcherIdle();

                Assert.True(picker.Toggle.IsChecked);
                Assert.True(picker.Toggle.IsKeyboardFocusWithin);
                Assert.Equal(1.0, focusAccentRing.Opacity);

                PickerClearToggleSelectionMethod.Invoke(picker, null);
                DrainDispatcherIdle();

                Assert.False(picker.Toggle.IsChecked);
                Assert.False(picker.Toggle.IsKeyboardFocusWithin);
                Assert.Equal(0.0, focusAccentRing.Opacity);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void CharacterPicker_Open_WithModalHost_CommitsSelectionAndClearsToggleOnReturn()
    {
        StaWpfHost.Run(() =>
        {
            var picker = new CharacterPicker
            {
                MonitorDisplayName = "Display 1",
            };
            picker.SetChoices(
                new[]
                {
                    MakeCharacter("Ellen", hasImages: true, folderSegments: new[] { "Victoria Housekeeping" }),
                },
                null);

            var host = CreateOffscreenHostWindow(picker);
            try
            {
                picker.Toggle.ApplyTemplate();
                var focusAccentRing = Assert.IsType<Border>(
                    picker.Toggle.Template.FindName("FocusAccentRing", picker.Toggle));

                var committedEvents = new List<string?>();
                picker.SelectionChanged += (_, e) => committedEvents.Add(e.Name);

                picker.Toggle.Focus();
                Keyboard.Focus(picker.Toggle);
                DrainDispatcherIdle();

                var modalInvoked = false;
                picker.ModalHost = modal =>
                {
                    modalInvoked = true;
                    var browser = Assert.IsType<CharacterBrowserWindow>(modal);
                    Assert.True(picker.IsPopupOpen);
                    Assert.True(picker.Toggle.IsChecked);
                    Assert.Equal(1.0, focusAccentRing.Opacity);

                    ShowBrowserOffscreen(browser);
                    try
                    {
                        var folderRow = browser.ItemList.Items
                            .OfType<PickerListRow>()
                            .Single(r => r.Kind == PickerRowKind.Folder && r.Title == "Victoria Housekeeping");
                        browser.ItemList.SelectedItem = folderRow;
                        RaisePreviewKeyDown(browser, browser.ItemList, Key.Enter);
                        DrainDispatcherIdle();

                        var ellenRow = browser.ItemList.Items
                            .OfType<PickerListRow>()
                            .Single(r => r.Kind == PickerRowKind.Character && r.Title == "Ellen");
                        browser.ItemList.SelectedItem = ellenRow;
                        RaisePreviewKeyDown(browser, browser.ItemList, Key.Enter);
                        DrainDispatcherIdle();

                        // Committed immediately while browser stays open
                        Assert.True(browser.IsLoaded);
                        Assert.Equal("Ellen", picker.SelectedName);
                        Assert.Equal(new string?[] { "Ellen" }, committedEvents);
                    }
                    finally
                    {
                        browser.Close();
                    }

                    return false;
                };

                picker.Open();
                DrainDispatcherIdle();

                Assert.True(modalInvoked);
                Assert.False(picker.IsPopupOpen);
                Assert.False(picker.Toggle.IsChecked);
                Assert.False(picker.Toggle.IsKeyboardFocusWithin);
                Assert.Equal(0.0, focusAccentRing.Opacity);
            }
            finally
            {
                host.Close();
            }
        });
    }

    // 3. CharacterBrowserWindow behavior

    [Fact]
    public void CharacterBrowserWindow_InitialFolderResolution_HeaderSubtitle_AndNoneRowWithoutCommittedBar()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby", folderSegments: new[] { "Cunning Hares", "Subgroup" }),
                MakeCharacter("Ellen", folderSegments: new[] { "Victoria Housekeeping" }),
                MakeCharacter("Miyabi", folderSegments: Array.Empty<string>()),
            };
            var root = CharacterTreeBuilder.Build(characters, "Anby");

            var browser = new CharacterBrowserWindow(root, characters.Length, "Anby", "Display 1");
            ShowBrowserOffscreen(browser);
            try
            {
                Assert.Equal("Display 1 · 3 characters", browser.HeaderSubtitleText.Text);
                Assert.Null(browser.FindName("CommittedBar"));
                Assert.DoesNotContain(
                    FindVisualAndLogicalDescendants<FrameworkElement>(browser),
                    el => string.Equals(el.Name, "CommittedBar", StringComparison.Ordinal));

                var current = GetCurrentFolder(browser);
                Assert.Equal("Subgroup", current.Name);
                Assert.Equal(new[] { "Cunning Hares", "Subgroup" }, current.Segments);

                var rows = browser.ItemList.Items.OfType<PickerListRow>().ToList();
                Assert.Equal(2, rows.Count);
                Assert.Equal(PickerRowKind.None, rows[0].Kind);
                Assert.Equal("None", rows[0].Title);
                Assert.False(rows[0].IsCommitted);

                var selected = Assert.IsType<PickerListRow>(browser.ItemList.SelectedItem);
                Assert.Equal("Anby", selected.Title);
                Assert.True(selected.IsCommitted);
            }
            finally
            {
                browser.Close();
            }

            // Verify singular, blank monitor name, and empty library subtitle variants
            var singleBrowser = new CharacterBrowserWindow(
                CharacterTreeBuilder.Build(new[] { MakeCharacter("Miyabi") }, null),
                totalCharacters: 1,
                selectedName: null,
                monitorDisplayName: string.Empty);
            try
            {
                Assert.Equal("1 character in library", singleBrowser.HeaderSubtitleText.Text);
                var singleRows = singleBrowser.ItemList.Items.OfType<PickerListRow>().ToList();
                Assert.Equal(PickerRowKind.None, singleRows[0].Kind);
                Assert.True(singleRows[0].IsCommitted);
                Assert.Same(singleRows[0], singleBrowser.ItemList.SelectedItem);
            }
            finally
            {
                singleBrowser.Close();
            }

            var emptyBrowser = new CharacterBrowserWindow(
                CharacterTreeBuilder.Build(Array.Empty<CharacterEntry>(), null),
                totalCharacters: 0,
                selectedName: null,
                monitorDisplayName: "Display 1");
            try
            {
                Assert.Equal("Library is empty", emptyBrowser.HeaderSubtitleText.Text);
                Assert.Equal(Visibility.Visible, emptyBrowser.EmptyHint.Visibility);
                var emptyRows = emptyBrowser.ItemList.Items.OfType<PickerListRow>().ToList();
                Assert.Single(emptyRows);
                Assert.Equal(PickerRowKind.None, emptyRows[0].Kind);
            }
            finally
            {
                emptyBrowser.Close();
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_NavigatingToFolderWithoutCommittedRow_LeavesListUnselected_AndEnterDoesNothing()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby", folderSegments: new[] { "Cunning Hares" }),
                MakeCharacter("Ellen", folderSegments: new[] { "Victoria Housekeeping" }),
            };
            var root = CharacterTreeBuilder.Build(characters, "Ellen");

            var browser = new CharacterBrowserWindow(root, characters.Length, "Ellen", "Display 1");
            var committed = new List<string?>();
            browser.SelectionCommitted += (_, e) => committed.Add(e.Name);

            ShowBrowserOffscreen(browser);
            try
            {
                // Opening lands in the committed character's folder with it selected.
                Assert.Equal("Victoria Housekeeping", GetCurrentFolder(browser).Name);
                var selected = Assert.IsType<PickerListRow>(browser.ItemList.SelectedItem);
                Assert.Equal("Ellen", selected.Title);
                Assert.True(selected.IsCommitted);

                // Clicking the Library breadcrumb goes to the root, which holds no
                // committed row: selection must stay empty instead of highlighting None.
                var libraryCrumb = Assert.IsType<Button>(browser.BreadcrumbPanel.Children[0]);
                Assert.Equal("Library", libraryCrumb.Content);
                libraryCrumb.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                DrainDispatcherIdle();

                Assert.Same(root, GetCurrentFolder(browser));
                var rootRows = browser.ItemList.Items.OfType<PickerListRow>().ToList();
                Assert.Equal(PickerRowKind.None, rootRows[0].Kind);
                Assert.False(rootRows[0].IsCommitted);
                Assert.DoesNotContain(rootRows, row => row.IsCommitted);
                Assert.Null(browser.ItemList.SelectedItem);
                Assert.Equal(-1, browser.ItemList.SelectedIndex);

                // Enter with no selection must not commit; the committed name is unchanged.
                var enterArgs = RaisePreviewKeyDown(browser, browser.ItemList, Key.Enter);
                DrainDispatcherIdle();

                Assert.False(enterArgs.Handled);
                Assert.Empty(committed);
                Assert.Equal("Ellen", GetCommittedName(browser));

                // Entering a faction that does not contain the committed character
                // also leaves the list unselected.
                var cunningRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Folder && r.Title == "Cunning Hares");
                BrowserActivateRowMethod.Invoke(browser, new object[] { cunningRow });
                DrainDispatcherIdle();

                Assert.Equal("Cunning Hares", GetCurrentFolder(browser).Name);
                var cunningRows = browser.ItemList.Items.OfType<PickerListRow>().ToList();
                Assert.Equal(PickerRowKind.None, cunningRows[0].Kind);
                Assert.False(cunningRows[0].IsCommitted);
                Assert.DoesNotContain(cunningRows, row => row.IsCommitted);
                Assert.Null(browser.ItemList.SelectedItem);
                Assert.Equal(-1, browser.ItemList.SelectedIndex);
                Assert.Empty(committed);
                Assert.Equal("Ellen", GetCommittedName(browser));

                // Returning to the committed character's folder selects its row again.
                browser.BackButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                DrainDispatcherIdle();
                var victoriaRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Folder && r.Title == "Victoria Housekeeping");
                BrowserActivateRowMethod.Invoke(browser, new object[] { victoriaRow });
                DrainDispatcherIdle();

                var reenteredSelection = Assert.IsType<PickerListRow>(browser.ItemList.SelectedItem);
                Assert.Equal("Ellen", reenteredSelection.Title);
                Assert.True(reenteredSelection.IsCommitted);
                Assert.Empty(committed);
                Assert.Equal("Ellen", GetCommittedName(browser));
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_OpeningWithNullCommittedName_StillSelectsCommittedNoneRow()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby", folderSegments: new[] { "Cunning Hares" }),
            };
            var root = CharacterTreeBuilder.Build(characters, null);

            var browser = new CharacterBrowserWindow(root, characters.Length, null, "Display 1");
            ShowBrowserOffscreen(browser);
            try
            {
                Assert.Same(root, GetCurrentFolder(browser));
                var rows = browser.ItemList.Items.OfType<PickerListRow>().ToList();
                var noneRow = rows[0];
                Assert.Equal(PickerRowKind.None, noneRow.Kind);
                Assert.True(noneRow.IsCommitted);
                Assert.Same(noneRow, browser.ItemList.SelectedItem);
                Assert.Equal(0, browser.ItemList.SelectedIndex);
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_ActivateOrEnter_RaisesSelectionCommitted_KeepsWindowOpen_AndUpdatesCommittedAcrossNavigation()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby", folderSegments: new[] { "Cunning Hares", "Subgroup" }),
                MakeCharacter("Billy", folderSegments: new[] { "Cunning Hares", "Subgroup" }),
                MakeCharacter("Ellen", folderSegments: new[] { "Victoria Housekeeping" }),
            };
            var root = CharacterTreeBuilder.Build(characters, "Anby");

            var browser = new CharacterBrowserWindow(root, characters.Length, "Anby", "Display 1");
            var committed = new List<string?>();
            browser.SelectionCommitted += (_, e) => committed.Add(e.Name);

            ShowBrowserOffscreen(browser);
            try
            {
                var subgroup = GetCurrentFolder(browser);
                Assert.Equal("Subgroup", subgroup.Name);

                // Select Billy via Enter -> raises SelectionCommitted, keeps window open, updates _committedName
                var billyRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Character && r.Title == "Billy");
                browser.ItemList.SelectedItem = billyRow;
                var enterArgs = RaisePreviewKeyDown(browser, browser.ItemList, Key.Enter);
                DrainDispatcherIdle();

                Assert.True(enterArgs.Handled);
                Assert.Equal(new string?[] { "Billy" }, committed);
                Assert.Equal("Billy", GetCommittedName(browser));
                Assert.True(browser.IsLoaded);
                Assert.True(browser.IsVisible);

                // NavigateUp re-selects the exited "Subgroup" folder
                var leftArgs = RaisePreviewKeyDown(browser, browser.ItemList, Key.Left);
                DrainDispatcherIdle();

                Assert.True(leftArgs.Handled);
                Assert.Equal("Cunning Hares", GetCurrentFolder(browser).Name);
                var reselectedFolder = Assert.IsType<PickerListRow>(browser.ItemList.SelectedItem);
                Assert.Equal(PickerRowKind.Folder, reselectedFolder.Kind);
                Assert.Same(subgroup, reselectedFolder.Folder);

                // Navigate back into "Subgroup" -> Billy should now be marked IsCommitted and initially selected
                var rightArgs = RaisePreviewKeyDown(browser, browser.ItemList, Key.Right);
                DrainDispatcherIdle();

                Assert.True(rightArgs.Handled);
                Assert.Same(subgroup, GetCurrentFolder(browser));
                var committedRowAfterReenter = Assert.IsType<PickerListRow>(browser.ItemList.SelectedItem);
                Assert.Equal("Billy", committedRowAfterReenter.Title);
                Assert.True(committedRowAfterReenter.IsCommitted);

                // Activate None row via ActivateRow -> raises SelectionCommitted(null) and keeps window open
                var noneRow = browser.ItemList.Items.OfType<PickerListRow>().First();
                Assert.Equal(PickerRowKind.None, noneRow.Kind);
                BrowserActivateRowMethod.Invoke(browser, new object[] { noneRow });
                DrainDispatcherIdle();

                Assert.Equal(new string?[] { "Billy", null }, committed);
                Assert.Null(GetCommittedName(browser));
                Assert.True(browser.IsLoaded);
                Assert.True(browser.IsVisible);

                // Navigate up then back in -> None row is committed & selected
                RaisePreviewKeyDown(browser, browser.ItemList, Key.Back);
                DrainDispatcherIdle();
                RaisePreviewKeyDown(browser, browser.ItemList, Key.Right);
                DrainDispatcherIdle();

                var noneAfterReenter = Assert.IsType<PickerListRow>(browser.ItemList.SelectedItem);
                Assert.Equal(PickerRowKind.None, noneAfterReenter.Kind);
                Assert.True(noneAfterReenter.IsCommitted);

                // Escape closes the window
                var escArgs = RaisePreviewKeyDown(browser, browser.ItemList, Key.Escape);
                DrainDispatcherIdle();
                Assert.True(escArgs.Handled);
                Assert.False(browser.IsLoaded);
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_BackButtonBreadcrumbsAndCloseButton_WorkAndMatchContract()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby", folderSegments: new[] { "Cunning Hares", "Subgroup" }),
            };
            var root = CharacterTreeBuilder.Build(characters, null);

            var browser = new CharacterBrowserWindow(root, characters.Length, null, "Display 1");
            ShowBrowserOffscreen(browser);
            try
            {
                // CloseButton checks
                Assert.True(browser.CloseButton.IsCancel);
                Assert.Same(browser.FindResource("TripleSlantedButton"), browser.CloseButton.Style);

                // At root: BackButton disabled, single "Library" crumb with no separators
                Assert.False(browser.BackButton.IsEnabled);
                Assert.Single(browser.BreadcrumbPanel.Children);
                var rootCrumb = Assert.IsType<Button>(browser.BreadcrumbPanel.Children[0]);
                Assert.Equal("Library", rootCrumb.Content);

                // Enter Cunning Hares -> Subgroup
                var cunningRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Folder && r.Title == "Cunning Hares");
                BrowserActivateRowMethod.Invoke(browser, new object[] { cunningRow });
                DrainDispatcherIdle();

                var subgroupRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Folder && r.Title == "Subgroup");
                BrowserActivateRowMethod.Invoke(browser, new object[] { subgroupRow });
                DrainDispatcherIdle();

                Assert.True(browser.BackButton.IsEnabled);
                var children = browser.BreadcrumbPanel.Children.Cast<UIElement>().ToList();
                Assert.Equal(5, children.Count);
                Assert.Equal("Library", Assert.IsType<Button>(children[0]).Content);
                var sep1 = Assert.IsType<ShapePath>(children[1]);
                Assert.Equal("Cunning Hares", Assert.IsType<Button>(children[2]).Content);
                var sep2 = Assert.IsType<ShapePath>(children[3]);
                Assert.Equal("Subgroup", Assert.IsType<Button>(children[4]).Content);

                foreach (var separator in new[] { sep1, sep2 })
                {
                    Assert.Equal(PenLineJoin.Round, separator.StrokeLineJoin);
                    Assert.Equal(2.0, separator.StrokeThickness);
                    Assert.False(separator.IsHitTestVisible);
                    Assert.NotNull(separator.Data);
                    Assert.False(separator.Data.Bounds.IsEmpty);
                }

                // Clicking "Cunning Hares" breadcrumb navigates back one level
                Assert.IsType<Button>(children[2]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                DrainDispatcherIdle();
                Assert.Equal("Cunning Hares", GetCurrentFolder(browser).Name);
                Assert.True(browser.BackButton.IsEnabled);
                Assert.Equal(3, browser.BreadcrumbPanel.Children.Count);

                // Clicking BackButton returns to root and disables BackButton
                browser.BackButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                DrainDispatcherIdle();
                Assert.Same(root, GetCurrentFolder(browser));
                Assert.False(browser.BackButton.IsEnabled);
                Assert.Single(browser.BreadcrumbPanel.Children);
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_PickerItemStyleAndPickerChipButton_HaveNoHoverBackgroundSetters()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby", folderSegments: new[] { "Cunning Hares" }),
                MakeCharacter("Miyabi"),
            };
            var root = CharacterTreeBuilder.Build(characters, null);

            var browser = new CharacterBrowserWindow(root, characters.Length, null, "Display 1");
            ShowBrowserOffscreen(browser);
            try
            {
                var itemStyle = Assert.IsType<Style>(browser.FindResource("PickerItemStyle"));
                var itemTemplate = GetControlTemplate(itemStyle);
                foreach (var trigger in itemTemplate.Triggers)
                {
                    if (TriggerConditionReferencesProperty(trigger, UIElement.IsMouseOverProperty))
                    {
                        Assert.False(
                            HasSetterForTargetAndProperty(trigger, "ItemBorder", Border.BackgroundProperty),
                            "PickerItemStyle must not set ItemBorder.Background on IsMouseOver.");
                    }
                }

                // Realized unselected vs selected ListBoxItem check
                var unselectedRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Folder);
                var selectedRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.None);

                var unselectedContainer = Assert.IsType<ListBoxItem>(
                    browser.ItemList.ItemContainerGenerator.ContainerFromItem(unselectedRow));
                var selectedContainer = Assert.IsType<ListBoxItem>(
                    browser.ItemList.ItemContainerGenerator.ContainerFromItem(selectedRow));

                Assert.False(unselectedContainer.IsSelected);
                Assert.True(selectedContainer.IsSelected);

                var unselectedBorder = Assert.IsType<Border>(
                    unselectedContainer.Template.FindName("ItemBorder", unselectedContainer));
                var selectedBorder = Assert.IsType<Border>(
                    selectedContainer.Template.FindName("ItemBorder", selectedContainer));

                Assert.Same(Brushes.Transparent, unselectedBorder.Background);
                Assert.NotSame(Brushes.Transparent, selectedBorder.Background);

                // Chip button styles (base and derived breadcrumb chips)
                foreach (var chipKey in new[] { "PickerChipButton", "BreadcrumbChip", "BreadcrumbChipActive" })
                {
                    var chipStyle = Assert.IsType<Style>(browser.FindResource(chipKey));
                    var chipTemplate = GetControlTemplate(chipStyle);
                    foreach (var trigger in chipTemplate.Triggers)
                    {
                        if (TriggerConditionReferencesProperty(trigger, UIElement.IsMouseOverProperty))
                        {
                            Assert.False(
                                HasSetterForTargetAndProperty(trigger, "ChipBorder", Border.BackgroundProperty),
                                $"{chipKey} must not set ChipBorder.Background on IsMouseOver.");
                        }
                    }
                }
            }
            finally
            {
                browser.Close();
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_BackButtonAndBreadcrumbChips_RenderNoBorder()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby", folderSegments: new[] { "Cunning Hares", "Subgroup" }),
            };
            var root = CharacterTreeBuilder.Build(characters, null);

            var browser = new CharacterBrowserWindow(root, characters.Length, null, "Display 1");
            ShowBrowserOffscreen(browser);
            try
            {
                var cunningRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Folder && r.Title == "Cunning Hares");
                BrowserActivateRowMethod.Invoke(browser, new object[] { cunningRow });
                DrainDispatcherIdle();

                var subgroupRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Folder && r.Title == "Subgroup");
                BrowserActivateRowMethod.Invoke(browser, new object[] { subgroupRow });
                browser.UpdateLayout();
                DrainDispatcherIdle();

                browser.BackButton.ApplyTemplate();
                var backBorder = Assert.IsType<Border>(
                    browser.BackButton.Template.FindName("ChipBorder", browser.BackButton));
                Assert.Equal(new Thickness(0), backBorder.BorderThickness);
                AssertTransparentBrush(backBorder.BorderBrush, "Back button ChipBorder.BorderBrush");

                var crumbs = browser.BreadcrumbPanel.Children.OfType<Button>().ToList();
                Assert.Equal(3, crumbs.Count);
                Assert.Equal("Library", crumbs[0].Content);
                Assert.Equal("Cunning Hares", crumbs[1].Content);
                Assert.Equal("Subgroup", crumbs[2].Content);
                Assert.Same(browser.FindResource("BreadcrumbChipActive"), crumbs[2].Style);

                foreach (var crumb in crumbs)
                {
                    crumb.ApplyTemplate();
                    var chipBorder = Assert.IsType<Border>(
                        crumb.Template.FindName("ChipBorder", crumb));
                    Assert.Equal(new Thickness(0), chipBorder.BorderThickness);
                    AssertTransparentBrush(
                        chipBorder.BorderBrush,
                        $"breadcrumb \"{crumb.Content}\" ChipBorder.BorderBrush");
                }
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    // 4. SettingsWindow integration

    [Fact]
    public void SettingsWindow_BuildMonitorRow_WiresCharacterPickerWithModalHostDisplayNameAndNoPlaceholderBackground()
    {
        StaWpfHost.Run(() =>
        {
            var monitors = new[]
            {
                MakeMonitor(@"\\.\DISPLAY1", "Primary OLED", isPrimary: true),
                MakeMonitor(@"\\.\DISPLAY2", "Side IPS", isPrimary: false),
            };
            var characters = new[]
            {
                MakeCharacter("Ellen", folderSegments: new[] { "Victoria Housekeeping" }),
            };

            var config = new AppConfig();
            config.Assignments[monitors[0].DeviceName] = "Ellen";
            var effectiveConfig = config.Clone();

            var window = new SettingsWindow(
                config,
                characters,
                monitors,
                (_, _) => characters,
                () => monitors,
                (snapshot, _, _, _) =>
                {
                    effectiveConfig = snapshot.Clone();
                    return Task.FromResult(new ApplyOutcome(true, null));
                },
                () => effectiveConfig,
                persisted => effectiveConfig = persisted.Clone());

            try
            {
                var pickers = FindVisualAndLogicalDescendants<CharacterPicker>(window.MonitorPanel).ToList();
                Assert.Equal(2, pickers.Count);

                Func<Window, bool?> expectedModalHost = window.ShowOwnedModal;
                for (var i = 0; i < monitors.Length; i++)
                {
                    var picker = pickers[i];
                    Assert.Equal(monitors[i].DisplayName, picker.MonitorDisplayName);
                    Assert.NotNull(picker.ModalHost);
                    Assert.Equal(expectedModalHost, picker.ModalHost);

                    picker.Toggle.ApplyTemplate();
                    var innerSurface = Assert.IsType<Border>(
                        picker.Toggle.Template.FindName("InnerSurface", picker.Toggle));
                    Assert.IsType<DrawingBrush>(innerSurface.Background);
                }

                Assert.Equal("Ellen", pickers[0].SelectedName);
                Assert.Null(pickers[1].SelectedName);

                var placeholderColor = Color.FromRgb(0x00, 0x50, 0xA0);
                foreach (var element in FindVisualAndLogicalDescendants<DependencyObject>(window.MonitorPanel))
                {
                    var bg = element switch
                    {
                        Border border => border.Background,
                        Panel panel => panel.Background,
                        Control control => control.Background,
                        _ => null,
                    };

                    if (bg is SolidColorBrush solid)
                    {
                        Assert.NotEqual(placeholderColor, solid.Color);
                    }
                }
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    // 5. Review-fix regressions: mouse-up safety, breadcrumb wheel routing, ShowOwnedModal scrim/toggle reset

    [Fact]
    public void CharacterBrowserWindow_MouseUpWithoutMatchingMouseDown_DoesNotCommitSelection()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby"),
                MakeCharacter("Ellen", folderSegments: new[] { "Victoria Housekeeping" }),
            };
            var root = CharacterTreeBuilder.Build(characters, null);

            var browser = new CharacterBrowserWindow(root, characters.Length, null, "Display 1");
            var committed = new List<string?>();
            browser.SelectionCommitted += (_, e) => committed.Add(e.Name);

            ShowBrowserOffscreen(browser);
            try
            {
                var noneRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.None);
                var anbyRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Character && r.Title == "Anby");

                var noneContainer = GetRealizedRowContainer(browser, noneRow);
                var anbyContainer = GetRealizedRowContainer(browser, anbyRow);

                // Stray mouse-up with no preceding mouse-down
                var strayUp = RaisePreviewMouseButton(
                    anbyContainer,
                    Mouse.PreviewMouseUpEvent,
                    MouseButton.Left);
                DrainDispatcherIdle();

                Assert.False(strayUp.Handled);
                Assert.Empty(committed);
                Assert.Null(GetCommittedName(browser));

                // Left mouse-down on one row, mouse-up on a different row
                RaisePreviewMouseButton(
                    noneContainer,
                    Mouse.PreviewMouseDownEvent,
                    MouseButton.Left);
                var mismatchedUp = RaisePreviewMouseButton(
                    anbyContainer,
                    Mouse.PreviewMouseUpEvent,
                    MouseButton.Left);
                DrainDispatcherIdle();

                Assert.False(mismatchedUp.Handled);
                Assert.Empty(committed);
                Assert.Null(GetCommittedName(browser));

                // Non-left mouse-down on the same row followed by left mouse-up
                RaisePreviewMouseButton(
                    anbyContainer,
                    Mouse.PreviewMouseDownEvent,
                    MouseButton.Right);
                var nonLeftDownUp = RaisePreviewMouseButton(
                    anbyContainer,
                    Mouse.PreviewMouseUpEvent,
                    MouseButton.Left);
                DrainDispatcherIdle();

                Assert.False(nonLeftDownUp.Handled);
                Assert.Empty(committed);
                Assert.Null(GetCommittedName(browser));
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_FolderClick_NavigatesClearsPressedRow_AndSubsequentStrayMouseUpOnNoneDoesNotCommit()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Miyabi"),
                MakeCharacter("Ellen", folderSegments: new[] { "Victoria Housekeeping" }),
            };
            var root = CharacterTreeBuilder.Build(characters, "Miyabi");

            var browser = new CharacterBrowserWindow(root, characters.Length, "Miyabi", "Display 1");
            var committed = new List<string?>();
            browser.SelectionCommitted += (_, e) => committed.Add(e.Name);

            ShowBrowserOffscreen(browser);
            try
            {
                var folderRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Folder && r.Title == "Victoria Housekeeping");
                var folderContainer = GetRealizedRowContainer(browser, folderRow);

                RaisePreviewMouseButton(
                    folderContainer,
                    Mouse.PreviewMouseDownEvent,
                    MouseButton.Left);
                var folderUp = RaisePreviewMouseButton(
                    folderContainer,
                    Mouse.PreviewMouseUpEvent,
                    MouseButton.Left);
                DrainDispatcherIdle();

                Assert.True(folderUp.Handled);
                Assert.Equal("Victoria Housekeeping", GetCurrentFolder(browser).Name);
                Assert.Null(BrowserPressedRowField.GetValue(browser));
                Assert.Empty(committed);
                Assert.Equal("Miyabi", GetCommittedName(browser));

                // Subsequent stray mouse-up on row 0 ("None") in the new folder must not commit None
                var noneRow = browser.ItemList.Items.OfType<PickerListRow>().First();
                Assert.Equal(PickerRowKind.None, noneRow.Kind);
                var noneContainer = GetRealizedRowContainer(browser, noneRow);

                var strayNoneUp = RaisePreviewMouseButton(
                    noneContainer,
                    Mouse.PreviewMouseUpEvent,
                    MouseButton.Left);
                DrainDispatcherIdle();

                Assert.False(strayNoneUp.Handled);
                Assert.Empty(committed);
                Assert.Equal("Miyabi", GetCommittedName(browser));

                // Even if mouse-down started on row 0 before navigating back up, Navigate clears _pressedRow
                RaisePreviewMouseButton(
                    noneContainer,
                    Mouse.PreviewMouseDownEvent,
                    MouseButton.Left);
                Assert.Same(noneRow, BrowserPressedRowField.GetValue(browser));

                RaisePreviewKeyDown(browser, browser.ItemList, Key.Left);
                DrainDispatcherIdle();

                Assert.Same(root, GetCurrentFolder(browser));
                Assert.Null(BrowserPressedRowField.GetValue(browser));

                var rootNoneRow = browser.ItemList.Items.OfType<PickerListRow>().First();
                var rootNoneContainer = GetRealizedRowContainer(browser, rootNoneRow);
                var rootNoneUp = RaisePreviewMouseButton(
                    rootNoneContainer,
                    Mouse.PreviewMouseUpEvent,
                    MouseButton.Left);
                DrainDispatcherIdle();

                Assert.False(rootNoneUp.Handled);
                Assert.Empty(committed);
                Assert.Equal("Miyabi", GetCommittedName(browser));
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_MatchingLeftClickOnCharacterRow_CommitsAndKeepsWindowOpen()
    {
        StaWpfHost.Run(() =>
        {
            var characters = new[]
            {
                MakeCharacter("Anby"),
                MakeCharacter("Miyabi"),
            };
            var root = CharacterTreeBuilder.Build(characters, null);

            var browser = new CharacterBrowserWindow(root, characters.Length, null, "Display 1");
            var committed = new List<string?>();
            browser.SelectionCommitted += (_, e) => committed.Add(e.Name);

            ShowBrowserOffscreen(browser);
            try
            {
                var miyabiRow = browser.ItemList.Items.OfType<PickerListRow>()
                    .Single(r => r.Kind == PickerRowKind.Character && r.Title == "Miyabi");
                var miyabiContainer = GetRealizedRowContainer(browser, miyabiRow);

                RaisePreviewMouseButton(
                    miyabiContainer,
                    Mouse.PreviewMouseDownEvent,
                    MouseButton.Left);
                var upArgs = RaisePreviewMouseButton(
                    miyabiContainer,
                    Mouse.PreviewMouseUpEvent,
                    MouseButton.Left);
                DrainDispatcherIdle();

                Assert.True(upArgs.Handled);
                Assert.Equal(new string?[] { "Miyabi" }, committed);
                Assert.Equal("Miyabi", GetCommittedName(browser));
                Assert.Same(miyabiRow, browser.ItemList.SelectedItem);
                Assert.True(browser.IsLoaded);
                Assert.True(browser.IsVisible);
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    [Fact]
    public void CharacterBrowserWindow_WindowPreviewMouseWheel_OverBreadcrumbScrollerWithOverflow_ScrollsBreadcrumbsHorizontally()
    {
        StaWpfHost.Run(() =>
        {
            var deepFolders = new[]
            {
                "Faction Alpha Long Name",
                "Division Beta Long Name",
                "Squad Gamma Long Name",
                "Unit Delta Long Name",
                "Team Epsilon Long Name",
            };
            var characters = Enumerable.Range(1, 15)
                .Select(i => MakeCharacter($"Agent{i:D2}", folderSegments: deepFolders))
                .ToArray();
            var root = CharacterTreeBuilder.Build(characters, "Agent01");

            var browser = new CharacterBrowserWindow(root, characters.Length, "Agent01", "Display 1");
            ShowBrowserOffscreen(browser);
            try
            {
                var itemViewer = GetListScrollViewer(browser);
                Assert.True(browser.BreadcrumbScroller.ScrollableWidth > 0.0);
                Assert.True(itemViewer.ScrollableHeight > 0.0);

                browser.BreadcrumbScroller.ScrollToHorizontalOffset(0.0);
                itemViewer.ScrollToVerticalOffset(0.0);
                browser.UpdateLayout();
                DrainDispatcherIdle();

                Assert.Equal(0.0, browser.BreadcrumbScroller.HorizontalOffset);
                Assert.Equal(0.0, itemViewer.VerticalOffset);

                var expectedHorizontal = Math.Min(60.0, browser.BreadcrumbScroller.ScrollableWidth);
                var previousDirectlyOver = Mouse.PrimaryDevice.DirectlyOver;
                MouseChangeMouseOverMethod.Invoke(Mouse.PrimaryDevice, new object?[] { browser.BreadcrumbScroller, 0 });
                try
                {
                    Assert.True(browser.BreadcrumbScroller.IsMouseOver);

                    var wheelArgs = RaisePreviewMouseWheel(browser.BreadcrumbScroller, delta: -120);
                    Assert.True(wheelArgs.Handled);
                    Assert.False(itemViewer.HasAnimatedProperties);
                    Assert.Equal(0.0, itemViewer.VerticalOffset);

                    PumpUntil(() => Math.Abs(browser.BreadcrumbScroller.HorizontalOffset - expectedHorizontal) < 0.01);
                    browser.BreadcrumbScroller.UpdateLayout();
                    DrainDispatcherIdle();

                    Assert.Equal(expectedHorizontal, browser.BreadcrumbScroller.HorizontalOffset, precision: 2);
                    Assert.Equal(0.0, itemViewer.VerticalOffset);
                }
                finally
                {
                    MouseChangeMouseOverMethod.Invoke(Mouse.PrimaryDevice, new object?[] { previousDirectlyOver, 0 });
                }

                // When mouse is not over BreadcrumbScroller, wheel scrolls ItemList vertically instead
                Assert.False(browser.BreadcrumbScroller.IsMouseOver);
                var expectedVertical = Math.Min(60.0, itemViewer.ScrollableHeight);
                var listWheelArgs = RaisePreviewMouseWheel(browser.ItemList, delta: -120);
                Assert.True(listWheelArgs.Handled);

                PumpUntil(() => Math.Abs(itemViewer.VerticalOffset - expectedVertical) < 0.01);
                itemViewer.UpdateLayout();
                DrainDispatcherIdle();

                Assert.Equal(expectedVertical, itemViewer.VerticalOffset, precision: 2);
                Assert.Equal(expectedHorizontal, browser.BreadcrumbScroller.HorizontalOffset, precision: 2);
            }
            finally
            {
                if (browser.IsLoaded)
                {
                    browser.Close();
                }
            }
        });
    }

    [Fact]
    public void SettingsWindow_ShowOwnedModal_UpdatesModalScrimHitTestVisibilityImmediatelyAndResetsToggle()
    {
        StaWpfHost.Run(() =>
        {
            var monitors = new[]
            {
                MakeMonitor(@"\\.\DISPLAY1", "Primary OLED", isPrimary: true),
            };
            var characters = new[]
            {
                MakeCharacter("Ellen", folderSegments: new[] { "Victoria Housekeeping" }),
            };

            var config = new AppConfig();
            var effectiveConfig = config.Clone();

            var window = new SettingsWindow(
                config,
                characters,
                monitors,
                (_, _) => characters,
                () => monitors,
                (snapshot, _, _, _) =>
                {
                    effectiveConfig = snapshot.Clone();
                    return Task.FromResult(new ApplyOutcome(true, null));
                },
                () => effectiveConfig,
                persisted => effectiveConfig = persisted.Clone())
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10000,
                Top = -10000,
                Width = 760,
                Height = 420,
                ShowActivated = false,
                ShowInTaskbar = false,
            };

            window.Show();
            window.UpdateLayout();
            DrainDispatcherIdle();

            try
            {
                var picker = FindVisualAndLogicalDescendants<CharacterPicker>(window.MonitorPanel).Single();
                picker.Toggle.ApplyTemplate();
                var focusAccentRing = Assert.IsType<Border>(
                    picker.Toggle.Template.FindName("FocusAccentRing", picker.Toggle));

                picker.Toggle.Focus();
                Keyboard.Focus(picker.Toggle);
                DrainDispatcherIdle();

                Assert.True(picker.Toggle.IsKeyboardFocusWithin);
                Assert.Equal(1.0, focusAccentRing.Opacity);
                Assert.Equal(Visibility.Collapsed, window.ModalScrim.Visibility);

                var observedWhileOpen = false;
                window.Dispatcher.BeginInvoke(
                    DispatcherPriority.ApplicationIdle,
                    new Action(() =>
                    {
                        var browser = window.OwnedWindows.OfType<CharacterBrowserWindow>().SingleOrDefault();
                        Assert.NotNull(browser);
                        Assert.True(browser.IsVisible);
                        Assert.True(window.ModalScrim.IsHitTestVisible);
                        Assert.Equal(Visibility.Visible, window.ModalScrim.Visibility);
                        Assert.True(picker.Toggle.IsChecked);

                        observedWhileOpen = true;
                        browser.Close();
                    }));

                picker.Open();

                // Immediately upon ShowDialog() returning (before the 150ms fade-out animation finishes):
                // ModalScrim must already stop swallowing input, and Toggle must be unchecked.
                Assert.True(observedWhileOpen);
                Assert.False(window.ModalScrim.IsHitTestVisible);
                Assert.Equal(Visibility.Visible, window.ModalScrim.Visibility);
                Assert.False(picker.Toggle.IsChecked);

                // Pump only Input priority (no 150ms wait) so CharacterPicker's post-ShowDialog focus clear runs.
                window.Dispatcher.Invoke(static () => { }, DispatcherPriority.Input);
                window.UpdateLayout();

                Assert.False(window.ModalScrim.IsHitTestVisible);
                Assert.False(picker.Toggle.IsChecked);
                Assert.False(picker.Toggle.IsKeyboardFocusWithin);
                Assert.Equal(0.0, focusAccentRing.Opacity);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }
}
