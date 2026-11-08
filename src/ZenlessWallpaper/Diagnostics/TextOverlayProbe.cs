using System.Globalization;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Overlay;
using ZenlessWallpaper.Services;
using ZenlessWallpaper.Text;

namespace ZenlessWallpaper.Diagnostics;

/// <summary>
/// Offscreen text-overlay probe used by <c>--text-probe</c>. Loads every
/// character sidecar, rasterizes both lines at 100% DPI and writes PNGs plus a
/// text report to the user's temp directory. Does not create windows or start
/// the wallpaper GUI.
/// </summary>
internal static class TextOverlayProbe
{
    private const int ProbeViewportWidthPx = 3840;
    private const int ProbeViewportHeightPx = 2160;
    private const double ProbeLayoutScale = ProbeViewportHeightPx / 1080.0;

    internal static int Run(string? libraryArgument)
    {
        var report = new StringBuilder();
        var hadIssue = false;

        report.AppendLine("Zenless Wallpaper - text overlay probe");
        report.AppendLine("======================================");
        report.AppendLine($"Generated: {DateTimeOffset.Now:O}");
        report.AppendLine($"Temp: {Path.GetTempPath()}");
        report.AppendLine();

        try
        {
            var configService = new ConfigService();
            var appConfig = configService.Load();
            var libraryService = new LibraryService();
            var resolution = libraryService.Resolve(libraryArgument, appConfig.LibraryFolder);
            var characters = resolution.Path is null
                ? Array.Empty<CharacterEntry>()
                : libraryService.Scan(resolution.Path);

            report.AppendLine($"[Library]");
            report.AppendLine($"Source: {resolution.Source}");
            report.AppendLine($"Path: {resolution.Path ?? "(none)"}");
            report.AppendLine($"Characters: {characters.Count}");
            report.AppendLine(
                $"Layout scale: {ProbeLayoutScale:0.00}x (reference height 1080 px)");
            report.AppendLine();

            if (characters.Count == 0)
            {
                report.AppendLine("[FAIL] No characters were found; nothing to rasterize.");
                hadIssue = true;
            }

            foreach (var character in characters)
            {
                var directory = Path.GetDirectoryName(character.BaseImagePath)
                    ?? string.Empty;
                var parsed = CharacterOverlayConfig.TryLoad(
                    directory,
                    character.Name,
                    out var config,
                    out var configWarning);

                report.AppendLine($"[{character.Name}]");
                report.AppendLine($"Folder: {directory}");
                report.AppendLine($"Sidecar: {(parsed ? "parsed" : "not parsed")}");

                if (!parsed)
                {
                    hadIssue = true;
                    report.AppendLine(
                        configWarning is null
                            ? "Warning: no overlay.jsonc/overlay.json; using defaults."
                            : $"Warning: {configWarning}");
                }
                else if (!string.IsNullOrWhiteSpace(configWarning))
                {
                    hadIssue = true;
                    report.AppendLine($"Warning: {configWarning}");
                }

                report.AppendLine(
                    $"Name='{config.Name}' Faction='{config.Faction}' " +
                    $"Color=#{config.ColorArgb:X8}; uppercase={config.Uppercase}; " +
                    $"backgroundVersion={config.BackgroundVersion}; " +
                    $"backgroundBlur={config.BackgroundBlur:0.##}; " +
                    $"nameOffsetY={config.NameOffsetY:0.##}; " +
                    $"factionOffsetY={config.FactionOffsetY:0.##}; " +
                    $"enabled={config.Enabled}");
                report.AppendLine(
                    $"Font sizes: name={config.NameFontSizeDips:0.##} ref px, " +
                    $"faction={config.FactionFontSizeDips:0.##} ref px");
                report.AppendLine($"Letter gap: {config.LetterGapDips:0.##} ref px");

                var resolvedFont = ResolveFontName(
                    config.FontFamily,
                    out var resolvedOk);
                report.AppendLine(
                    $"Font requested: {config.FontFamily}; resolved: {resolvedFont}");

                if (!resolvedOk)
                {
                    hadIssue = true;
                    report.AppendLine("Warning: no usable font face was resolved.");
                }

                if (string.IsNullOrWhiteSpace(config.Name))
                {
                    report.AppendLine("Warning: name text is empty.");
                    hadIssue = true;
                }

                var namePath = Path.Combine(
                    Path.GetTempPath(),
                    $"zw-text-{SafeFileName(character.Name)}-name.png");
                var nameStrip = TextLineRasterizer.Rasterize(
                    config.Name,
                    config.NameFontSizeDips,
                    ProbeLayoutScale,
                    config.FontFamily,
                    config.ColorArgb,
                    config.Color2Argb,
                    config.Color2Argb is not null
                        ? TextGradientMode.Diagonal
                        : TextGradientMode.Solid,
                    config.LetterGapDips,
                    ProbeViewportWidthPx,
                    ProbeViewportHeightPx,
                    TextVerticalAnchor.Bottom,
                    out var nameWarning);

                AppendRasterResult(
                    report,
                    "name",
                    nameStrip,
                    namePath,
                    nameWarning,
                    ref hadIssue);

                var factionPath = Path.Combine(
                    Path.GetTempPath(),
                    $"zw-text-{SafeFileName(character.Name)}-faction.png");

                if (string.IsNullOrWhiteSpace(config.Faction))
                {
                    report.AppendLine("Faction: (empty; skipped)");
                }
                else
                {
                    var factionStrip = TextLineRasterizer.Rasterize(
                        config.Faction,
                        config.FactionFontSizeDips,
                        ProbeLayoutScale,
                        config.FontFamily,
                        config.AltColorArgb ?? config.ColorArgb,
                        config.Alt2Argb,
                        config.AltGradientHorizontal
                            ? TextGradientMode.Horizontal
                            : config.Alt2Argb is not null
                                ? TextGradientMode.Diagonal
                                : TextGradientMode.Solid,
                        config.LetterGapDips,
                        ProbeViewportWidthPx,
                        ProbeViewportHeightPx,
                        TextVerticalAnchor.Top,
                        out var factionWarning);

                    AppendRasterResult(
                        report,
                        "faction",
                        factionStrip,
                        factionPath,
                        factionWarning,
                        ref hadIssue);
                }

                report.AppendLine();
            }
        }
        catch (Exception exception)
        {
            report.AppendLine("[FATAL] Text overlay probe failed:");
            report.AppendLine(exception.ToString());
            hadIssue = true;
        }

        report.AppendLine("======================================");
        report.AppendLine(hadIssue ? "Result: FAIL (warnings or failures)" : "Result: OK");

        var reportPath = Path.Combine(Path.GetTempPath(), "zw-text-probe.txt");
        try
        {
            File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
            LogService.Info($"Text overlay probe report written to {reportPath}.");
        }
        catch (Exception exception)
        {
            LogService.Error(
                $"Text overlay probe could not write {reportPath}: " +
                $"{exception.GetType().Name}: {exception.Message}");
            hadIssue = true;
        }

        return hadIssue ? 1 : 0;
    }

    private static void AppendRasterResult(
        StringBuilder report,
        string label,
        TextStrip? strip,
        string pngPath,
        string? warning,
        ref bool hadIssue)
    {
        if (!string.IsNullOrWhiteSpace(warning))
        {
            hadIssue = true;
            report.AppendLine($"{Capitalize(label)} warning: {warning}");
        }

        if (strip is null || strip.IsEmpty)
        {
            hadIssue = true;
            report.AppendLine($"{Capitalize(label)}: FAILED (no strip)");
            return;
        }

        try
        {
            SavePng(strip, pngPath);
            report.AppendLine(
                $"{Capitalize(label)}: OK {strip.WidthPx}x{strip.HeightPx}px -> {pngPath}");
        }
        catch (Exception exception)
        {
            hadIssue = true;
            report.AppendLine(
                $"{Capitalize(label)}: FAILED to write {pngPath}: " +
                $"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static void SavePng(TextStrip strip, string path)
    {
        var stride = strip.WidthPx * 4;
        var source = BitmapSource.Create(
            strip.WidthPx,
            strip.HeightPx,
            96.0,
            96.0,
            PixelFormats.Pbgra32,
            null,
            strip.PixelsBgra32,
            stride);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));

        using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read);
        encoder.Save(stream);
    }

    private static string ResolveFontName(string requested, out bool ok)
    {
        try
        {
            ok = TextLineRasterizer.TryResolveTypeface(
                requested,
                out var typeface,
                out var glyphTypeface,
                out _);

            if (!ok)
            {
                return "(none)";
            }

            try
            {
                if (glyphTypeface.FamilyNames.Count > 0)
                {
                    foreach (var value in glyphTypeface.FamilyNames.Values)
                    {
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            return value;
                        }
                    }
                }
            }
            catch
            {
                // Fall back to the WPF family source.
            }

            return typeface.FontFamily.Source;
        }
        catch (Exception exception)
        {
            ok = false;
            return $"(error: {exception.GetType().Name}: {exception.Message})";
        }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);

        foreach (var character in name)
        {
            builder.Append(Array.IndexOf(invalid, character) >= 0 ? '_' : character);
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? "character" : result;
    }

    private static string Quote(string text) =>
        string.IsNullOrEmpty(text) ? "(empty)" : $"\"{text}\"";

    private static string Capitalize(string text) =>
        string.IsNullOrEmpty(text)
            ? text
            : char.ToUpper(text[0], CultureInfo.InvariantCulture) + text[1..];
}
