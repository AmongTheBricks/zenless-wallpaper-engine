namespace ZenlessWallpaper.Models;

/// <summary>
/// One selectable character folder.
/// </summary>
/// <param name="Name">Folder name used as the assignment key.</param>
/// <param name="BaseImagePath">
/// Path to image-c0.png: the character layer drawn in front
/// of the faction text and behind the name text.
/// </param>
/// <param name="RevealImagePath">
/// Path to image-c3.png: the full colour render revealed
/// inside the cursor circle, using exactly the same transform as the base
/// layer.
/// </param>
/// <param name="FolderPath">Absolute folder path.</param>
/// <param name="DisplayName">Overlay display name, falling back to the folder name.</param>
/// <param name="Faction">Immediate parent folder name.</param>
/// <param name="HasImages">
/// True when at least one artwork layer (base, reveal or C6) is present.
/// </param>
public sealed record CharacterEntry(
    string Name,
    string? BaseImagePath,
    string? RevealImagePath,
    string FolderPath,
    string DisplayName,
    string Faction,
    bool HasImages)
{
    /// <summary>
    /// Path to image-c6.png: the mindscape layer revealed
    /// inside the circle in C6 style. Null when absent.
    /// </summary>
    public string? C6ImagePath { get; init; }

    /// <summary>
    /// All path segments of the character's parent folder relative to the
    /// library root, outermost first. The leaf character folder is excluded,
    /// so root-level characters have no segments.
    /// </summary>
    public IReadOnlyList<string> FolderSegments { get; init; } = Array.Empty<string>();

    /// <summary>True when image-c0.png exists in the folder.</summary>
    public bool HasBaseImage { get; init; }

    /// <summary>True when image-c3.png exists in the folder.</summary>
    public bool HasRevealImage { get; init; }

    /// <summary>True when image-c6.png exists in the folder.</summary>
    public bool HasC6Image { get; init; }

    /// <summary>True when overlay.toml exists in the folder.</summary>
    public bool HasSidecar { get; init; }

    /// <summary>
    /// Names of required artwork files that are missing from this folder, in the
    /// fixed order image-c0.png, image-c3.png, image-c6.png. Empty when complete.
    /// </summary>
    public IReadOnlyList<string> MissingArtwork { get; init; } = Array.Empty<string>();

    /// <summary>True when all three required artwork files are present.</summary>
    public bool IsArtworkComplete => MissingArtwork.Count == 0;
}
