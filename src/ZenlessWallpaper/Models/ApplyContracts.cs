namespace ZenlessWallpaper.Models;

/// <summary>
/// How much work an apply should perform. Light persists the config and
/// refreshes the wallpaper/reveal overlays; Full additionally reconciles
/// startup state, rescans the library and re-enumerates monitors.
/// </summary>
public enum ApplyScope
{
    Light = 0,
    Full = 1,
}

/// <summary>
/// Result of an apply request. A failed apply leaves the persisted and
/// in-memory configuration unchanged.
/// </summary>
public sealed record ApplyOutcome(bool Success, string? Message);
