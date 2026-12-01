using System.Globalization;
using System.Text;
using Tomlyn;
using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Overlay;

/// <summary>
/// Per-character text overlay settings loaded from <c>overlay.toml</c> next to
/// the character images. Font sizes and letter
/// gaps are 1080p reference pixels: they are scaled by
/// <c>monitorPixelHeight / 1080</c>, independent of Windows DPI.
/// </summary>
internal sealed record CharacterOverlayConfig(
    string Name,
    string Faction,
    double NameFontSizeDips,
    double FactionFontSizeDips,
    string FontFamily,
    uint ColorArgb,
    double LetterGapDips,
    bool Enabled,
    bool Uppercase,
    bool Background,
    double BackgroundTint,
    double BackgroundTintWidth,
    int BackgroundVersion,
    double BackgroundBlur,
    double NameOffsetY,
    double FactionOffsetY,
    uint? Color2Argb,
    uint? AltColorArgb,
    uint? Alt2Argb,
    uint? GradientTopArgb,
    uint? GradientBottomArgb,
    uint? GradientTopLeftArgb,
    uint? GradientBottomLeftArgb,
    uint? GradientTopRightArgb,
    uint? GradientBottomRightArgb,
    bool AltGradientHorizontal,
    int BackgroundMode,
    double ScrollSpeedRefPxPerSec,
    double ScrollGapRefPx)
{
    internal const string SidecarTomlName = "overlay.toml";
    internal const string SharedTomlName = "overlay.shared.toml";
    internal const long MaxSidecarBytes = 256 * 1024;

    // Shared text-layout defaults live on SharedOverlaySettings so the
    // read/write paths and the settings UI cannot drift.
    private const double DefaultNameFontSize = SharedOverlaySettings.DefaultNameFontSize;
    private const double DefaultFactionFontSize = SharedOverlaySettings.DefaultFactionFontSize;
    private const string DefaultFontFamily = SharedOverlaySettings.DefaultFontFamily;
    private const uint DefaultColor = 0xFFFFFFFF;
    private const double DefaultLetterGap = SharedOverlaySettings.DefaultLetterGap;
    internal const double MinFontSize = SharedOverlaySettings.MinFontSize;
    internal const double MaxFontSize = SharedOverlaySettings.MaxFontSize;
    internal const double MinLetterGap = SharedOverlaySettings.MinLetterGap;
    internal const double MaxLetterGap = SharedOverlaySettings.MaxLetterGap;
    private const double DefaultBackgroundTint = 0.115;
    private const double DefaultBackgroundTintWidth = 0.18;
    private const double MinBackgroundTint = 0.0;
    private const double MaxBackgroundTint = 1.0;
    private const double MinBackgroundTintWidth = 0.0;
    private const double MaxBackgroundTintWidth = 0.5;
    private const double DefaultBackgroundBlur = 1.5;
    private const double MinBackgroundBlur = 0.0;
    private const double MaxBackgroundBlur = 20.0;
    private const double DefaultNameOffsetY = SharedOverlaySettings.DefaultOffsetY;
    internal const double MinNameOffsetY = SharedOverlaySettings.MinOffsetY;
    internal const double MaxNameOffsetY = SharedOverlaySettings.MaxOffsetY;
    private const double DefaultFactionOffsetY = SharedOverlaySettings.DefaultOffsetY;
    internal const double MinFactionOffsetY = SharedOverlaySettings.MinOffsetY;
    internal const double MaxFactionOffsetY = SharedOverlaySettings.MaxOffsetY;
    internal const double DefaultScrollSpeedRefPxPerSec = 60.0;
    private const double MinScrollSpeedRefPxPerSec = 0.0;
    private const double MaxScrollSpeedRefPxPerSec = 600.0;
    internal const double DefaultScrollGapRefPx = 600.0;
    private const double MinScrollGapRefPx = 0.0;
    private const double MaxScrollGapRefPx = 4000.0;

    /// <summary>
    /// The shared layout a character falls back to when no
    /// <c>overlay.shared.toml</c> is present.
    /// </summary>
    internal static readonly SharedOverlayConfig DefaultSharedConfig = new(
        DefaultNameFontSize,
        DefaultFactionFontSize,
        DefaultFontFamily,
        DefaultLetterGap,
        DefaultNameOffsetY,
        DefaultFactionOffsetY,
        DefaultScrollSpeedRefPxPerSec,
        DefaultScrollGapRefPx);

    internal static CharacterOverlayConfig Default(
        string fallbackName,
        SharedOverlayConfig? shared = null)
    {
        var name = string.IsNullOrWhiteSpace(fallbackName)
            ? string.Empty
            : fallbackName.Trim();

        return new CharacterOverlayConfig(
            NormalizeDisplay(name, uppercase: true),
            string.Empty,
            shared?.NameFontSize ?? DefaultNameFontSize,
            shared?.FactionFontSize ?? DefaultFactionFontSize,
            shared?.FontFamily ?? DefaultFontFamily,
            DefaultColor,
            shared?.LetterGap ?? DefaultLetterGap,
            Enabled: true,
            Uppercase: true,
            Background: true,
            BackgroundTint: DefaultBackgroundTint,
            BackgroundTintWidth: DefaultBackgroundTintWidth,
            BackgroundVersion: 1,
            BackgroundBlur: DefaultBackgroundBlur,
            NameOffsetY: shared?.NameOffsetY ?? DefaultNameOffsetY,
            FactionOffsetY: shared?.FactionOffsetY ?? DefaultFactionOffsetY,
            Color2Argb: null,
            AltColorArgb: null,
            Alt2Argb: null,
            GradientTopArgb: null,
            GradientBottomArgb: null,
            GradientTopLeftArgb: null,
            GradientBottomLeftArgb: null,
            GradientTopRightArgb: null,
            GradientBottomRightArgb: null,
            AltGradientHorizontal: false,
            BackgroundMode: 0,
            ScrollSpeedRefPxPerSec: ResolveScrollSpeed(shared),
            ScrollGapRefPx: ResolveScrollGap(shared));
    }

    internal static bool TryLoadShared(
        string characterDirectory,
        out SharedOverlayConfig? shared,
        out string? warning)
    {
        shared = null;
        warning = null;

        if (string.IsNullOrWhiteSpace(characterDirectory))
        {
            return false;
        }

        DirectoryInfo? current;
        try
        {
            current = new DirectoryInfo(Path.GetFullPath(characterDirectory));
            current = current.Parent;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or PathTooLongException
                or IOException
                or System.Security.SecurityException)
        {
            warning = BuildWarning(characterDirectory, exception);
            return false;
        }

        for (var depth = 0; depth < 10 && current is not null; depth++, current = current.Parent)
        {
            string? path = null;
            try
            {
                var tomlPath = Path.Combine(current.FullName, SharedTomlName);
                if (File.Exists(tomlPath))
                {
                    path = tomlPath;
                }
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or System.Security.SecurityException
                    or ArgumentException
                    or NotSupportedException)
            {
                warning = BuildWarning(current.FullName, exception);
                return false;
            }

            if (path is null)
            {
                continue;
            }

            shared = LoadSharedFile(path, out warning);
            return shared is not null;
        }

        return false;
    }

    private static SharedOverlayConfig? LoadSharedFile(
        string path,
        out string? warning)
    {
        warning = null;

        long length;
        try
        {
            length = new FileInfo(path).Length;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or System.Security.SecurityException
                or ArgumentException
                or NotSupportedException)
        {
            warning = BuildWarning(path, exception);
            return null;
        }

        if (length > MaxSidecarBytes)
        {
            warning =
                $"Shared overlay sidecar '{path}' is {length} bytes; the limit is " +
                $"{MaxSidecarBytes} bytes. Using defaults.";
            return null;
        }

        string toml;
        try
        {
            toml = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or System.Security.SecurityException
                or ArgumentException
                or NotSupportedException)
        {
            warning = BuildWarning(path, exception);
            return null;
        }

        SharedOverlayDocument document;
        try
        {
            document = OverlayTomlReader.ReadShared(toml);
        }
        catch (Exception exception) when (exception is TomlException or FormatException)
        {
            warning = BuildWarning(path, exception);
            return null;
        }

        var nameSize = Clamp(
            CoerceFinite(document.NameFontSize, DefaultNameFontSize),
            MinFontSize,
            MaxFontSize);
        var factionSize = Clamp(
            CoerceFinite(document.FactionFontSize, DefaultFactionFontSize),
            MinFontSize,
            MaxFontSize);
        var fontFamily = string.IsNullOrWhiteSpace(document.FontFamily)
            ? DefaultFontFamily
            : document.FontFamily.Trim();
        var letterGap = Clamp(
            CoerceFinite(document.LetterGap, DefaultLetterGap),
            MinLetterGap,
            MaxLetterGap);
        var nameOffsetY = Clamp(
            CoerceFinite(document.NameOffsetY, DefaultNameOffsetY),
            MinNameOffsetY,
            MaxNameOffsetY);
        var factionOffsetY = Clamp(
            CoerceFinite(document.FactionOffsetY, DefaultFactionOffsetY),
            MinFactionOffsetY,
            MaxFactionOffsetY);
        var scrollSpeed = Clamp(
            CoerceFinite(document.ScrollSpeed, DefaultScrollSpeedRefPxPerSec),
            MinScrollSpeedRefPxPerSec,
            MaxScrollSpeedRefPxPerSec);
        var scrollGap = Clamp(
            CoerceFinite(document.ScrollGap, DefaultScrollGapRefPx),
            MinScrollGapRefPx,
            MaxScrollGapRefPx);

        return new SharedOverlayConfig(
            nameSize,
            factionSize,
            fontFamily,
            letterGap,
            nameOffsetY,
            factionOffsetY,
            scrollSpeed,
            scrollGap);
    }

    /// <summary>
    /// Loads <c>overlay.toml</c>. Never throws; a missing sidecar yields
    /// defaults with no warning, and an unreadable or malformed sidecar yields
    /// defaults plus a single warning.
    /// </summary>
    /// <returns>True when a sidecar was found and parsed successfully.</returns>
    internal static bool TryLoad(
        string characterDirectory,
        string fallbackName,
        out CharacterOverlayConfig config,
        out string? warning,
        SharedOverlayConfig? sharedOverride = null)
    {
        SharedOverlayConfig? shared;
        string? sharedWarning;
        if (sharedOverride is null)
        {
            TryLoadShared(characterDirectory, out shared, out sharedWarning);
        }
        else
        {
            // The caller already resolved overlay.shared.toml for this apply
            // (one read for every monitor instead of one read per monitor).
            shared = sharedOverride;
            sharedWarning = null;
        }

        config = Default(fallbackName, shared);
        warning = sharedWarning;

        try
        {
            if (string.IsNullOrWhiteSpace(characterDirectory))
            {
                return false;
            }

            string? path = null;
            var tomlPath = Path.Combine(characterDirectory, SidecarTomlName);

            if (File.Exists(tomlPath))
            {
                path = tomlPath;
            }

            if (path is null)
            {
                return false;
            }

            long length;
            try
            {
                length = new FileInfo(path).Length;
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or System.Security.SecurityException
                    or ArgumentException
                    or NotSupportedException)
            {
                warning = AddWarning(sharedWarning, BuildWarning(path, exception));
                return false;
            }

            if (length > MaxSidecarBytes)
            {
                warning = AddWarning(
                    sharedWarning,
                    $"Overlay sidecar '{path}' is {length} bytes; the limit is " +
                    $"{MaxSidecarBytes} bytes. Using defaults.");
                return false;
            }

            string toml;
            try
            {
                toml = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or System.Security.SecurityException
                    or ArgumentException
                    or NotSupportedException)
            {
                warning = AddWarning(sharedWarning, BuildWarning(path, exception));
                return false;
            }

            OverlayDocument document;
            try
            {
                document = OverlayTomlReader.ReadOverlay(toml);
            }
            catch (Exception exception) when (exception is TomlException or FormatException)
            {
                warning = AddWarning(sharedWarning, BuildWarning(path, exception));
                return false;
            }

            config = Apply(document, fallbackName, shared, out var valueWarning);
            warning = AddWarning(sharedWarning, valueWarning);
            return true;
        }
        catch (Exception exception)
        {
            config = Default(fallbackName, shared);
            warning = AddWarning(
                sharedWarning,
                $"Overlay sidecar could not be loaded: " +
                $"{exception.GetType().Name}: {exception.Message}. Using defaults.");
            return false;
        }
    }

    private static CharacterOverlayConfig Apply(
        OverlayDocument document,
        string fallbackName,
        SharedOverlayConfig? shared,
        out string? warning)
    {
        warning = null;

        var name = document.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = string.IsNullOrWhiteSpace(fallbackName)
                ? string.Empty
                : fallbackName.Trim();
        }

        var faction = document.Faction?.Trim() ?? string.Empty;
        var uppercase = document.Uppercase ?? true;

        name = NormalizeDisplay(name, uppercase);
        faction = NormalizeDisplay(faction, uppercase);

        var nameSize = shared?.NameFontSize ?? DefaultNameFontSize;
        var factionSize = shared?.FactionFontSize ?? DefaultFactionFontSize;
        var fontFamily = shared?.FontFamily ?? DefaultFontFamily;

        var color = DefaultColor;
        if (!string.IsNullOrWhiteSpace(document.Color)
            && !TryParseColor(document.Color, out color))
        {
            color = DefaultColor;
            warning = AddWarning(
                warning,
                $"Overlay color '{document.Color}' is not #AARRGGBB or #RRGGBB; " +
                $"using white (#{DefaultColor:X8}).");
        }

        var color2 = ParseOptionalColor(document.Color2, "color-2", ref warning);
        var alt = ParseOptionalColor(document.Alt, "alt", ref warning);
        var alt2 = ParseOptionalColor(document.Alt2, "alt-2", ref warning);
        var gradientTop = ParseOptionalColor(
            document.GradientTop,
            "gradient-top",
            ref warning);
        var gradientBottom = ParseOptionalColor(
            string.IsNullOrWhiteSpace(document.GradientBottom)
                ? document.GradientRight
                : document.GradientBottom,
            "gradient-bottom",
            ref warning);
        var gradientTopLeft = ParseOptionalColor(
            document.GradientTopLeft,
            "gradient-top-left",
            ref warning);
        var gradientBottomLeft = ParseOptionalColor(
            document.GradientBottomLeft,
            "gradient-bottom-left",
            ref warning);
        var gradientTopRight = ParseOptionalColor(
            document.GradientTopRight,
            "gradient-top-right",
            ref warning);
        var gradientBottomRight = ParseOptionalColor(
            document.GradientBottomRight,
            "gradient-bottom-right",
            ref warning);

        var altGradientHorizontal = string.Equals(
            document.AltGradientDirection?.Trim(),
            "horizontal",
            StringComparison.OrdinalIgnoreCase);

        var backgroundStyle = document.BackgroundStyle?.Trim();
        int backgroundMode;
        if (string.Equals(backgroundStyle, "tint", StringComparison.OrdinalIgnoreCase))
        {
            backgroundMode = 0;
        }
        else if (string.Equals(backgroundStyle, "image", StringComparison.OrdinalIgnoreCase))
        {
            backgroundMode = 4;
        }
        else if (gradientTopLeft is not null
                 && gradientTopRight is not null
                 && gradientBottomLeft is not null
                 && gradientBottomRight is not null)
        {
            backgroundMode = 2;
        }
        else if (gradientTop is not null || gradientBottom is not null)
        {
            backgroundMode = 1;
            gradientTop ??= gradientBottom;
            gradientBottom ??= gradientTop;
        }
        else
        {
            backgroundMode = 0;
        }

        var letterGap = shared?.LetterGap ?? DefaultLetterGap;

        var backgroundTint = Clamp(
            CoerceFinite(document.BackgroundTint, DefaultBackgroundTint),
            MinBackgroundTint,
            MaxBackgroundTint);
        var backgroundTintWidth = Clamp(
            CoerceFinite(document.BackgroundTintWidth, DefaultBackgroundTintWidth),
            MinBackgroundTintWidth,
            MaxBackgroundTintWidth);

        var version = document.BackgroundVersion ?? 1;
        if (version < 1 || version > 3)
        {
            warning = AddWarning(
                warning,
                $"backgroundVersion {version} is not 1-3; using 1.");
            version = 1;
        }

        var backgroundBlur = Clamp(
            CoerceFinite(document.BackgroundBlur, DefaultBackgroundBlur),
            MinBackgroundBlur,
            MaxBackgroundBlur);

        var nameOffsetY = shared?.NameOffsetY ?? DefaultNameOffsetY;
        var factionOffsetY = shared?.FactionOffsetY ?? DefaultFactionOffsetY;
        var scrollSpeed = ResolveScrollSpeed(shared);
        var scrollGap = ResolveScrollGap(shared);

        return new CharacterOverlayConfig(
            name ?? string.Empty,
            faction,
            nameSize,
            factionSize,
            fontFamily,
            color,
            letterGap,
            document.Enabled ?? true,
            uppercase,
            document.Background ?? true,
            backgroundTint,
            backgroundTintWidth,
            version,
            backgroundBlur,
            nameOffsetY,
            factionOffsetY,
            color2,
            alt,
            alt2,
            gradientTop,
            gradientBottom,
            gradientTopLeft,
            gradientBottomLeft,
            gradientTopRight,
            gradientBottomRight,
            altGradientHorizontal,
            backgroundMode,
            scrollSpeed,
            scrollGap);
    }

    private static string NormalizeDisplay(string text, bool uppercase)
    {
        var normalized = NormalizeQuoteSpacing(text);
        return uppercase ? normalized.ToUpperInvariant() : normalized;
    }

    private static string NormalizeQuoteSpacing(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 8);
        foreach (var character in text)
        {
            if (character == '\u201C')
            {
                builder.Append(character);
                // Insert one space after an opening curly quote unless the
                // next source character is already whitespace.
                continue;
            }

            if (character == '\u201D')
            {
                if (builder.Length > 0 && !char.IsWhiteSpace(builder[^1]))
                {
                    builder.Append(' ');
                }

                builder.Append(character);
                continue;
            }

            if (builder.Length > 0
                && builder[^1] == '\u201C'
                && !char.IsWhiteSpace(character))
            {
                builder.Append(' ');
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    private static double ResolveScrollSpeed(SharedOverlayConfig? shared)
    {
        return Clamp(
            CoerceFinite(
                shared?.ScrollSpeedRefPxPerSec ?? DefaultScrollSpeedRefPxPerSec,
                DefaultScrollSpeedRefPxPerSec),
            MinScrollSpeedRefPxPerSec,
            MaxScrollSpeedRefPxPerSec);
    }

    private static double ResolveScrollGap(SharedOverlayConfig? shared)
    {
        return Clamp(
            CoerceFinite(
                shared?.ScrollGapRefPx ?? DefaultScrollGapRefPx,
                DefaultScrollGapRefPx),
            MinScrollGapRefPx,
            MaxScrollGapRefPx);
    }

    private static double CoerceFinite(double? value, double fallback)
    {
        if (value is null || !double.IsFinite(value.Value))
        {
            return fallback;
        }

        return value.Value;
    }

    private static double Clamp(double value, double minimum, double maximum)
    {
        if (double.IsNaN(value))
        {
            return minimum;
        }

        return Math.Clamp(value, minimum, maximum);
    }

    private static uint? ParseOptionalColor(
        string? text,
        string key,
        ref string? warning)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (TryParseColor(text, out var argb))
        {
            return argb;
        }

        warning = AddWarning(
            warning,
            $"Overlay {key} '{text}' is not #AARRGGBB or #RRGGBB; ignoring.");
        return null;
    }

    internal static bool TryParseColor(string text, out uint argb)
    {
        argb = DefaultColor;

        var value = text.Trim();
        if (value.StartsWith('#'))
        {
            value = value[1..];
        }

        if (value.Length == 6)
        {
            if (!uint.TryParse(
                    value,
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture,
                    out var rgb))
            {
                return false;
            }

            argb = 0xFF000000u | rgb;
            return true;
        }

        if (value.Length == 8)
        {
            return uint.TryParse(
                value,
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out argb);
        }

        return false;
    }

    private static string BuildWarning(string path, Exception exception) =>
        $"Overlay sidecar '{path}' is unreadable: " +
        $"{exception.GetType().Name}: {exception.Message}. Using defaults.";

    private static string? AddWarning(string? existing, string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return existing;
        }

        return string.IsNullOrEmpty(existing) ? message : existing + " " + message;
    }

    /// <summary>
    /// Resolved shared text-layout values from the library-root
    /// <c>overlay.shared.toml</c>.
    /// </summary>
    internal sealed record SharedOverlayConfig(
        double NameFontSize,
        double FactionFontSize,
        string FontFamily,
        double LetterGap,
        double NameOffsetY,
        double FactionOffsetY,
        double ScrollSpeedRefPxPerSec,
        double ScrollGapRefPx);
}

/// <summary>
/// Flat DTO so absent keys remain distinguishable from explicit values.
/// Unknown keys are ignored by the TOML reader.
/// </summary>
internal sealed class OverlayDocument
{
    public string? Name { get; set; }

    public string? Faction { get; set; }

    public string? Color { get; set; }

    public bool? Enabled { get; set; }

    public bool? Uppercase { get; set; }

    public bool? Background { get; set; }

    public double? BackgroundTint { get; set; }

    public double? BackgroundTintWidth { get; set; }

    public int? BackgroundVersion { get; set; }

    public double? BackgroundBlur { get; set; }

    public string? Color2 { get; set; }

    public string? Alt { get; set; }

    public string? Alt2 { get; set; }

    public string? GradientTop { get; set; }

    public string? GradientBottom { get; set; }

    public string? GradientRight { get; set; }

    public string? GradientTopLeft { get; set; }

    public string? GradientBottomLeft { get; set; }

    public string? GradientTopRight { get; set; }

    public string? GradientBottomRight { get; set; }

    public string? AltGradientDirection { get; set; }

    public string? BackgroundStyle { get; set; }
}

internal sealed class SharedOverlayDocument
{
    public double? NameFontSize { get; set; }

    public double? FactionFontSize { get; set; }

    public string? FontFamily { get; set; }

    public double? LetterGap { get; set; }

    public double? NameOffsetY { get; set; }

    public double? FactionOffsetY { get; set; }

    public double? ScrollSpeed { get; set; }

    public double? ScrollGap { get; set; }
}
