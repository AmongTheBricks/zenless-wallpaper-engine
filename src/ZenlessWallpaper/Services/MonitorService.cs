using System.Runtime.InteropServices;
using System.Text;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Services;

internal sealed class MonitorService
{
    private static readonly object RefreshGate = new();
    private static readonly HashSet<string> RefreshWarned = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var monitors = new List<MonitorInfo>();

        try
        {
            NativeMethods.EnumDisplayMonitors(
                IntPtr.Zero,
                IntPtr.Zero,
                (IntPtr hMonitor, IntPtr _, ref NativeMethods.RECT _, IntPtr _) =>
                {
                    var info = new NativeMethods.MONITORINFOEX
                    {
                        cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>(),
                        szDevice = string.Empty,
                    };

                    if (!NativeMethods.GetMonitorInfo(hMonitor, ref info))
                    {
                        return true;
                    }

                    uint dpiX = 96;
                    uint dpiY = 96;
                    try
                    {
                        if (NativeMethods.GetDpiForMonitor(
                                hMonitor,
                                NativeMethods.MDT_EFFECTIVE_DPI,
                                out var effectiveX,
                                out var effectiveY) == 0)
                        {
                            if (effectiveX >= 48)
                            {
                                dpiX = effectiveX;
                            }

                            if (effectiveY >= 48)
                            {
                                dpiY = effectiveY;
                            }
                        }
                    }
                    catch (DllNotFoundException)
                    {
                        // Shcore is present on Windows 8.1+, but never take the app down.
                    }
                    catch (EntryPointNotFoundException)
                    {
                        // Same.
                    }

                    var deviceName = string.IsNullOrWhiteSpace(info.szDevice)
                        ? $"DISPLAY{monitors.Count + 1}"
                        : info.szDevice;
                    var refreshHz = QueryRefreshHz(deviceName);

                    monitors.Add(new MonitorInfo
                    {
                        DeviceName = deviceName,
                        Bounds = ToPixelRect(info.rcMonitor),
                        WorkArea = ToPixelRect(info.rcWork),
                        DpiX = dpiX,
                        DpiY = dpiY,
                        IsPrimary = (info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0,
                        RefreshHz = refreshHz,
                    });

                    return true;
                },
                IntPtr.Zero);
        }
        catch (Exception exception)
        {
            LogService.Exception("Monitor enumeration failed", exception);
        }

        monitors.Sort((left, right) =>
        {
            var primary = right.IsPrimary.CompareTo(left.IsPrimary);
            return primary != 0
                ? primary
                : StringComparer.OrdinalIgnoreCase.Compare(left.DeviceName, right.DeviceName);
        });

        return monitors;
    }

    public static string Signature(IEnumerable<MonitorInfo> monitors)
    {
        var parts = monitors
            .OrderBy(monitor => monitor.DeviceName, StringComparer.OrdinalIgnoreCase)
            .Select(monitor =>
                $"{monitor.DeviceName}|{monitor.Bounds.Left},{monitor.Bounds.Top}," +
                $"{monitor.Bounds.Width},{monitor.Bounds.Height}|{monitor.DpiX}x{monitor.DpiY}|" +
                $"{monitor.RefreshHz}Hz|{(monitor.IsPrimary ? "P" : "S")}");

        return string.Join(";", parts);
    }

    /// <summary>
    /// Queries the current DEVMODE display frequency for a GDI device name.
    /// Every failure path degrades to 60 Hz and logs at most one warning per
    /// device for the lifetime of the process.
    /// </summary>
    internal static uint QueryRefreshHz(string deviceName)
    {
        try
        {
            var size = Marshal.SizeOf<NativeMethods.DEVMODEW>();
            if (size != NativeMethods.DEVMODEW_SIZE)
            {
                WarnRefreshOnce(
                    deviceName,
                    $"DEVMODEW size mismatch: {size} bytes, expected {NativeMethods.DEVMODEW_SIZE}");
                return 60;
            }

            var mode = new NativeMethods.DEVMODEW
            {
                dmDeviceName = string.Empty,
                dmFormName = string.Empty,
                dmSize = (ushort)size,
                dmDriverExtra = 0,
            };

            if (!NativeMethods.EnumDisplaySettings(
                    deviceName,
                    NativeMethods.ENUM_CURRENT_SETTINGS,
                    ref mode))
            {
                WarnRefreshOnce(
                    deviceName,
                    $"EnumDisplaySettingsW failed (Win32Error={Marshal.GetLastWin32Error()})");
                return 60;
            }

            // 0 is "unknown" and 1 is documented as "hardware default".
            if (mode.dmDisplayFrequency <= 1)
            {
                WarnRefreshOnce(
                    deviceName,
                    $"EnumDisplaySettingsW returned dmDisplayFrequency={mode.dmDisplayFrequency}");
                return 60;
            }

            return Math.Clamp(mode.dmDisplayFrequency, 24u, 500u);
        }
        catch (Exception exception)
        {
            WarnRefreshOnce(
                deviceName,
                $"{exception.GetType().Name}: {exception.Message}");
            return 60;
        }
    }

    private static void WarnRefreshOnce(string deviceName, string detail)
    {
        lock (RefreshGate)
        {
            if (!RefreshWarned.Add(deviceName))
            {
                return;
            }
        }

        LogService.Warn(
            $"Monitor refresh query for {deviceName} failed ({detail}); using 60 Hz.");
    }

    private static PixelRect ToPixelRect(NativeMethods.RECT rect) =>
        new(rect.Left, rect.Top, rect.Width, rect.Height);
}
