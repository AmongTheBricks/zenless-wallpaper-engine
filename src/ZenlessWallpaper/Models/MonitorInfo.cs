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
    /// Current mode refresh rate in Hz. Falls back to 60 when the query fails.
    /// </summary>
    public uint RefreshHz { get; init; } = 60;

    public double ScaleX => DpiX / 96.0;

    public double ScaleY => DpiY / 96.0;

    public string ScaleLabel => $"{Math.Round(ScaleX * 100.0)}%";

    public string ResolutionLabel => $"{Bounds.Width} x {Bounds.Height}";

    public override string ToString() =>
        $"{DeviceName} {(IsPrimary ? "(primary) " : string.Empty)}{Bounds} dpi={DpiX}x{DpiY} " +
        $"scale={ScaleLabel} refresh={RefreshHz}Hz";
}
