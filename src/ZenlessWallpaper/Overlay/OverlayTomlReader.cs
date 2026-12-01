using System.Globalization;
using Tomlyn;
using Tomlyn.Model;

namespace ZenlessWallpaper.Overlay;

/// <summary>
/// Reads the TOML overlay sidecars into the flat overlay DTOs. Leaf values are
/// TOML <c>string</c>, <c>bool</c>, <c>long</c> and <c>double</c>; unknown keys
/// and tables are ignored. Missing keys stay <c>null</c> so callers can apply
/// their defaults.
/// </summary>
internal static class OverlayTomlReader
{
    internal static OverlayDocument ReadOverlay(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new OverlayDocument();
        }

        var table = Parse(text);

        return new OverlayDocument
        {
            Name = GetString(table, "name"),
            Faction = GetString(table, "faction"),
            Color = GetString(table, "color"),
            Enabled = GetBool(table, "enabled"),
            Uppercase = GetBool(table, "uppercase"),
            Background = GetBool(table, "background"),
            BackgroundTint = GetDouble(table, "backgroundTint"),
            BackgroundTintWidth = GetDouble(table, "backgroundTintWidth"),
            BackgroundVersion = GetInt(table, "backgroundVersion"),
            BackgroundBlur = GetDouble(table, "backgroundBlur"),
            Color2 = GetString(table, "color-2"),
            Alt = GetString(table, "alt"),
            Alt2 = GetString(table, "alt-2"),
            GradientTop = GetString(table, "gradient-top"),
            GradientBottom = GetString(table, "gradient-bottom"),
            GradientRight = GetString(table, "gradient-right"),
            GradientTopLeft = GetString(table, "gradient-top-left"),
            GradientBottomLeft = GetString(table, "gradient-bottom-left"),
            GradientTopRight = GetString(table, "gradient-top-right"),
            GradientBottomRight = GetString(table, "gradient-bottom-right"),
            AltGradientDirection = GetString(table, "alt-gradient-direction"),
            BackgroundStyle = GetString(table, "background-style")
                ?? GetString(table, "backgroundStyle"),
        };
    }

    internal static SharedOverlayDocument ReadShared(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new SharedOverlayDocument();
        }

        var table = Parse(text);

        return new SharedOverlayDocument
        {
            NameFontSize = GetDouble(table, "nameFontSize"),
            FactionFontSize = GetDouble(table, "factionFontSize"),
            FontFamily = GetString(table, "fontFamily"),
            LetterGap = GetDouble(table, "letterGap"),
            NameOffsetY = GetDouble(table, "nameOffsetY"),
            FactionOffsetY = GetDouble(table, "factionOffsetY"),
            ScrollSpeed = GetDouble(table, "scrollSpeed"),
            ScrollGap = GetDouble(table, "scrollGap"),
        };
    }

    private static TomlTable Parse(string text)
    {
        var table = TomlSerializer.Deserialize<TomlTable>(text);
        if (table is null)
        {
            throw new FormatException("The TOML overlay document is null.");
        }

        return table;
    }

    private static bool TryGetValue(
        TomlTable table,
        string key,
        out object? value)
    {
        // Exact match first (the old serializer was case-insensitive, so a
        // single case-insensitive pass restores that behaviour afterwards).
        foreach (var pair in table)
        {
            if (string.Equals(pair.Key, key, StringComparison.Ordinal))
            {
                value = pair.Value;
                return true;
            }
        }

        foreach (var pair in table)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string? GetString(TomlTable table, string key)
    {
        if (!TryGetValue(table, key, out var value))
        {
            return null;
        }

        if (value is string text)
        {
            return text;
        }

        throw Mismatch(key, "a string", value);
    }

    private static bool? GetBool(TomlTable table, string key)
    {
        if (!TryGetValue(table, key, out var value))
        {
            return null;
        }

        if (value is bool flag)
        {
            return flag;
        }

        throw Mismatch(key, "a boolean", value);
    }

    private static double? GetDouble(TomlTable table, string key)
    {
        if (!TryGetValue(table, key, out var value))
        {
            return null;
        }

        return value switch
        {
            double number => number,
            long integer => Convert.ToDouble(integer, CultureInfo.InvariantCulture),
            _ => throw Mismatch(key, "a float or integer", value),
        };
    }

    private static int? GetInt(TomlTable table, string key)
    {
        if (!TryGetValue(table, key, out var value))
        {
            return null;
        }

        if (value is not long integer)
        {
            throw Mismatch(key, "an integer", value);
        }

        if (integer < int.MinValue || integer > int.MaxValue)
        {
            throw new FormatException(
                $"Overlay TOML key '{key}' expected an integer in the " +
                $"{int.MinValue}..{int.MaxValue} range but found {integer}.");
        }

        return (int)integer;
    }

    private static FormatException Mismatch(
        string key,
        string expected,
        object? value) =>
        new($"Overlay TOML key '{key}' expected {expected} but found " +
            $"{Describe(value)}.");

    private static string Describe(object? value) => value switch
    {
        null => "null",
        string => "a string",
        bool => "a boolean",
        long => "an integer",
        double => "a float",
        TomlTable => "a table",
        TomlArray => "an array",
        TomlTableArray => "an array of tables",
        _ => value.GetType().Name,
    };
}
