using System.Text.Json.Serialization;

namespace ZenlessWallpaper.Models;

/// <summary>
/// Persisted user configuration. Version 1 is the only format this build understands.
/// </summary>
public sealed class AppConfig
{
    public const int CurrentVersion = 1;

    /// <summary>
    /// Device-independent pixels per physical centimetre. Reveal metrics are
    /// authored in physical units (1u = 1cm) and converted per monitor with its
    /// true pixel density, so the circle is the same physical size everywhere.
    /// </summary>
    public const double DipsPerCm = 96.0 / 2.54;
    public const double DefaultRadiusUnits = 5.0;
    public const double MinRadiusUnits = 1.5;
    public const double MaxRadiusUnits = 22.0;
    public const double DefaultEdgeBlurUnits = 0.4;
    public const double MinEdgeBlurUnits = 0.0;
    public const double MaxEdgeBlurUnits = 2.0;
    public const double DefaultMonitorDiagonalInches = 27.0;
    public const double MinMonitorDiagonalInches = 5.0;
    public const double MaxMonitorDiagonalInches = 120.0;
    public const double DefaultTrailSpeed = 1.0;
    public const double MinTrailSpeed = 0.5;
    public const double MaxTrailSpeed = 1.5;
    public const LayerVariant DefaultFrontLayer = LayerVariant.C0;
    public const LayerVariant DefaultBackLayer = LayerVariant.C3;
    public const SizeUnit DefaultMonitorSizeUnit = SizeUnit.Inches;
    public const double CmPerInch = 2.54;

    public int Version { get; set; } = CurrentVersion;

    public string? LibraryFolder { get; set; }

    private double? _radiusUnits;
    private double? _edgeBlurUnits;

    /// <summary>
    /// Reveal circle radius in physical units (1u = 1cm). The default is
    /// represented by the backing field staying null until normalization.
    /// </summary>
    public double RadiusUnits
    {
        get => _radiusUnits ?? DefaultRadiusUnits;
        set => _radiusUnits = value;
    }

    /// <summary>
    /// Reveal circle edge feather width in physical units (1u = 1cm).
    /// </summary>
    public double EdgeBlurUnits
    {
        get => _edgeBlurUnits ?? DefaultEdgeBlurUnits;
        set => _edgeBlurUnits = value;
    }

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
    /// Monitor device name to the artwork layer shown outside the cursor circle.
    /// The default (C0) is represented by the key being absent.
    /// </summary>
    public Dictionary<string, LayerVariant> FrontLayers { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Monitor device name to the artwork layer revealed inside the cursor
    /// circle. The default (C3) is represented by the key being absent.
    /// </summary>
    public Dictionary<string, LayerVariant> BackLayers { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Legacy on/off C6 flag from older configs. Only read during
    /// <see cref="Normalize"/> and migrated into <see cref="FrontLayers"/> /
    /// <see cref="BackLayers"/>; always null afterwards.
    /// </summary>
    [JsonPropertyName("c6Style")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, bool>? LegacyC6Style { get; set; }

    /// <summary>
    /// Monitor device name to its physical diagonal size in inches. Used to
    /// convert the physical-unit reveal metrics to true screen pixels. The
    /// default (27.0) is represented by the key being absent.
    /// </summary>
    public Dictionary<string, double> MonitorDiagonalInches { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Monitor device name to the unit the settings window displays its diagonal
    /// in. The default (inches) is represented by the key being absent; the
    /// diagonal itself is always persisted in inches.
    /// </summary>
    public Dictionary<string, SizeUnit> MonitorSizeUnits { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Legacy DIP radius from older configs. Only read during
    /// <see cref="Normalize"/> and migrated into <see cref="RadiusUnits"/>;
    /// always null afterwards.
    /// </summary>
    [JsonPropertyName("radiusDips")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LegacyRadiusDips { get; set; }

    /// <summary>
    /// Legacy DIP edge blur from older configs. Only read during
    /// <see cref="Normalize"/> and migrated into <see cref="EdgeBlurUnits"/>;
    /// always null afterwards.
    /// </summary>
    [JsonPropertyName("edgeBlurDips")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LegacyEdgeBlurDips { get; set; }

    public bool StartWithWindows { get; set; }

    public bool StartMinimized { get; set; }

    public LayerVariant GetFrontLayer(string monitorDeviceName)
    {
        if (!string.IsNullOrWhiteSpace(monitorDeviceName)
            && FrontLayers is not null
            && FrontLayers.TryGetValue(monitorDeviceName.Trim(), out var layer)
            && Enum.IsDefined(layer))
        {
            return layer;
        }

        return DefaultFrontLayer;
    }

    public LayerVariant GetBackLayer(string monitorDeviceName)
    {
        if (!string.IsNullOrWhiteSpace(monitorDeviceName)
            && BackLayers is not null
            && BackLayers.TryGetValue(monitorDeviceName.Trim(), out var layer)
            && Enum.IsDefined(layer))
        {
            return layer;
        }

        return DefaultBackLayer;
    }

    public void SetFrontLayer(string monitorDeviceName, LayerVariant layer)
    {
        if (string.IsNullOrWhiteSpace(monitorDeviceName))
        {
            return;
        }

        FrontLayers ??= new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase);
        var key = monitorDeviceName.Trim();
        if (!Enum.IsDefined(layer) || layer == DefaultFrontLayer)
        {
            FrontLayers.Remove(key);
        }
        else
        {
            FrontLayers[key] = layer;
        }
    }

    public void SetBackLayer(string monitorDeviceName, LayerVariant layer)
    {
        if (string.IsNullOrWhiteSpace(monitorDeviceName))
        {
            return;
        }

        BackLayers ??= new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase);
        var key = monitorDeviceName.Trim();
        if (!Enum.IsDefined(layer) || layer == DefaultBackLayer)
        {
            BackLayers.Remove(key);
        }
        else
        {
            BackLayers[key] = layer;
        }
    }

    /// <summary>
    /// Physical diagonal size of <paramref name="monitorDeviceName"/> in inches,
    /// clamped to the supported range. Missing or invalid entries fall back to
    /// <see cref="DefaultMonitorDiagonalInches"/>.
    /// </summary>
    public double GetMonitorDiagonalInches(string monitorDeviceName)
    {
        if (!string.IsNullOrWhiteSpace(monitorDeviceName)
            && MonitorDiagonalInches is not null
            && TryGetDiagonal(
                MonitorDiagonalInches,
                monitorDeviceName.Trim(),
                out var inches)
            && double.IsFinite(inches)
            && inches > 0)
        {
            return Math.Clamp(
                inches,
                MinMonitorDiagonalInches,
                MaxMonitorDiagonalInches);
        }

        return DefaultMonitorDiagonalInches;
    }

    /// <summary>
    /// Case- and whitespace-insensitive lookup that does not rely on the
    /// dictionary's comparer. JSON deserialization can produce an
    /// <see cref="StringComparer.Ordinal"/> dictionary before
    /// <see cref="Normalize"/> rebuilds it.
    /// </summary>
    private static bool TryGetDiagonal(
        IReadOnlyDictionary<string, double> map,
        string key,
        out double inches)
    {
        if (map.TryGetValue(key, out inches))
        {
            return true;
        }

        foreach (var pair in map)
        {
            if (string.Equals(
                    pair.Key?.Trim(),
                    key,
                    StringComparison.OrdinalIgnoreCase))
            {
                inches = pair.Value;
                return true;
            }
        }

        inches = 0;
        return false;
    }

    /// <summary>
    /// Removes every key that matches <paramref name="key"/> after trimming and
    /// case folding, regardless of the dictionary's comparer.
    /// </summary>
    private static void RemoveDiagonal(
        Dictionary<string, double> map,
        string key)
    {
        List<string>? stale = null;
        foreach (var existing in map.Keys)
        {
            if (existing is null)
            {
                continue;
            }

            if (string.Equals(
                    existing.Trim(),
                    key,
                    StringComparison.OrdinalIgnoreCase))
            {
                (stale ??= new List<string>()).Add(existing);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var existing in stale)
        {
            map.Remove(existing);
        }
    }

    /// <summary>
    /// Stores the physical diagonal size of a monitor. A null, non-finite,
    /// non-positive or default value removes the entry so the key stays absent.
    /// </summary>
    public void SetMonitorDiagonalInches(string monitorDeviceName, double? inches)
    {
        if (string.IsNullOrWhiteSpace(monitorDeviceName))
        {
            return;
        }

        MonitorDiagonalInches ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var key = monitorDeviceName.Trim();
        RemoveDiagonal(MonitorDiagonalInches, key);
        if (inches is null || !double.IsFinite(inches.Value) || inches.Value <= 0)
        {
            return;
        }

        var normalized = Math.Clamp(
            Math.Round(inches.Value, 2),
            MinMonitorDiagonalInches,
            MaxMonitorDiagonalInches);
        if (IsDefaultDiagonal(normalized))
        {
            return;
        }

        MonitorDiagonalInches[key] = normalized;
    }

    internal static bool IsDefaultDiagonal(double inches) =>
        Math.Abs(inches - DefaultMonitorDiagonalInches) < 1e-6;

    /// <summary>
    /// Unit used to display the physical diagonal of
    /// <paramref name="monitorDeviceName"/>. Missing or invalid entries fall back
    /// to <see cref="DefaultMonitorSizeUnit"/>.
    /// </summary>
    public SizeUnit GetMonitorSizeUnit(string monitorDeviceName)
    {
        if (!string.IsNullOrWhiteSpace(monitorDeviceName)
            && MonitorSizeUnits is not null
            && TryGetSizeUnit(
                MonitorSizeUnits,
                monitorDeviceName.Trim(),
                out var unit)
            && Enum.IsDefined(unit))
        {
            return unit;
        }

        return DefaultMonitorSizeUnit;
    }

    /// <summary>
    /// Stores the display unit of a monitor. The default (inches) and invalid
    /// values remove the entry so the key stays absent.
    /// </summary>
    public void SetMonitorSizeUnit(string monitorDeviceName, SizeUnit unit)
    {
        if (string.IsNullOrWhiteSpace(monitorDeviceName))
        {
            return;
        }

        MonitorSizeUnits ??= new Dictionary<string, SizeUnit>(StringComparer.OrdinalIgnoreCase);
        var key = monitorDeviceName.Trim();
        RemoveSizeUnit(MonitorSizeUnits, key);
        if (!Enum.IsDefined(unit) || unit == DefaultMonitorSizeUnit)
        {
            return;
        }

        MonitorSizeUnits[key] = unit;
    }

    /// <summary>
    /// Case- and whitespace-insensitive lookup that does not rely on the
    /// dictionary's comparer, mirroring <see cref="TryGetDiagonal"/>.
    /// </summary>
    private static bool TryGetSizeUnit(
        IReadOnlyDictionary<string, SizeUnit> map,
        string key,
        out SizeUnit unit)
    {
        if (map.TryGetValue(key, out unit))
        {
            return true;
        }

        foreach (var pair in map)
        {
            if (string.Equals(
                    pair.Key?.Trim(),
                    key,
                    StringComparison.OrdinalIgnoreCase))
            {
                unit = pair.Value;
                return true;
            }
        }

        unit = DefaultMonitorSizeUnit;
        return false;
    }

    /// <summary>
    /// Removes every key that matches <paramref name="key"/> after trimming and
    /// case folding, regardless of the dictionary's comparer.
    /// </summary>
    private static void RemoveSizeUnit(
        Dictionary<string, SizeUnit> map,
        string key)
    {
        List<string>? stale = null;
        foreach (var existing in map.Keys)
        {
            if (existing is null)
            {
                continue;
            }

            if (string.Equals(
                    existing.Trim(),
                    key,
                    StringComparison.OrdinalIgnoreCase))
            {
                (stale ??= new List<string>()).Add(existing);
            }
        }

        if (stale is null)
        {
            return;
        }

        foreach (var existing in stale)
        {
            map.Remove(existing);
        }
    }

    public AppConfig Clone()
    {
        var clone = new AppConfig
        {
            Version = Version,
            LibraryFolder = LibraryFolder,
            TrailSpeed = TrailSpeed,
            Assignments = Assignments is null
                ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string?>(Assignments, StringComparer.OrdinalIgnoreCase),
            FrontLayers = FrontLayers is null
                ? new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, LayerVariant>(FrontLayers, StringComparer.OrdinalIgnoreCase),
            BackLayers = BackLayers is null
                ? new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, LayerVariant>(BackLayers, StringComparer.OrdinalIgnoreCase),
            LegacyC6Style = LegacyC6Style is null
                ? null
                : new Dictionary<string, bool>(LegacyC6Style, StringComparer.OrdinalIgnoreCase),
            MonitorDiagonalInches = MonitorDiagonalInches is null
                ? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, double>(MonitorDiagonalInches, StringComparer.OrdinalIgnoreCase),
            MonitorSizeUnits = MonitorSizeUnits is null
                ? new Dictionary<string, SizeUnit>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, SizeUnit>(MonitorSizeUnits, StringComparer.OrdinalIgnoreCase),
            LegacyRadiusDips = LegacyRadiusDips,
            LegacyEdgeBlurDips = LegacyEdgeBlurDips,
            StartWithWindows = StartWithWindows,
            StartMinimized = StartMinimized,
        };

        // Copy the nullable backing fields directly so an unnormalized config
        // still migrates its legacy values after cloning.
        clone._radiusUnits = _radiusUnits;
        clone._edgeBlurUnits = _edgeBlurUnits;
        return clone;
    }

    public void Normalize()
    {
        if (Version <= 0)
        {
            Version = CurrentVersion;
        }

        if (!double.IsFinite(TrailSpeed) || TrailSpeed < 0)
        {
            TrailSpeed = DefaultTrailSpeed;
        }

        TrailSpeed = Math.Clamp(TrailSpeed, MinTrailSpeed, MaxTrailSpeed);

        // Migrate legacy DIP metrics only when the new physical-unit value was
        // absent from the JSON (the backing field stays null until set).
        if (_radiusUnits is null && LegacyRadiusDips is { } legacyRadius)
        {
            // Clamp before rounding so a tiny positive legacy value (for
            // example 1 DIP) lands on MinRadiusUnits rather than rounding to
            // 0.0 and falling back to the default.
            _radiusUnits = double.IsFinite(legacyRadius) && legacyRadius > 0
                ? Math.Clamp(
                    Math.Round(legacyRadius / DipsPerCm, 1),
                    MinRadiusUnits,
                    MaxRadiusUnits)
                : DefaultRadiusUnits;
        }

        if (!double.IsFinite(RadiusUnits) || RadiusUnits <= 0)
        {
            RadiusUnits = DefaultRadiusUnits;
        }

        // Clamp before rounding so a tiny positive explicit value (for
        // example 1e-9) cannot round to 0.0 and flip to the default.
        RadiusUnits = Math.Round(
            Math.Clamp(RadiusUnits, MinRadiusUnits, MaxRadiusUnits),
            1);

        if (_edgeBlurUnits is null && LegacyEdgeBlurDips is { } legacyBlur)
        {
            _edgeBlurUnits = double.IsFinite(legacyBlur) && legacyBlur >= 0
                ? Math.Clamp(
                    Math.Round(legacyBlur / DipsPerCm, 2),
                    MinEdgeBlurUnits,
                    MaxEdgeBlurUnits)
                : DefaultEdgeBlurUnits;
        }

        if (!double.IsFinite(EdgeBlurUnits) || EdgeBlurUnits < 0)
        {
            EdgeBlurUnits = DefaultEdgeBlurUnits;
        }

        EdgeBlurUnits = Math.Round(
            Math.Clamp(EdgeBlurUnits, MinEdgeBlurUnits, MaxEdgeBlurUnits),
            2);

        var normalizedDiagonals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (MonitorDiagonalInches is not null)
        {
            foreach (var pair in MonitorDiagonalInches)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)
                    || !double.IsFinite(pair.Value)
                    || pair.Value <= 0)
                {
                    continue;
                }

                var rounded = Math.Round(
                    Math.Clamp(
                        pair.Value,
                        MinMonitorDiagonalInches,
                        MaxMonitorDiagonalInches),
                    2);
                if (IsDefaultDiagonal(rounded))
                {
                    continue;
                }

                normalizedDiagonals[pair.Key.Trim()] = rounded;
            }
        }

        MonitorDiagonalInches = normalizedDiagonals;

        var normalizedSizeUnits = new Dictionary<string, SizeUnit>(StringComparer.OrdinalIgnoreCase);
        if (MonitorSizeUnits is not null)
        {
            foreach (var pair in MonitorSizeUnits)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)
                    || !Enum.IsDefined(pair.Value)
                    || pair.Value == DefaultMonitorSizeUnit)
                {
                    continue;
                }

                normalizedSizeUnits[pair.Key.Trim()] = pair.Value;
            }
        }

        MonitorSizeUnits = normalizedSizeUnits;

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

        var rawFront = new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase);
        if (FrontLayers is not null)
        {
            foreach (var pair in FrontLayers)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || !Enum.IsDefined(pair.Value))
                {
                    continue;
                }

                rawFront[pair.Key.Trim()] = pair.Value;
            }
        }

        var rawBack = new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase);
        if (BackLayers is not null)
        {
            foreach (var pair in BackLayers)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || !Enum.IsDefined(pair.Value))
                {
                    continue;
                }

                rawBack[pair.Key.Trim()] = pair.Value;
            }
        }

        // Older configs stored a per-monitor "C6 style" flag: C3 outside,
        // C6 inside. Migrate it only where the new keys are not already set.
        if (LegacyC6Style is not null)
        {
            foreach (var pair in LegacyC6Style)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || !pair.Value)
                {
                    continue;
                }

                var key = pair.Key.Trim();
                if (!rawFront.ContainsKey(key))
                {
                    rawFront[key] = LayerVariant.C3;
                }

                if (!rawBack.ContainsKey(key))
                {
                    rawBack[key] = LayerVariant.C6;
                }
            }
        }

        FrontLayers = StripDefaults(rawFront, DefaultFrontLayer);
        BackLayers = StripDefaults(rawBack, DefaultBackLayer);
        LegacyC6Style = null;
        LegacyRadiusDips = null;
        LegacyEdgeBlurDips = null;
    }

    private static Dictionary<string, LayerVariant> StripDefaults(
        Dictionary<string, LayerVariant> layers,
        LayerVariant defaultValue)
    {
        var stripped = new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in layers)
        {
            if (pair.Value != defaultValue)
            {
                stripped[pair.Key] = pair.Value;
            }
        }

        return stripped;
    }
}
