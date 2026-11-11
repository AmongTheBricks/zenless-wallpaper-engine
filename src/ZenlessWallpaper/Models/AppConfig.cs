namespace ZenlessWallpaper.Models;

/// <summary>
/// Persisted user configuration. Version 1 is the only format this build understands.
/// </summary>
public sealed class AppConfig
{
    public const int CurrentVersion = 1;
    public const double DefaultRadiusDips = 200;
    public const double MinRadiusDips = 60;
    public const double MaxRadiusDips = 800;
    public const double DefaultEdgeBlurDips = 16.0;
    public const double MinEdgeBlurDips = 0.0;
    public const double MaxEdgeBlurDips = 48.0;
    public const double DefaultTrailSpeed = 1.0;
    public const double MinTrailSpeed = 0.5;
    public const double MaxTrailSpeed = 1.5;

    public int Version { get; set; } = CurrentVersion;

    public string? LibraryFolder { get; set; }

    public double RadiusDips { get; set; } = DefaultRadiusDips;

    public double EdgeBlurDips { get; set; } = DefaultEdgeBlurDips;

    /// <summary>
    /// Multiplier applied to the spring omega. 1.0 is the tuned default.
    /// </summary>
    public double TrailSpeed { get; set; } = DefaultTrailSpeed;

    /// <summary>
    /// Monitor device name (for example <c>\\.\DISPLAY1</c>) to character name.
    /// A null value means "None". Unknown entries are deliberately retained.
    /// </summary>
    public Dictionary<string, string?> Assignments { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Monitor device name to "C6 style" flag. OFF is represented by the key
    /// being absent, so only true values are persisted.
    /// </summary>
    public Dictionary<string, bool> C6Style { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public bool StartWithWindows { get; set; }

    public bool StartMinimized { get; set; }

    public AppConfig Clone()
    {
        return new AppConfig
        {
            Version = Version,
            LibraryFolder = LibraryFolder,
            RadiusDips = RadiusDips,
            EdgeBlurDips = EdgeBlurDips,
            TrailSpeed = TrailSpeed,
            Assignments = new Dictionary<string, string?>(Assignments, StringComparer.OrdinalIgnoreCase),
            C6Style = new Dictionary<string, bool>(C6Style, StringComparer.OrdinalIgnoreCase),
            StartWithWindows = StartWithWindows,
            StartMinimized = StartMinimized,
        };
    }

    public void Normalize()
    {
        if (Version <= 0)
        {
            Version = CurrentVersion;
        }

        if (!double.IsFinite(RadiusDips) || RadiusDips <= 0)
        {
            RadiusDips = DefaultRadiusDips;
        }

        RadiusDips = Math.Clamp(RadiusDips, MinRadiusDips, MaxRadiusDips);

        if (!double.IsFinite(EdgeBlurDips) || EdgeBlurDips < 0)
        {
            EdgeBlurDips = DefaultEdgeBlurDips;
        }

        EdgeBlurDips = Math.Clamp(EdgeBlurDips, MinEdgeBlurDips, MaxEdgeBlurDips);

        if (!double.IsFinite(TrailSpeed) || TrailSpeed < 0)
        {
            TrailSpeed = DefaultTrailSpeed;
        }

        TrailSpeed = Math.Clamp(TrailSpeed, MinTrailSpeed, MaxTrailSpeed);

        LibraryFolder = string.IsNullOrWhiteSpace(LibraryFolder)
            ? null
            : LibraryFolder.Trim();

        var normalized = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (Assignments is not null)
        {
            foreach (var pair in Assignments)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    continue;
                }

                normalized[pair.Key.Trim()] = string.IsNullOrWhiteSpace(pair.Value)
                    ? null
                    : pair.Value.Trim();
            }
        }

        Assignments = normalized;

        var normalizedC6 = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (C6Style is not null)
        {
            foreach (var pair in C6Style)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || !pair.Value)
                {
                    continue;
                }

                normalizedC6[pair.Key.Trim()] = true;
            }
        }

        C6Style = normalizedC6;
    }
}
