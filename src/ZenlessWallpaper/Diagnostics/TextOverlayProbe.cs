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
                var directory = character.FolderPath;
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

        if (!FitWidthSelfCheck(report))
        {
            hadIssue = true;
        }

        if (!ScrollWrapSelfCheck(report))
        {
            hadIssue = true;
        }

        if (!WhiteStripSelfCheck(report))
        {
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

    /// <summary>
    /// One-off proof that scroll-mode rasterization uses the full line width
    /// instead of the monitor viewport, and that lines above the 16384 px
    /// texture cap are scaled down to fit rather than cropped.
    /// </summary>
    private static bool FitWidthSelfCheck(StringBuilder report)
    {
        const string sample = "CRIMINAL INVESTIGATION SPECIAL RESPONSE TEAM";
        const int maxTextureDimension = 16384;
        string? failure = null;

        try
        {
            var single = TextLineRasterizer.Rasterize(
                sample,
                485.0,
                1.0,
                "Elephant",
                0xFFFFFFFF,
                null,
                TextGradientMode.Solid,
                0.0,
                ProbeViewportWidthPx,
                ProbeViewportHeightPx,
                TextVerticalAnchor.Top,
                cropToViewport: false,
                out _);

            if (single is null || single.IsEmpty)
            {
                failure = "scale 1.0 produced no strip";
            }
            else if (single.WidthPx <= ProbeViewportWidthPx)
            {
                failure = $"scale 1.0 width {single.WidthPx} <= {ProbeViewportWidthPx} " +
                    "(line was viewport-cropped)";
            }
            else if (single.WidthPx > maxTextureDimension)
            {
                failure = $"scale 1.0 width {single.WidthPx} > {maxTextureDimension}";
            }

            if (failure is null)
            {
                var doubled = TextLineRasterizer.Rasterize(
                    sample,
                    485.0,
                    2.0,
                    "Elephant",
                    0xFFFFFFFF,
                    null,
                    TextGradientMode.Solid,
                    0.0,
                    ProbeViewportWidthPx,
                    ProbeViewportHeightPx,
                    TextVerticalAnchor.Top,
                    cropToViewport: false,
                    out _);

                if (doubled is null || doubled.IsEmpty)
                {
                    failure = "scale 2.0 produced no strip";
                }
                else if (doubled.HeightPx <= 0)
                {
                    failure = "scale 2.0 strip height is zero";
                }
                else if (doubled.WidthPx != maxTextureDimension)
                {
                    failure = $"scale 2.0 width {doubled.WidthPx} != " +
                        $"{maxTextureDimension} after fit";
                }
            }
        }
        catch (Exception exception)
        {
            failure = $"{exception.GetType().Name}: {exception.Message}";
        }

        if (failure is not null)
        {
            report.AppendLine($"FitWidth: FAIL: {failure}");
            return false;
        }

        report.AppendLine("FitWidth: PASS");
        return true;
    }

    /// <summary>
    /// Pure mirror of the HLSL scroll wrap for one text line. Returns the
    /// texture column in [0, stripWidth) or -1 for a gap/degenerate strip.
    /// Texture column T is displayed at screen x = T + rectX - sign*phase.
    /// </summary>
    private static int WrapColumn(
        int pixelX,
        double rectX,
        double stripWidth,
        double gapPx,
        double phasePx,
        double shiftSign)
    {
        var period = stripWidth + gapPx;
        if (stripWidth < 1.0 || period < 1.0)
        {
            return -1;
        }

        var u0 = pixelX - rectX + (shiftSign * phasePx);
        var u = u0 - Math.Floor(u0 / period) * period;
        if (u >= stripWidth)
        {
            return -1;
        }

        var column = (int)Math.Floor(u);
        return Math.Clamp(column, 0, (int)stripWidth - 1);
    }

    private static bool ScrollWrapSelfCheck(StringBuilder report)
    {
        string? failure = null;

        const double stripWidth = 1000.0;
        const double rectX = 0.0;
        // Explicit gap values controlled here: the default non-zero 600
        // reference-px gap plus the zero-gap edge case further below.
        const double scrollGap = 600.0;
        var period = stripWidth + scrollGap;
        var signs = new[] { -1.0, 1.0 };

        // 1. Every swept sample is a gap (-1) or a column inside the strip.
        for (var x = -2500; x <= 2500 && failure is null; x += 7)
        {
            for (var phase = -500.5; phase <= 500.5 && failure is null; phase += 11.25)
            {
                foreach (var sign in signs)
                {
                    var column = WrapColumn(x, rectX, stripWidth, scrollGap, phase, sign);
                    if (column != -1 && (column < 0 || column >= (int)stripWidth))
                    {
                        failure = $"sweep column {column} outside [0,{stripWidth}) " +
                            $"at x={x}, phase={phase}, sign={sign}";
                        break;
                    }
                }
            }
        }

        // 2. Exact periodicity: same column at phase and phase + k*period.
        if (failure is null)
        {
            var phases = new[] { 0.0, 37.5, 123.25, 999.0 };
            var multiples = new[] { 1, 7, 123 };
            foreach (var basePhase in phases)
            {
                foreach (var k in multiples)
                {
                    for (var x = 0; x <= 2200 && failure is null; x += 37)
                    {
                        foreach (var sign in signs)
                        {
                            var a = WrapColumn(x, rectX, stripWidth, scrollGap, basePhase, sign);
                            var b = WrapColumn(
                                x,
                                rectX,
                                stripWidth,
                                scrollGap,
                                basePhase + (k * period),
                                sign);
                            if (a != b)
                            {
                                failure = $"periodicity x={x}, phase={basePhase}, " +
                                    $"k={k}, sign={sign}: {a} != {b}";
                                break;
                            }
                        }
                    }

                    if (failure is not null)
                    {
                        break;
                    }
                }

                if (failure is not null)
                {
                    break;
                }
            }
        }

        // 3. Direction at an interior column: +1 phase moves the top line one
        // pixel right (sample column -1) and the bottom line one pixel left
        // (+1). Column 500 is safely away from both wrap edges.
        if (failure is null)
        {
            const int x = 500;
            var topBase = WrapColumn(x, rectX, stripWidth, scrollGap, 0.0, -1.0);
            var topNext = WrapColumn(x, rectX, stripWidth, scrollGap, 1.0, -1.0);
            if (topBase != 500 || topNext != 499)
            {
                failure = $"top direction base={topBase}, next={topNext} " +
                    "(expected 500 -> 499, pattern moves right)";
            }
            else
            {
                var bottomBase = WrapColumn(x, rectX, stripWidth, scrollGap, 0.0, 1.0);
                var bottomNext = WrapColumn(x, rectX, stripWidth, scrollGap, 1.0, 1.0);
                if (bottomBase != 500 || bottomNext != 501)
                {
                    failure = $"bottom direction base={bottomBase}, next={bottomNext} " +
                        "(expected 500 -> 501, pattern moves left)";
                }
            }
        }

        // 4. gap == 0: period must equal the width and no column may be
        // skipped. At the period boundary (u == width) the wrap lands on the
        // next repeat's first column; the out-of-range guard still treats a
        // raw u == width as a gap instead of sampling column `width`.
        if (failure is null)
        {
            const double gaplessWidth = 10.0;
            const double gaplessGap = 0.0;
            for (var x = -50; x <= 50; x++)
            {
                var column = WrapColumn(x, rectX, gaplessWidth, gaplessGap, 0.0, 1.0);
                if (column == -1 || column < 0 || column >= (int)gaplessWidth)
                {
                    failure = $"gap==0 skipped a column at x={x}: {column}";
                    break;
                }
            }

            if (failure is null)
            {
                // u0 == width wraps to column 0 (period == width).
                var boundary = WrapColumn(10, rectX, gaplessWidth, gaplessGap, 0.0, 1.0);
                if (boundary != 0)
                {
                    failure = $"gap==0 boundary u==width returned {boundary}, expected 0";
                }
            }
        }

        // 5. Exact negative wrap: floor-modulo must give column 9 for u0 = -1
        // and period 10. A truncating modulo returns 0 or -1 and fails here.
        if (failure is null)
        {
            var negative = WrapColumn(-1, rectX, 10.0, 0.0, 0.0, 1.0);
            if (negative != 9)
            {
                failure = $"negative wrap returned {negative}, expected 9 " +
                    "(truncating modulo would fail)";
            }
        }

        // 6. Zero-width strip with gap 0 (period 0) must return -1 without
        // dividing by zero.
        if (failure is null && WrapColumn(10, rectX, 0.0, 0.0, 0.0, 1.0) != -1)
        {
            failure = "zero-width strip with gap 0 did not return -1";
        }

        if (failure is not null)
        {
            report.AppendLine($"ScrollWrap: FAIL: {failure}");
            return false;
        }

        report.AppendLine("ScrollWrap: PASS");
        return true;
    }

    /// <summary>
    /// Verifies the invariant the screen-anchored gradient relies on: a solid
    /// white rasterization must be premultiplied, i.e. every inked pixel has
    /// r == g == b == a within 8-bit rounding. If it were not, the pixel shader
    /// multiplying by coverage would tint the glyphs incorrectly.
    /// </summary>
    private static bool WhiteStripSelfCheck(StringBuilder report)
    {
        string? failure = null;

        try
        {
            var strip = TextLineRasterizer.Rasterize(
                "TEST",
                485.0,
                1.0,
                "Elephant",
                0xFFFFFFFF,
                null,
                TextGradientMode.Solid,
                0.0,
                ProbeViewportWidthPx,
                ProbeViewportHeightPx,
                TextVerticalAnchor.Top,
                cropToViewport: false,
                out var warning);

            if (!string.IsNullOrWhiteSpace(warning))
            {
                failure = $"warning: {warning}";
            }
            else if (strip is null || strip.IsEmpty)
            {
                failure = "sample produced no strip";
            }
            else
            {
                var pixels = strip.PixelsBgra32;
                for (var offset = 0; offset + 3 < pixels.Length; offset += 4)
                {
                    var alpha = pixels[offset + 3];
                    if (alpha == 0)
                    {
                        continue;
                    }

                    var blue = pixels[offset];
                    var green = pixels[offset + 1];
                    var red = pixels[offset + 2];
                    if (Math.Abs(red - alpha) > 2
                        || Math.Abs(green - alpha) > 2
                        || Math.Abs(blue - alpha) > 2)
                    {
                        failure = $"premultiplied white broken at pixel {offset / 4}: " +
                            $"bgra=({blue},{green},{red},{alpha})";
                        break;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            failure = $"{exception.GetType().Name}: {exception.Message}";
        }

        if (failure is not null)
        {
            report.AppendLine($"WhiteStrip: FAIL: {failure}");
            return false;
        }

        report.AppendLine("WhiteStrip: PASS");
        return true;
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
