using System.Runtime.InteropServices;

namespace ZenlessWallpaper.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct RECT
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;

    public readonly int Width => Right - Left;

    public readonly int Height => Bottom - Top;
}

public enum DESKTOP_WALLPAPER_POSITION
{
    Center = 0,
    Tile = 1,
    Stretch = 2,
    Fit = 3,
    Fill = 4,
    Span = 5,
}

public enum DESKTOP_SLIDESHOW_OPTIONS : uint
{
    Enable = 0x1,
    Shuffle = 0x2,
}

public enum DESKTOP_SLIDESHOW_DIRECTION
{
    Forward = 0,
    Backward = 1,
}

public enum DESKTOP_SLIDESHOW_STATE : uint
{
    Enabled = 0x1,
    Slideshow = 0x2,
    Disabled = 0x0,
}

[ComImport]
[Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
internal class DesktopWallpaper
{
}

/// <summary>
/// IDesktopWallpaper (Windows 8+). Vtable order is significant; every method
/// uses PreserveSig so HRESULTs can be logged instead of becoming exceptions.
/// </summary>
[ComImport]
[Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDesktopWallpaper
{
    [PreserveSig]
    int SetWallpaper(
        [MarshalAs(UnmanagedType.LPWStr)] string? monitorID,
        [MarshalAs(UnmanagedType.LPWStr)] string? wallpaper);

    [PreserveSig]
    int GetWallpaper(
        [MarshalAs(UnmanagedType.LPWStr)] string? monitorID,
        [MarshalAs(UnmanagedType.LPWStr)] out string wallpaper);

    [PreserveSig]
    int GetMonitorDevicePathAt(
        uint monitorIndex,
        [MarshalAs(UnmanagedType.LPWStr)] out string monitorID);

    [PreserveSig]
    int GetMonitorDevicePathCount(out uint count);

    [PreserveSig]
    int GetMonitorRECT(
        [MarshalAs(UnmanagedType.LPWStr)] string monitorID,
        out RECT displayRect);

    [PreserveSig]
    int SetBackgroundColor(uint color);

    [PreserveSig]
    int GetBackgroundColor(out uint color);

    [PreserveSig]
    int SetPosition(DESKTOP_WALLPAPER_POSITION position);

    [PreserveSig]
    int GetPosition(out DESKTOP_WALLPAPER_POSITION position);

    [PreserveSig]
    int SetSlideshowOptions(DESKTOP_SLIDESHOW_OPTIONS options, uint slideshowTick);

    [PreserveSig]
    int AdvanceSlideshow(
        [MarshalAs(UnmanagedType.LPWStr)] string monitorID,
        DESKTOP_SLIDESHOW_DIRECTION direction);

    [PreserveSig]
    int GetStatus(out DESKTOP_SLIDESHOW_STATE state);

    [PreserveSig]
    int Enable([MarshalAs(UnmanagedType.Bool)] bool enable);
}
