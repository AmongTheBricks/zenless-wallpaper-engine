using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZenlessWallpaper.Services;

namespace ZenlessWallpaper.Text;

/// <summary>
/// A tightly cropped, premultiplied BGRA32 text bitmap. The pixel buffer is
/// ready to upload as an immutable B8G8R8A8_UNorm texture.
/// </summary>
internal sealed record TextStrip(int WidthPx, int HeightPx, byte[] PixelsBgra32)
{
    public bool IsEmpty => WidthPx <= 0 || HeightPx <= 0 || PixelsBgra32.Length == 0;
}

/// <summary>
/// Which part of an oversized text line survives viewport cropping.
/// </summary>
internal enum TextVerticalAnchor
{
    Top,
    Bottom,
}

internal enum TextGradientMode
{
    Solid,
    Diagonal,
    Horizontal,
}

/// <summary>
/// Rasterizes a single line of text from WPF glyph outlines. Geometry fill
/// uses grayscale antialiasing, which produces clean premultiplied edges for
/// the D3D reveal shader. Lines are always drawn at the requested size and
/// cropped to the monitor viewport instead of being scaled down.
/// </summary>
internal static class TextLineRasterizer
{
    private const int MaxTextureDimension = 16384;
    private const int EdgeAlphaThreshold = 64;

    private static readonly string[] FallbackFamilies =
    {
        "Segoe UI",
        "Segoe UI Symbol",
    };

    internal static TextStrip? Rasterize(
        string text,
        double fontDips,
        double layoutScale,
        string fontFamily,
        uint colorArgb,
        uint? color2Argb,
        TextGradientMode gradientMode,
        double letterGapDips,
        int viewportWidthPx,
        int viewportHeightPx,
        TextVerticalAnchor verticalAnchor,
        out string? warning)
    {
        return Rasterize(
            text,
            fontDips,
            layoutScale,
            fontFamily,
            colorArgb,
            color2Argb,
            gradientMode,
            letterGapDips,
            viewportWidthPx,
            viewportHeightPx,
            verticalAnchor,
            cropToViewport: true,
            out warning);
    }

    internal static TextStrip? Rasterize(
        string text,
        double fontDips,
        double layoutScale,
        string fontFamily,
        uint colorArgb,
        uint? color2Argb,
        TextGradientMode gradientMode,
        double letterGapDips,
        int viewportWidthPx,
        int viewportHeightPx,
        TextVerticalAnchor verticalAnchor,
        bool cropToViewport,
        out string? warning)
    {
        warning = null;

        // WPF FormattedText/RenderTargetBitmap require an STA apartment, but not
        // a specific dispatcher: the reveal overlays rasterize on their own
        // dedicated overlay STA thread and the text probe runs on the UI thread.
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException(
                "Text rasterization must run on an STA thread.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (!double.IsFinite(layoutScale) || layoutScale <= 0.0)
        {
            layoutScale = 1.0;
        }

        if (!double.IsFinite(fontDips) || fontDips <= 0.0)
        {
            warning = $"Font size {fontDips:0.##} DIP is invalid.";
            return null;
        }

        var fontPx = fontDips * layoutScale;
        var letterGapPx = (double.IsFinite(letterGapDips) ? letterGapDips : 0.0) * layoutScale;

        if (fontPx < 0.5)
        {
            warning = $"Font size {fontDips:0.##} DIP is too small to rasterize.";
            return null;
        }

        if (!TryResolveTypeface(
                fontFamily,
                out _,
                out var primaryGlyph,
                out var resolvedFamily))
        {
            warning =
                $"No usable font could be resolved for '{fontFamily}' " +
                "(also tried Segoe UI and Segoe UI Symbol).";
            return null;
        }

        var warnings = new StringBuilder();
        var requestedFamily = string.IsNullOrWhiteSpace(fontFamily)
            ? "Elephant"
            : fontFamily.Trim();
        if (!string.Equals(resolvedFamily, requestedFamily, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Append(
                $"font '{requestedFamily}' unavailable; using '{resolvedFamily}'. ");
        }

        var fallbackGlyphs = new List<GlyphTypeface>();
        foreach (var fallbackFamily in FallbackFamilies)
        {
            if (TryGetGlyphTypeface(fallbackFamily, out var fallbackGlyph))
            {
                fallbackGlyphs.Add(fallbackGlyph);
            }
        }

        var loggedMissing = new HashSet<int>();
        var layout = Layout(
            text,
            fontPx,
            letterGapPx,
            primaryGlyph,
            fallbackGlyphs,
            warnings,
            loggedMissing,
            emitWarnings: true);

        if (layout.Placements.Count == 0 || !layout.HasInk)
        {
            warning = warnings.Length > 0 ? warnings.ToString() : null;
            return null;
        }

        var viewportH = Math.Clamp(viewportHeightPx, 1, MaxTextureDimension);
        var effectiveViewportW = cropToViewport
            ? Math.Clamp(viewportWidthPx, 1, MaxTextureDimension)
            : MaxTextureDimension;
        var useCapWidth = false;

        if (!cropToViewport && layout.WidthPx > MaxTextureDimension)
        {
            // The full line cannot fit the maximum texture width at the
            // requested size. Re-run the layout once at a slightly reduced
            // scale so the WHOLE string fits instead of cropping its ends.
            var fit = (MaxTextureDimension * 0.999) / layout.WidthPx;
            var fitted = Layout(
                text,
                fontPx * fit,
                letterGapPx * fit,
                primaryGlyph,
                fallbackGlyphs,
                warnings,
                loggedMissing,
                emitWarnings: false);

            if (fitted.Placements.Count > 0
                && fitted.HasInk
                && fitted.WidthPx <= MaxTextureDimension)
            {
                layout = fitted;
                // Use the full cap width so long lines keep a stable 16384 px
                // strip with only a sub-pixel transparent tail after the fit.
                useCapWidth = true;
                warnings.Append("text scaled to fit 16384px texture limit. ");
            }
            else
            {
                warnings.Append(
                    "text exceeded the 16384px texture limit after scaling; " +
                    "using cropped text. ");
            }
        }

        var cropW = useCapWidth
            ? MaxTextureDimension
            : Math.Min(layout.WidthPx, effectiveViewportW);
        var cropH = Math.Min(layout.HeightPx, viewportH);
        var cropLeft = useCapWidth ? 0 : (layout.WidthPx - cropW) / 2;
        var cropTop = verticalAnchor == TextVerticalAnchor.Top
            ? 0
            : layout.HeightPx - cropH;

        try
        {
            var strip = Render(
                layout,
                colorArgb,
                color2Argb,
                gradientMode,
                cropLeft,
                cropTop,
                cropW,
                cropH);
            warning = warnings.Length > 0 ? warnings.ToString() : null;
            return strip;
        }
        catch (Exception exception)
        {
            warning =
                $"Text rasterization failed: {exception.GetType().Name}: " +
                $"{exception.Message}";
            return null;
        }
    }

    internal static bool TryResolveTypeface(
        string family,
        out Typeface typeface,
        out GlyphTypeface glyphTypeface,
        out string resolvedFamily)
    {
        var requested = string.IsNullOrWhiteSpace(family) ? "Elephant" : family.Trim();
        if (TryCreateTypeface(requested, out typeface, out glyphTypeface))
        {
            resolvedFamily = requested;
            return true;
        }

        foreach (var fallback in FallbackFamilies)
        {
            if (TryCreateTypeface(fallback, out typeface, out glyphTypeface))
            {
                resolvedFamily = fallback;
                LogService.Warn(
                    $"Text overlay font '{requested}' is not available; using '{fallback}'.");
                return true;
            }
        }

        typeface = new Typeface("Segoe UI");
        glyphTypeface = null!;
        resolvedFamily = string.Empty;
        LogService.Error(
            $"Text overlay font resolution failed for '{requested}' and all fallbacks.");
        return false;
    }

    private static bool TryCreateTypeface(
        string family,
        out Typeface typeface,
        out GlyphTypeface glyphTypeface)
    {
        typeface = new Typeface(
            new FontFamily(family),
            FontStyles.Normal,
            FontWeights.Normal,
            FontStretches.Normal);

        if (typeface.TryGetGlyphTypeface(out glyphTypeface))
        {
            return true;
        }

        glyphTypeface = null!;
        return false;
    }

    private static bool TryGetGlyphTypeface(string family, out GlyphTypeface glyphTypeface)
    {
        glyphTypeface = null!;
        try
        {
            var typeface = new Typeface(
                new FontFamily(family),
                FontStyles.Normal,
                FontWeights.Normal,
                FontStretches.Normal);
            return typeface.TryGetGlyphTypeface(out glyphTypeface);
        }
        catch
        {
            return false;
        }
    }

    private static LayoutResult Layout(
        string text,
        double fontPx,
        double letterGapPx,
        GlyphTypeface primary,
        IReadOnlyList<GlyphTypeface> fallbackGlyphs,
        StringBuilder warnings,
        HashSet<int> loggedMissing,
        bool emitWarnings)
    {
        var placements = new List<GeometryPlacement>();
        var penX = 0.0;
        var previousWasLetterWithInk = false;
        var previousInkRight = 0.0;
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var hasInk = false;

        for (var index = 0; index < text.Length;)
        {
            int codePoint;
            if (char.IsHighSurrogate(text[index])
                && index + 1 < text.Length
                && char.IsLowSurrogate(text[index + 1]))
            {
                codePoint = char.ConvertToUtf32(text[index], text[index + 1]);
                index += 2;
            }
            else
            {
                codePoint = text[index];
                index++;
            }

            var face = primary;
            ushort glyphIndex = 0;
            var found = primary.CharacterToGlyphMap.TryGetValue(codePoint, out var mapped)
                && mapped != 0;
            if (found)
            {
                glyphIndex = mapped;
            }
            else
            {
                foreach (var fallback in fallbackGlyphs)
                {
                    if (fallback.CharacterToGlyphMap.TryGetValue(
                            codePoint,
                            out var fallbackGlyph)
                        && fallbackGlyph != 0)
                    {
                        face = fallback;
                        glyphIndex = fallbackGlyph;
                        found = true;
                        break;
                    }
                }
            }

            if (!found)
            {
                glyphIndex = 0;
                if (loggedMissing.Add(codePoint) && emitWarnings)
                {
                    warnings.Append(
                        $"Missing glyph U+{codePoint:X4}; drawing the fallback .notdef box. ");
                }
            }

            var advanceEm = 0.0;
            if (!face.AdvanceWidths.TryGetValue(glyphIndex, out advanceEm)
                || !double.IsFinite(advanceEm)
                || advanceEm <= 0.0)
            {
                advanceEm = 0.5;
            }

            var advancePx = advanceEm * fontPx;

            Geometry? geometry = null;
            Rect bounds = Rect.Empty;
            try
            {
                geometry = face.GetGlyphOutline(glyphIndex, fontPx, fontPx);
                bounds = geometry.Bounds;
            }
            catch
            {
                geometry = null;
            }

            var hasGlyphInk = geometry is not null
                && !bounds.IsEmpty
                && bounds.Width > 0.0
                && bounds.Height > 0.0;

            double glyphPenX;
            if (previousWasLetterWithInk
                && IsLetter(codePoint)
                && hasGlyphInk)
            {
                // Touching letters: pin this glyph's left ink edge to the
                // previous letter's right ink edge plus the configured gap.
                glyphPenX = previousInkRight + letterGapPx - bounds.Left;
            }
            else
            {
                glyphPenX = penX;
            }

            if (hasGlyphInk)
            {
                var inkLeft = bounds.Left + glyphPenX;
                var inkRight = bounds.Right + glyphPenX;
                var inkTop = bounds.Top;
                var inkBottom = bounds.Bottom;

                if (inkLeft < minX) minX = inkLeft;
                if (inkRight > maxX) maxX = inkRight;
                if (inkTop < minY) minY = inkTop;
                if (inkBottom > maxY) maxY = inkBottom;

                placements.Add(new GeometryPlacement(geometry!, glyphPenX));
                hasInk = true;
                previousInkRight = inkRight;
                previousWasLetterWithInk = IsLetter(codePoint);
            }
            else
            {
                previousWasLetterWithInk = false;
            }

            penX = glyphPenX + advancePx;
        }

        if (!hasInk)
        {
            return new LayoutResult(
                placements,
                HasInk: false,
                WidthPx: 0,
                HeightPx: 0,
                OffsetX: 0,
                OffsetY: 0);
        }

        var left = (int)Math.Floor(minX);
        var top = (int)Math.Floor(minY);
        var right = (int)Math.Ceiling(maxX);
        var bottom = (int)Math.Ceiling(maxY);
        var width = Math.Max(1, right - left);
        var height = Math.Max(1, bottom - top);

        return new LayoutResult(
            placements,
            HasInk: true,
            WidthPx: width,
            HeightPx: height,
            OffsetX: left,
            OffsetY: top);
    }

    private static TextStrip Render(
        LayoutResult layout,
        uint colorArgb,
        uint? color2Argb,
        TextGradientMode gradientMode,
        int cropLeft,
        int cropTop,
        int cropWidth,
        int cropHeight)
    {
        var bitmap = new RenderTargetBitmap(
            cropWidth,
            cropHeight,
            96.0,
            96.0,
            PixelFormats.Pbgra32);

        var visual = new DrawingVisual();
        var color = Color.FromArgb(
            (byte)(colorArgb >> 24),
            (byte)(colorArgb >> 16),
            (byte)(colorArgb >> 8),
            (byte)colorArgb);
        var useGradient = gradientMode != TextGradientMode.Solid
            && color2Argb is not null;
        var brush = useGradient
            ? new SolidColorBrush(Colors.White)
            : new SolidColorBrush(color);
        brush.Freeze();

        using (var context = visual.RenderOpen())
        {
            context.PushTransform(
                new TranslateTransform(
                    -(layout.OffsetX + cropLeft),
                    -(layout.OffsetY + cropTop)));

            foreach (var placement in layout.Placements)
            {
                context.PushTransform(new TranslateTransform(placement.PenX, 0.0));
                context.DrawGeometry(brush, null, placement.Geometry);
                context.Pop();
            }

            context.Pop();
        }

        bitmap.Render(visual);

        var stride = cropWidth * 4;
        var pixels = new byte[stride * cropHeight];
        bitmap.CopyPixels(pixels, stride, 0);

        if (useGradient)
        {
            var endColor = Color.FromArgb(
                (byte)(color2Argb!.Value >> 24),
                (byte)(color2Argb.Value >> 16),
                (byte)(color2Argb.Value >> 8),
                (byte)color2Argb.Value);
            ColorizeGradient(
                pixels,
                cropWidth,
                cropHeight,
                stride,
                color,
                endColor,
                gradientMode == TextGradientMode.Horizontal);
        }

        var top = -1;
        var bottom = -1;
        var firstAnyAlpha = -1;
        var lastAnyAlpha = -1;

        for (var y = 0; y < cropHeight; y++)
        {
            var rowStart = y * stride;
            var rowMaxAlpha = 0;
            for (var x = 0; x < cropWidth; x++)
            {
                var alpha = pixels[rowStart + (x * 4) + 3];
                if (alpha > rowMaxAlpha)
                {
                    rowMaxAlpha = alpha;
                }
            }

            if (rowMaxAlpha > 0)
            {
                if (firstAnyAlpha < 0)
                {
                    firstAnyAlpha = y;
                }

                lastAnyAlpha = y;
            }

            if (rowMaxAlpha >= EdgeAlphaThreshold)
            {
                if (top < 0)
                {
                    top = y;
                }

                bottom = y;
            }
        }

        if (top < 0)
        {
            top = firstAnyAlpha;
            bottom = lastAnyAlpha;
        }

        if (top < 0 || bottom < 0)
        {
            return new TextStrip(0, 0, Array.Empty<byte>());
        }

        if (top == 0 && bottom == cropHeight - 1)
        {
            return new TextStrip(cropWidth, cropHeight, pixels);
        }

        var newHeight = bottom - top + 1;
        var trimmed = new byte[cropWidth * newHeight * 4];
        Buffer.BlockCopy(
            pixels,
            top * stride,
            trimmed,
            0,
            stride * newHeight);

        return new TextStrip(cropWidth, newHeight, trimmed);
    }

    private static void ColorizeGradient(
        byte[] pixels,
        int width,
        int height,
        int stride,
        Color startColor,
        Color endColor,
        bool horizontal)
    {
        var horizontalDivisor = Math.Max(1, width - 1);
        var diagonalDivisor = Math.Max(1, width + height - 2);

        for (var y = 0; y < height; y++)
        {
            var rowStart = y * stride;
            for (var x = 0; x < width; x++)
            {
                var offset = rowStart + (x * 4);
                var alpha = pixels[offset + 3];
                if (alpha == 0)
                {
                    continue;
                }

                var t = horizontal
                    ? (double)x / horizontalDivisor
                    : (double)(x + y) / diagonalDivisor;
                if (t < 0.0)
                {
                    t = 0.0;
                }
                else if (t > 1.0)
                {
                    t = 1.0;
                }

                var r = Math.Clamp(
                    (int)Math.Round(startColor.R + (endColor.R - startColor.R) * t),
                    0,
                    255);
                var g = Math.Clamp(
                    (int)Math.Round(startColor.G + (endColor.G - startColor.G) * t),
                    0,
                    255);
                var b = Math.Clamp(
                    (int)Math.Round(startColor.B + (endColor.B - startColor.B) * t),
                    0,
                    255);

                pixels[offset] = (byte)(b * alpha / 255);
                pixels[offset + 1] = (byte)(g * alpha / 255);
                pixels[offset + 2] = (byte)(r * alpha / 255);
                // Alpha (offset + 3) is left as the rendered glyph coverage.
            }
        }
    }

    private static bool IsLetter(int codePoint)
    {
        if (codePoint is >= 0 and <= 0xFFFF)
        {
            return char.IsLetter((char)codePoint);
        }

        var text = char.ConvertFromUtf32(codePoint);
        return text.Length > 0 && char.IsLetter(text, 0);
    }

    private sealed record GeometryPlacement(Geometry Geometry, double PenX);

    private sealed record LayoutResult(
        List<GeometryPlacement> Placements,
        bool HasInk,
        int WidthPx,
        int HeightPx,
        int OffsetX,
        int OffsetY);
}
