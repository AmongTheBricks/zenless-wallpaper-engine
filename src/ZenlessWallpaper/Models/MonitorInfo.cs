namespace ZenlessWallpaper.Models;

/// <summary>
/// Rectangle in physical (virtual-screen) pixels.
/// </summary>
public readonly record struct PixelRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;

    public int Bottom => Top + Height;

    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    public override string ToString() => $"{Left},{Top} {Width}x{Height}";
}

public sealed class MonitorInfo
{
    public required string DeviceName { get; init; }

    public required PixelRect Bounds { get; init; }

    public required PixelRect WorkArea { get; init; }

    public required uint DpiX { get; init; }

    public required uint DpiY { get; init; }

    public required bool IsPrimary { get; init; }

    /// <summary>
    /// Win32 monitor handle from <c>EnumDisplayMonitors</c>. Zero when the
    /// monitor was not created by that enumeration.
    /// </summary>
    public nint HMonitor { get; init; }

    /// <summary>
    /// DXGI adapter LUID (as a 64-bit value) that drives this monitor. Zero
    /// when display config did not report an adapter.
    /// </summary>
    public long AdapterLuid { get; init; }

    /// <summary>
    /// Current mode refresh rate in Hz. Falls back to 60 when the query fails.
    /// </summary>
    public uint RefreshHz { get; init; } = 60;

    /// <summary>
    /// EDID/Windows friendly monitor name such as "DELL U2720Q". Null when it
    /// cannot be resolved or is a generic PnP placeholder.
    /// </summary>
    public string? FriendlyName { get; set; }

    public string DisplayName =>
        string.IsNullOrWhiteSpace(FriendlyName) ? DeviceName : FriendlyName;

    public double ScaleX => DpiX / 96.0;

    public double ScaleY => DpiY / 96.0;

    public string ScaleLabel => $"{Math.Round(ScaleX * 100.0)}%";

    public string ResolutionLabel => $"{Bounds.Width} \u00D7 {Bounds.Height}";

    public override string ToString() =>
        $"{DisplayName} {(IsPrimary ? "(primary) " : string.Empty)}{Bounds} dpi={DpiX}x{DpiY} " +
        $"scale={ScaleLabel} refresh={RefreshHz}Hz";
}
