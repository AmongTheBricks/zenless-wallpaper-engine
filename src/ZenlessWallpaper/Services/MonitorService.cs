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
                    var displayConfig = QueryDisplayConfigInfo(deviceName);

                    monitors.Add(new MonitorInfo
                    {
                        DeviceName = deviceName,
                        FriendlyName = !string.IsNullOrWhiteSpace(displayConfig.FriendlyName)
                            ? displayConfig.FriendlyName
                            : QueryFriendlyNameFallback(deviceName),
                        Bounds = ToPixelRect(info.rcMonitor),
                        WorkArea = ToPixelRect(info.rcWork),
                        DpiX = dpiX,
                        DpiY = dpiY,
                        IsPrimary = (info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0,
                        HMonitor = hMonitor,
                        AdapterLuid = displayConfig.AdapterLuid,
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

        ApplyFriendlyNameSuffixes(monitors);

        return monitors;
    }

    public static string Signature(IEnumerable<MonitorInfo> monitors)
    {
        var parts = monitors
            .OrderBy(monitor => monitor.DeviceName, StringComparer.OrdinalIgnoreCase)
            .Select(monitor =>
                $"{monitor.DeviceName}|{monitor.Bounds.Left},{monitor.Bounds.Top}," +
                $"{monitor.Bounds.Width},{monitor.Bounds.Height}|{monitor.DpiX}x{monitor.DpiY}|" +
                $"{monitor.RefreshHz}Hz|{(monitor.IsPrimary ? "P" : "S")}|" +
                $"luid=0x{monitor.AdapterLuid:X}");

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

    /// <summary>
    /// When two or more monitors report the same EDID name, append (1), (2), ...
    /// ordered by screen position so the UI can distinguish them.
    /// </summary>
    internal static void ApplyFriendlyNameSuffixes(List<MonitorInfo> monitors)
    {
        var duplicateGroups = monitors
            .Where(monitor => !string.IsNullOrWhiteSpace(monitor.FriendlyName))
            .GroupBy(monitor => monitor.FriendlyName!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .ToList();

        foreach (var group in duplicateGroups)
        {
            var baseName = group.First().FriendlyName!;
            var ordered = group
                .OrderBy(monitor => monitor.Bounds.Left)
                .ThenBy(monitor => monitor.Bounds.Top)
                .ThenBy(monitor => monitor.DeviceName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (var index = 0; index < ordered.Count; index++)
            {
                ordered[index].FriendlyName = $"{baseName} ({index + 1})";
            }
        }
    }

    /// <summary>
    /// Display config details for one GDI device: the EDID-friendly name (when
    /// available) and the DXGI adapter LUID that drives it.
    /// </summary>
    private readonly record struct DisplayConfigInfo(string? FriendlyName, long AdapterLuid);

    private static DisplayConfigInfo QueryDisplayConfigInfo(string gdiDeviceName)
    {
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (NativeMethods.GetDisplayConfigBufferSizes(
                        NativeMethods.QDC_ONLY_ACTIVE_PATHS,
                        out var pathCount,
                        out var modeCount) != 0)
                {
                    return default;
                }

                var paths = new NativeMethods.DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new NativeMethods.DISPLAYCONFIG_MODE_INFO[modeCount];

                var result = NativeMethods.QueryDisplayConfig(
                    NativeMethods.QDC_ONLY_ACTIVE_PATHS,
                    ref pathCount,
                    paths,
                    ref modeCount,
                    modes,
                    IntPtr.Zero);

                if (result == 122) // ERROR_INSUFFICIENT_BUFFER: topology changed; retry.
                {
                    continue;
                }

                if (result != 0)
                {
                    return default;
                }

                foreach (var path in paths)
                {
                    if ((path.flags & NativeMethods.DISPLAYCONFIG_PATH_ACTIVE) == 0)
                    {
                        continue;
                    }

                    var source = new NativeMethods.DISPLAYCONFIG_SOURCE_DEVICE_NAME
                    {
                        header = new NativeMethods.DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                            size = (uint)Marshal.SizeOf<NativeMethods.DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                            adapterId = path.sourceInfo.adapterId,
                            id = path.sourceInfo.id,
                        },
                        viewGdiDeviceName = string.Empty,
                    };

                    if (NativeMethods.DisplayConfigGetDeviceInfo(ref source) != 0
                        || !string.Equals(
                            source.viewGdiDeviceName,
                            gdiDeviceName,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var adapterLuid = ToLuid64(path.sourceInfo.adapterId);

                    var target = new NativeMethods.DISPLAYCONFIG_TARGET_DEVICE_NAME
                    {
                        header = new NativeMethods.DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                            size = (uint)Marshal.SizeOf<NativeMethods.DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                            adapterId = path.targetInfo.adapterId,
                            id = path.targetInfo.id,
                        },
                        monitorFriendlyDeviceName = string.Empty,
                        monitorDevicePath = string.Empty,
                    };

                    if (NativeMethods.DisplayConfigGetDeviceInfo(ref target) != 0)
                    {
                        return new DisplayConfigInfo(null, adapterLuid);
                    }

                    var name = target.monitorFriendlyDeviceName?.Trim();
                    if (!string.IsNullOrWhiteSpace(name)
                        && !name.Contains("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase)
                        && !name.Contains("Generic Non-PnP Monitor", StringComparison.OrdinalIgnoreCase))
                    {
                        return new DisplayConfigInfo(name, adapterLuid);
                    }

                    return new DisplayConfigInfo(null, adapterLuid);
                }

                return default;
            }
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"DisplayConfig friendly-name query failed for {gdiDeviceName}: {exception.Message}");
        }

        return default;
    }

    internal static long ToLuid64(NativeMethods.LUID luid) =>
        ((long)luid.HighPart << 32) | luid.LowPart;

    private static string? QueryFriendlyNameFallback(string deviceName)
    {
        try
        {
            var display = new NativeMethods.DISPLAY_DEVICE
            {
                cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>(),
                DeviceName = string.Empty,
                DeviceString = string.Empty,
                DeviceID = string.Empty,
                DeviceKey = string.Empty,
            };

            if (!NativeMethods.EnumDisplayDevices(deviceName, 0, ref display, 0))
            {
                return null;
            }

            var name = display.DeviceString?.Trim();
            if (string.IsNullOrWhiteSpace(name)
                || name.Contains("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Generic Non-PnP Monitor", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return name;
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"Friendly monitor name query failed for {deviceName}: {exception.Message}");
            return null;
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
