using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZenlessWallpaper.Models;

/// <summary>
/// Unit the settings window uses to display and accept a monitor's physical
/// diagonal size. The persisted diagonal itself is always stored in inches.
/// </summary>
[JsonConverter(typeof(LenientSizeUnitJsonConverter))]
public enum SizeUnit
{
    Inches = 0,
    Centimeters = 1,
}

/// <summary>
/// Reads <see cref="SizeUnit"/> values leniently so a hand-edited config never
/// fails to load: "Inches"/"in" and "Centimeters"/"cm" are accepted in any
/// casing, numeric values 0 and 1 map by their enum value, and anything else
/// falls back to <see cref="SizeUnit.Inches"/>. Writes the canonical enum name.
/// </summary>
public sealed class LenientSizeUnitJsonConverter : JsonConverter<SizeUnit>
{
    public override SizeUnit Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                var text = reader.GetString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    return SizeUnit.Inches;
                }

                var trimmed = text.Trim();
                if (string.Equals(trimmed, "in", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(
                        trimmed,
                        nameof(SizeUnit.Inches),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return SizeUnit.Inches;
                }

                if (string.Equals(trimmed, "cm", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(
                        trimmed,
                        nameof(SizeUnit.Centimeters),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return SizeUnit.Centimeters;
                }

                if (int.TryParse(
                    trimmed,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var numeric))
                {
                    return FromNumber(numeric);
                }

                if (double.TryParse(
                    trimmed,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var numericDouble))
                {
                    return FromDouble(numericDouble);
                }

                return SizeUnit.Inches;

            case JsonTokenType.Number:
                if (reader.TryGetInt32(out var value))
                {
                    return FromNumber(value);
                }

                return reader.TryGetDouble(out var numberValue)
                    ? FromDouble(numberValue)
                    : SizeUnit.Inches;

            case JsonTokenType.StartObject:
            case JsonTokenType.StartArray:
                // Consume the unexpected container so parsing can continue.
                reader.Skip();
                return SizeUnit.Inches;

            default:
                return SizeUnit.Inches;
        }
    }

    public override void Write(
        Utf8JsonWriter writer,
        SizeUnit value,
        JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }

    private static SizeUnit FromNumber(int value) => value switch
    {
        0 => SizeUnit.Inches,
        1 => SizeUnit.Centimeters,
        _ => SizeUnit.Inches,
    };

    private static SizeUnit FromDouble(double value) =>
        double.IsFinite(value) && Math.Abs(value - (double)SizeUnit.Centimeters) < 1e-9
            ? SizeUnit.Centimeters
            : SizeUnit.Inches;
}
