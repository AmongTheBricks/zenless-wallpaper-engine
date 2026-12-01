using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Reveal;

/// <summary>
/// One monitor whose overlay must be rebuilt, with the image paths needed to
/// preload it and the text-cache identity of its rasterized text.
/// </summary>
internal readonly record struct MonitorChangePlan(
    MonitorInfo Monitor,
    CharacterEntry Character,
    LayerVariant FrontLayer,
    LayerVariant BackLayer,
    IReadOnlyList<string> ImagePaths,
    string TextKey,
    double TextScale);

/// <summary>
/// Immutable result of change detection. Shared by preloading and the
/// synchronous apply core so the two cannot disagree about what changed.
/// </summary>
internal sealed class RevealChangePlan
{
    internal RevealChangePlan(IReadOnlyList<MonitorChangePlan> changes)
    {
        Changes = changes ?? Array.Empty<MonitorChangePlan>();
    }

    internal IReadOnlyList<MonitorChangePlan> Changes { get; }

    internal bool HasChanges => Changes.Count > 0;

    internal bool TryGetChange(string deviceName, out MonitorChangePlan change)
    {
        foreach (var candidate in Changes)
        {
            if (string.Equals(
                    candidate.Monitor.DeviceName,
                    deviceName,
                    StringComparison.OrdinalIgnoreCase))
            {
                change = candidate;
                return true;
            }
        }

        change = default;
        return false;
    }
}
