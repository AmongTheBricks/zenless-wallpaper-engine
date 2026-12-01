using ZenlessWallpaper.Text;

namespace ZenlessWallpaper.Tests;

public sealed class TextLineRasterizerTests
{
    [Fact]
    public void TextLineRasterizer_WorksOnNonUiStaThread_AndThrowsOnMtaThread()
    {
        TextStrip? staStrip = null;
        string? staWarning = null;
        Exception? staException = null;

        var staThread = new Thread(() =>
        {
            try
            {
                staStrip = TextLineRasterizer.Rasterize(
                    text: "ANBY",
                    fontDips: 72.0,
                    layoutScale: 1.0,
                    fontFamily: "Segoe UI",
                    colorArgb: 0xFFFFFFFF,
                    color2Argb: null,
                    gradientMode: TextGradientMode.Solid,
                    letterGapDips: 0.0,
                    viewportWidthPx: 1920,
                    viewportHeightPx: 1080,
                    verticalAnchor: TextVerticalAnchor.Top,
                    out staWarning);
            }
            catch (Exception exception)
            {
                staException = exception;
            }
        })
        {
            IsBackground = true,
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(15)));

        Assert.Null(staException);
        Assert.Null(staWarning);
        Assert.NotNull(staStrip);
        Assert.False(staStrip!.IsEmpty);
        Assert.True(staStrip.WidthPx > 0);
        Assert.True(staStrip.HeightPx > 0);
        Assert.Equal(staStrip.WidthPx * staStrip.HeightPx * 4, staStrip.PixelsBgra32.Length);

        var hasNonZeroAlpha = false;
        for (var offset = 3; offset < staStrip.PixelsBgra32.Length; offset += 4)
        {
            if (staStrip.PixelsBgra32[offset] > 0)
            {
                hasNonZeroAlpha = true;
                break;
            }
        }

        Assert.True(hasNonZeroAlpha);

        Exception? mtaException = null;
        var mtaThread = new Thread(() =>
        {
            try
            {
                _ = TextLineRasterizer.Rasterize(
                    text: "ANBY",
                    fontDips: 72.0,
                    layoutScale: 1.0,
                    fontFamily: "Segoe UI",
                    colorArgb: 0xFFFFFFFF,
                    color2Argb: null,
                    gradientMode: TextGradientMode.Solid,
                    letterGapDips: 0.0,
                    viewportWidthPx: 1920,
                    viewportHeightPx: 1080,
                    verticalAnchor: TextVerticalAnchor.Top,
                    out _);
            }
            catch (Exception exception)
            {
                mtaException = exception;
            }
        })
        {
            IsBackground = true,
        };
        mtaThread.SetApartmentState(ApartmentState.MTA);
        mtaThread.Start();
        Assert.True(mtaThread.Join(TimeSpan.FromSeconds(15)));

        Assert.IsType<InvalidOperationException>(mtaException);
    }
}
