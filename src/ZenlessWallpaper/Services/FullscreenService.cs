using System.Runtime.InteropServices;
using System.Text;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Detects whether a visible, top-level application window fully covers one
/// monitor. Detection is stateless and meant to be polled at a low rate: it
/// walks the top-level window list until the first fullscreen candidate.
/// </summary>
internal sealed class FullscreenService
{
    private const int WindowEdgeTolerancePx = 2;

    // WS_EX_LAYERED is not declared in NativeMethods; kept local so this
    // detection fix stays confined to this file.
    private const int WsExLayered = 0x00080000;

    private static readonly HashSet<string> ShellClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
    };

    public bool IsFullscreenOn(MonitorInfo monitor, out string? trigger)
    {
        trigger = null;

        if (monitor is null)
        {
            return false;
        }

        var found = false;
        string? matchTrigger = null;

        try
        {
            NativeMethods.EnumWindows(
                (hwnd, _) =>
                {
                    try
                    {
                        if (IsFullscreenWindow(hwnd, monitor, out var windowTrigger))
                        {
                            found = true;
                            matchTrigger = windowTrigger;
                            return false;
                        }
                    }
                    catch
                    {
                        // A single window that cannot be inspected is skipped.
                    }

                    return true;
                },
                IntPtr.Zero);
        }
        catch
        {
            return false;
        }

        if (found)
        {
            trigger = matchTrigger;
        }

        return found;
    }

    private static bool IsFullscreenWindow(IntPtr hwnd, MonitorInfo monitor, out string? trigger)
    {
        trigger = null;

        if (!NativeMethods.IsWindowVisible(hwnd))
        {
            return false;
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            return false;
        }

        // Maximized windows intentionally count as a pause trigger too. Their
        // GetWindowRect is inflated past the monitor edges, so the coverage test
        // uses the work area for them instead of the full monitor bounds.
        var placement = new NativeMethods.WINDOWPLACEMENT
        {
            length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
        };
        var isMaximized = NativeMethods.GetWindowPlacement(hwnd, ref placement)
            && placement.showCmd == NativeMethods.SW_SHOWMAXIMIZED;

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId)
        {
            return false;
        }

        var exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
        if ((exStyle & (NativeMethods.WS_EX_TOOLWINDOW
                | NativeMethods.WS_EX_NOACTIVATE
                | NativeMethods.WS_EX_TRANSPARENT
                | WsExLayered)) != 0)
        {
            return false;
        }

        var className = new StringBuilder(256);
        string? classNameText = null;
        if (NativeMethods.GetClassName(hwnd, className, className.Capacity) > 0)
        {
            classNameText = className.ToString();
            if (ShellClassNames.Contains(classNameText)
                || classNameText.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // Fail open: a failed cloaked query means "not cloaked".
        if (NativeMethods.DwmGetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_CLOAKED,
                out var cloaked,
                sizeof(int)) == 0
            && cloaked != 0)
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
        {
            return false;
        }

        if (isMaximized)
        {
            // A maximized window covers its monitor's work area. Using WorkArea scopes
            // the match to the correct monitor (a maximized window on monitor A must not
            // pause monitor B) while still accepting the normal ~8 px DWM overhang.
            var work = monitor.WorkArea;
            var matches = rect.Left <= work.Left + WindowEdgeTolerancePx
                && rect.Top <= work.Top + WindowEdgeTolerancePx
                && rect.Right >= work.Right - WindowEdgeTolerancePx
                && rect.Bottom >= work.Bottom - WindowEdgeTolerancePx;
            if (matches)
            {
                trigger = $"class={classNameText ?? "?"}, pid={pid}";
            }

            return matches;
        }

        var bounds = monitor.Bounds;
        var covers = rect.Left <= bounds.Left + WindowEdgeTolerancePx
            && rect.Top <= bounds.Top + WindowEdgeTolerancePx
            && rect.Right >= bounds.Right - WindowEdgeTolerancePx
            && rect.Bottom >= bounds.Bottom - WindowEdgeTolerancePx;
        if (covers)
        {
            trigger = $"class={classNameText ?? "?"}, pid={pid}";
        }

        return covers;
    }
}
