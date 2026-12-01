using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ZenlessWallpaper.Controls;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Services;
using ZenlessWallpaper.Settings;

namespace ZenlessWallpaper.Tests;

internal static class StaWpfHost
{
    private static readonly object InitLock = new();
    private static readonly object RunLock = new();
    private static Dispatcher? _dispatcher;

    public static void Run(Action action)
    {
        var dispatcher = EnsureDispatcher();
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        lock (RunLock)
        {
            dispatcher.Invoke(action);
        }
    }

    private static Dispatcher EnsureDispatcher()
    {
        lock (InitLock)
        {
            if (_dispatcher is not null)
            {
                return _dispatcher;
            }

            using var ready = new ManualResetEventSlim(false);
            Exception? startupException = null;
            Dispatcher? createdDispatcher = null;

            var thread = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                    {
                        var app = new Application
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown,
                        };
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri(
                                "pack://application:,,,/ZenlessWallpaper;component/Themes/Theme.xaml",
                                UriKind.Absolute),
                        });
                    }

                    createdDispatcher = Dispatcher.CurrentDispatcher;
                }
                catch (Exception ex)
                {
                    startupException = ex;
                }
                finally
                {
                    ready.Set();
                }

                if (startupException is null)
                {
                    Dispatcher.Run();
                }
            })
            {
                IsBackground = true,
                Name = "ZenlessWallpaper.Tests.WpfSta",
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();

            if (startupException is not null)
            {
                throw new InvalidOperationException(
                    "Failed to initialize WPF STA test host.",
                    startupException);
            }

            _dispatcher = createdDispatcher
                ?? throw new InvalidOperationException("WPF STA dispatcher was not created.");
            return _dispatcher;
        }
    }
}

public sealed class SettingsWindowTests
{
    private const string PrimaryMonitorDevice = @"\\.\DISPLAY1";

    private static readonly FieldInfo ConfigField = typeof(SettingsWindow)
        .GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(SettingsWindow).FullName, "_config");

    private static readonly FieldInfo CommitTimerField = typeof(SettingsWindow)
        .GetField("_commitTimer", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(SettingsWindow).FullName, "_commitTimer");

    private static readonly FieldInfo SharedDirtyField = typeof(SettingsWindow)
        .GetField("_sharedDirty", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(SettingsWindow).FullName, "_sharedDirty");

    private static MonitorInfo CreatePrimaryMonitor() =>
        new()
        {
            DeviceName = PrimaryMonitorDevice,
            FriendlyName = "Test Monitor",
            Bounds = new PixelRect(0, 0, 1920, 1080),
            WorkArea = new PixelRect(0, 0, 1920, 1080),
            DpiX = 96,
            DpiY = 96,
            IsPrimary = true,
        };

    private static (
        SettingsWindow Window,
        TextBox SizeBox,
        RadioButton InchesRadio,
        RadioButton CentimetersRadio,
        List<AppConfig> AppliedSnapshots)
        CreateWindowForSingleMonitor(
            double initialInches,
            SizeUnit initialUnit = SizeUnit.Inches)
    {
        var initialConfig = new AppConfig();
        initialConfig.SetMonitorDiagonalInches(PrimaryMonitorDevice, initialInches);
        initialConfig.SetMonitorSizeUnit(PrimaryMonitorDevice, initialUnit);

        var effectiveConfig = initialConfig.Clone();
        var appliedSnapshots = new List<AppConfig>();
        var monitors = new[] { CreatePrimaryMonitor() };

        var window = new SettingsWindow(
            initialConfig,
            Array.Empty<CharacterEntry>(),
            monitors,
            (_, _) => Array.Empty<CharacterEntry>(),
            () => monitors,
            (snapshot, _, _, _) =>
            {
                var cloned = snapshot.Clone();
                appliedSnapshots.Add(cloned);
                effectiveConfig = cloned;
                return Task.FromResult(new ApplyOutcome(true, null));
            },
            () => effectiveConfig,
            persisted => effectiveConfig = persisted.Clone());

        var sizeBox = FindDescendants<TextBox>(window.MonitorPanel).Single();
        var unitRadios = FindDescendants<RadioButton>(window.MonitorPanel)
            .Where(r => r.GroupName.StartsWith("SizeUnit_", StringComparison.Ordinal))
            .ToList();

        var inchesRadio = unitRadios.Single(r => Equals(r.Content, "in"));
        var centimetersRadio = unitRadios.Single(r => Equals(r.Content, "cm"));

        return (window, sizeBox, inchesRadio, centimetersRadio, appliedSnapshots);
    }

    private static AppConfig GetLiveConfig(SettingsWindow window) =>
        (AppConfig)(ConfigField.GetValue(window)
            ?? throw new InvalidOperationException("SettingsWindow._config was null."));

    private static void RaiseFocusEvent(UIElement element, RoutedEvent routedEvent) =>
        element.RaiseEvent(new RoutedEventArgs(routedEvent, element));

    private static KeyEventArgs RaiseKeyDown(SettingsWindow window, UIElement target, Key key)
    {
        var source = new TestPresentationSource(window);
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = UIElement.KeyDownEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static KeyEventArgs RaisePreviewKeyDown(SettingsWindow window, UIElement target, Key key)
    {
        var source = new TestPresentationSource(window);
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindDescendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    private sealed class TestPresentationSource : PresentationSource
    {
        private readonly Visual _root;

        public TestPresentationSource(Visual root)
        {
            _root = root;
        }

        public override Visual RootVisual
        {
            get => _root;
            set => throw new NotSupportedException();
        }

        public override bool IsDisposed => false;

        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    [Fact]
    public void SizeBox_AbandonedOutOfRangeEditAfterIntermediateLiveUpdate_RevertsToPreEditInches_OnLostFocus()
    {
        StaWpfHost.Run(() =>
        {
            var (window, sizeBox, _, _, _) = CreateWindowForSingleMonitor(24.0);
            try
            {
                var config = GetLiveConfig(window);
                Assert.Equal("24", sizeBox.Text);
                Assert.Equal(24.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                RaiseFocusEvent(sizeBox, UIElement.GotFocusEvent);

                // Typing a valid intermediate value live-updates _config.
                sizeBox.Text = "30";
                Assert.Equal(30.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                // Continuing into an out-of-range value leaves _config at 30.0 until commit.
                sizeBox.Text = "3";
                Assert.Equal(30.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                // Losing focus must restore the pre-edit value (24"), not keep the intermediate 30".
                RaiseFocusEvent(sizeBox, UIElement.LostFocusEvent);

                Assert.Equal("24", sizeBox.Text);
                Assert.Equal(24.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void SizeBox_AbandonedOutOfRangeEditAfterIntermediateLiveUpdate_RevertsToPreEditInches_OnEnter()
    {
        StaWpfHost.Run(() =>
        {
            var (window, sizeBox, _, _, appliedSnapshots) = CreateWindowForSingleMonitor(24.0);
            try
            {
                var config = GetLiveConfig(window);

                RaiseFocusEvent(sizeBox, UIElement.GotFocusEvent);
                sizeBox.Text = "30";
                Assert.Equal(30.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                sizeBox.Text = "3";
                var keyArgs = RaiseKeyDown(window, sizeBox, Key.Enter);

                Assert.True(keyArgs.Handled);
                Assert.Equal("24", sizeBox.Text);
                Assert.Equal(24.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
                Assert.Empty(appliedSnapshots);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void SizeBox_EscapeAfterIntermediateLiveUpdate_RestoresPreEditInches()
    {
        StaWpfHost.Run(() =>
        {
            var (window, sizeBox, _, _, _) = CreateWindowForSingleMonitor(24.0);
            try
            {
                var config = GetLiveConfig(window);
                Assert.Equal("24", sizeBox.Text);

                RaiseFocusEvent(sizeBox, UIElement.GotFocusEvent);
                sizeBox.Text = "30";
                Assert.Equal(30.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                var keyArgs = RaiseKeyDown(window, sizeBox, Key.Escape);

                Assert.True(keyArgs.Handled);
                Assert.Equal("24", sizeBox.Text);
                Assert.Equal(24.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void SizeUnitToggle_InToCmAndBack_IsLosslessFor27Inches()
    {
        StaWpfHost.Run(() =>
        {
            var (window, sizeBox, inchesRadio, centimetersRadio, _) = CreateWindowForSingleMonitor(27.0);
            try
            {
                var config = GetLiveConfig(window);
                Assert.True(inchesRadio.IsChecked);
                Assert.False(centimetersRadio.IsChecked);
                Assert.Equal("27", sizeBox.Text);
                Assert.Equal(27.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                centimetersRadio.IsChecked = true;

                Assert.Equal("68.58", sizeBox.Text);
                Assert.Equal(SizeUnit.Centimeters, config.GetMonitorSizeUnit(PrimaryMonitorDevice));
                Assert.Equal(27.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                inchesRadio.IsChecked = true;

                Assert.Equal("27", sizeBox.Text);
                Assert.Equal(SizeUnit.Inches, config.GetMonitorSizeUnit(PrimaryMonitorDevice));
                Assert.Equal(27.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void SizeUnitToggle_CommitsValidPendingTextInOldUnitFirst()
    {
        StaWpfHost.Run(() =>
        {
            // Trailing decimal "24." is ignored by live TextChanged (allowTrailingDecimal: false),
            // so SizeUnit_Checked must parse it under the old unit (inches) before switching to cm.
            var (window, sizeBox, inchesRadio, centimetersRadio, _) = CreateWindowForSingleMonitor(27.0);
            try
            {
                var config = GetLiveConfig(window);
                RaiseFocusEvent(sizeBox, UIElement.GotFocusEvent);
                sizeBox.Text = "24.";
                Assert.Equal(27.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                centimetersRadio.IsChecked = true;

                Assert.Equal(SizeUnit.Centimeters, config.GetMonitorSizeUnit(PrimaryMonitorDevice));
                Assert.Equal(24.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
                Assert.Equal("60.96", sizeBox.Text);

                // Likewise when switching cm -> in with pending "60.", parse 60 cm (~23.62 in), not 60 in.
                RaiseFocusEvent(sizeBox, UIElement.GotFocusEvent);
                sizeBox.Text = "60.";
                Assert.Equal(24.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));

                inchesRadio.IsChecked = true;

                var expectedInches = Math.Round(60.0 / AppConfig.CmPerInch, 2);
                Assert.Equal(SizeUnit.Inches, config.GetMonitorSizeUnit(PrimaryMonitorDevice));
                Assert.Equal(expectedInches, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
                Assert.Equal(SettingsWindow.FormatDiagonal(expectedInches, SizeUnit.Inches), sizeBox.Text);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void SizeUnitToggle_OutOfRangePendingText_RestoresPreEditInchesBeforeConverting()
    {
        StaWpfHost.Run(() =>
        {
            var (window, sizeBox, inchesRadio, centimetersRadio, _) = CreateWindowForSingleMonitor(24.0);
            try
            {
                var config = GetLiveConfig(window);
                RaiseFocusEvent(sizeBox, UIElement.GotFocusEvent);

                // Intermediate live update writes 30", then edit becomes out-of-range ("3").
                sizeBox.Text = "30";
                Assert.Equal(30.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
                sizeBox.Text = "3";

                centimetersRadio.IsChecked = true;

                Assert.Equal(SizeUnit.Centimeters, config.GetMonitorSizeUnit(PrimaryMonitorDevice));
                Assert.Equal(24.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
                Assert.Equal("60.96", sizeBox.Text);

                // Also verify cm -> in reverts an abandoned out-of-range cm edit to PreEditInches (24").
                RaiseFocusEvent(sizeBox, UIElement.GotFocusEvent);
                sizeBox.Text = "80";
                Assert.Equal(Math.Round(80.0 / AppConfig.CmPerInch, 2), config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
                sizeBox.Text = "10"; // 10 cm = 3.94" (< 5" min)

                inchesRadio.IsChecked = true;

                Assert.Equal(SizeUnit.Inches, config.GetMonitorSizeUnit(PrimaryMonitorDevice));
                Assert.Equal(24.0, config.GetMonitorDiagonalInches(PrimaryMonitorDevice));
                Assert.Equal("24", sizeBox.Text);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    private sealed class SharedWindowHarness
    {
        public required SettingsWindow Window { get; init; }

        public required List<(AppConfig Config, SharedOverlayWriteRequest? SharedWrite, ApplyScope Scope)> ApplyCalls { get; init; }

        public required List<(string Folder, SharedOverlaySettings Settings)> PersistSharedCalls { get; init; }

        public required List<string?> LoadSharedCalls { get; init; }

        public required List<string> Events { get; init; }
    }

    private static SharedWindowHarness CreateWindowWithSharedStore(
        string? libraryFolder = @"C:\lib",
        Func<string?, SharedOverlayLoadResult>? onLoad = null,
        Func<string, SharedOverlaySettings, SharedOverlaySaveResult>? onPersist = null,
        Func<AppConfig, SharedOverlayWriteRequest?, ApplyScope, long, CancellationToken, Task<ApplyOutcome>>? onApply = null,
        Func<string, CancellationToken, IReadOnlyList<CharacterEntry>>? rescanLibrary = null)
    {
        var initialConfig = new AppConfig
        {
            LibraryFolder = libraryFolder,
        };
        initialConfig.SetMonitorDiagonalInches(PrimaryMonitorDevice, 24.0);

        var effectiveConfig = initialConfig.Clone();
        var applyCalls = new List<(AppConfig Config, SharedOverlayWriteRequest? SharedWrite, ApplyScope Scope)>();
        var persistSharedCalls = new List<(string Folder, SharedOverlaySettings Settings)>();
        var loadSharedCalls = new List<string?>();
        var events = new List<string>();
        var sync = new object();
        var monitors = new[] { CreatePrimaryMonitor() };

        var callbacks = new SharedOverlayStoreCallbacks(
            folder =>
            {
                lock (sync)
                {
                    loadSharedCalls.Add(folder);
                    events.Add($"Load:{folder}");
                }

                return onLoad is not null
                    ? onLoad(folder)
                    : new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        folder,
                        folder is null ? null : System.IO.Path.Combine(folder, "overlay.shared.toml"),
                        SharedOverlaySettings.Default,
                        null);
            },
            (folder, settings) =>
            {
                lock (sync)
                {
                    persistSharedCalls.Add((folder, settings));
                    events.Add($"Persist:{folder}");
                }

                return onPersist is not null
                    ? onPersist(folder, settings)
                    : new SharedOverlaySaveResult(
                        true,
                        System.IO.Path.Combine(folder, "overlay.shared.toml"),
                        null);
            },
            (snapshot, sharedWrite, scope, generation, ct) =>
            {
                var cloned = snapshot.Clone();
                lock (sync)
                {
                    applyCalls.Add((cloned, sharedWrite, scope));
                    events.Add($"Apply:{cloned.LibraryFolder}");
                    effectiveConfig = cloned;
                }

                return onApply is not null
                    ? onApply(cloned, sharedWrite, scope, generation, ct)
                    : Task.FromResult(new ApplyOutcome(true, null));
            });

        var window = new SettingsWindow(
            initialConfig,
            Array.Empty<CharacterEntry>(),
            monitors,
            rescanLibrary ?? ((_, _) => Array.Empty<CharacterEntry>()),
            () => monitors,
            (_, _, _, _) => throw new InvalidOperationException("Expected SharedOverlayStoreCallbacks.Apply to be used."),
            () =>
            {
                lock (sync)
                {
                    return effectiveConfig;
                }
            },
            persisted =>
            {
                lock (sync)
                {
                    effectiveConfig = persisted.Clone();
                }
            },
            callbacks);

        return new SharedWindowHarness
        {
            Window = window,
            ApplyCalls = applyCalls,
            PersistSharedCalls = persistSharedCalls,
            LoadSharedCalls = loadSharedCalls,
            Events = events,
        };
    }

    private static DispatcherTimer GetCommitTimer(SettingsWindow window) =>
        (DispatcherTimer)(CommitTimerField.GetValue(window)
            ?? throw new InvalidOperationException("SettingsWindow._commitTimer was null."));

    private static bool GetSharedDirty(SettingsWindow window) =>
        (bool)(SharedDirtyField.GetValue(window)
            ?? throw new InvalidOperationException("SettingsWindow._sharedDirty was null."));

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

        Assert.True(condition(), $"Timed out after {timeoutMs} ms waiting for UI condition.");
    }

    private static void DrainDispatcherIdle()
    {
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
    }

    [Fact]
    public void BackgroundLetters_InitialLoad_PopulatesAllControlsWithoutCoercingFractionals()
    {
        StaWpfHost.Run(() =>
        {
            var custom = new SharedOverlaySettings(
                NameFontSize: 330,
                FactionFontSize: 52.5,
                FontFamily: "Elephant",
                LetterGap: -7.5,
                NameOffsetY: 14.25,
                FactionOffsetY: -9.5);

            var harness = CreateWindowWithSharedStore(
                libraryFolder: @"C:\lib",
                onLoad: folder => new SharedOverlayLoadResult(
                    SharedOverlayLoadStatus.Loaded,
                    folder,
                    @"C:\lib\overlay.shared.toml",
                    custom,
                    null));
            var window = harness.Window;
            try
            {
                Assert.True(window.BackgroundLettersPanel.IsEnabled);
                Assert.Equal(Visibility.Collapsed, window.BackgroundLettersStatusText.Visibility);

                Assert.Equal("Elephant", window.FontFamilyBox.Text);
                Assert.Equal("330", window.NameFontSizeBox.Text);
                Assert.Equal(330, window.NameFontSizeSlider.Value);
                Assert.Equal("52.5", window.FactionFontSizeBox.Text);
                Assert.Equal(52.5, window.FactionFontSizeSlider.Value);
                Assert.Equal("-7.5", window.LetterGapBox.Text);
                Assert.Equal(-7.5, window.LetterGapSlider.Value);
                Assert.Equal("14.25", window.NameOffsetYBox.Text);
                Assert.Equal(14.25, window.NameOffsetYSlider.Value);
                Assert.Equal("-9.5", window.FactionOffsetYBox.Text);
                Assert.Equal(-9.5, window.FactionOffsetYSlider.Value);

                // MissingFile also enables the panel with defaults and no status message.
                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.MissingFile,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default,
                        null));

                Assert.True(window.BackgroundLettersPanel.IsEnabled);
                Assert.Equal(Visibility.Collapsed, window.BackgroundLettersStatusText.Visibility);
                Assert.Equal(SharedOverlaySettings.DefaultFontFamily, window.FontFamilyBox.Text);
                Assert.Equal("72", window.NameFontSizeBox.Text);
                Assert.Equal("40", window.FactionFontSizeBox.Text);
                Assert.Equal("0", window.LetterGapBox.Text);
                Assert.Equal("0", window.NameOffsetYBox.Text);
                Assert.Equal("0", window.FactionOffsetYBox.Text);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_UnavailableIoErrorAndInvalidToml_SetPanelStateStatusAndMissingBadge()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(
                libraryFolder: null,
                onLoad: _ => new SharedOverlayLoadResult(
                    SharedOverlayLoadStatus.Unavailable,
                    null,
                    null,
                    SharedOverlaySettings.Default,
                    "The library folder is not configured."));
            var window = harness.Window;
            try
            {
                Assert.False(window.BackgroundLettersPanel.IsEnabled);
                Assert.Equal(Visibility.Visible, window.BackgroundLettersStatusText.Visibility);
                Assert.Equal("The library folder is not configured.", window.BackgroundLettersStatusText.Text);

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.IoError,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default,
                        "Access denied reading overlay.shared.toml."));

                Assert.False(window.BackgroundLettersPanel.IsEnabled);
                Assert.Equal(Visibility.Visible, window.BackgroundLettersStatusText.Visibility);
                Assert.Equal("Access denied reading overlay.shared.toml.", window.BackgroundLettersStatusText.Text);

                var installedFont = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .FirstOrDefault()?.Name;

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.InvalidToml,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = "UnlistedMissingFont_Test" },
                        "Malformed TOML at line 1."));

                Assert.True(window.BackgroundLettersPanel.IsEnabled);
                Assert.Equal(Visibility.Visible, window.BackgroundLettersStatusText.Visibility);
                Assert.Equal("Malformed TOML at line 1.", window.BackgroundLettersStatusText.Text);
                Assert.Equal(Visibility.Visible, window.FontMissingBadge.Visibility);

                if (installedFont is not null)
                {
                    window.UpdateData(
                        GetLiveConfig(window).Clone(),
                        Array.Empty<CharacterEntry>(),
                        new[] { CreatePrimaryMonitor() },
                        new SharedOverlayLoadResult(
                            SharedOverlayLoadStatus.Loaded,
                            @"C:\lib",
                            @"C:\lib\overlay.shared.toml",
                            SharedOverlaySettings.Default with { FontFamily = installedFont },
                            null));

                    Assert.Equal(Visibility.Collapsed, window.FontMissingBadge.Visibility);
                }
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_OutOfDefaultRangeValuesOnLoad_WidenSliderBoundsInsteadOfClamping()
    {
        StaWpfHost.Run(() =>
        {
            var large = new SharedOverlaySettings(
                NameFontSize: 1200,
                FactionFontSize: 1450,
                FontFamily: "Elephant",
                LetterGap: -120,
                NameOffsetY: 450,
                FactionOffsetY: -350);

            var harness = CreateWindowWithSharedStore(
                libraryFolder: @"C:\lib",
                onLoad: folder => new SharedOverlayLoadResult(
                    SharedOverlayLoadStatus.Loaded,
                    folder,
                    @"C:\lib\overlay.shared.toml",
                    large,
                    null));
            var window = harness.Window;
            try
            {
                Assert.True(window.NameFontSizeSlider.Maximum >= 1200);
                Assert.Equal(1200, window.NameFontSizeSlider.Value);
                Assert.Equal("1200", window.NameFontSizeBox.Text);

                Assert.True(window.FactionFontSizeSlider.Maximum >= 1450);
                Assert.Equal(1450, window.FactionFontSizeSlider.Value);
                Assert.Equal("1450", window.FactionFontSizeBox.Text);

                Assert.True(window.LetterGapSlider.Minimum <= -120);
                Assert.Equal(-120, window.LetterGapSlider.Value);
                Assert.Equal("-120", window.LetterGapBox.Text);

                Assert.True(window.NameOffsetYSlider.Maximum >= 450);
                Assert.Equal(450, window.NameOffsetYSlider.Value);

                Assert.True(window.FactionOffsetYSlider.Minimum <= -350);
                Assert.Equal(-350, window.FactionOffsetYSlider.Value);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_NumericBoxEnter_UpdatesSliderWidensBoundsAndEmitsApplyRequest()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                RaiseFocusEvent(window.LetterGapBox, UIElement.GotFocusEvent);
                window.LetterGapBox.Text = "-12.5";
                var gapKey = RaiseKeyDown(window, window.LetterGapBox, Key.Enter);

                Assert.True(gapKey.Handled);
                Assert.Equal(-12.5, window.LetterGapSlider.Value);
                Assert.Equal("-12.5", window.LetterGapBox.Text);

                PumpUntil(() => harness.ApplyCalls.Count == 1);
                var firstApply = harness.ApplyCalls[0];
                Assert.Equal(ApplyScope.Light, firstApply.Scope);
                Assert.NotNull(firstApply.SharedWrite);
                Assert.Equal(@"C:\lib", firstApply.SharedWrite!.LibraryFolder);
                Assert.Equal(-12.5, firstApply.SharedWrite.Settings.LetterGap);

                // Typing a value past the default slider maximum (800) widens the slider instead of clamping.
                RaiseFocusEvent(window.NameFontSizeBox, UIElement.GotFocusEvent);
                window.NameFontSizeBox.Text = "1200";
                var nameKey = RaiseKeyDown(window, window.NameFontSizeBox, Key.Enter);

                Assert.True(nameKey.Handled);
                Assert.True(window.NameFontSizeSlider.Maximum >= 1200);
                Assert.Equal(1200, window.NameFontSizeSlider.Value);

                PumpUntil(() => harness.ApplyCalls.Count == 2);
                var secondApply = harness.ApplyCalls[1];
                Assert.NotNull(secondApply.SharedWrite);
                Assert.Equal(1200, secondApply.SharedWrite!.Settings.NameFontSize);
                Assert.Equal(-12.5, secondApply.SharedWrite.Settings.LetterGap);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_NumericBoxInvalidTextOrEscape_RevertsWithoutCommitting()
    {
        StaWpfHost.Run(() =>
        {
            var initial = SharedOverlaySettings.Default with
            {
                NameFontSize = 330,
                LetterGap = -7.5,
            };
            var harness = CreateWindowWithSharedStore(
                libraryFolder: @"C:\lib",
                onLoad: folder => new SharedOverlayLoadResult(
                    SharedOverlayLoadStatus.Loaded,
                    folder,
                    @"C:\lib\overlay.shared.toml",
                    initial,
                    null));
            var window = harness.Window;
            try
            {
                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                // Invalid text + Enter reverts to prior value without committing.
                RaiseFocusEvent(window.LetterGapBox, UIElement.GotFocusEvent);
                window.LetterGapBox.Text = "not-a-number";
                var invalidEnter = RaiseKeyDown(window, window.LetterGapBox, Key.Enter);

                Assert.True(invalidEnter.Handled);
                Assert.Equal("-7.5", window.LetterGapBox.Text);
                Assert.Equal(-7.5, window.LetterGapSlider.Value);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));

                // Non-finite text + LostFocus reverts without committing.
                RaiseFocusEvent(window.NameFontSizeBox, UIElement.GotFocusEvent);
                window.NameFontSizeBox.Text = "NaN";
                RaiseFocusEvent(window.NameFontSizeBox, UIElement.LostFocusEvent);

                Assert.Equal("330", window.NameFontSizeBox.Text);
                Assert.Equal(330, window.NameFontSizeSlider.Value);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));

                // Escape after typing a valid number reverts to prior value without committing.
                RaiseFocusEvent(window.LetterGapBox, UIElement.GotFocusEvent);
                window.LetterGapBox.Text = "-18";
                var escapeKey = RaiseKeyDown(window, window.LetterGapBox, Key.Escape);

                Assert.True(escapeKey.Handled);
                Assert.Equal("-7.5", window.LetterGapBox.Text);
                Assert.Equal(-7.5, window.LetterGapSlider.Value);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));

                DrainDispatcherIdle();
                Assert.Empty(harness.ApplyCalls);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_MovingSliders_UpdatesBoxesAndEmitsDebouncedWriteRequest()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                window.NameOffsetYSlider.Value = 42;
                window.FactionOffsetYSlider.Value = -18;

                Assert.Equal("42", window.NameOffsetYBox.Text);
                Assert.Equal("-18", window.FactionOffsetYBox.Text);
                Assert.Empty(harness.ApplyCalls);
                Assert.True(GetCommitTimer(window).IsEnabled);

                PumpUntil(() => harness.ApplyCalls.Count == 1);

                var apply = harness.ApplyCalls[0];
                Assert.Equal(ApplyScope.Light, apply.Scope);
                Assert.NotNull(apply.SharedWrite);
                Assert.Equal(@"C:\lib", apply.SharedWrite!.LibraryFolder);
                Assert.Equal(42, apply.SharedWrite.Settings.NameOffsetY);
                Assert.Equal(-18, apply.SharedWrite.Settings.FactionOffsetY);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_FontFamilyPicker_CommitBlankAndEscapeBehavior()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var installedFont = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .FirstOrDefault()?.Name ?? "Segoe UI";

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = installedFont },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                // Blank Enter reverts to prior font without committing.
                window.FontFamilyBox.Text = "   ";
                var blankEnter = RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Enter);
                Assert.True(blankEnter.Handled);
                Assert.Equal(installedFont, window.FontFamilyBox.Text);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                // Escape reverts pending text to prior font without committing.
                window.FontFamilyBox.Text = "TemporaryUncommittedFont";
                var escapeKey = RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Escape);
                Assert.True(escapeKey.Handled);
                Assert.Equal(installedFont, window.FontFamilyBox.Text);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                // Typing a custom font name + Enter shows FontMissingBadge and emits write request.
                window.FontFamilyBox.Text = "CustomUninstalledFont_XYZ";
                var commitEnter = RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Enter);
                Assert.True(commitEnter.Handled);
                Assert.Equal(Visibility.Visible, window.FontMissingBadge.Visibility);

                PumpUntil(() => harness.ApplyCalls.Count == 1);
                var apply = harness.ApplyCalls[0];
                Assert.NotNull(apply.SharedWrite);
                Assert.Equal("CustomUninstalledFont_XYZ", apply.SharedWrite!.Settings.FontFamily);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_ExternalUpdateDataWithoutPreloadedShared_PreservesDirtyPendingEdit()
    {
        StaWpfHost.Run(() =>
        {
            var loaded = SharedOverlaySettings.Default with { NameFontSize = 100 };
            var harness = CreateWindowWithSharedStore(
                libraryFolder: @"C:\lib",
                onLoad: folder => new SharedOverlayLoadResult(
                    SharedOverlayLoadStatus.Loaded,
                    folder,
                    @"C:\lib\overlay.shared.toml",
                    loaded,
                    null));
            var window = harness.Window;
            try
            {
                Assert.Equal("100", window.NameFontSizeBox.Text);

                // Stage a dirty edit that has not been persisted yet.
                window.NameFontSizeSlider.Value = 180;
                Assert.True(GetSharedDirty(window));
                GetCommitTimer(window).Stop();

                // An external reload (preloadedShared omitted) sees the old disk
                // value; it must refresh the committed baseline but keep the
                // user's queued 180 pending.
                loaded = loaded with { NameFontSize = 250 };
                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() });

                Assert.Equal("180", window.NameFontSizeBox.Text);
                Assert.Equal(180, window.NameFontSizeSlider.Value);
                Assert.True(GetSharedDirty(window));
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_LibraryFolderSwitch_FlushesDirtySharedEditsToOldFolderBeforeLoadingNewFolder()
    {
        using var dirA = new TempDirectory();
        using var dirB = new TempDirectory();
        TempDirectory.WriteFile(dirA.Path, "overlay.shared.toml", "nameFontSize = 100\n");
        TempDirectory.WriteFile(dirB.Path, "overlay.shared.toml", "nameFontSize = 250\nletterGap = -12\n");

        StaWpfHost.Run(() =>
        {
            var service = new OverlaySharedTomlService();
            var harness = CreateWindowWithSharedStore(
                libraryFolder: dirA.Path,
                onLoad: service.Load,
                onPersist: service.Save);
            var window = harness.Window;
            try
            {
                Assert.Equal("100", window.NameFontSizeBox.Text);

                // Stage a dirty edit in dirA without waiting for the debounce timer.
                window.NameFontSizeSlider.Value = 180;
                Assert.Equal("180", window.NameFontSizeBox.Text);
                Assert.Empty(harness.PersistSharedCalls);

                // Switch LibraryFolder to dirB.
                window.LibraryPathBox.Text = dirB.Path;
                var enterArgs = RaiseKeyDown(window, window.LibraryPathBox, Key.Enter);
                Assert.True(enterArgs.Handled);

                PumpUntil(() =>
                    harness.LoadSharedCalls.Contains(dirB.Path)
                    && window.NameFontSizeBox.Text == "250"
                    && window.LetterGapBox.Text == "-12");

                // Dirty shared edit was persisted to dirA BEFORE dirB was applied/loaded.
                Assert.Single(harness.PersistSharedCalls);
                Assert.Equal(dirA.Path, harness.PersistSharedCalls[0].Folder);
                Assert.Equal(180, harness.PersistSharedCalls[0].Settings.NameFontSize);

                var persistIndex = harness.Events.IndexOf($"Persist:{dirA.Path}");
                var applyNewIndex = harness.Events.IndexOf($"Apply:{dirB.Path}");
                var loadNewIndex = harness.Events.IndexOf($"Load:{dirB.Path}");
                Assert.True(persistIndex >= 0);
                Assert.True(applyNewIndex > persistIndex);
                Assert.True(loadNewIndex > persistIndex);

                // Verify dirA on disk received the flushed value and dirB loaded into UI.
                var reloadedA = service.Load(dirA.Path);
                Assert.Equal(180, reloadedA.Settings.NameFontSize);
                Assert.Equal("250", window.NameFontSizeBox.Text);
                Assert.Equal("-12", window.LetterGapBox.Text);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void BackgroundLetters_CloseForExit_PersistsDirtySharedSettingsWithoutWaitingForTimer()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;

            window.LetterGapSlider.Value = -9.5;
            window.NameFontSizeSlider.Value = 144;
            Assert.True(GetCommitTimer(window).IsEnabled);
            Assert.Empty(harness.PersistSharedCalls);

            window.CloseForExit();

            Assert.Single(harness.PersistSharedCalls);
            Assert.Equal(@"C:\lib", harness.PersistSharedCalls[0].Folder);
            Assert.Equal(-9.5, harness.PersistSharedCalls[0].Settings.LetterGap);
            Assert.Equal(144, harness.PersistSharedCalls[0].Settings.NameFontSize);
            Assert.Empty(harness.ApplyCalls);
        });
    }

    public static IEnumerable<object[]> ScrollHasMoreBelowCases()
    {
        // Visible when ScrollableHeight > 0.5 and VerticalOffset < ScrollableHeight - 0.5
        yield return new object[] { new object[] { 0.0, 100.0 }, Visibility.Visible };
        yield return new object[] { new object[] { 0.0, 0.51 }, Visibility.Visible };
        yield return new object[] { new object[] { 99.49, 100.0 }, Visibility.Visible };
        yield return new object[] { new object[] { 42.25, 100.0 }, Visibility.Visible };

        // Collapsed at or past bottom (VerticalOffset >= ScrollableHeight - 0.5)
        yield return new object[] { new object[] { 99.5, 100.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 100.0, 100.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 125.0, 100.0 }, Visibility.Collapsed };

        // Collapsed when ScrollableHeight <= 0.5
        yield return new object[] { new object[] { 0.0, 0.5 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 0.0, 0.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 0.0, -5.0 }, Visibility.Collapsed };

        // Collapsed on non-finite inputs
        yield return new object[] { new object[] { double.NaN, 100.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 0.0, double.NaN }, Visibility.Collapsed };
        yield return new object[] { new object[] { double.PositiveInfinity, 100.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 0.0, double.PositiveInfinity }, Visibility.Collapsed };
        yield return new object[] { new object[] { double.NegativeInfinity, 100.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 0.0, double.NegativeInfinity }, Visibility.Collapsed };

        // Collapsed on missing or wrong-typed inputs
        yield return new object[] { Array.Empty<object>(), Visibility.Collapsed };
        yield return new object[] { new object[] { 0.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { null!, 100.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 0.0, null! }, Visibility.Collapsed };
        yield return new object[] { new object[] { DependencyProperty.UnsetValue, 100.0 }, Visibility.Collapsed };
        yield return new object[] { new object[] { 0.0, DependencyProperty.UnsetValue }, Visibility.Collapsed };
        yield return new object[] { new object[] { 0, 100 }, Visibility.Collapsed };
        yield return new object[] { new object[] { "0", "100" }, Visibility.Collapsed };
    }

    [Theory]
    [MemberData(nameof(ScrollHasMoreBelowCases))]
    public void ScrollHasMoreBelowConverter_Convert_ReturnsExpectedVisibility(
        object[] values,
        Visibility expected)
    {
        var converter = new ScrollHasMoreBelowConverter();
        var actual = converter.Convert(values, typeof(Visibility), null!, CultureInfo.InvariantCulture);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ScrollHasMoreBelowConverter_ConvertBack_ThrowsNotSupportedException()
    {
        var converter = new ScrollHasMoreBelowConverter();
        Assert.Throws<NotSupportedException>(() =>
            converter.ConvertBack(
                Visibility.Visible,
                [typeof(double), typeof(double)],
                null!,
                CultureInfo.InvariantCulture));
    }

    private sealed class MousePositionOverride : IDisposable
    {
        private static readonly FieldInfo InputSourceField = typeof(MouseDevice)
            .GetField("_inputSource", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(MouseDevice).FullName, "_inputSource");

        private static readonly FieldInfo LastPositionField = typeof(MouseDevice)
            .GetField("_lastPosition", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(typeof(MouseDevice).FullName, "_lastPosition");

        private readonly object? _previousInputSource;
        private readonly object? _previousLastPosition;

        private MousePositionOverride(Visual positionRelativeTo, Point localPosition)
        {
            var device = Mouse.PrimaryDevice;
            _previousInputSource = InputSourceField.GetValue(device);
            _previousLastPosition = LastPositionField.GetValue(device);

            var source = PresentationSource.FromVisual(positionRelativeTo)
                ?? throw new InvalidOperationException("Target visual has no PresentationSource.");
            var rootPosition = positionRelativeTo.TransformToAncestor(source.RootVisual).Transform(localPosition);

            InputSourceField.SetValue(device, source);
            LastPositionField.SetValue(device, rootPosition);
        }

        public static MousePositionOverride At(Visual positionRelativeTo, Point localPosition) =>
            new(positionRelativeTo, localPosition);

        public void Dispose()
        {
            var device = Mouse.PrimaryDevice;
            InputSourceField.SetValue(device, _previousInputSource);
            LastPositionField.SetValue(device, _previousLastPosition);
        }
    }

    private static SettingsWindow CreateShownScrollableWindow()
    {
        var monitors = Enumerable.Range(1, 4)
            .Select(i => new MonitorInfo
            {
                DeviceName = $@"\\.\DISPLAY{i}",
                FriendlyName = $"Test Monitor {i}",
                Bounds = new PixelRect((i - 1) * 1920, 0, 1920, 1080),
                WorkArea = new PixelRect((i - 1) * 1920, 0, 1920, 1080),
                DpiX = 96,
                DpiY = 96,
                IsPrimary = i == 1,
            })
            .ToArray();

        var initialConfig = new AppConfig();
        foreach (var monitor in monitors)
        {
            initialConfig.SetMonitorDiagonalInches(monitor.DeviceName, 24.0);
        }

        var effectiveConfig = initialConfig.Clone();
        var window = new SettingsWindow(
            initialConfig,
            Array.Empty<CharacterEntry>(),
            monitors,
            (_, _) => Array.Empty<CharacterEntry>(),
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

        Assert.True(window.PageScroll.ScrollableHeight > 20.0);
        Assert.True(window.MonitorScroll.ScrollableWidth > 20.0);
        return window;
    }

    private static MouseWheelEventArgs RaisePreviewMouseWheel(
        UIElement target,
        Visual positionRelativeTo,
        Point localPosition,
        int delta)
    {
        using var _ = MousePositionOverride.At(positionRelativeTo, localPosition);
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static ScrollViewer OpenFontFamilyDropDownAndGetScrollViewer(SettingsWindow window)
    {
        window.FontFamilyPopup.IsOpen = true;

        ScrollViewer? dropDownScroll = null;
        PumpUntil(() =>
        {
            window.FontFamilyList.ApplyTemplate();
            dropDownScroll = window.FontFamilyList.Template?.FindName("DropDownScroll", window.FontFamilyList) as ScrollViewer;
            if (dropDownScroll is null)
            {
                return false;
            }

            dropDownScroll.UpdateLayout();
            return dropDownScroll.ActualWidth > 0
                && dropDownScroll.ActualHeight > 0
                && dropDownScroll.ScrollableHeight > 0
                && PresentationSource.FromVisual(dropDownScroll) is not null;
        });

        DrainDispatcherIdle();
        dropDownScroll!.UpdateLayout();
        return dropDownScroll;
    }

    [Fact]
    public void FontFamilyPicker_DropDownOpen_WheelRoutesToDropDownOnlyAndLocksBackgroundScroll()
    {
        StaWpfHost.Run(() =>
        {
            var window = CreateShownScrollableWindow();
            try
            {
                Assert.True(window.FontFamilyList.Items.Count >= 50);

                var dropDownScroll = OpenFontFamilyDropDownAndGetScrollViewer(window);

                Assert.Equal(ScrollBarVisibility.Hidden, dropDownScroll.VerticalScrollBarVisibility);
                // DropDownScroll must operate in pixel units (VirtualizingPanel.ScrollUnit="Pixel"),
                // not item units where ViewportHeight would be ~8 items and ScrollableHeight < 500.
                Assert.True(dropDownScroll.ViewportHeight > 100.0);
                Assert.True(dropDownScroll.ScrollableHeight > 1000.0);

                window.PageScroll.ScrollToVerticalOffset(10.0);
                window.MonitorScroll.ScrollToHorizontalOffset(10.0);
                window.UpdateLayout();

                Assert.Equal(0.0, dropDownScroll.VerticalOffset);
                Assert.False(window.PageScroll.HasAnimatedProperties);
                Assert.False(window.MonitorScroll.HasAnimatedProperties);

                // Wheel over DropDownScroll scrolls the dropdown list and marks Handled without moving PageScroll/MonitorScroll.
                var overDropDownCenter = new Point(dropDownScroll.ActualWidth / 2.0, dropDownScroll.ActualHeight / 2.0);
                using (MousePositionOverride.At(dropDownScroll, overDropDownCenter))
                {
                    var simulatedPos = Mouse.PrimaryDevice.GetPosition(dropDownScroll);
                    Assert.InRange(simulatedPos.X, 0.0, dropDownScroll.ActualWidth);
                    Assert.InRange(simulatedPos.Y, 0.0, dropDownScroll.ActualHeight);
                }

                var wheelOverDropDown = RaisePreviewMouseWheel(window, dropDownScroll, overDropDownCenter, delta: -120);

                Assert.True(wheelOverDropDown.Handled);
                Assert.True(dropDownScroll.HasAnimatedProperties);

                // The dropdown glides smoothly in pixel units (60 px <= 100 px per -120 notch)
                // instead of snapping or leaping by item units.
                var expectedOffsetAfterOneNotch = Math.Min(60.0, dropDownScroll.ScrollableHeight);
                Assert.True(expectedOffsetAfterOneNotch <= 100.0);
                Assert.True(dropDownScroll.VerticalOffset < expectedOffsetAfterOneNotch);

                PumpUntil(() => Math.Abs(dropDownScroll.VerticalOffset - expectedOffsetAfterOneNotch) < 0.0005);
                dropDownScroll.UpdateLayout();
                DrainDispatcherIdle();

                Assert.InRange(dropDownScroll.VerticalOffset, 1.0, 100.0);
                Assert.Equal(expectedOffsetAfterOneNotch, dropDownScroll.VerticalOffset, precision: 3);
                Assert.False(window.PageScroll.HasAnimatedProperties);
                Assert.False(window.MonitorScroll.HasAnimatedProperties);
                Assert.Equal(10.0, window.PageScroll.VerticalOffset);
                Assert.Equal(10.0, window.MonitorScroll.HorizontalOffset);

                // Wheel outside DropDownScroll while dropdown is open still marks Handled and locks PageScroll/MonitorScroll.
                var outsideDropDown = new Point(-50.0, -50.0);
                var wheelOutsideDropDown = RaisePreviewMouseWheel(window, dropDownScroll, outsideDropDown, delta: -120);

                Assert.True(wheelOutsideDropDown.Handled);
                Assert.Equal(expectedOffsetAfterOneNotch, dropDownScroll.VerticalOffset, precision: 3);
                Assert.False(window.PageScroll.HasAnimatedProperties);
                Assert.False(window.MonitorScroll.HasAnimatedProperties);
                Assert.Equal(10.0, window.PageScroll.VerticalOffset);
                Assert.Equal(10.0, window.MonitorScroll.HorizontalOffset);

                // Wheel raised on MonitorScroll while dropdown is open is also locked.
                var monitorCenter = new Point(window.MonitorScroll.ActualWidth / 2.0, window.MonitorScroll.ActualHeight / 2.0);
                var wheelOnMonitorScroll = RaisePreviewMouseWheel(window.MonitorScroll, window.MonitorScroll, monitorCenter, delta: -120);

                Assert.True(wheelOnMonitorScroll.Handled);
                Assert.False(window.MonitorScroll.HasAnimatedProperties);
                Assert.False(window.PageScroll.HasAnimatedProperties);
                Assert.Equal(10.0, window.MonitorScroll.HorizontalOffset);
                Assert.Equal(10.0, window.PageScroll.VerticalOffset);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void SettingsWindow_MonitorScrollAndPageScroll_LockWhenDropDownOpen_AndScrollWhenClosed()
    {
        StaWpfHost.Run(() =>
        {
            var monitorWheelHandler = typeof(SettingsWindow)
                .GetMethod("MonitorScroll_PreviewMouseWheel", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(typeof(SettingsWindow).FullName, "MonitorScroll_PreviewMouseWheel");

            var window = CreateShownScrollableWindow();
            try
            {
                var dropDownScroll = OpenFontFamilyDropDownAndGetScrollViewer(window);
                Assert.Equal(ScrollBarVisibility.Hidden, dropDownScroll.VerticalScrollBarVisibility);

                window.PageScroll.ScrollToVerticalOffset(10.0);
                window.MonitorScroll.ScrollToHorizontalOffset(10.0);
                window.UpdateLayout();

                // Direct invocation of MonitorScroll_PreviewMouseWheel while dropdown is open must lock horizontal scroll.
                var monitorCenter = new Point(window.MonitorScroll.ActualWidth / 2.0, window.MonitorScroll.ActualHeight / 2.0);
                MouseWheelEventArgs lockedMonitorArgs;
                using (MousePositionOverride.At(window.MonitorScroll, monitorCenter))
                {
                    lockedMonitorArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                    {
                        RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    };
                    monitorWheelHandler.Invoke(window, [window.MonitorScroll, lockedMonitorArgs]);
                }

                Assert.True(lockedMonitorArgs.Handled);
                Assert.False(window.MonitorScroll.HasAnimatedProperties);
                Assert.Equal(10.0, window.MonitorScroll.HorizontalOffset);

                // Closing the dropdown restores wheel scrolling on both MonitorScroll and PageScroll.
                window.FontFamilyPopup.IsOpen = false;
                DrainDispatcherIdle();

                MouseWheelEventArgs unlockedMonitorArgs;
                using (MousePositionOverride.At(window.MonitorScroll, monitorCenter))
                {
                    unlockedMonitorArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                    {
                        RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    };
                    monitorWheelHandler.Invoke(window, [window.MonitorScroll, unlockedMonitorArgs]);
                }

                Assert.True(unlockedMonitorArgs.Handled);
                Assert.True(window.MonitorScroll.HasAnimatedProperties);

                var pageBottom = new Point(window.PageScroll.ActualWidth / 2.0, window.PageScroll.ActualHeight - 10.0);
                var unlockedPageArgs = RaisePreviewMouseWheel(window, window.PageScroll, pageBottom, delta: -120);

                Assert.True(unlockedPageArgs.Handled);
                Assert.True(window.PageScroll.HasAnimatedProperties);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_TypingWhileFocused_OpensFilteredListWithoutLosingCaret()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var allChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                var initialChoice = allChoices[0];

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);
                var editableTextBox = window.FontFamilyBox;

                editableTextBox.Focus();
                Keyboard.Focus(editableTextBox);
                DrainDispatcherIdle();
                Assert.True(editableTextBox.IsKeyboardFocusWithin);

                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, "s");
                DrainDispatcherIdle();

                // Typing opens the filtered list under the box. The list is a separate
                // popup, so opening it must not move the caret or replace the query.
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal("s", editableTextBox.Text);
                Assert.Equal(0, editableTextBox.SelectionLength);
                Assert.Equal(1, editableTextBox.CaretIndex);

                SendTextInput(editableTextBox, "e");
                DrainDispatcherIdle();

                Assert.Equal("se", editableTextBox.Text);
                Assert.Equal(0, editableTextBox.SelectionLength);
                Assert.Equal(2, editableTextBox.CaretIndex);
                Assert.True(window.FontFamilyList.Items.Count < allChoices.Count);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    private static void SendTextInput(TextBox target, string text)
    {
        var composition = new TextComposition(InputManager.Current, target, text);
        var args = new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
        {
            RoutedEvent = UIElement.TextInputEvent,
        };
        target.RaiseEvent(args);
    }

    private static void SendBackspace(TextBox target) =>
        EditingCommands.Backspace.Execute(null, target);

    private static MouseButtonEventArgs RaisePreviewMouseDown(UIElement target, MouseButton button)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button)
        {
            RoutedEvent = UIElement.PreviewMouseDownEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static MouseButtonEventArgs RaisePreviewMouseLeftButtonDown(UIElement target)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
        };
        target.RaiseEvent(args);
        return args;
    }

    private static IReadOnlyList<Rect> GetRenderedCaretRects(Adorner adorner)
    {
        var rects = new List<Rect>();
        CollectDrawingRects(VisualTreeHelper.GetDrawing(adorner), rects);
        return rects;

        static void CollectDrawingRects(Drawing? drawing, List<Rect> results)
        {
            switch (drawing)
            {
                case DrawingGroup group:
                    foreach (var child in group.Children)
                    {
                        CollectDrawingRects(child, results);
                    }
                    break;

                case GeometryDrawing { Geometry: RectangleGeometry rectGeometry }:
                    results.Add(rectGeometry.Rect);
                    break;
            }
        }
    }

    private static void ShowWindowOffscreen(SettingsWindow window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -10000;
        window.Top = -10000;
        window.Width = 760;
        window.Height = 420;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
        window.UpdateLayout();
        DrainDispatcherIdle();
    }

    [Fact]
    public void FontFamilyPicker_FreeTypingPrefix_DoesNotAutocompleteOrApply_UntilEnterCommits()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var choices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                var initialChoice = choices.First(c => !c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase));
                var seChoice = choices.FirstOrDefault(c => c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase));
                Assert.NotNull(seChoice);

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);
                var editableTextBox = window.FontFamilyBox;
                editableTextBox.Focus();
                Keyboard.Focus(editableTextBox);
                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(initialChoice, window.FontFamilyList.SelectedItem);

                // Replace the current text by typing "s" then "e" via TextInput.
                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, "s");
                DrainDispatcherIdle();

                Assert.Equal("s", editableTextBox.Text);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                SendTextInput(editableTextBox, "e");
                DrainDispatcherIdle();

                Assert.Equal("se", editableTextBox.Text);
                Assert.Equal("se", window.FontFamilyBox.Text);
                Assert.NotEqual(seChoice, window.FontFamilyList.SelectedItem);
                // The typed query narrows the list, so the previously highlighted
                // family is no longer visible and the selection is cleared.
                Assert.Null(window.FontFamilyList.SelectedItem);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                // Pressing Enter commits the first font starting with "se", updates
                // the text box and list selection, and closes the popup.
                var enterArgs = RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Enter);
                Assert.True(enterArgs.Handled);

                PumpUntil(() =>
                    !window.FontFamilyPopup.IsOpen
                    && window.FontFamilyList.Items.Count == choices.Count
                    && harness.ApplyCalls.Count == 1);
                DrainDispatcherIdle();

                Assert.Equal(seChoice!.Name, window.FontFamilyBox.Text);
                Assert.Equal(seChoice, window.FontFamilyList.SelectedItem);
                var apply = harness.ApplyCalls[0];
                Assert.NotNull(apply.SharedWrite);
                Assert.Equal(seChoice.Name, apply.SharedWrite!.Settings.FontFamily);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_TypingFiltersDropDownListAndEscapeRestoresIt()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var allChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                var seMatches = allChoices
                    .Where(c => c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var midNameSeChoices = allChoices
                    .Where(c => c.Name.Contains("se", StringComparison.OrdinalIgnoreCase)
                        && !c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Assert.NotEmpty(seMatches);
                Assert.True(
                    seMatches.Count < allChoices.Count,
                    $"Need at least one font not starting with \"se\" in its name (found {seMatches.Count} of {allChoices.Count}).");

                var initialChoice = allChoices[0];

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                var editableTextBox = window.FontFamilyBox;

                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, "se");
                DrainDispatcherIdle();

                var visibleChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();

                Assert.Equal(seMatches.Count, visibleChoices.Count);
                Assert.Equal(seMatches, visibleChoices);
                Assert.All(
                    visibleChoices,
                    choice => Assert.True(
                        choice.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase),
                        $"{choice.Name} does not match the typed prefix filter."));
                if (midNameSeChoices.Count > 0)
                {
                    Assert.All(
                        midNameSeChoices,
                        excluded => Assert.DoesNotContain(excluded, visibleChoices));
                }
                Assert.Equal("se", window.FontFamilyBox.Text);
                Assert.Equal(2, editableTextBox.CaretIndex);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                // Escape drops the filter and restores the committed font.
                var escapeArgs = RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Escape);
                DrainDispatcherIdle();

                Assert.True(escapeArgs.Handled);
                Assert.Equal(allChoices.Count, window.FontFamilyList.Items.Count);
                Assert.Equal(initialChoice.Name, window.FontFamilyBox.Text);
                Assert.Equal(initialChoice, window.FontFamilyList.SelectedItem);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_FocusOpensFullList_AndClickWhileFocusedReopensWhenDismissed()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var allChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                var initialChoice = allChoices.First(c =>
                    allChoices.Count(other => other.Name.StartsWith(c.Name, StringComparison.OrdinalIgnoreCase)) < allChoices.Count);

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);
                var editableTextBox = window.FontFamilyBox;

                Assert.False(window.FontFamilyPopup.IsOpen);
                Assert.Equal(initialChoice.Name, editableTextBox.Text);

                editableTextBox.Focus();
                Keyboard.Focus(editableTextBox);
                DrainDispatcherIdle();

                Assert.True(editableTextBox.IsKeyboardFocusWithin);
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(allChoices.Count, window.FontFamilyList.Items.Count);
                Assert.Equal(initialChoice, window.FontFamilyList.SelectedItem);
                Assert.Equal(initialChoice.Name, editableTextBox.Text);

                // Dismiss the popup while keeping keyboard focus inside the box.
                window.FontFamilyPopup.IsOpen = false;
                DrainDispatcherIdle();

                Assert.False(window.FontFamilyPopup.IsOpen);
                Assert.True(editableTextBox.IsKeyboardFocusWithin);

                // Clicking inside the already-focused box reopens the full list without swallowing the click.
                var clickArgs = RaisePreviewMouseLeftButtonDown(editableTextBox);
                DrainDispatcherIdle();

                Assert.False(clickArgs.Handled);
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(allChoices.Count, window.FontFamilyList.Items.Count);
                Assert.Equal(initialChoice, window.FontFamilyList.SelectedItem);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_NonMatchingQueryClosesWithoutWiping_AndBackspaceToEmptyReopensFullList()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var allChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                var sePrefixMatches = allChoices
                    .Where(c => c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var midNameSeChoices = allChoices
                    .Where(c => c.Name.Contains("se", StringComparison.OrdinalIgnoreCase)
                        && !c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Assert.NotEmpty(sePrefixMatches);

                const string noMatchQuery = "zxqv_no_font";
                Assert.DoesNotContain(
                    allChoices,
                    c => c.Name.StartsWith(noMatchQuery, StringComparison.OrdinalIgnoreCase));

                var initialChoice = allChoices[0];
                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);
                var editableTextBox = window.FontFamilyBox;
                editableTextBox.Focus();
                Keyboard.Focus(editableTextBox);
                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);

                // Prefix filter uses StartsWith rather than Contains.
                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, "se");
                DrainDispatcherIdle();

                var visibleForPrefix = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                Assert.Equal(sePrefixMatches, visibleForPrefix);
                if (midNameSeChoices.Count > 0)
                {
                    Assert.All(midNameSeChoices, excluded => Assert.DoesNotContain(excluded, visibleForPrefix));
                }

                // Non-matching query hides the popup without wiping or reverting the typed text or caret.
                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, noMatchQuery);
                DrainDispatcherIdle();

                Assert.False(window.FontFamilyPopup.IsOpen);
                Assert.Equal(noMatchQuery, editableTextBox.Text);
                Assert.Equal(noMatchQuery.Length, editableTextBox.CaretIndex);
                Assert.Empty(window.FontFamilyList.Items);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                // Backspacing all the way to "" keeps/reopens the popup with all fonts and CaretIndex == 0.
                for (var i = 0; i < noMatchQuery.Length; i++)
                {
                    SendBackspace(editableTextBox);
                }

                DrainDispatcherIdle();

                Assert.Equal(string.Empty, editableTextBox.Text);
                Assert.Equal(0, editableTextBox.CaretIndex);
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(allChoices.Count, window.FontFamilyList.Items.Count);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_ZeroMatchCloseThenImmediateBackspaceMidFade_ClickOutsideStillCommits()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var allChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                var initialChoice = allChoices.First(c =>
                    !c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(allChoices, c => c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase));

                var nonMatchingSuffix = new[] { "z", "q", "x", "!" }
                    .First(suffix => !allChoices.Any(c =>
                        c.Name.StartsWith("se" + suffix, StringComparison.OrdinalIgnoreCase)));

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);
                var editableTextBox = window.FontFamilyBox;
                editableTextBox.Focus();
                Keyboard.Focus(editableTextBox);
                DrainDispatcherIdle();

                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, "se");
                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.NotEmpty(window.FontFamilyList.Items);

                // Close due to 0 matches, then immediately Backspace mid-fade (without draining dispatcher)
                // so the popup reopens before Fade-out completes.
                SendTextInput(editableTextBox, nonMatchingSuffix);
                Assert.False(window.FontFamilyPopup.IsOpen);
                Assert.Equal("se" + nonMatchingSuffix, editableTextBox.Text);

                SendBackspace(editableTextBox);
                Assert.Equal("se", editableTextBox.Text);
                Assert.True(window.FontFamilyPopup.IsOpen);

                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.NotEmpty(window.FontFamilyList.Items);
                Assert.Empty(harness.ApplyCalls);

                // Clicking outside afterward must still close the popup, restore the full list, and commit "se".
                Assert.False(window.FontFamilyPickerRoot.IsMouseOver);
                RaisePreviewMouseDown(window.PageScroll, MouseButton.Left);

                PumpUntil(() => !window.FontFamilyPopup.IsOpen && window.FontFamilyList.Items.Count == allChoices.Count);
                PumpUntil(() => harness.ApplyCalls.Count == 1);

                Assert.Equal(allChoices.Count, window.FontFamilyList.Items.Count);
                var apply = harness.ApplyCalls[0];
                Assert.NotNull(apply.SharedWrite);
                Assert.Equal("se", apply.SharedWrite!.Settings.FontFamily);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_ClosingDropDown_RestoresFullListAndCommitsTypedName()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var allChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                var initialChoice = allChoices[0];

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);
                window.FontFamilyPopup.IsOpen = true;
                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);

                var editableTextBox = window.FontFamilyBox;

                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, "se");
                DrainDispatcherIdle();

                Assert.True(
                    window.FontFamilyList.Items.Count < allChoices.Count,
                    "The open drop-down should only show fonts matching the typed query.");

                window.FontFamilyPopup.IsOpen = false;
                PumpUntil(() => window.FontFamilyList.Items.Count == allChoices.Count);

                Assert.Equal(allChoices.Count, window.FontFamilyList.Items.Count);

                PumpUntil(() => harness.ApplyCalls.Count == 1);
                var apply = harness.ApplyCalls[0];
                Assert.NotNull(apply.SharedWrite);
                Assert.Equal("se", apply.SharedWrite!.Settings.FontFamily);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_ArrowBrowseAndEscape_RevertsWithoutApplyingOrPersistingOnClose()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            var closed = false;
            try
            {
                var choices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                Assert.True(choices.Count >= 2);

                var initialChoice = choices[0];
                var browsedChoice = choices[1];
                Assert.NotEqual(initialChoice.Name, browsedChoice.Name);

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);

                window.FontFamilyPopup.IsOpen = true;
                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(initialChoice, window.FontFamilyList.SelectedItem);

                // Arrow keys highlight the next row without rewriting the edited text.
                RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Down);
                DrainDispatcherIdle();

                Assert.Equal(browsedChoice, window.FontFamilyList.SelectedItem);
                Assert.Equal(initialChoice.Name, window.FontFamilyBox.Text);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                // Escape cancels browsing, closes the dropdown, and reverts to the prior font.
                var escapeArgs = RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Escape);
                DrainDispatcherIdle();

                Assert.True(escapeArgs.Handled);
                Assert.False(window.FontFamilyPopup.IsOpen);
                Assert.Equal(initialChoice.Name, window.FontFamilyBox.Text);
                Assert.Equal(initialChoice, window.FontFamilyList.SelectedItem);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                closed = true;
                window.CloseForExit();

                Assert.Empty(harness.PersistSharedCalls);
                Assert.Empty(harness.ApplyCalls);
            }
            finally
            {
                if (!closed)
                {
                    window.CloseForExit();
                }
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_ArrowBrowseAndCloseDropDown_CommitsSelectedFontViaApply()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var choices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                Assert.True(choices.Count >= 2);

                var initialChoice = choices[0];
                var selectedChoice = choices[1];
                Assert.NotEqual(initialChoice.Name, selectedChoice.Name);

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = initialChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);

                window.FontFamilyPopup.IsOpen = true;
                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(initialChoice, window.FontFamilyList.SelectedItem);

                // Pressing Down from the pre-selected committed choice moves to the second row.
                RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Down);
                DrainDispatcherIdle();

                Assert.Equal(selectedChoice, window.FontFamilyList.SelectedItem);
                Assert.False(commitTimer.IsEnabled);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);

                // Closing the dropdown normally commits the highlighted selection.
                window.FontFamilyPopup.IsOpen = false;

                PumpUntil(() => harness.ApplyCalls.Count == 1);
                var apply = harness.ApplyCalls[0];
                Assert.NotNull(apply.SharedWrite);
                Assert.Equal(selectedChoice.Name, apply.SharedWrite!.Settings.FontFamily);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_EnterCommitsFirstPrefixMatch_UnlessExactMatchOrArrowHighlighted()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var allChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                var seMatches = allChoices
                    .Where(c => c.Name.StartsWith("se", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Assert.True(
                    seMatches.Count >= 2,
                    $"Need at least two installed fonts starting with \"se\" (found {seMatches.Count}).");

                var firstSe = seMatches[0];
                var laterSe = seMatches.FirstOrDefault(c =>
                    string.Equals(c.Name, "Segoe UI", StringComparison.OrdinalIgnoreCase) && c != firstSe)
                    ?? seMatches[^1];
                Assert.NotEqual(firstSe, laterSe);

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = laterSe.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                ShowWindowOffscreen(window);
                var editableTextBox = window.FontFamilyBox;

                // 1. Committed font remains highlighted while still present in the filtered list,
                //    but pressing Enter without arrow navigation still picks the first "se*" match.
                editableTextBox.Focus();
                Keyboard.Focus(editableTextBox);
                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(laterSe, window.FontFamilyList.SelectedItem);

                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, "se");
                DrainDispatcherIdle();

                Assert.Equal(seMatches, window.FontFamilyList.Items.Cast<SettingsWindow.FontFamilyChoice>().ToList());
                Assert.Equal(laterSe, window.FontFamilyList.SelectedItem);
                Assert.Empty(harness.ApplyCalls);

                var prefixEnter = RaisePreviewKeyDown(window, editableTextBox, Key.Enter);
                Assert.True(prefixEnter.Handled);

                PumpUntil(() =>
                    !window.FontFamilyPopup.IsOpen
                    && window.FontFamilyList.Items.Count == allChoices.Count
                    && harness.ApplyCalls.Count == 1);
                DrainDispatcherIdle();

                Assert.Equal(firstSe.Name, editableTextBox.Text);
                Assert.Equal(firstSe, window.FontFamilyList.SelectedItem);
                Assert.Equal(firstSe.Name, harness.ApplyCalls[0].SharedWrite!.Settings.FontFamily);

                // 2. Typing "se" and arrowing Down commits the arrow-highlighted row on Enter.
                var arrowTarget = seMatches[1];
                Assert.NotEqual(firstSe, arrowTarget);

                editableTextBox.Focus();
                Keyboard.Focus(editableTextBox);
                DrainDispatcherIdle();
                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(firstSe, window.FontFamilyList.SelectedItem);

                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, "se");
                DrainDispatcherIdle();
                Assert.Equal(firstSe, window.FontFamilyList.SelectedItem);

                RaisePreviewKeyDown(window, editableTextBox, Key.Down);
                DrainDispatcherIdle();
                Assert.Equal(arrowTarget, window.FontFamilyList.SelectedItem);

                var arrowEnter = RaisePreviewKeyDown(window, editableTextBox, Key.Enter);
                Assert.True(arrowEnter.Handled);

                PumpUntil(() =>
                    !window.FontFamilyPopup.IsOpen
                    && window.FontFamilyList.Items.Count == allChoices.Count
                    && harness.ApplyCalls.Count == 2);
                DrainDispatcherIdle();

                Assert.Equal(arrowTarget.Name, editableTextBox.Text);
                Assert.Equal(arrowTarget, window.FontFamilyList.SelectedItem);
                Assert.Equal(arrowTarget.Name, harness.ApplyCalls[1].SharedWrite!.Settings.FontFamily);

                // 3. Typing an exact font name (case-insensitive) picks the exact font on Enter.
                var exactTarget = arrowTarget == laterSe ? firstSe : laterSe;

                editableTextBox.Focus();
                Keyboard.Focus(editableTextBox);
                DrainDispatcherIdle();

                editableTextBox.SelectAll();
                SendTextInput(editableTextBox, exactTarget.Name.ToLowerInvariant());
                DrainDispatcherIdle();

                var exactEnter = RaisePreviewKeyDown(window, editableTextBox, Key.Enter);
                Assert.True(exactEnter.Handled);

                PumpUntil(() =>
                    !window.FontFamilyPopup.IsOpen
                    && window.FontFamilyList.Items.Count == allChoices.Count
                    && harness.ApplyCalls.Count == 3);
                DrainDispatcherIdle();

                Assert.Equal(exactTarget.Name, editableTextBox.Text);
                Assert.Equal(exactTarget, window.FontFamilyList.SelectedItem);
                Assert.Equal(exactTarget.Name, harness.ApplyCalls[2].SharedWrite!.Settings.FontFamily);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_OpeningViaFocusOrButton_SelectsAndScrollsToCommittedFont_AndSyncPreservesIt()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                var allChoices = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .ToList();
                Assert.True(allChoices.Count >= 30);

                var committedChoice = allChoices[^5];

                // Case-insensitive load still matches the installed FontFamilyChoice.
                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = committedChoice.Name.ToLowerInvariant() },
                        null));
                Assert.Equal(committedChoice, window.FontFamilyList.SelectedItem);
                Assert.Equal(committedChoice.Name, window.FontFamilyBox.Text);

                window.UpdateData(
                    GetLiveConfig(window).Clone(),
                    Array.Empty<CharacterEntry>(),
                    new[] { CreatePrimaryMonitor() },
                    new SharedOverlayLoadResult(
                        SharedOverlayLoadStatus.Loaded,
                        @"C:\lib",
                        @"C:\lib\overlay.shared.toml",
                        SharedOverlaySettings.Default with { FontFamily = committedChoice.Name },
                        null));

                var commitTimer = GetCommitTimer(window);
                PumpUntil(() => !commitTimer.IsEnabled);

                // SyncFontFamilyBox during UpdateData already highlights the committed choice.
                Assert.Equal(committedChoice, window.FontFamilyList.SelectedItem);
                Assert.Equal(committedChoice.Name, window.FontFamilyBox.Text);

                ShowWindowOffscreen(window);

                // 1. Focusing the box opens the popup with committedChoice selected (lime pill) and scrolled into view.
                window.FontFamilyBox.Focus();
                Keyboard.Focus(window.FontFamilyBox);

                ScrollViewer? dropDownScroll = null;
                PumpUntil(() =>
                {
                    if (!window.FontFamilyPopup.IsOpen)
                    {
                        return false;
                    }

                    window.FontFamilyList.ApplyTemplate();
                    dropDownScroll = window.FontFamilyList.Template?.FindName("DropDownScroll", window.FontFamilyList) as ScrollViewer;
                    if (dropDownScroll is null)
                    {
                        return false;
                    }

                    dropDownScroll.UpdateLayout();
                    return dropDownScroll.ActualHeight > 0 && dropDownScroll.VerticalOffset > 0;
                });
                DrainDispatcherIdle();

                Assert.Equal(committedChoice, window.FontFamilyList.SelectedItem);
                Assert.True(dropDownScroll!.VerticalOffset > 0.0);

                var focusedContainer = Assert.IsType<ListBoxItem>(
                    window.FontFamilyList.ItemContainerGenerator.ContainerFromItem(committedChoice));
                Assert.True(focusedContainer.IsSelected);
                focusedContainer.ApplyTemplate();
                var itemBorder = Assert.IsType<Border>(focusedContainer.Template.FindName("ItemBorder", focusedContainer));
                var nameText = Assert.IsType<TextBlock>(focusedContainer.Template.FindName("NameText", focusedContainer));
                var pillBrush = Assert.IsType<SolidColorBrush>(itemBorder.Background);
                Assert.True(
                    pillBrush.Color.A == 0xFF && pillBrush.Color.R > 0x80 && pillBrush.Color.G > 0xA0 && pillBrush.Color.B < 0x40,
                    $"Expected lime-yellow selected pill background, got {pillBrush.Color}.");
                var nameBrush = Assert.IsType<SolidColorBrush>(nameText.Foreground);
                Assert.Equal(Colors.Black, nameBrush.Color);

                // 2. Typing a filter and pressing Escape restores the full list and keeps committedChoice selected.
                window.FontFamilyBox.SelectAll();
                SendTextInput(window.FontFamilyBox, "zxqv_no_match");
                DrainDispatcherIdle();
                Assert.False(window.FontFamilyPopup.IsOpen);

                var escapeArgs = RaisePreviewKeyDown(window, window.FontFamilyBox, Key.Escape);
                DrainDispatcherIdle();
                Assert.True(escapeArgs.Handled);
                Assert.Equal(allChoices.Count, window.FontFamilyList.Items.Count);
                Assert.Equal(committedChoice.Name, window.FontFamilyBox.Text);
                Assert.Equal(committedChoice, window.FontFamilyList.SelectedItem);

                // 3. Clicking the dropdown button also opens the popup with committedChoice selected and scrolled into view.
                window.FontFamilyBox.Focus();
                Keyboard.Focus(window.FontFamilyBox);
                PumpUntil(() => window.FontFamilyPopup.IsOpen);
                DrainDispatcherIdle();
                dropDownScroll.ScrollToVerticalOffset(0.0);
                PumpUntil(() => dropDownScroll.VerticalOffset == 0.0);
                window.FontFamilyPopup.IsOpen = false;
                Keyboard.ClearFocus();
                PumpUntil(() => !window.FontFamilyPopup.IsOpen && !dropDownScroll.IsVisible);
                DrainDispatcherIdle();

                window.FontFamilyDropDownButton.RaiseEvent(
                    new RoutedEventArgs(ButtonBase.ClickEvent, window.FontFamilyDropDownButton));
                PumpUntil(() => window.FontFamilyPopup.IsOpen && dropDownScroll.VerticalOffset > 0);
                DrainDispatcherIdle();

                Assert.True(window.FontFamilyPopup.IsOpen);
                Assert.Equal(allChoices.Count, window.FontFamilyList.Items.Count);
                Assert.Equal(committedChoice, window.FontFamilyList.SelectedItem);
                Assert.True(dropDownScroll.VerticalOffset > 0.0);

                var buttonContainer = Assert.IsType<ListBoxItem>(
                    window.FontFamilyList.ItemContainerGenerator.ContainerFromItem(committedChoice));
                Assert.True(buttonContainer.IsSelected);

                // Clicking the dropdown button again closes it without dirtying or applying.
                window.FontFamilyDropDownButton.RaiseEvent(
                    new RoutedEventArgs(ButtonBase.ClickEvent, window.FontFamilyDropDownButton));
                DrainDispatcherIdle();
                Assert.False(window.FontFamilyPopup.IsOpen);
                Assert.False(GetSharedDirty(window));
                Assert.Empty(harness.ApplyCalls);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void FontFamilyPicker_DropDownCloseMidGlide_StopsSmoothScrollWithoutSnappingToZero()
    {
        StaWpfHost.Run(() =>
        {
            var window = CreateShownScrollableWindow();
            try
            {
                var dropDownScroll = OpenFontFamilyDropDownAndGetScrollViewer(window);
                var overDropDownCenter = new Point(dropDownScroll.ActualWidth / 2.0, dropDownScroll.ActualHeight / 2.0);

                // First notch partially scrolls the dropdown so VerticalOffset > 0.
                var firstWheel = RaisePreviewMouseWheel(window, dropDownScroll, overDropDownCenter, delta: -120);
                Assert.True(firstWheel.Handled);
                PumpUntil(() => dropDownScroll.VerticalOffset >= 15.0);

                // Start a second smooth glide and close the dropdown immediately mid-glide.
                var secondWheel = RaisePreviewMouseWheel(window, dropDownScroll, overDropDownCenter, delta: -120);
                Assert.True(secondWheel.Handled);
                Assert.True(dropDownScroll.HasAnimatedProperties);

                var offsetBeforeClose = dropDownScroll.VerticalOffset;
                Assert.InRange(offsetBeforeClose, 15.0, 60.0);

                window.FontFamilyPopup.IsOpen = false;

                // Flipping IsOpen to false must synchronously invoke
                // OnFontDropDownOpenChanged -> StopFontDropDownGlide before Popup fade-out.
                Assert.False(dropDownScroll.HasAnimatedProperties);
                Assert.Equal(offsetBeforeClose, dropDownScroll.VerticalOffset, precision: 3);

                DrainDispatcherIdle();
                dropDownScroll.UpdateLayout();

                Assert.False(dropDownScroll.HasAnimatedProperties);
                Assert.Equal(offsetBeforeClose, dropDownScroll.VerticalOffset, precision: 3);
                Assert.True(dropDownScroll.VerticalOffset > 0.0);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void ThickCaret_AttachDetachUnloadScrollAndEmptyNameFontSizeBox_BehaveCleanly()
    {
        StaWpfHost.Run(() =>
        {
            var window = CreateShownScrollableWindow();
            try
            {
                var box = window.NameFontSizeBox;
                Assert.True(ThickCaret.GetWidth(box) > 0.0);

                var layer = AdornerLayer.GetAdornerLayer(box);
                Assert.NotNull(layer);

                var adorners = layer!.GetAdorners(box);
                Assert.NotNull(adorners);
                var adorner = Assert.Single(adorners!);
                Assert.Equal("CaretAdorner", adorner.GetType().Name);
                Assert.Same(Brushes.Transparent, box.CaretBrush);

                // Empty centered NameFontSizeBox reports a character origin past Padding.Left.
                box.Text = string.Empty;
                box.UpdateLayout();
                var emptyRect = box.GetRectFromCharacterIndex(0, false);
                Assert.False(emptyRect.IsEmpty);
                Assert.True(emptyRect.Left > box.Padding.Left);

                // Scrolling a ThickCaret-enabled TextBox keeps the adorner responsive without throwing.
                var pathBox = window.LibraryPathBox;
                var pathLayer = AdornerLayer.GetAdornerLayer(pathBox);
                Assert.NotNull(pathLayer);
                Assert.Single(pathLayer!.GetAdorners(pathBox)!);
                pathBox.Text = new string('A', 200);
                pathBox.UpdateLayout();
                var pathHost = Assert.IsType<ScrollViewer>(pathBox.Template.FindName("PART_ContentHost", pathBox));
                pathHost.ScrollToHorizontalOffset(40.0);
                pathBox.UpdateLayout();
                DrainDispatcherIdle();

                // Setting ThickCaret.Width to 0 detaches the adorner and restores the native CaretBrush.
                ThickCaret.SetWidth(box, 0.0);
                Assert.Null(layer.GetAdorners(box));
                Assert.NotSame(Brushes.Transparent, box.CaretBrush);

                // Re-attaching works cleanly and Unloaded detaches without throwing.
                ThickCaret.SetWidth(box, 2.0);
                Assert.Single(layer.GetAdorners(box)!);
                box.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent, box));
                Assert.Null(layer.GetAdorners(box));
                Assert.NotSame(Brushes.Transparent, box.CaretBrush);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void ThickCaret_FontFamilyBox_NeverDrawsLeftEdgeFallbackDuringEditsAndRepaintsOnArrowAndSelection()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            EventHandler? onRendering = null;
            try
            {
                ShowWindowOffscreen(window);
                var box = window.FontFamilyBox;
                Assert.True(box.IsEnabled);

                var caretWidth = ThickCaret.GetWidth(box);
                Assert.True(caretWidth > 0.0);
                var syntheticFallbackWidth = Math.Max(1.0, box.FontSize * 0.5);
                Assert.NotEqual(caretWidth, syntheticFallbackWidth, precision: 2);

                var layer = AdornerLayer.GetAdornerLayer(box);
                Assert.NotNull(layer);
                var adorner = Assert.Single(layer!.GetAdorners(box)!);

                box.Focus();
                Keyboard.Focus(box);
                DrainDispatcherIdle();
                Assert.True(box.IsKeyboardFocusWithin);

                var observedNonEmptyEditRects = new List<(string Text, IReadOnlyList<Rect> Rects)>();
                onRendering = (_, _) =>
                {
                    if (box.Text.Length > 0 && box.SelectionLength == 0)
                    {
                        observedNonEmptyEditRects.Add((box.Text, GetRenderedCaretRects(adorner)));
                    }
                };
                CompositionTarget.Rendering += onRendering;

                // Type multiple characters one by one and verify the rendered caret never falls back
                // to the synthetic FontSize * 0.5 left-edge rect and advances monotonically.
                box.SelectAll();
                const string typedText = "Segoe";
                var typingLefts = new List<double>();
                for (var i = 0; i < typedText.Length; i++)
                {
                    SendTextInput(box, typedText[i].ToString());
                    DrainDispatcherIdle();

                    var expectedPrefix = typedText[..(i + 1)];
                    Assert.Equal(expectedPrefix, box.Text);
                    Assert.Equal(i + 1, box.CaretIndex);

                    var rendered = Assert.Single(GetRenderedCaretRects(adorner));
                    Assert.Equal(caretWidth, rendered.Width, precision: 3);
                    Assert.True(rendered.Left > box.Padding.Left);

                    var charRect = box.GetRectFromCharacterIndex(i, true);
                    Assert.False(charRect.IsEmpty);
                    Assert.Equal(charRect.Right - (caretWidth / 2.0), rendered.Left, precision: 3);

                    if (typingLefts.Count > 0)
                    {
                        Assert.True(rendered.Left > typingLefts[^1]);
                    }

                    typingLefts.Add(rendered.Left);
                }

                // Backspace one character at a time down to 1 character and verify monotonic leftward
                // tracking with exact trailing-edge alignment.
                var previousLeft = typingLefts[^1];
                for (var len = typedText.Length - 1; len >= 1; len--)
                {
                    SendBackspace(box);
                    DrainDispatcherIdle();

                    var expectedPrefix = typedText[..len];
                    Assert.Equal(expectedPrefix, box.Text);
                    Assert.Equal(len, box.CaretIndex);

                    var rendered = Assert.Single(GetRenderedCaretRects(adorner));
                    Assert.Equal(caretWidth, rendered.Width, precision: 3);
                    Assert.True(rendered.Left > box.Padding.Left);

                    var charRect = box.GetRectFromCharacterIndex(len - 1, true);
                    Assert.False(charRect.IsEmpty);
                    Assert.Equal(charRect.Right - (caretWidth / 2.0), rendered.Left, precision: 3);
                    Assert.True(rendered.Left < previousLeft);
                    previousLeft = rendered.Left;
                }

                // No intermediate render frame for non-empty text may ever draw the synthetic fallback rect.
                Assert.NotEmpty(observedNonEmptyEditRects);
                foreach (var (textSnapshot, rects) in observedNonEmptyEditRects)
                {
                    foreach (var rect in rects)
                    {
                        var isSyntheticLeftEdgeFallback =
                            Math.Abs(rect.Width - syntheticFallbackWidth) < 0.05
                            && Math.Abs(rect.Left - box.Padding.Left) < 0.05;
                        Assert.False(
                            isSyntheticLeftEdgeFallback,
                            $"Observed synthetic left-edge fallback rect {rect} for non-empty text \"{textSnapshot}\".");
                        Assert.Equal(caretWidth, rect.Width, precision: 3);
                    }
                }

                // Backspacing the final character to "" keeps the caret at Padding.Left without throwing.
                SendBackspace(box);
                DrainDispatcherIdle();
                Assert.Equal(string.Empty, box.Text);
                Assert.Equal(0, box.CaretIndex);
                var emptyRect = Assert.Single(GetRenderedCaretRects(adorner));
                Assert.Equal(caretWidth, emptyRect.Width, precision: 3);

                // Pure arrow and selection moves on unchanged text must still repaint immediately.
                SendTextInput(box, typedText);
                DrainDispatcherIdle();
                Assert.Equal(typedText, box.Text);
                Assert.Equal(typedText.Length, box.CaretIndex);
                var endCaretRect = Assert.Single(GetRenderedCaretRects(adorner));

                EditingCommands.MoveLeftByCharacter.Execute(null, box);
                DrainDispatcherIdle();
                Assert.Equal(typedText, box.Text);
                Assert.Equal(typedText.Length - 1, box.CaretIndex);
                var movedLeftRect = Assert.Single(GetRenderedCaretRects(adorner));
                Assert.True(movedLeftRect.Left < endCaretRect.Left);
                Assert.Equal(
                    box.GetRectFromCharacterIndex(typedText.Length - 2, true).Right - (caretWidth / 2.0),
                    movedLeftRect.Left,
                    precision: 3);

                EditingCommands.MoveRightByCharacter.Execute(null, box);
                DrainDispatcherIdle();
                Assert.Equal(typedText.Length, box.CaretIndex);
                var movedRightRect = Assert.Single(GetRenderedCaretRects(adorner));
                Assert.Equal(endCaretRect.Left, movedRightRect.Left, precision: 3);

                // Expanding a selection hides the caret immediately; collapsing repaints it.
                EditingCommands.SelectLeftByCharacter.Execute(null, box);
                DrainDispatcherIdle();
                Assert.Equal(typedText, box.Text);
                Assert.Equal(1, box.SelectionLength);
                Assert.Empty(GetRenderedCaretRects(adorner));

                EditingCommands.MoveLeftByCharacter.Execute(null, box);
                DrainDispatcherIdle();
                Assert.Equal(0, box.SelectionLength);
                Assert.Equal(typedText.Length - 1, box.CaretIndex);
                var collapsedRect = Assert.Single(GetRenderedCaretRects(adorner));
                Assert.Equal(movedLeftRect.Left, collapsedRect.Left, precision: 3);
            }
            finally
            {
                if (onRendering is not null)
                {
                    CompositionTarget.Rendering -= onRendering;
                }

                window.CloseForExit();
            }
        });
    }

    private static (
        System.Windows.Shapes.Path GreenRing,
        System.Windows.Shapes.Path CheckMark,
        System.Windows.Shapes.Path CheckKnockout,
        ScaleTransform BadgeSquishScale,
        ScaleTransform BadgePressScale)
        GetCheckBoxTemplateParts(CheckBox checkBox)
    {
        checkBox.ApplyTemplate();
        return (
            Assert.IsType<System.Windows.Shapes.Path>(checkBox.Template.FindName("GreenRing", checkBox)),
            Assert.IsType<System.Windows.Shapes.Path>(checkBox.Template.FindName("CheckMark", checkBox)),
            Assert.IsType<System.Windows.Shapes.Path>(checkBox.Template.FindName("CheckKnockout", checkBox)),
            Assert.IsType<ScaleTransform>(checkBox.Template.FindName("BadgeSquishScale", checkBox)),
            Assert.IsType<ScaleTransform>(checkBox.Template.FindName("BadgePressScale", checkBox)));
    }

    [Fact]
    public void StartupCheckBoxes_ResolveZzzCheckBoxStyle_AndInstantiateTemplateParts()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                ShowWindowOffscreen(window);

                var expectedStyle = Assert.IsType<Style>(window.Resources["ZzzCheckBoxStyle"]);

                foreach (var checkBox in new[] { window.StartWithWindowsCheck, window.StartMinimizedCheck })
                {
                    Assert.Same(expectedStyle, checkBox.Style);

                    var (greenRing, checkMark, checkKnockout, squishScale, pressScale) =
                        GetCheckBoxTemplateParts(checkBox);

                    Assert.NotNull(greenRing);
                    Assert.NotNull(checkMark);
                    Assert.NotNull(checkKnockout);
                    Assert.NotSame(squishScale, pressScale);
                    Assert.Equal(1.0, squishScale.ScaleX);
                    Assert.Equal(1.0, squishScale.ScaleY);
                    Assert.Equal(1.0, pressScale.ScaleX);
                    Assert.Equal(1.0, pressScale.ScaleY);
                }
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void StartupCheckBoxes_ToggleIsChecked_OnlyCheckMarkAndKnockoutChangeVisibility_GreenRingStaysVisible()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                ShowWindowOffscreen(window);

                foreach (var checkBox in new[] { window.StartWithWindowsCheck, window.StartMinimizedCheck })
                {
                    var (greenRing, checkMark, checkKnockout, _, _) = GetCheckBoxTemplateParts(checkBox);

                    Assert.False(checkBox.IsChecked);
                    Assert.Equal(Visibility.Visible, greenRing.Visibility);
                    Assert.Equal(Visibility.Collapsed, checkMark.Visibility);
                    Assert.Equal(Visibility.Collapsed, checkKnockout.Visibility);

                    checkBox.IsChecked = true;
                    checkBox.UpdateLayout();
                    DrainDispatcherIdle();

                    Assert.Equal(Visibility.Visible, greenRing.Visibility);
                    Assert.Equal(Visibility.Visible, checkMark.Visibility);
                    Assert.Equal(Visibility.Visible, checkKnockout.Visibility);

                    checkBox.IsChecked = false;
                    checkBox.UpdateLayout();
                    DrainDispatcherIdle();

                    Assert.Equal(Visibility.Visible, greenRing.Visibility);
                    Assert.Equal(Visibility.Collapsed, checkMark.Visibility);
                    Assert.Equal(Visibility.Collapsed, checkKnockout.Visibility);
                }
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void StartupCheckBoxes_ClickAndToggle_UpdatesConfigCommitsAndSettlesBadgeSquishScale()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                ShowWindowOffscreen(window);
                var expectedApplyCount = 0;

                void VerifyClickToggleCycle(
                    CheckBox checkBox,
                    Func<AppConfig, bool> readFlag,
                    ApplyScope expectedScope)
                {
                    var (_, _, _, squishScale, pressScale) = GetCheckBoxTemplateParts(checkBox);
                    Assert.False(readFlag(GetLiveConfig(window)));
                    Assert.False(squishScale.HasAnimatedProperties);
                    Assert.Equal(1.0, squishScale.ScaleX);
                    Assert.Equal(1.0, squishScale.ScaleY);

                    // Toggle on and raise ButtonBase.ClickEvent like a real user click.
                    checkBox.IsChecked = true;
                    checkBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, checkBox));

                    Assert.True(readFlag(GetLiveConfig(window)));
                    Assert.True(squishScale.HasAnimatedProperties);
                    Assert.Equal(1.0, pressScale.ScaleX);
                    Assert.Equal(1.0, pressScale.ScaleY);

                    expectedApplyCount++;
                    var onDeadline = Environment.TickCount64 + 320;
                    PumpUntil(() =>
                        harness.ApplyCalls.Count == expectedApplyCount
                        && Environment.TickCount64 >= onDeadline
                        && Math.Abs(squishScale.ScaleX - 1.0) < 0.0001
                        && Math.Abs(squishScale.ScaleY - 1.0) < 0.0001);
                    DrainDispatcherIdle();

                    var onApply = harness.ApplyCalls[expectedApplyCount - 1];
                    Assert.Equal(expectedScope, onApply.Scope);
                    Assert.True(readFlag(onApply.Config));
                    Assert.Equal(1.0, squishScale.ScaleX, precision: 4);
                    Assert.Equal(1.0, squishScale.ScaleY, precision: 4);

                    // Toggle off and fire consecutive Click events to ensure the squish storyboard restarts and settles cleanly.
                    checkBox.IsChecked = false;
                    checkBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, checkBox));
                    checkBox.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, checkBox));

                    Assert.False(readFlag(GetLiveConfig(window)));
                    Assert.True(squishScale.HasAnimatedProperties);

                    expectedApplyCount++;
                    var offDeadline = Environment.TickCount64 + 320;
                    PumpUntil(() =>
                        harness.ApplyCalls.Count == expectedApplyCount
                        && Environment.TickCount64 >= offDeadline
                        && Math.Abs(squishScale.ScaleX - 1.0) < 0.0001
                        && Math.Abs(squishScale.ScaleY - 1.0) < 0.0001);
                    DrainDispatcherIdle();

                    var offApply = harness.ApplyCalls[expectedApplyCount - 1];
                    Assert.Equal(expectedScope, offApply.Scope);
                    Assert.False(readFlag(offApply.Config));
                    Assert.Equal(1.0, squishScale.ScaleX, precision: 4);
                    Assert.Equal(1.0, squishScale.ScaleY, precision: 4);
                }

                VerifyClickToggleCycle(
                    window.StartWithWindowsCheck,
                    c => c.StartWithWindows,
                    ApplyScope.Full);

                VerifyClickToggleCycle(
                    window.StartMinimizedCheck,
                    c => c.StartMinimized,
                    ApplyScope.Light);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    private static Border GetParameterRowFocusAccentRing(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null;)
        {
            if (current is HeaderedContentControl row)
            {
                row.ApplyTemplate();
                return Assert.IsType<Border>(row.Template.FindName("FocusAccentRing", row));
            }

            current = current is ContentElement
                ? LogicalTreeHelper.GetParent(current)
                : VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
        }

        throw new InvalidOperationException("Control is not hosted inside a ZzzParameterRowStyle row.");
    }

    private static (Thumb Thumb, System.Windows.Shapes.Ellipse DragOverlay) GetSliderThumbAndDragOverlay(Slider slider)
    {
        slider.ApplyTemplate();
        var track = Assert.IsType<Track>(slider.Template.FindName("PART_Track", slider));
        var thumb = Assert.IsType<Thumb>(track.Thumb);
        thumb.ApplyTemplate();

        Assert.Null(thumb.Template.FindName("DragHalo", thumb));
        Assert.False(ContainsNamedVisualDescendant(thumb, "DragHalo"));

        var dragOverlay = Assert.IsType<System.Windows.Shapes.Ellipse>(
            thumb.Template.FindName("DragOverlay", thumb));
        return (thumb, dragOverlay);
    }

    private static bool ContainsNamedVisualDescendant(DependencyObject root, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && string.Equals(fe.Name, name, StringComparison.Ordinal))
            {
                return true;
            }

            if (ContainsNamedVisualDescendant(child, name))
            {
                return true;
            }
        }

        return false;
    }

    private static MouseButtonEventArgs RaiseMouseButtonEvent(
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

    [Fact]
    public void Sliders_AreNotFocusable_HaveDragOverlayWithoutDragHalo_AndAnimateDragWithoutFocusRing()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            try
            {
                ShowWindowOffscreen(window);

                var allSliders = new[]
                {
                    window.RadiusSlider,
                    window.EdgeBlurSlider,
                    window.TrailSpeedSlider,
                    window.NameFontSizeSlider,
                    window.FactionFontSizeSlider,
                    window.LetterGapSlider,
                    window.NameOffsetYSlider,
                    window.FactionOffsetYSlider,
                };

                foreach (var slider in allSliders)
                {
                    Assert.False(slider.Focusable);
                    var focusAccentRing = GetParameterRowFocusAccentRing(slider);
                    Assert.Equal(0.0, focusAccentRing.Opacity);

                    var (thumb, dragOverlay) = GetSliderThumbAndDragOverlay(slider);
                    Assert.False(thumb.Focusable);
                    Assert.Equal(0.0, dragOverlay.Opacity);
                }

                foreach (var slider in new[] { window.RadiusSlider, window.NameFontSizeSlider })
                {
                    var focusAccentRing = GetParameterRowFocusAccentRing(slider);
                    var (thumb, dragOverlay) = GetSliderThumbAndDragOverlay(slider);
                    var thumbCenter = new Point(thumb.ActualWidth / 2.0, thumb.ActualHeight / 2.0);
                    bool? handledAfterWindowPreview = null;
                    MouseButtonEventHandler spy = (_, e) => handledAfterWindowPreview = e.Handled;
                    window.PreviewMouseDown += spy;

                    try
                    {
                        using var _ = MousePositionOverride.At(thumb, thumbCenter);

                        RaisePreviewMouseDown(thumb, MouseButton.Left);
                        Assert.False(Assert.NotNull(handledAfterWindowPreview));
                        Assert.False(slider.IsKeyboardFocusWithin);
                        Assert.Null(Keyboard.FocusedElement);
                        Assert.Equal(0.0, focusAccentRing.Opacity);

                        // Prevent Mouse.Synchronize from delivering a physical LeftButton=Released
                        // MouseMove to Thumb.OnMouseMove before the 80ms DragOverlay fade-in completes.
                        MouseEventHandler suppressSyncMove = (_, args) =>
                        {
                            if (args.LeftButton == MouseButtonState.Released)
                            {
                                args.Handled = true;
                            }
                        };
                        thumb.PreviewMouseMove += suppressSyncMove;
                        try
                        {
                            RaiseMouseButtonEvent(thumb, UIElement.MouseLeftButtonDownEvent, MouseButton.Left);
                            Assert.True(thumb.IsDragging);
                            Assert.True(dragOverlay.HasAnimatedProperties);
                            Assert.False(slider.IsKeyboardFocusWithin);
                            Assert.Null(Keyboard.FocusedElement);
                            Assert.Equal(0.0, focusAccentRing.Opacity);

                            PumpUntil(() => dragOverlay.Opacity >= 0.99);
                            Assert.True(thumb.IsDragging);
                            Assert.Equal(1.0, dragOverlay.Opacity, precision: 3);
                            Assert.Equal(0.0, focusAccentRing.Opacity);
                        }
                        finally
                        {
                            thumb.PreviewMouseMove -= suppressSyncMove;
                        }

                        thumb.CancelDrag();
                        Assert.False(thumb.IsDragging);

                        PumpUntil(() => dragOverlay.Opacity <= 0.01);
                        DrainDispatcherIdle();
                        Assert.Equal(0.0, dragOverlay.Opacity, precision: 3);
                        Assert.Equal(0.0, focusAccentRing.Opacity);
                    }
                    finally
                    {
                        window.PreviewMouseDown -= spy;
                    }
                }
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void SliderPreviewMouseDown_WhileFontFamilyBoxHoldsKeyboardFocus_ClearsFocusClosesPopupCommitsAndTurnsOffFocusAccentRing()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            bool? handledAfterWindowPreview = null;
            MouseButtonEventHandler spy = (_, e) => handledAfterWindowPreview = e.Handled;
            window.PreviewMouseDown += spy;
            try
            {
                ShowWindowOffscreen(window);

                var fontBox = window.FontFamilyBox;
                var fontRing = GetParameterRowFocusAccentRing(fontBox);
                var radiusRing = GetParameterRowFocusAccentRing(window.RadiusSlider);
                var (radiusThumb, _) = GetSliderThumbAndDragOverlay(window.RadiusSlider);
                var allChoiceCount = window.FontFamilyList.Items.Count;

                var targetFont = window.FontFamilyList.Items
                    .Cast<SettingsWindow.FontFamilyChoice>()
                    .First(c => !string.Equals(c.Name, fontBox.Text, StringComparison.OrdinalIgnoreCase));

                fontBox.Focus();
                Keyboard.Focus(fontBox);
                PumpUntil(() => window.FontFamilyPopup.IsOpen);
                DrainDispatcherIdle();
                Assert.Same(fontBox, Keyboard.FocusedElement);
                Assert.True(fontBox.IsKeyboardFocusWithin);
                Assert.Equal(1.0, fontRing.Opacity);

                fontBox.Text = targetFont.Name;

                handledAfterWindowPreview = null;
                using (MousePositionOverride.At(
                           radiusThumb,
                           new Point(radiusThumb.ActualWidth / 2.0, radiusThumb.ActualHeight / 2.0)))
                {
                    RaisePreviewMouseDown(radiusThumb, MouseButton.Left);
                    Assert.False(Assert.NotNull(handledAfterWindowPreview));
                    RaiseMouseButtonEvent(radiusThumb, UIElement.MouseLeftButtonDownEvent, MouseButton.Left);
                    Assert.True(radiusThumb.IsDragging);
                    radiusThumb.CancelDrag();
                    Assert.False(radiusThumb.IsDragging);
                }

                PumpUntil(() => !window.FontFamilyPopup.IsOpen && window.FontFamilyList.Items.Count == allChoiceCount);
                DrainDispatcherIdle();
                Assert.Null(Keyboard.FocusedElement);
                Assert.False(fontBox.IsKeyboardFocusWithin);
                Assert.False(window.RadiusSlider.IsKeyboardFocusWithin);
                Assert.Equal(0.0, fontRing.Opacity);
                Assert.Equal(0.0, radiusRing.Opacity);
                Assert.Equal(targetFont.Name, fontBox.Text);

                PumpUntil(() =>
                    harness.ApplyCalls.Any(c => c.SharedWrite is not null)
                    && !GetCommitTimer(window).IsEnabled);
                var lastSharedApply = harness.ApplyCalls.Last(c => c.SharedWrite is not null);
                Assert.Equal(targetFont.Name, lastSharedApply.SharedWrite!.Settings.FontFamily);
            }
            finally
            {
                window.PreviewMouseDown -= spy;
                window.CloseForExit();
            }
        });
    }

    [Fact]
    public void SliderPreviewMouseDown_WhileNameFontSizeBoxHoldsKeyboardFocus_ClearsFocusCommitsAndTurnsOffFocusAccentRing()
    {
        StaWpfHost.Run(() =>
        {
            var harness = CreateWindowWithSharedStore(libraryFolder: @"C:\lib");
            var window = harness.Window;
            bool? handledAfterWindowPreview = null;
            MouseButtonEventHandler spy = (_, e) => handledAfterWindowPreview = e.Handled;
            window.PreviewMouseDown += spy;
            try
            {
                ShowWindowOffscreen(window);

                var nameBox = window.NameFontSizeBox;
                var nameRing = GetParameterRowFocusAccentRing(nameBox);
                var radiusRing = GetParameterRowFocusAccentRing(window.RadiusSlider);
                var (radiusThumb, _) = GetSliderThumbAndDragOverlay(window.RadiusSlider);

                nameBox.Focus();
                Keyboard.Focus(nameBox);
                DrainDispatcherIdle();
                Assert.Same(nameBox, Keyboard.FocusedElement);
                Assert.True(nameBox.IsKeyboardFocusWithin);
                Assert.Equal(1.0, nameRing.Opacity);

                nameBox.Text = "220";
                Assert.NotEqual(220.0, window.NameFontSizeSlider.Value);

                handledAfterWindowPreview = null;
                using (MousePositionOverride.At(
                           radiusThumb,
                           new Point(radiusThumb.ActualWidth / 2.0, radiusThumb.ActualHeight / 2.0)))
                {
                    RaisePreviewMouseDown(radiusThumb, MouseButton.Left);
                    Assert.False(Assert.NotNull(handledAfterWindowPreview));
                    RaiseMouseButtonEvent(radiusThumb, UIElement.MouseLeftButtonDownEvent, MouseButton.Left);
                    Assert.True(radiusThumb.IsDragging);
                    radiusThumb.CancelDrag();
                    Assert.False(radiusThumb.IsDragging);
                }

                DrainDispatcherIdle();
                Assert.Null(Keyboard.FocusedElement);
                Assert.False(nameBox.IsKeyboardFocusWithin);
                Assert.False(window.RadiusSlider.IsKeyboardFocusWithin);
                Assert.Equal(0.0, nameRing.Opacity);
                Assert.Equal(0.0, radiusRing.Opacity);
                Assert.Equal(220.0, window.NameFontSizeSlider.Value);
                Assert.Equal("220", nameBox.Text);

                PumpUntil(() => harness.ApplyCalls.Count >= 1 && !GetCommitTimer(window).IsEnabled);
                var lastApply = harness.ApplyCalls[^1];
                Assert.NotNull(lastApply.SharedWrite);
                Assert.Equal(220.0, lastApply.SharedWrite!.Settings.NameFontSize);
            }
            finally
            {
                window.PreviewMouseDown -= spy;
                window.CloseForExit();
            }
        });
    }
}
