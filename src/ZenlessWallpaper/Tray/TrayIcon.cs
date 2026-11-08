using System.Drawing;
using ZenlessWallpaper.Services;
using WinForms = System.Windows.Forms;

namespace ZenlessWallpaper.Tray;

internal sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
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

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = SystemIcons.Application,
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
