using System.Drawing;
using ZenlessWallpaper.Services;
using WinForms = System.Windows.Forms;

namespace ZenlessWallpaper.Tray;

internal sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly Icon _icon;
    private bool _disposed;

    public TrayIcon(Action openSettings, Action reload, Action fixNvidiaOverlay, Action exit)
    {
        ArgumentNullException.ThrowIfNull(openSettings);
        ArgumentNullException.ThrowIfNull(reload);
        ArgumentNullException.ThrowIfNull(fixNvidiaOverlay);
        ArgumentNullException.ThrowIfNull(exit);

        _menu = new WinForms.ContextMenuStrip
        {
            ShowImageMargin = false,
        };

        _menu.Items.Add(new WinForms.ToolStripMenuItem(
            "Settings",
            null,
            (_, _) => Dispatch(openSettings)));
        _menu.Items.Add(new WinForms.ToolStripMenuItem(
            "Reload",
            null,
            (_, _) => Dispatch(reload)));
        _menu.Items.Add(new WinForms.ToolStripMenuItem(
            "Fix NVIDIA overlay hint…",
            null,
            (_, _) => Dispatch(fixNvidiaOverlay)));
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(new WinForms.ToolStripMenuItem(
            "Exit",
            null,
            (_, _) => Dispatch(exit)));

        _icon = LoadAppIcon();

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = "Zenless Wallpaper",
            Visible = true,
            ContextMenuStrip = _menu,
        };

        _notifyIcon.DoubleClick += (_, _) => Dispatch(openSettings);
        _notifyIcon.BalloonTipClicked += (_, _) => Dispatch(openSettings);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
        }
        catch (Exception exception)
        {
            LogService.Exception("Tray icon dispose failed", exception);
        }
        finally
        {
            _icon.Dispose();
        }
    }

    /// <summary>
    /// Loads the embedded app icon. The returned icon is always a private clone so
    /// the caller can dispose it without touching a shared system icon.
    /// </summary>
    private static Icon LoadAppIcon()
    {
        try
        {
            var resource = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/ZenlessWallpaper;component/Assets/app-icon.ico"));
            if (resource?.Stream is not null)
            {
                using var stream = resource.Stream;
                // Pick the frame matching the shell's small-icon metric so the
                // 16/24px artwork is used instead of a downscaled 32px frame.
                using var icon = new Icon(stream, WinForms.SystemInformation.SmallIconSize);
                return (Icon)icon.Clone();
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Tray icon asset load failed", exception);
        }

        return (Icon)SystemIcons.Application.Clone();
    }

    private static void Dispatch(Action action)
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.BeginInvoke(action);
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Tray action failed", exception);
        }
    }
}
