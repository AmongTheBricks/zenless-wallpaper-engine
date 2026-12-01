using System.Globalization;
using System.Text;
using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Overlay;

/// <summary>
/// Edits the six managed top-level keys of <c>overlay.shared.toml</c> while
/// preserving everything else in the file: comments, key order, unknown keys,
/// <c>scrollSpeed</c>/<c>scrollGap</c>, string style, table headers and the
/// original line endings.
/// </summary>
internal static class OverlaySharedTomlCodec
{
    private const string TemplateHeader =
        "# Shared text layout for every character wallpaper.\n" +
        "# Sizes/gaps are 1080p reference px; offsets are physical screen px (positive = down).\n";

    private static readonly string[] ManagedKeys =
    {
        "nameFontSize",
        "factionFontSize",
        "fontFamily",
        "letterGap",
        "nameOffsetY",
        "factionOffsetY",
    };

    /// <summary>
    /// Returns <paramref name="existingText"/> with the managed keys updated,
    /// or a fresh template when the text is empty. The result is parsed once
    /// before it is returned so a malformed edit can never reach the disk.
    /// </summary>
    internal static string UpdateText(string? existingText, SharedOverlaySettings settings)
    {
        var normalized = settings.Normalize();

        if (string.IsNullOrWhiteSpace(existingText))
        {
            return Validate(BuildTemplate(normalized), normalized);
        }

        var lines = SplitLines(existingText);
        var defaultEnding = DetectEnding(lines);
        var replaced = new bool[ManagedKeys.Length];
        var firstHeaderIndex = -1;
        string? openMultiline = null;
        var arrayDepth = 0;

        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var text = line.Text;

            if (openMultiline is not null)
            {
                if (text.Contains(openMultiline, StringComparison.Ordinal))
                {
                    openMultiline = null;
                }

                continue;
            }

            // Inside a multiline array every line is part of the value, so a
            // nested "[1, 2]," row must never be mistaken for a table header.
            if (arrayDepth > 0)
            {
                arrayDepth = ScanBracketDepth(text, 0, arrayDepth);
                continue;
            }

            // Top-level keys only: once a [table] header starts, the remaining
            // lines belong to that table and are left untouched.
            if (IsTableHeader(text))
            {
                firstHeaderIndex = index;
                break;
            }

            var equals = FindAssignmentEquals(text);
            if (equals < 0)
            {
                continue;
            }

            var managed = FindManagedKey(text[..equals]);
            var (commentIndex, unclosedMultiline) = ScanValue(text, equals + 1);
            if (unclosedMultiline is not null)
            {
                if (managed < 0)
                {
                    // A multiline value spans later lines; skip its contents so
                    // keys quoted inside it are never treated as top-level.
                    openMultiline = unclosedMultiline;
                    continue;
                }

                var multilineEnd = FindMultilineEnd(lines, index + 1, unclosedMultiline);
                if (replaced[managed])
                {
                    // A duplicate managed key cannot be left behind: Tomlyn
                    // would keep the stale multiline copy as the winner.
                    lines.RemoveRange(index, multilineEnd - index + 1);
                    index--;
                    continue;
                }

                // Collapse the whole multiline assignment into one canonical
                // line, preserving the key text and the equals sign.
                lines[index] = line with
                {
                    Text = text[..(equals + 1)]
                        + " "
                        + FormatValue(ManagedKeys[managed], normalized),
                };
                if (multilineEnd > index)
                {
                    lines.RemoveRange(index + 1, multilineEnd - index);
                }

                replaced[managed] = true;
                continue;
            }

            arrayDepth = ScanBracketDepth(text, equals + 1, arrayDepth);

            if (managed < 0)
            {
                continue;
            }

            if (replaced[managed])
            {
                // Remove duplicate top-level managed keys instead of leaving a
                // stale copy that would win when Tomlyn reads the file.
                lines.RemoveAt(index);
                index--;
                continue;
            }

            var valueEnd = commentIndex >= 0 ? commentIndex : text.Length;
            var valueRegion = text[(equals + 1)..valueEnd];

            var leadingLength = 0;
            while (leadingLength < valueRegion.Length
                   && char.IsWhiteSpace(valueRegion[leadingLength]))
            {
                leadingLength++;
            }

            var trailingStart = valueRegion.Length;
            while (trailingStart > leadingLength
                   && char.IsWhiteSpace(valueRegion[trailingStart - 1]))
            {
                trailingStart--;
            }

            var leading = valueRegion[..leadingLength];
            var trailing = valueRegion[trailingStart..];
            var comment = valueEnd < text.Length ? text[valueEnd..] : string.Empty;

            lines[index] = line with
            {
                Text = text[..(equals + 1)]
                    + leading
                    + FormatValue(ManagedKeys[managed], normalized)
                    + trailing
                    + comment,
            };
            replaced[managed] = true;
        }

        InsertMissingKeys(lines, replaced, normalized, firstHeaderIndex, defaultEnding);

        return Validate(Join(lines), normalized);
    }

    private static int FindMultilineEnd(List<Line> lines, int startIndex, string delimiter)
    {
        for (var index = startIndex; index < lines.Count; index++)
        {
            if (lines[index].Text.Contains(delimiter, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return lines.Count - 1;
    }

    /// <summary>
    /// Walks a value region tracking <c>[</c>/<c>]</c> outside strings and
    /// comments so continuations of a multiline array are not read as headers.
    /// </summary>
    private static int ScanBracketDepth(string text, int start, int depth)
    {
        var index = start;
        while (index < text.Length)
        {
            var character = text[index];

            if (character == '#')
            {
                break;
            }

            if (character is '"' or '\'')
            {
                var delimiter = character == '"' ? "\"\"\"" : "'''";
                if (index + 3 <= text.Length
                    && string.CompareOrdinal(text, index, delimiter, 0, 3) == 0)
                {
                    var close = text.IndexOf(delimiter, index + 3, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        return depth;
                    }

                    index = close + 3;
                    continue;
                }

                index++;
                while (index < text.Length)
                {
                    if (character == '"' && text[index] == '\\')
                    {
                        index += 2;
                        continue;
                    }

                    if (text[index] == character)
                    {
                        index++;
                        break;
                    }

                    index++;
                }

                continue;
            }

            if (character == '[')
            {
                depth++;
            }
            else if (character == ']' && depth > 0)
            {
                depth--;
            }

            index++;
        }

        return depth;
    }

    private static string BuildTemplate(SharedOverlaySettings settings)
    {
        var builder = new StringBuilder(TemplateHeader);
        foreach (var key in ManagedKeys)
        {
            builder
                .Append(key)
                .Append(" = ")
                .Append(FormatValue(key, settings))
                .Append('\n');
        }

        return builder.ToString();
    }

    private static void InsertMissingKeys(
        List<Line> lines,
        bool[] replaced,
        SharedOverlaySettings settings,
        int firstHeaderIndex,
        string defaultEnding)
    {
        var missing = new List<Line>();
        for (var index = 0; index < ManagedKeys.Length; index++)
        {
            if (replaced[index])
            {
                continue;
            }

            missing.Add(new Line(
                $"{ManagedKeys[index]} = {FormatValue(ManagedKeys[index], settings)}",
                defaultEnding));
        }

        if (missing.Count == 0)
        {
            return;
        }

        var insertIndex = firstHeaderIndex >= 0 ? firstHeaderIndex : lines.Count;

        // A file without a trailing newline must gain one before new keys are
        // appended, or the last existing line and the first new key would merge.
        if (firstHeaderIndex < 0 && lines.Count > 0 && lines[^1].Ending.Length == 0)
        {
            lines[^1] = lines[^1] with { Ending = defaultEnding };
        }

        lines.InsertRange(insertIndex, missing);
    }

    private static bool IsTableHeader(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith('[');
    }

    /// <summary>
    /// Finds the <c>=</c> that separates a top-level key from its value,
    /// skipping quoted keys and full-line comments.
    /// </summary>
    private static int FindAssignmentEquals(string text)
    {
        var quote = '\0';
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (quote != '\0')
            {
                if (quote == '"' && character == '\\')
                {
                    index += 2;
                    continue;
                }

                if (character == quote)
                {
                    quote = '\0';
                }

                index++;
                continue;
            }

            if (character is '"' or '\'')
            {
                quote = character;
                index++;
                continue;
            }

            if (character == '=')
            {
                return index;
            }

            if (character == '#')
            {
                return -1;
            }

            index++;
        }

        return -1;
    }

    /// <summary>
    /// Scans a value region for an inline comment and for a multiline string
    /// that is still open at the end of the line.
    /// </summary>
    private static (int CommentIndex, string? OpenMultiline) ScanValue(string text, int start)
    {
        var index = start;
        while (index < text.Length)
        {
            var character = text[index];

            if (character == '#')
            {
                return (index, null);
            }

            if (character is '"' or '\'')
            {
                var delimiter = character == '"' ? "\"\"\"" : "'''";
                if (index + 3 <= text.Length
                    && string.CompareOrdinal(text, index, delimiter, 0, 3) == 0)
                {
                    var close = text.IndexOf(delimiter, index + 3, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        return (-1, delimiter);
                    }

                    index = close + 3;
                    continue;
                }

                // Single-line string: skip its contents so a '#' inside it is
                // never mistaken for a comment start.
                index++;
                while (index < text.Length)
                {
                    if (character == '"' && text[index] == '\\')
                    {
                        index += 2;
                        continue;
                    }

                    if (text[index] == character)
                    {
                        index++;
                        break;
                    }

                    index++;
                }

                continue;
            }

            index++;
        }

        return (-1, null);
    }

    private static int FindManagedKey(string keyText)
    {
        var key = NormalizeKey(keyText);
        for (var index = 0; index < ManagedKeys.Length; index++)
        {
            if (string.Equals(ManagedKeys[index], key, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private static string NormalizeKey(string keyText)
    {
        var key = keyText.Trim();
        if (key.Length >= 2
            && ((key[0] == '"' && key[^1] == '"')
                || (key[0] == '\'' && key[^1] == '\'')))
        {
            key = key[1..^1];
        }

        return key;
    }

    private static string FormatValue(string key, SharedOverlaySettings settings)
    {
        return key switch
        {
            "nameFontSize" => FormatNumber(settings.NameFontSize),
            "factionFontSize" => FormatNumber(settings.FactionFontSize),
            "fontFamily" => QuoteString(settings.FontFamily),
            "letterGap" => FormatNumber(settings.LetterGap),
            "nameOffsetY" => FormatNumber(settings.NameOffsetY),
            "factionOffsetY" => FormatNumber(settings.FactionOffsetY),
            _ => "0",
        };
    }

    private static string FormatNumber(double value)
    {
        if (!double.IsFinite(value) || value == 0.0)
        {
            // Also normalizes -0.0 to a clean 0.
            return "0";
        }

        if (Math.Truncate(value) == value && Math.Abs(value) <= long.MaxValue)
        {
            return ((long)value).ToString(CultureInfo.InvariantCulture);
        }

        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string QuoteString(string? value)
    {
        var builder = new StringBuilder((value?.Length ?? 0) + 2);
        builder.Append('"');

        foreach (var character in value ?? string.Empty)
        {
            switch (character)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                default:
                    if (character < ' ' || character == '\u007F')
                    {
                        builder
                            .Append("\\u")
                            .Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    private static string Validate(string text, SharedOverlaySettings expected)
    {
        var document = OverlayTomlReader.ReadShared(text);
        var actual = new SharedOverlaySettings(
            document.NameFontSize ?? SharedOverlaySettings.DefaultNameFontSize,
            document.FactionFontSize ?? SharedOverlaySettings.DefaultFactionFontSize,
            document.FontFamily ?? SharedOverlaySettings.DefaultFontFamily,
            document.LetterGap ?? SharedOverlaySettings.DefaultLetterGap,
            document.NameOffsetY ?? SharedOverlaySettings.DefaultOffsetY,
            document.FactionOffsetY ?? SharedOverlaySettings.DefaultOffsetY).Normalize();
        var wanted = expected.Normalize();

        if (actual != wanted)
        {
            throw new FormatException(
                "The edited shared overlay TOML did not round-trip the requested values.");
        }

        return text;
    }

    private static List<Line> SplitLines(string text)
    {
        var lines = new List<Line>();
        var start = 0;

        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n')
            {
                continue;
            }

            var content = text[start..index];
            var ending = "\n";
            if (content.EndsWith('\r'))
            {
                content = content[..^1];
                ending = "\r\n";
            }

            lines.Add(new Line(content, ending));
            start = index + 1;
        }

        if (start < text.Length)
        {
            lines.Add(new Line(text[start..], string.Empty));
        }

        return lines;
    }

    private static string DetectEnding(List<Line> lines)
    {
        foreach (var line in lines)
        {
            if (line.Ending.Length > 0)
            {
                return line.Ending;
            }
        }

        return "\n";
    }

    private static string Join(List<Line> lines)
    {
        var builder = new StringBuilder();
        foreach (var line in lines)
        {
            builder.Append(line.Text).Append(line.Ending);
        }

        return builder.ToString();
    }

    private readonly record struct Line(string Text, string Ending);
}
