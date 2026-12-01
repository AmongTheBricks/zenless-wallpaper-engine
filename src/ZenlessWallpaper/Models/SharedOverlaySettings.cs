namespace ZenlessWallpaper.Models;

/// <summary>
/// User-editable values of the library-root <c>overlay.shared.toml</c>
/// ("Background letters"). They apply to every character wallpaper: the name
/// and faction font sizes/letter gap are 1080p reference pixels, the vertical
/// offsets are physical screen pixels (positive = down).
/// </summary>
public sealed record SharedOverlaySettings(
    double NameFontSize,
    double FactionFontSize,
    string FontFamily,
    double LetterGap,
    double NameOffsetY,
    double FactionOffsetY)
{
    public const double DefaultNameFontSize = 72.0;
    public const double DefaultFactionFontSize = 40.0;
    public const string DefaultFontFamily = "Elephant";
    public const double DefaultLetterGap = 0.0;
    public const double DefaultOffsetY = 0.0;

    public const double MinFontSize = 8.0;
    public const double MaxFontSize = 65536.0;
    public const double MinLetterGap = -1000.0;
    public const double MaxLetterGap = 20.0;
    public const double MinOffsetY = -1000.0;
    public const double MaxOffsetY = 1000.0;

    public static SharedOverlaySettings Default { get; } = new(
        DefaultNameFontSize,
        DefaultFactionFontSize,
        DefaultFontFamily,
        DefaultLetterGap,
        DefaultOffsetY,
        DefaultOffsetY);

    /// <summary>
    /// Clamps every value the same way <c>CharacterOverlayConfig</c> does:
    /// non-finite numbers fall back to the default, then values are clamped to
    /// the shared bounds. A blank font family becomes the default family.
    /// </summary>
    public SharedOverlaySettings Normalize()
    {
        return new SharedOverlaySettings(
            NormalizeNumber(NameFontSize, DefaultNameFontSize, MinFontSize, MaxFontSize),
            NormalizeNumber(FactionFontSize, DefaultFactionFontSize, MinFontSize, MaxFontSize),
            NormalizeFontFamily(FontFamily),
            NormalizeNumber(LetterGap, DefaultLetterGap, MinLetterGap, MaxLetterGap),
            NormalizeNumber(NameOffsetY, DefaultOffsetY, MinOffsetY, MaxOffsetY),
            NormalizeNumber(FactionOffsetY, DefaultOffsetY, MinOffsetY, MaxOffsetY));
    }

    private static double NormalizeNumber(
        double value,
        double fallback,
        double minimum,
        double maximum)
    {
        return Clamp(CoerceFinite(value, fallback), minimum, maximum);
    }

    private static double CoerceFinite(double value, double fallback)
    {
        return double.IsFinite(value) ? value : fallback;
    }

    private static double Clamp(double value, double minimum, double maximum)
    {
        if (double.IsNaN(value))
        {
            return minimum;
        }

        return Math.Clamp(value, minimum, maximum);
    }

    private static string NormalizeFontFamily(string? fontFamily)
    {
        return string.IsNullOrWhiteSpace(fontFamily)
            ? DefaultFontFamily
            : fontFamily.Trim();
    }
}

/// <summary>
/// Result of reading the library-root <c>overlay.shared.toml</c>.
/// </summary>
public enum SharedOverlayLoadStatus
{
    Unavailable = 0,
    MissingFile = 1,
    Loaded = 2,
    InvalidToml = 3,
    IoError = 4,
}

/// <summary>
/// Load result for <c>overlay.shared.toml</c>. <see cref="Settings"/> is
/// always usable: defaults when the file is missing, unreadable or malformed.
/// </summary>
public sealed record SharedOverlayLoadResult(
    SharedOverlayLoadStatus Status,
    string? LibraryFolder,
    string? FilePath,
    SharedOverlaySettings Settings,
    string? Warning);

/// <summary>
/// Result of an atomic save of <c>overlay.shared.toml</c>.
/// </summary>
public sealed record SharedOverlaySaveResult(
    bool Success,
    string? FilePath,
    string? ErrorMessage);

/// <summary>
/// Pending shared-overlay write that must be persisted together with a config
/// apply so the TOML and <c>config.json</c> cannot drift.
/// </summary>
public sealed record SharedOverlayWriteRequest(
    string LibraryFolder,
    SharedOverlaySettings Settings);

/// <summary>
/// Storage/apply surface the settings window uses to read, persist and apply
/// the shared overlay values.
/// </summary>
public sealed record SharedOverlayStoreCallbacks(
    Func<string?, SharedOverlayLoadResult> Load,
    Func<string, SharedOverlaySettings, SharedOverlaySaveResult> Persist,
    Func<AppConfig, SharedOverlayWriteRequest?, ApplyScope, long, CancellationToken, Task<ApplyOutcome>> Apply);
