using System.Windows;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Settings;

namespace ZenlessWallpaper.Tests;

public sealed class AppIconTests
{
    private const string PrimaryMonitorDevice = @"\\.\DISPLAY1";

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

    [Fact]
    public void AppIcon_IsEmbeddedAndLoadsAsIconForTray()
    {
        StaWpfHost.Run(() =>
        {
            var resource = Application.GetResourceStream(
                new Uri("pack://application:,,,/ZenlessWallpaper;component/Assets/app-icon.ico"));

            Assert.NotNull(resource);
            using var stream = resource!.Stream;
            Assert.NotNull(stream);

            using var icon = new System.Drawing.Icon(
                stream,
                System.Windows.Forms.SystemInformation.SmallIconSize);
            // The shell metric may be 20px at 125% scaling, so Icon picks the
            // nearest embedded frame rather than the exact request.
            Assert.Contains(icon.Width, new[] { 16, 24, 32 });
            Assert.Equal(icon.Width, icon.Height);
        });
    }

    [Fact]
    public void SettingsWindow_LoadsIconFromPackResource()
    {
        StaWpfHost.Run(() =>
        {
            var config = new AppConfig();
            config.SetMonitorDiagonalInches(PrimaryMonitorDevice, 24.0);
            var monitors = new[] { CreatePrimaryMonitor() };

            var window = new SettingsWindow(
                config,
                Array.Empty<CharacterEntry>(),
                monitors,
                (_, _) => Array.Empty<CharacterEntry>(),
                () => monitors,
                (_, _, _, _) => Task.FromResult(new ApplyOutcome(true, null)),
                () => config,
                _ => { });
            try
            {
                Assert.NotNull(window.Icon);
                Assert.True(window.Icon.Width > 0);
            }
            finally
            {
                window.CloseForExit();
            }
        });
    }
}
