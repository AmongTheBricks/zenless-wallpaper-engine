using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZenlessWallpaper.Models;

/// <summary>
/// One artwork layer generation of a character: C0 (base), C3 (reveal) or C6
/// (mindscape). The numeric values are also uploaded to the shader, so they
/// must stay stable.
/// </summary>
[JsonConverter(typeof(LenientLayerVariantJsonConverter))]
public enum LayerVariant
{
    C0 = 0,
    C3 = 1,
    C6 = 2,
}

/// <summary>
/// Reads <see cref="LayerVariant"/> values leniently so a hand-edited config
/// never fails to load: known names ("C0", "C3", "C6") are accepted in any
/// casing, numeric values and numeric strings map by their enum value, and
/// unknown names fall back to <see cref="LayerVariant.C0"/>. Out-of-range
/// numeric values are preserved so the existing validation can reject them.
/// Writes the canonical enum name.
/// </summary>
public sealed class LenientLayerVariantJsonConverter : JsonConverter<LayerVariant>
{
    public override LayerVariant Read(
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
                    return LayerVariant.C0;
                }

                var trimmed = text.Trim();
                if (Enum.TryParse<LayerVariant>(trimmed, ignoreCase: true, out var parsed)
                    && Enum.IsDefined(parsed))
                {
                    return parsed;
                }

                if (int.TryParse(
                    trimmed,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var numeric))
                {
                    return FromNumber(numeric);
                }

                return LayerVariant.C0;

            case JsonTokenType.Number:
                return reader.TryGetInt32(out var value)
                    ? FromNumber(value)
                    : LayerVariant.C0;

            case JsonTokenType.StartObject:
            case JsonTokenType.StartArray:
                // Consume the unexpected container so parsing can continue.
                reader.Skip();
                return LayerVariant.C0;

            default:
                return LayerVariant.C0;
        }
    }

    public override void Write(
        Utf8JsonWriter writer,
        LayerVariant value,
        JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }

    // Out-of-range numbers are preserved rather than coerced to C0 so the
    // existing GetFrontLayer/GetBackLayer/Normalize checks can reject them and
    // fall back to the per-dictionary default. Coercing an invalid Back value
    // to C0 would silently turn it into an explicit (and persisted) C0.
    private static LayerVariant FromNumber(int value) => (LayerVariant)value;
}
