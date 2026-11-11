using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using ZenlessWallpaper.Graphics;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Overlay;
using ZenlessWallpaper.Services;
using ZenlessWallpaper.Text;

namespace ZenlessWallpaper.Rendering;

/// <summary>
/// Full-screen DirectComposition/D3D11 overlay on the active monitor. The
/// reveal circle is an opaque HLSL radial gradient; DComp composites the
/// flip-model swap chain over the real wallpaper and icons.
/// </summary>
internal sealed class DCompRevealOverlay : IDisposable
{
    private const string WindowClassName = "ZenlessWallpaperDCompOverlay";
    internal const float DefaultEdgeBlurDips = 16.0f;
    internal const float ScrollGapRefPx = 600.0f;
    internal const int ConstantBufferBytes = 320;
    internal const int ConstantFloatCount = 80;
    internal const double TextReferenceHeightPx = 1080.0;
    private const double TextEdgeOverscanRefPx = 2.0;

    private static readonly object ClassGate = new();
    private static NativeMethods.WndProc? _wndProc;
    private static bool _classRegistered;
    private static IntPtr _moduleHandle;

    private static readonly ShaderBytecodeCache ShaderCache = new();

    private static readonly TextStrip EmptyTextStrip =
        new(0, 0, Array.Empty<byte>());

    /// <summary>
    /// Shared decoded-image cache. RevealManager replaces this with the
    /// instance it owns so preload and synchronous fallback share entries.
    /// </summary>
    internal static ImageDecodeCache ImageCache { get; set; } = new();

    /// <summary>
    /// Shared rasterized-text cache. C6 toggles reuse the c0/c3 text strips
    /// because their cache key excludes the C6 flag.
    /// </summary>
    internal static TextStripCache TextCache { get; set; } = new();

    private readonly float[] _constants = new float[ConstantFloatCount];

    private IntPtr _hwnd;
    private bool _faulted;
    private bool _disposed;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIDevice? _dxgiDevice;
    private IDXGIFactory2? _factory;
    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11RenderTargetView[]? _rtvArray;

    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11Buffer? _constantBuffer;
    private ID3D11SamplerState? _sampler;
    private ID3D11RasterizerState? _rasterizer;

    private IDCompositionDevice? _dcomp;
    private IDCompositionTarget? _target;
    private IDCompositionVisual? _visual;
    private IDCompositionEffectGroup? _opacityEffect;
    private float _lastVisualOpacity = float.NaN;
    private bool _opacityFailureLogged;

    private ID3D11Texture2D? _characterTexture;
    private ID3D11ShaderResourceView? _characterSrv;
    private string? _characterPath;
    private float _spriteTexW;
    private float _spriteTexH;
    private bool _hasCharacter;
    private ID3D11Texture2D? _revealTexture;
    private ID3D11ShaderResourceView? _revealSrv;
    private string? _revealPath;
    private bool _hasReveal;
    private bool _c6Style;
    private string? _c6Path;
    private ID3D11Texture2D? _c6Texture;
    private ID3D11ShaderResourceView? _c6Srv;
    private bool _c6Available;
    private string? _c6LoadedPath;
    private bool _c6LoadedStyle;
    private ID3D11Texture2D? _backgroundTexture;
    private ID3D11ShaderResourceView? _backgroundSrv;
    private string? _backgroundTexturePath;
    private float _backgroundTexW;
    private float _backgroundTexH;

    private ID3D11Texture2D? _nameTexture;
    private ID3D11ShaderResourceView? _nameSrv;
    private ID3D11Texture2D? _factionAltTexture;
    private ID3D11ShaderResourceView? _factionAltSrv;
    private ID3D11Texture2D? _factionMainTexture;
    private ID3D11ShaderResourceView? _factionMainSrv;
    private ID3D11Texture2D? _dummyTexture;
    private ID3D11ShaderResourceView? _dummySrv;
    private ID3D11Texture2D? _transitionTexture;
    private ID3D11ShaderResourceView? _transitionSrv;
    private float _transitionBlend = 1f;
    private string? _textKey;
    private double _textRasterScale;
    private CharacterEntry? _textCharacter;
    private bool _textReloadPending;
    private bool _backgroundEnabled = true;
    private float _backgroundTint = 0.115f;
    private float _backgroundTintWidth = 0.18f;
    private float _backgroundBlurPx = 1.5f;
    private float _nameOffsetY;
    private float _factionOffsetY;
    private uint _tintColorArgb = 0xFFFFFFFF;
    private int _backgroundMode;
    private uint _bgGradTlArgb;
    private uint _bgGradTrArgb;
    private uint _bgGradBlArgb;
    private uint _bgGradBrArgb;
    private int _nameWidthPx;
    private int _nameHeightPx;
    private int _factionWidthPx;
    private int _factionHeightPx;
    private float _nameRectX;
    private float _nameRectY;
    private float _factionRectX;
    private float _factionRectY;
    private float _scrollSpeedRefPxPerSec;
    private double _scrollGapRefPx = ScrollGapRefPx;

    private uint _nameGradStartArgb;
    private uint? _nameGradEndArgb;
    private int _nameGradMode;
    private uint _altGradStartArgb;
    private uint? _altGradEndArgb;
    private int _altGradMode;
    private uint _mainGradStartArgb;
    private uint? _mainGradEndArgb;
    private int _mainGradMode;

    private MonitorInfo? _monitor;
    private int _pxWidth;
    private int _pxHeight;
    private double _textScale = 1.0;
    private double _radiusDips = AppConfig.DefaultRadiusDips;
    private int _width;
    private int _height;
    private float _radiusPx;
    private float _featherPx;

    public IntPtr Handle => _hwnd;

    internal IntPtr WindowHandle => _hwnd;

    public bool Faulted => _faulted;

    public bool IsScrolling { get; private set; }

    /// <summary>
    /// Stores the 1080p-reference-pixel-per-second scroll speed. The clock and
    /// phase live in RevealManager; this only decides whether text scrolls and
    /// whether the rects are left-aligned (x = 0) instead of centred.
    /// </summary>
    public void SetScrollSpeed(float refPxPerSec)
    {
        _scrollSpeedRefPxPerSec = refPxPerSec;
        var scrolling = _scrollSpeedRefPxPerSec > 0f;
        if (scrolling != IsScrolling)
        {
            IsScrolling = scrolling;
            // Scroll mode rasterizes the full line width, so the cached
            // viewport-cropped strips are invalid. The next render rebuilds
            // them via EnsureTextOverlay (the text key also changes).
            ReleaseTextResources();
            RepositionTextRects();
            _textReloadPending = true;
        }
    }

    internal void SetCircleMetrics(float radiusPx, float featherPx)
    {
        _featherPx = Math.Max(0f, featherPx);
        _radiusPx = Math.Max(0.5f, radiusPx);
        if (_radiusPx <= _featherPx)
        {
            _radiusPx = _featherPx + 1f;
        }
    }

    public bool Ensure(
        MonitorInfo monitor,
        CharacterEntry character,
        double radiusDips,
        bool c6Style,
        PreloadedAssets? preloaded = null)
    {
        if (_disposed || _faulted)
        {
            return false;
        }

        try
        {
            var width = Math.Max(1, monitor.Bounds.Width);
            var height = Math.Max(1, monitor.Bounds.Height);
            var textScale = height / TextReferenceHeightPx;
            if (!double.IsFinite(textScale) || textScale <= 0.0)
            {
                textScale = 1.0;
            }

            var sizeChanged = _swapChain is not null && (_width != width || _height != height);

            _monitor = monitor;
            _radiusDips = radiusDips;
            _width = width;
            _height = height;
            _pxWidth = width;
            _pxHeight = height;
            _textScale = textScale;

            if (!EnsureWindow(monitor))
            {
                return false;
            }

            if (!EnsureDevice())
            {
                return false;
            }

            if (!EnsurePipeline())
            {
                return false;
            }

            if (_swapChain is null)
            {
                if (!CreateSwapChain(width, height))
                {
                    return false;
                }
            }
            else if (sizeChanged)
            {
                if (!ResizeSwapChain(width, height))
                {
                    return false;
                }
            }

            _c6Style = c6Style;
            _c6Path = c6Style
                ? ImageDecoder.NormalizePath(
                    Path.Combine(character.FolderPath, "image-c6.png"))
                : null;

            if (!EnsureTextures(character, preloaded))
            {
                return false;
            }

            _textCharacter = character;
            EnsureTextOverlay(character, preloaded);

            // Never show the window here: RevealManager.Apply seeds the first
            // correct reveal frame before HostInDesktop shows the overlay.
            return true;
        }
        catch (Exception exception)
        {
            Fail("Ensure overlay", exception);
            return false;
        }
    }

    public bool Render(
        float centerLocalXPx,
        float centerLocalYPx,
        float opacity01,
        float scrollPhaseRefPx)
    {
        if (_disposed
            || _faulted
            || _context is null
            || _swapChain is null
            || _rtv is null
            || _rtvArray is null)
        {
            return false;
        }

        try
        {
            // A scroll-mode flip invalidates the text strips. Rebuild them on
            // the next render at the correct (full or cropped) width.
            if (_textReloadPending && _textCharacter is not null)
            {
                _textReloadPending = false;
                EnsureTextOverlay(_textCharacter, null);
            }

            if (!RenderScene(centerLocalXPx, centerLocalYPx, opacity01, scrollPhaseRefPx))
            {
                return false;
            }

            var present = _swapChain.Present(1, PresentFlags.None);
            if (present.Failure)
            {
                var reason = IsDeviceLost(present.Code)
                    ? "device lost"
                    : "present failure";
                LogService.Error(
                    $"DComp overlay Present failed ({reason}): " +
                    $"HRESULT=0x{present.Code:X8} ({present.Description}).");
                _faulted = true;
                return false;
            }

            return true;
        }
        catch (Exception exception)
        {
            Fail("Render overlay", exception);
            return false;
        }
    }

    /// <summary>
    /// Builds constants, binds resources and draws one frame into the current
    /// render target. The caller owns presenting and exception handling.
    /// </summary>
    private bool RenderScene(
        float centerLocalXPx,
        float centerLocalYPx,
        float opacity01,
        float scrollPhaseRefPx)
    {
        var monitorScale = _monitor is null ? 1.0 : _monitor.DpiX / 96.0;
        var metricsSet = _radiusPx > 0f;

        _constants[0] = centerLocalXPx;
        _constants[1] = centerLocalYPx;
        _constants[2] = _width;
        _constants[3] = _height;
        _constants[4] = metricsSet ? _radiusPx : (float)(_radiusDips * monitorScale);
        _constants[5] = metricsSet ? _featherPx : (float)(DefaultEdgeBlurDips * monitorScale);
        _constants[6] = Math.Clamp(opacity01, 0f, 1f);
        _constants[7] = _hasCharacter ? 1f : 0f;
        _constants[8] = _nameRectX;
        _constants[9] = _nameRectY;
        _constants[10] = _nameWidthPx;
        _constants[11] = _nameHeightPx;
        _constants[12] = _factionRectX;
        _constants[13] = _factionRectY;
        _constants[14] = _factionWidthPx;
        _constants[15] = _factionHeightPx;
        _constants[16] = ((_tintColorArgb >> 16) & 0xFF) / 255f;
        _constants[17] = ((_tintColorArgb >> 8) & 0xFF) / 255f;
        _constants[18] = (_tintColorArgb & 0xFF) / 255f;
        _constants[19] = ((_tintColorArgb >> 24) & 0xFF) / 255f;
        _constants[20] = Math.Clamp(_backgroundTint, 0f, 1f);
        _constants[21] = Math.Clamp(_backgroundTintWidth, 0f, 0.5f);
        _constants[22] = _backgroundEnabled ? 1f : 0f;
        _constants[23] =
            (_backgroundMode == 4 || _backgroundMode == 5)
            && _backgroundSrv is not null
                ? 1f
                : 0f;
        _constants[24] = Math.Max(0f, _backgroundBlurPx);
        _constants[25] = _backgroundTexW;
        _constants[26] = _backgroundTexH;
        _constants[27] = _c6Style ? 1f : 0f;
        WriteColor(_constants, 28, _bgGradTlArgb);
        WriteColor(_constants, 32, _bgGradTrArgb);
        WriteColor(_constants, 36, _bgGradBlArgb);
        WriteColor(_constants, 40, _bgGradBrArgb);
        _constants[44] = _backgroundMode;
        _constants[45] = _spriteTexW;
        _constants[46] = _spriteTexH;
        _constants[47] = _hasReveal ? 1f : 0f;

        // Indices 48..51: per-line phase/gap in physical px, enabled, faction
        // phase. Each phase is reduced modulo that line's own period before
        // the float cast so long uptimes stay sub-milli-pixel precise.
        var textScale = _textScale > 0.0 && double.IsFinite(_textScale)
            ? _textScale
            : 1.0;
        var gapPx = _scrollGapRefPx * textScale;
        var phasePx = (double)scrollPhaseRefPx * textScale;
        _constants[48] = (float)ReduceScrollPhase(phasePx, _nameWidthPx + gapPx);
        _constants[49] = (float)gapPx;
        _constants[50] = IsScrolling ? 1f : 0f;
        _constants[51] = (float)ReduceScrollPhase(phasePx, _factionWidthPx + gapPx);

        // Indices 52..79: per-line screen-anchored gradient descriptors,
        // uploaded on every frame. Colors are straight (non-premultiplied)
        // RGBA; the shader multiplies by glyph coverage from the strip.
        WriteColorArgb(_constants, 52, _nameGradStartArgb);
        WriteColorArgb(_constants, 56, _nameGradEndArgb ?? _nameGradStartArgb);
        WriteColorArgb(_constants, 60, _altGradStartArgb);
        WriteColorArgb(_constants, 64, _altGradEndArgb ?? _altGradStartArgb);
        WriteColorArgb(_constants, 68, _mainGradStartArgb);
        WriteColorArgb(_constants, 72, _mainGradEndArgb ?? _mainGradStartArgb);
        _constants[76] = _nameGradMode;
        _constants[77] = _altGradMode;
        _constants[78] = _mainGradMode;
        _constants[79] = _transitionBlend;

        var mapped = _context!.Map(
            _constantBuffer!,
            MapMode.WriteDiscard,
            Vortice.Direct3D11.MapFlags.None);
        Marshal.Copy(_constants, 0, mapped.DataPointer, _constants.Length);
        _context.Unmap(_constantBuffer!);

        _context.OMSetRenderTargets(1, _rtvArray!, null);
        _context.RSSetViewport(new Viewport(0, 0, _width, _height, 0.0f, 1.0f));
        _context.ClearRenderTargetView(_rtv!, new Color4(0.0f, 0.0f, 0.0f, 1.0f));

        _context.VSSetShader(_vertexShader!);
        _context.PSSetShader(_pixelShader!);
        _context.PSSetConstantBuffer(0, _constantBuffer!);
        _context.PSSetShaderResource(0, _characterSrv!);
        _context.PSSetShaderResource(1, _revealSrv!);
        // The dummy keeps a valid SRV bound when a line is absent; the
        // shader never samples it because the matching rect has zero size.
        _context.PSSetShaderResource(2, _nameSrv ?? _dummySrv!);
        _context.PSSetShaderResource(3, _factionAltSrv ?? _dummySrv!);
        _context.PSSetShaderResource(4, _factionMainSrv ?? _dummySrv!);
        _context.PSSetShaderResource(5, _backgroundSrv ?? _dummySrv!);
        _context.PSSetShaderResource(6, _c6Srv ?? _dummySrv!);
        _context.PSSetShaderResource(7, _transitionSrv ?? _dummySrv!);
        _context.PSSetSampler(0, _sampler!);
        _context.RSSetState(_rasterizer!);
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.Draw(3, 0);
        return true;
    }

    /// <summary>
    /// Renders the current overlay frame into an offscreen texture and reads
    /// it back so it can seed the next overlay's crossfade. Never presents.
    /// </summary>
    internal DecodedImage? CaptureFrame(
        float centerLocalXPx,
        float centerLocalYPx,
        float opacity01,
        float scrollPhaseRefPx)
    {
        if (_disposed
            || _faulted
            || _device is null
            || _context is null
            || _width <= 0
            || _height <= 0)
        {
            return null;
        }

        var savedRtv = _rtv;
        var savedArray = _rtvArray;
        ID3D11Texture2D? offscreen = null;
        ID3D11RenderTargetView? offscreenRtv = null;
        ID3D11Texture2D? staging = null;

        try
        {
            offscreen = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            });
            offscreenRtv = _device.CreateRenderTargetView(offscreen);

            _rtv = offscreenRtv;
            _rtvArray = new[] { offscreenRtv };

            if (!RenderScene(centerLocalXPx, centerLocalYPx, opacity01, scrollPhaseRefPx))
            {
                return null;
            }

            staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            });

            _context.CopyResource(staging, offscreen);

            var stride = _width * 4;
            var pixels = new byte[stride * _height];
            var mapped = _context.Map(
                staging,
                0,
                MapMode.Read,
                Vortice.Direct3D11.MapFlags.None);
            try
            {
                for (var y = 0; y < _height; y++)
                {
                    Marshal.Copy(
                        IntPtr.Add(mapped.DataPointer, y * (int)mapped.RowPitch),
                        pixels,
                        y * stride,
                        stride);
                }
            }
            finally
            {
                _context.Unmap(staging, 0);
            }

            return new DecodedImage(_width, _height, stride, pixels);
        }
        catch (Exception exception)
        {
            LogService.Exception("Capturing DComp overlay frame failed", exception);
            return null;
        }
        finally
        {
            _rtv = savedRtv;
            _rtvArray = savedArray;
            TryRelease(offscreenRtv, "frame capture render target view");
            TryRelease(offscreen, "frame capture texture");
            TryRelease(staging, "frame capture staging texture");
        }
    }

    internal bool SetTransitionFrame(DecodedImage frame)
    {
        if (_disposed
            || _faulted
            || _device is null
            || frame.Width <= 0
            || frame.Height <= 0)
        {
            return false;
        }

        try
        {
            ClearTransitionFrame();

            var pixels = frame.Pixels;
            if (frame.Stride != frame.Width * 4)
            {
                var stride = frame.Width * 4;
                var repacked = new byte[stride * frame.Height];
                for (var y = 0; y < frame.Height; y++)
                {
                    Buffer.BlockCopy(
                        frame.Pixels,
                        y * frame.Stride,
                        repacked,
                        y * stride,
                        stride);
                }

                pixels = repacked;
            }

            _transitionTexture = CreateImmutableTexture(
                frame.Width,
                frame.Height,
                pixels,
                out var srv);
            _transitionSrv = srv;
            _transitionBlend = 0f;
            return _transitionSrv is not null;
        }
        catch (Exception exception)
        {
            LogService.Exception("Setting DComp transition frame failed", exception);
            ClearTransitionFrame();
            return false;
        }
    }

    internal void SetTransitionBlend(float blend)
    {
        if (float.IsFinite(blend))
        {
            _transitionBlend = Math.Clamp(blend, 0f, 1f);
        }
    }

    internal void ClearTransitionFrame()
    {
        TryRelease(_transitionSrv, "transition shader resource view");
        _transitionSrv = null;
        TryRelease(_transitionTexture, "transition texture");
        _transitionTexture = null;
        _transitionBlend = 1f;
    }

    /// <summary>
    /// True when this overlay owns a working DComp effect group, so its visual
    /// can be crossfaded instead of snapped.
    /// </summary>
    public bool SupportsVisualOpacity
        => _opacityEffect is not null
            && _dcomp is not null
            && !_disposed
            && !_faulted;

    /// <summary>
    /// Sets the whole-visual opacity (0..1) through the effect group. No-ops
    /// when the overlay cannot fade, is faulted/disposed, or is already at the
    /// requested value.
    /// </summary>
    public void SetVisualOpacity(float opacity)
    {
        if (_disposed
            || _faulted
            || _opacityEffect is null
            || _dcomp is null
            || !float.IsFinite(opacity))
        {
            return;
        }

        var clamped = Math.Clamp(opacity, 0f, 1f);
        if (MathF.Abs(clamped - _lastVisualOpacity) < 0.001f)
        {
            return;
        }

        try
        {
            _opacityEffect.SetOpacity(clamped);
            var result = _dcomp.Commit();
            if (result.Failure)
            {
                if (!_opacityFailureLogged)
                {
                    _opacityFailureLogged = true;
                    LogService.Warn(
                        $"DComp opacity commit failed: HRESULT=0x{result.Code:X8}");
                }

                return;
            }

            _lastVisualOpacity = clamped;
        }
        catch (Exception exception)
        {
            if (!_opacityFailureLogged)
            {
                _opacityFailureLogged = true;
                LogService.Exception("Setting DComp overlay opacity failed", exception);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            ReleaseGraphics();
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"DComp overlay graphics release failed: " +
                $"{exception.GetType().Name}: {exception.Message}.");
        }

        if (_hwnd != IntPtr.Zero)
        {
            if (!NativeMethods.DestroyWindow(_hwnd))
            {
                LogService.Warn(
                    $"DComp overlay DestroyWindow failed, Win32Error={Marshal.GetLastWin32Error()}.");
            }

            _hwnd = IntPtr.Zero;
        }

        lock (ClassGate)
        {
            if (_classRegistered && _moduleHandle != IntPtr.Zero)
            {
                if (NativeMethods.UnregisterClass(WindowClassName, _moduleHandle))
                {
                    _classRegistered = false;
                }
            }
        }
    }

    private bool EnsureWindow(MonitorInfo monitor)
    {
        if (_hwnd != IntPtr.Zero)
        {
            return true;
        }

        if (!EnsureClassRegistered())
        {
            return false;
        }

        _hwnd = NativeMethods.CreateWindowEx(
            (uint)(NativeMethods.WS_EX_NOREDIRECTIONBITMAP
                | NativeMethods.WS_EX_TOOLWINDOW
                | NativeMethods.WS_EX_NOACTIVATE),
            WindowClassName,
            string.Empty,
            NativeMethods.WS_POPUP,
            monitor.Bounds.Left,
            monitor.Bounds.Top,
            1,
            1,
            IntPtr.Zero,
            IntPtr.Zero,
            _moduleHandle,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            LogService.Error(
                $"DComp overlay CreateWindowEx failed, Win32Error={Marshal.GetLastWin32Error()}.");
            _faulted = true;
            return false;
        }

        LogService.Info(
            $"DComp overlay window created: hwnd=0x{_hwnd.ToInt64():X}, " +
            "exstyle=WS_EX_NOREDIRECTIONBITMAP|TOOLWINDOW|NOACTIVATE.");
        return true;
    }

    private bool EnsureDevice()
    {
        if (_device is not null && _context is not null)
        {
            return true;
        }

        var featureLevels = new[]
        {
            FeatureLevel.Level_11_1,
            FeatureLevel.Level_11_0,
        };

        var result = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            featureLevels,
            out var device,
            out var featureLevel,
            out var context);

        if (result.Failure)
        {
            LogService.Warn(
                $"DComp overlay D3D11 creation with 11_1/11_0 failed: " +
                $"HRESULT=0x{result.Code:X8} ({result.Description}); retrying 11_0.");
            device?.Dispose();
            context?.Dispose();

            result = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 },
                out device,
                out featureLevel,
                out context);
        }

        if (result.Failure || device is null || context is null)
        {
            LogService.Error(
                $"DComp overlay D3D11 device failed: HRESULT=0x{result.Code:X8} " +
                $"({result.Description}).");
            device?.Dispose();
            context?.Dispose();
            _faulted = true;
            return false;
        }

        _device = device;
        _context = context;
        LogService.Info(
            $"DComp overlay D3D11 device: featureLevel={featureLevel}, " +
            $"BgraSupport, adapter query pending.");

        try
        {
            _dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = _dxgiDevice.GetAdapter();
            _factory = adapter.GetParent<IDXGIFactory2>();

            var description = adapter.Description;
            LogService.Info(
                $"DComp overlay adapter: {description.Description}, " +
                $"VendorId=0x{description.VendorId:X4}, DeviceId=0x{description.DeviceId:X4}.");
        }
        catch (Exception exception)
        {
            Fail("Query DXGI device/adapter", exception);
            return false;
        }

        return true;
    }

    private bool EnsurePipeline()
    {
        if (_vertexShader is not null
            && _pixelShader is not null
            && _constantBuffer is not null
            && _sampler is not null
            && _rasterizer is not null)
        {
            return true;
        }

        try
        {
            var vsBytes = GetShaderBytecode("VSMain", "vs_5_0");
            var psBytes = GetShaderBytecode("PS", "ps_5_0");

            _vertexShader = _device!.CreateVertexShader(vsBytes, null);
            _pixelShader = _device.CreatePixelShader(psBytes, null);
            _constantBuffer = _device.CreateBuffer(
                ConstantBufferBytes,
                BindFlags.ConstantBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write,
                ResourceOptionFlags.None,
                0);

            _sampler = _device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                MipLODBias = 0.0f,
                MaxAnisotropy = 1,
                ComparisonFunc = ComparisonFunction.Never,
                BorderColor = new Color4(0.0f, 0.0f, 0.0f, 0.0f),
                MinLOD = 0.0f,
                MaxLOD = float.MaxValue,
            });

            _rasterizer = _device.CreateRasterizerState(new RasterizerDescription
            {
                FillMode = FillMode.Solid,
                CullMode = CullMode.None,
                FrontCounterClockwise = false,
                DepthBias = 0,
                DepthBiasClamp = 0.0f,
                SlopeScaledDepthBias = 0.0f,
                DepthClipEnable = false,
                ScissorEnable = false,
                MultisampleEnable = false,
                AntialiasedLineEnable = false,
            });

            LogService.Info(
                $"DComp overlay shaders compiled: VS={vsBytes.Length} bytes, " +
                $"PS={psBytes.Length} bytes.");
            return true;
        }
        catch (Exception exception)
        {
            Fail("Create D3D11 pipeline", exception);
            return false;
        }
    }

    private static byte[] GetShaderBytecode(string entryPoint, string profile)
    {
        if (ShaderCache.TryGet(
                RevealShader.Source,
                entryPoint,
                profile,
                out var cached))
        {
            return cached;
        }

        var compiled = Compiler.Compile(
            RevealShader.Source,
            entryPoint,
            "zenless-dcomp-overlay.hlsl",
            profile);
        var bytecode = compiled.Span.ToArray();
        ShaderCache.Add(RevealShader.Source, entryPoint, profile, bytecode);
        return bytecode;
    }

    private bool CreateSwapChain(int width, int height)
    {
        if (_dcomp is null)
        {
            var dcompResult = DComp.DCompositionCreateDevice(
                _dxgiDevice!,
                out IDCompositionDevice? dcompDevice);

            if (dcompResult.Failure || dcompDevice is null)
            {
                LogService.Error(
                    $"DComp overlay DCompositionCreateDevice failed: " +
                    $"HRESULT=0x{dcompResult.Code:X8} ({dcompResult.Description}).");
                _faulted = true;
                return false;
            }

            _dcomp = dcompDevice;
        }

        if (_target is null)
        {
            var targetResult = _dcomp.CreateTargetForHwnd(
                _hwnd,
                new RawBool(true),
                out var target);
            if (targetResult.Failure || target is null)
            {
                LogService.Error(
                    $"DComp overlay CreateTargetForHwnd failed: " +
                    $"HRESULT=0x{targetResult.Code:X8} ({targetResult.Description}).");
                _faulted = true;
                return false;
            }

            _target = target;
        }

        if (_visual is null)
        {
            try
            {
                _visual = _dcomp.CreateVisual();
            }
            catch (Exception exception)
            {
                Fail("DComp CreateVisual", exception);
                return false;
            }
        }

        try
        {
            var description = new SwapChainDescription1
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Premultiplied,
                Flags = SwapChainFlags.None,
            };

            _swapChain = _factory!.CreateSwapChainForComposition(_device!, description);

            // Visual opacity is driven by an effect group so the two overlays
            // of a crossfade can be composited independently. A fresh swap
            // chain always starts fully opaque.
            if (_opacityEffect is not null)
            {
                TryRelease(_opacityEffect, "composition opacity effect");
                _opacityEffect = null;
            }

            var effectResult = _dcomp.CreateEffectGroup(out var opacityEffect);
            if (effectResult.Failure || opacityEffect is null)
            {
                LogService.Warn(
                    $"DComp overlay CreateEffectGroup failed: HRESULT=0x{effectResult.Code:X8} " +
                    $"({effectResult.Description}); opacity fades are unavailable.");
                _opacityEffect = null;
                _lastVisualOpacity = float.NaN;
            }
            else
            {
                // Attaching the effect group can fail on its own. Treat that as
                // "no opacity fades" instead of faulting the whole overlay: the
                // overlay keeps rendering at full opacity and the manager snaps.
                var effectAttached = false;
                try
                {
                    opacityEffect.SetOpacity(1f);
                    var setEffectResult = _visual!.SetEffect(opacityEffect);
                    if (setEffectResult.Failure)
                    {
                        LogService.Warn(
                            $"DComp overlay SetEffect failed: HRESULT=0x{setEffectResult.Code:X8} " +
                            $"({setEffectResult.Description}); opacity fades are unavailable.");
                    }
                    else
                    {
                        effectAttached = true;
                    }
                }
                catch (Exception exception)
                {
                    LogService.Warn(
                        $"DComp overlay SetEffect failed: {exception.GetType().Name}: " +
                        $"{exception.Message}; opacity fades are unavailable.");
                }

                if (effectAttached)
                {
                    _opacityEffect = opacityEffect;
                    _lastVisualOpacity = 1f;
                }
                else
                {
                    TryRelease(opacityEffect, "composition opacity effect");
                    _opacityEffect = null;
                    _lastVisualOpacity = float.NaN;
                }
            }

            _opacityFailureLogged = false;

            var contentResult = _visual!.SetContent(_swapChain);
            if (contentResult.Failure)
            {
                LogService.Error(
                    $"DComp overlay SetContent failed: HRESULT=0x{contentResult.Code:X8} " +
                    $"({contentResult.Description}).");
                _faulted = true;
                return false;
            }

            var rootResult = _target!.SetRoot(_visual);
            if (rootResult.Failure)
            {
                LogService.Error(
                    $"DComp overlay SetRoot failed: HRESULT=0x{rootResult.Code:X8} " +
                    $"({rootResult.Description}).");
                _faulted = true;
                return false;
            }

            var commitResult = _dcomp.Commit();
            if (commitResult.Failure)
            {
                LogService.Error(
                    $"DComp overlay Commit failed: HRESULT=0x{commitResult.Code:X8} " +
                    $"({commitResult.Description}).");
                _faulted = true;
                return false;
            }

            if (!CreateRenderTargetView())
            {
                return false;
            }

            LogService.Info(
                $"DComp composition swap chain created: {width}x{height}, B8G8R8A8_UNorm, " +
                "2 buffers, FlipSequential, AlphaMode.Premultiplied (opaque shader output, visual-opacity blend).");
            return true;
        }
        catch (Exception exception)
        {
            Fail("Create composition swap chain", exception);
            return false;
        }
    }

    private bool ResizeSwapChain(int width, int height)
    {
        try
        {
            _pxWidth = Math.Max(1, width);
            _pxHeight = Math.Max(1, height);
            _textScale = _pxHeight / TextReferenceHeightPx;
            if (!double.IsFinite(_textScale) || _textScale <= 0.0)
            {
                _textScale = 1.0;
            }

            if (Math.Abs(_textRasterScale - _textScale) > 0.0001)
            {
                ReleaseTextResources();
            }
            else
            {
                RepositionTextRects();
            }

            _context!.OMSetRenderTargets(
                0,
                Array.Empty<ID3D11RenderTargetView>(),
                null);
            _rtv?.Dispose();
            _rtv = null;
            _rtvArray = null;

            var result = _swapChain!.ResizeBuffers(
                2,
                (uint)width,
                (uint)height,
                Format.B8G8R8A8_UNorm,
                SwapChainFlags.None);

            if (result.Failure)
            {
                LogService.Error(
                    $"DComp overlay ResizeBuffers({width}x{height}) failed: " +
                    $"HRESULT=0x{result.Code:X8} ({result.Description}).");
                _faulted = true;
                return false;
            }

            if (!CreateRenderTargetView())
            {
                return false;
            }

            _dcomp?.Commit();
            LogService.Info($"DComp swap chain resized: {width}x{height}.");
            return true;
        }
        catch (Exception exception)
        {
            Fail("Resize DComp swap chain", exception);
            return false;
        }
    }

    private bool CreateRenderTargetView()
    {
        try
        {
            using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
            _rtv = _device!.CreateRenderTargetView(backBuffer);
            _rtvArray = new[] { _rtv! };
            _context!.RSSetViewport(new Viewport(0, 0, _width, _height, 0.0f, 1.0f));
            return true;
        }
        catch (Exception exception)
        {
            Fail("Create render target view", exception);
            return false;
        }
    }

    private bool EnsureTextures(CharacterEntry character, PreloadedAssets? preloaded)
    {
        var characterImagePath = NormalizePathOrNull(character.BaseImagePath);
        var revealImagePath = NormalizePathOrNull(character.RevealImagePath);

        if (_characterSrv is not null
            && _revealSrv is not null
            && string.Equals(_characterPath, characterImagePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_revealPath, revealImagePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_c6LoadedPath, _c6Path, StringComparison.OrdinalIgnoreCase)
            && _c6LoadedStyle == _c6Style)
        {
            return true;
        }

        ID3D11Texture2D? newCharacterTexture = null;
        ID3D11ShaderResourceView? newCharacterSrv = null;
        ID3D11Texture2D? newRevealTexture = null;
        ID3D11ShaderResourceView? newRevealSrv = null;
        ID3D11Texture2D? newC6Texture = null;
        ID3D11ShaderResourceView? newC6Srv = null;
        var newSpriteTexW = 0f;
        var newSpriteTexH = 0f;
        var newHasCharacter = false;
        var newHasReveal = false;
        var newC6Available = false;

        var placeholderPixels = new byte[] { 0, 0, 0, 255 };

        try
        {
            // Each slot is resolved independently: image-c0.png is the
            // character sprite, image-c3.png is the full-colour reveal.
            byte[]? characterPixels = null;
            var characterWidth = 0;
            var characterHeight = 0;
            if (characterImagePath is not null)
            {
                var decoded = LoadDecodedImage(characterImagePath, preloaded);
                characterPixels = decoded.Pixels;
                characterWidth = decoded.Width;
                characterHeight = decoded.Height;
            }

            byte[]? revealPixels = null;
            var revealWidth = 0;
            var revealHeight = 0;
            if (revealImagePath is not null)
            {
                var decoded = LoadDecodedImage(revealImagePath, preloaded);
                revealPixels = decoded.Pixels;
                revealWidth = decoded.Width;
                revealHeight = decoded.Height;
            }

            // C6 style only: image-c6.png replaces image-c3 inside the circle.
            byte[]? c6Pixels = null;
            var c6Width = 0;
            var c6Height = 0;
            if (_c6Style && _c6Path is not null && File.Exists(_c6Path))
            {
                var decoded = LoadDecodedImage(_c6Path, preloaded);
                c6Pixels = decoded.Pixels;
                c6Width = decoded.Width;
                c6Height = decoded.Height;
            }
            else if (_c6Style)
            {
                LogService.Warn(
                    $"C6 style for '{character.Name}': image-c6.png was not found; " +
                    "the inside reveal will be unavailable.");
            }

            if (characterPixels is not null
                && revealPixels is not null
                && (revealWidth != characterWidth || revealHeight != characterHeight))
            {
                LogService.Warn(
                    $"Sprite alignment for '{character.Name}': image-c3 is " +
                    $"{revealWidth}x{revealHeight} but image-c0 is " +
                    $"{characterWidth}x{characterHeight}; using image-c0's bounds.");
            }

            if (characterImagePath is not null)
            {
                // All three layers share one canvas; upload image-c0 in full.
                // image-c3/image-c6 are sampled with the same rect, so cropping
                // here would stretch them relative to each other.
                newCharacterTexture = CreateImmutableTexture(
                    characterWidth,
                    characterHeight,
                    characterPixels!,
                    out newCharacterSrv);
                newSpriteTexW = characterWidth;
                newSpriteTexH = characterHeight;
                newHasCharacter = true;
            }
            else
            {
                newCharacterTexture = CreateImmutableTexture(
                    1,
                    1,
                    placeholderPixels,
                    out newCharacterSrv);
                LogService.Info(
                    $"Overlay textures: no image-c0 for '{character.Name}'; " +
                    "using placeholders.");
            }

            if (revealImagePath is not null)
            {
                // Full canvas, same rect as image-c0 (no crop).
                newRevealTexture = CreateImmutableTexture(
                    revealWidth,
                    revealHeight,
                    revealPixels!,
                    out newRevealSrv);
                newHasReveal = true;
            }
            else
            {
                newRevealTexture = CreateImmutableTexture(
                    1,
                    1,
                    placeholderPixels,
                    out newRevealSrv);
                LogService.Info(
                    $"Overlay textures: no image-c3 for '{character.Name}'; " +
                    "reveal disabled.");
            }

            if (c6Pixels is not null)
            {
                if (characterPixels is not null
                    && (c6Width != characterWidth || c6Height != characterHeight))
                {
                    LogService.Warn(
                        $"Sprite alignment for '{character.Name}': image-c6 is " +
                        $"{c6Width}x{c6Height} but image-c0 is " +
                        $"{characterWidth}x{characterHeight}; using image-c0's sprite rect.");
                }

                // image-c6.png is uploaded uncropped; all three layers share
                // the full canvas, so the shader samples them with one rect.
                newC6Texture = CreateImmutableTexture(
                    c6Width,
                    c6Height,
                    c6Pixels,
                    out newC6Srv);
                newC6Available = true;
            }

            _characterSrv?.Dispose();
            _characterTexture?.Dispose();
            _revealSrv?.Dispose();
            _revealTexture?.Dispose();
            _c6Srv?.Dispose();
            _c6Texture?.Dispose();

            _characterTexture = newCharacterTexture;
            _characterSrv = newCharacterSrv;
            _characterPath = characterImagePath;
            _revealTexture = newRevealTexture;
            _revealSrv = newRevealSrv;
            _revealPath = revealImagePath;
            _c6Texture = newC6Texture;
            _c6Srv = newC6Srv;
            _c6Available = newC6Available;
            _c6LoadedPath = _c6Path;
            _c6LoadedStyle = _c6Style;
            _spriteTexW = newSpriteTexW;
            _spriteTexH = newSpriteTexH;
            _hasCharacter = newHasCharacter;
            _hasReveal = _c6Style
                ? newC6Available
                : (newRevealSrv is not null && newHasReveal);

            LogService.Info(
                $"DComp textures loaded for '{character.Name}': " +
                $"character={characterImagePath ?? "(none)"}, " +
                $"reveal={revealImagePath ?? "(none)"}, " +
                $"c6={(_c6Style ? (_c6Path ?? "(none)") : "(off)")}.");
            return true;
        }
        catch (Exception exception)
        {
            newCharacterSrv?.Dispose();
            newCharacterTexture?.Dispose();
            newRevealSrv?.Dispose();
            newRevealTexture?.Dispose();
            newC6Srv?.Dispose();
            newC6Texture?.Dispose();
            Fail("Load character/reveal textures", exception);
            return false;
        }
    }

    private ID3D11Texture2D LoadTexture(
        string path,
        PreloadedAssets? preloaded,
        out ID3D11ShaderResourceView srv,
        out int width,
        out int height)
    {
        var decoded = LoadDecodedImage(path, preloaded);
        width = decoded.Width;
        height = decoded.Height;
        return CreateImmutableTexture(width, height, decoded.Pixels, out srv);
    }

    /// <summary>
    /// Resolves a decoded image in the same order everywhere: a preloaded
    /// result first, then the shared cache, then a synchronous decode (which
    /// keeps today's failure behavior when the background worker missed).
    /// </summary>
    private static DecodedImage LoadDecodedImage(
        string path,
        PreloadedAssets? preloaded)
    {
        var normalized = ImageDecoder.NormalizePath(path);
        if (preloaded is not null
            && preloaded.TryGetImage(normalized, out var preloadedImage))
        {
            return preloadedImage;
        }

        var info = new FileInfo(normalized);
        var lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;
        if (ImageCache.TryGet(
                normalized,
                lastWriteUtcTicks,
                length,
                out var cached))
        {
            return cached;
        }

        var decoded = ImageDecoder.Decode(normalized);
        ImageCache.Add(normalized, lastWriteUtcTicks, length, decoded);
        return decoded;
    }

    private static string? NormalizePathOrNull(string? path)
    {
        return string.IsNullOrWhiteSpace(path)
            ? null
            : ImageDecoder.NormalizePath(path);
    }

    private void EnsureTextOverlay(
        CharacterEntry character,
        PreloadedAssets? preloaded)
    {
        try
        {
            var directory = character.FolderPath;
            _ = CharacterOverlayConfig.TryLoad(
                directory,
                character.Name,
                out var config,
                out var configWarning);

            if (!string.IsNullOrWhiteSpace(configWarning))
            {
                LogService.Warn(configWarning);
            }

            // Apply the shared scroll mode before rasterizing so the first
            // strip is built at the correct (full or cropped) width.
            SetScrollSpeed((float)config.ScrollSpeedRefPxPerSec);
            _scrollGapRefPx = config.ScrollGapRefPx;

            // Per-line gradient descriptors: 0 = Solid, 1 = Horizontal,
            // 2 = Diagonal. In scroll mode these colorize white strips from
            // screen coordinates; in static mode they feed the baked strip.
            _nameGradStartArgb = config.ColorArgb;
            _nameGradEndArgb = config.Color2Argb;
            _nameGradMode = config.Color2Argb is not null ? 2 : 0;
            _altGradStartArgb = config.AltColorArgb ?? config.ColorArgb;
            _altGradEndArgb = config.Alt2Argb;
            _altGradMode = config.AltGradientHorizontal
                ? 1
                : config.Alt2Argb is not null
                    ? 2
                    : 0;
            _mainGradStartArgb = config.ColorArgb;
            _mainGradEndArgb = config.Color2Argb;
            _mainGradMode = config.Color2Argb is not null ? 2 : 0;

            _tintColorArgb = config.ColorArgb;
            _backgroundEnabled = config.Enabled && (config.Background || _c6Style);
            _backgroundTint = (float)config.BackgroundTint;
            _backgroundTintWidth = (float)config.BackgroundTintWidth;
            _backgroundBlurPx = (float)(config.BackgroundBlur * _textScale);
            _nameOffsetY = (float)config.NameOffsetY;
            _factionOffsetY = (float)config.FactionOffsetY;
            _backgroundMode = config.BackgroundMode;
            _bgGradTlArgb = config.GradientTopArgb
                ?? config.GradientTopLeftArgb
                ?? 0u;
            _bgGradBrArgb = config.GradientBottomArgb
                ?? config.GradientBottomRightArgb
                ?? 0u;
            _bgGradTrArgb = config.GradientTopRightArgb ?? _bgGradTlArgb;
            _bgGradBlArgb = config.GradientBottomLeftArgb ?? _bgGradBrArgb;

            ResolveBackgroundPaths(
                character,
                _c6Style,
                config,
                out var mindscapePath,
                out var backgroundPath);

            if (_c6Style)
            {
                var version = Math.Clamp(config.BackgroundVersion, 1, 3);

                if (mindscapePath is not null
                    && EnsureBackgroundTextureFromPath(mindscapePath, preloaded))
                {
                    _backgroundMode = 5;
                }
                else
                {
                    LogService.Warn(
                        $"C6 style for '{character.Name}': " +
                        $"backgrounds/mindscape_v{version}.png was not found or " +
                        "could not be loaded; using the normal background.");

                    if (backgroundPath is not null)
                    {
                        _backgroundMode = 4;
                        EnsureBackgroundTextureFromPath(backgroundPath, preloaded);
                    }
                    else
                    {
                        _backgroundMode = config.BackgroundMode;
                        ReleaseBackgroundTexture();
                    }
                }
            }
            else if (backgroundPath is not null)
            {
                EnsureBackgroundTextureFromPath(backgroundPath, preloaded);
            }
            else
            {
                if (config.Enabled
                    && config.Background
                    && config.BackgroundMode == 4)
                {
                    LogService.Warn(
                        "Background texture background.png was not found; " +
                        "using a plain black background.");
                }

                ReleaseBackgroundTexture();
            }

            var textScale = _textScale > 0.0 && double.IsFinite(_textScale)
                ? _textScale
                : 1.0;
            var key = BuildTextKey(directory, config, IsScrolling);

            if (!config.Enabled)
            {
                if (!string.Equals(_textKey, key, StringComparison.Ordinal))
                {
                    ReleaseTextResources();
                    _textKey = key;
                    _textRasterScale = textScale;
                }

                EnsureDummyTexture();
                RepositionTextRects();
                _textReloadPending = false;
                return;
            }

            var needsRaster = !string.Equals(_textKey, key, StringComparison.Ordinal)
                || Math.Abs(_textRasterScale - textScale) > 0.0001;

            if (needsRaster)
            {
                ReleaseTextResources();

                var cacheKey = new TextStripCacheKey(
                    key,
                    textScale,
                    _pxWidth,
                    _pxHeight);

                TextStrip? nameStrip;
                TextStrip? factionAltStrip;
                TextStrip? factionMainStrip;

                if (TextCache.TryGet(cacheKey, out var cachedStrips)
                    && cachedStrips.Count >= 3)
                {
                    nameStrip = cachedStrips[0];
                    factionAltStrip = cachedStrips[1];
                    factionMainStrip = cachedStrips[2];
                }
                else
                {
                    // Scroll mode rasterizes pure white (premultiplied coverage)
                    // strips and lets the pixel shader colorize them from screen
                    // position, so the gradient stays fixed while glyphs slide.
                    var stripColor = IsScrolling ? 0xFFFFFFFFu : _nameGradStartArgb;
                    var altStripColor = IsScrolling ? 0xFFFFFFFFu : _altGradStartArgb;
                    var mainStripColor = IsScrolling ? 0xFFFFFFFFu : _mainGradStartArgb;
                    var stripColor2 = IsScrolling ? null : _nameGradEndArgb;
                    var altStripColor2 = IsScrolling ? null : _altGradEndArgb;
                    var mainStripColor2 = IsScrolling ? null : _mainGradEndArgb;
                    var stripMode = IsScrolling
                        ? TextGradientMode.Solid
                        : ToGradientMode(_nameGradMode);
                    var altStripMode = IsScrolling
                        ? TextGradientMode.Solid
                        : ToGradientMode(_altGradMode);
                    var mainStripMode = IsScrolling
                        ? TextGradientMode.Solid
                        : ToGradientMode(_mainGradMode);

                    nameStrip = TextLineRasterizer.Rasterize(
                        config.Name,
                        config.NameFontSizeDips,
                        textScale,
                        config.FontFamily,
                        stripColor,
                        stripColor2,
                        stripMode,
                        config.LetterGapDips,
                        _pxWidth,
                        _pxHeight,
                        TextVerticalAnchor.Bottom,
                        cropToViewport: !IsScrolling,
                        out var nameWarning);
                    if (!string.IsNullOrWhiteSpace(nameWarning))
                    {
                        LogService.Warn($"Name text for '{character.Name}': {nameWarning}");
                    }

                    factionAltStrip = TextLineRasterizer.Rasterize(
                        config.Faction,
                        config.FactionFontSizeDips,
                        textScale,
                        config.FontFamily,
                        altStripColor,
                        altStripColor2,
                        altStripMode,
                        config.LetterGapDips,
                        _pxWidth,
                        _pxHeight,
                        TextVerticalAnchor.Top,
                        cropToViewport: !IsScrolling,
                        out var factionAltWarning);
                    if (!string.IsNullOrWhiteSpace(factionAltWarning))
                    {
                        LogService.Warn(
                            $"Faction alt text for '{character.Name}': {factionAltWarning}");
                    }

                    factionMainStrip = TextLineRasterizer.Rasterize(
                        config.Faction,
                        config.FactionFontSizeDips,
                        textScale,
                        config.FontFamily,
                        mainStripColor,
                        mainStripColor2,
                        mainStripMode,
                        config.LetterGapDips,
                        _pxWidth,
                        _pxHeight,
                        TextVerticalAnchor.Top,
                        cropToViewport: !IsScrolling,
                        out var factionMainWarning);
                    if (!string.IsNullOrWhiteSpace(factionMainWarning))
                    {
                        LogService.Warn(
                            $"Faction main text for '{character.Name}': {factionMainWarning}");
                    }

                    TextCache.Add(
                        cacheKey,
                        new[]
                        {
                            nameStrip ?? EmptyTextStrip,
                            factionAltStrip ?? EmptyTextStrip,
                            factionMainStrip ?? EmptyTextStrip,
                        });
                }

                if (nameStrip is not null && !nameStrip.IsEmpty)
                {
                    _nameTexture = CreateImmutableTexture(
                        nameStrip.WidthPx,
                        nameStrip.HeightPx,
                        nameStrip.PixelsBgra32,
                        out var nameSrv);
                    _nameSrv = nameSrv;
                    _nameWidthPx = nameStrip.WidthPx;
                    _nameHeightPx = nameStrip.HeightPx;
                    LogService.Info(
                        $"Overlay name strip for '{character.Name}': " +
                        $"{nameStrip.WidthPx}x{nameStrip.HeightPx}px, font={config.FontFamily}, " +
                        $"size={config.NameFontSizeDips:0.##} reference px.");
                }

                var factionAltWidth = 0;
                var factionAltHeight = 0;
                if (factionAltStrip is not null && !factionAltStrip.IsEmpty)
                {
                    _factionAltTexture = CreateImmutableTexture(
                        factionAltStrip.WidthPx,
                        factionAltStrip.HeightPx,
                        factionAltStrip.PixelsBgra32,
                        out var factionAltSrv);
                    _factionAltSrv = factionAltSrv;
                    factionAltWidth = factionAltStrip.WidthPx;
                    factionAltHeight = factionAltStrip.HeightPx;
                }

                var factionMainWidth = 0;
                var factionMainHeight = 0;
                if (factionMainStrip is not null && !factionMainStrip.IsEmpty)
                {
                    _factionMainTexture = CreateImmutableTexture(
                        factionMainStrip.WidthPx,
                        factionMainStrip.HeightPx,
                        factionMainStrip.PixelsBgra32,
                        out var factionMainSrv);
                    _factionMainSrv = factionMainSrv;
                    factionMainWidth = factionMainStrip.WidthPx;
                    factionMainHeight = factionMainStrip.HeightPx;
                }

                if (factionAltWidth > 0 && factionMainWidth > 0
                    && (factionAltWidth != factionMainWidth
                        || factionAltHeight != factionMainHeight))
                {
                    LogService.Warn(
                        $"Faction alt/main strips differ for '{character.Name}': " +
                        $"alt={factionAltWidth}x{factionAltHeight}, " +
                        $"main={factionMainWidth}x{factionMainHeight}.");
                }

                _factionWidthPx = Math.Max(factionAltWidth, factionMainWidth);
                _factionHeightPx = Math.Max(factionAltHeight, factionMainHeight);
                if (_factionWidthPx > 0 && _factionHeightPx > 0)
                {
                    LogService.Info(
                        $"Overlay faction strips for '{character.Name}': " +
                        $"{_factionWidthPx}x{_factionHeightPx}px, " +
                        $"size={config.FactionFontSizeDips:0.##} reference px.");
                }

                _textKey = key;
                _textRasterScale = textScale;
            }

            EnsureDummyTexture();
            RepositionTextRects();
            _textReloadPending = false;
        }
        catch (Exception exception)
        {
            LogService.Error(
                $"Overlay text setup failed for '{character.Name}': " +
                $"{exception.GetType().Name}: {exception.Message}");
            if (_backgroundEnabled)
            {
                LogService.Warn(
                    $"Background disabled for '{character.Name}' after text setup failure.");
            }
            _backgroundEnabled = false;
            ReleaseBackgroundTexture();
            ReleaseTextResources();
            RepositionTextRects();
            _textReloadPending = false;
        }
    }

    internal readonly record struct AssetRequest(
        CharacterEntry Character,
        bool C6Enabled);

    /// <summary>
    /// Resolves every image file that an overlay may need for the given
    /// character/C6 state. Build and preload share these helpers so their
    /// resolved paths cannot drift.
    /// </summary>
    internal static IReadOnlyList<string> ResolveAssetPaths(AssetRequest request)
    {
        var character = request.Character;
        var paths = new List<string>(5);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            var normalized = NormalizePathOrNull(path);
            if (normalized is not null && seen.Add(normalized))
            {
                paths.Add(normalized);
            }
        }

        Add(character.BaseImagePath);
        Add(character.RevealImagePath);

        if (request.C6Enabled)
        {
            try
            {
                var c6Path = Path.Combine(character.FolderPath, "image-c6.png");
                if (File.Exists(c6Path))
                {
                    Add(c6Path);
                }
            }
            catch
            {
                // Invalid paths are treated as missing.
            }
        }

        _ = CharacterOverlayConfig.TryLoad(
            character.FolderPath,
            character.Name,
            out var config,
            out _);

        ResolveBackgroundPaths(
            character,
            request.C6Enabled,
            config,
            out var mindscapePath,
            out var backgroundPath);
        Add(mindscapePath);
        Add(backgroundPath);
        return paths;
    }

    private static void ResolveBackgroundPaths(
        CharacterEntry character,
        bool c6Enabled,
        CharacterOverlayConfig config,
        out string? mindscapePath,
        out string? backgroundPath)
    {
        mindscapePath = null;
        backgroundPath = null;

        if (c6Enabled)
        {
            var version = Math.Clamp(config.BackgroundVersion, 1, 3);
            mindscapePath = NormalizePathOrNull(
                ResolveMindscapePath(character.FolderPath, version));
            if (mindscapePath is null && config.BackgroundMode == 4)
            {
                backgroundPath = NormalizePathOrNull(
                    ResolveBackgroundTexturePath(character));
            }

            return;
        }

        if (config.Enabled && config.Background && config.BackgroundMode == 4)
        {
            backgroundPath = NormalizePathOrNull(
                ResolveBackgroundTexturePath(character));
        }
    }

    internal static string? ResolveBackgroundTexturePath(
        CharacterEntry character)
    {
        var characterDirectory = character.FolderPath;
        if (string.IsNullOrWhiteSpace(characterDirectory))
        {
            return null;
        }

        try
        {
            var candidate = Path.GetFullPath(
                Path.Combine(characterDirectory, "background.png"));
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        catch
        {
            // Invalid or unreadable candidate path; treat it as missing.
        }

        return null;
    }

    /// <summary>
    /// Walks up to eight ancestors from <paramref name="characterFolder"/> and
    /// returns the first existing backgrounds/mindscape_v{version}.png. This
    /// reaches the repository-level shared CPU backgrounds folder.
    /// </summary>
    internal static string? ResolveMindscapePath(string characterFolder, int version)
    {
        if (string.IsNullOrWhiteSpace(characterFolder))
        {
            return null;
        }

        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(characterFolder));
            for (var depth = 0; depth < 8 && current is not null; depth++)
            {
                var candidate = Path.Combine(
                    current.FullName,
                    "backgrounds",
                    $"mindscape_v{version}.png");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                current = current.Parent;
            }
        }
        catch
        {
            // Invalid or unreadable paths are treated as not found.
        }

        return null;
    }

    private bool EnsureBackgroundTextureFromPath(
        string resolved,
        PreloadedAssets? preloaded)
    {
        if (_backgroundSrv is not null
            && string.Equals(
                _backgroundTexturePath,
                resolved,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var texture = LoadTexture(
                resolved,
                preloaded,
                out var srv,
                out var textureWidth,
                out var textureHeight);
            ReleaseBackgroundTexture();
            _backgroundTexture = texture;
            _backgroundSrv = srv;
            _backgroundTexturePath = resolved;
            _backgroundTexW = textureWidth;
            _backgroundTexH = textureHeight;
            LogService.Info($"Background texture loaded: {resolved}");
            return true;
        }
        catch (Exception exception)
        {
            LogService.Error(
                $"Background texture load failed for {resolved}: " +
                $"{exception.GetType().Name}: {exception.Message}");
            ReleaseBackgroundTexture();
            return false;
        }
    }

    private void ReleaseBackgroundTexture()
    {
        TryRelease(_backgroundSrv, "background shader resource view");
        _backgroundSrv = null;
        TryRelease(_backgroundTexture, "background texture");
        _backgroundTexture = null;
        _backgroundTexturePath = null;
        _backgroundTexW = 0f;
        _backgroundTexH = 0f;
    }

    internal static string BuildTextKey(
        string directory,
        CharacterOverlayConfig config,
        bool scrolling)
    {
        return string.Join(
            '|',
            directory.ToUpperInvariant(),
            config.Name,
            config.Faction,
            config.NameFontSizeDips.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            config.FactionFontSizeDips.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            config.FontFamily,
            config.ColorArgb.ToString("X8", System.Globalization.CultureInfo.InvariantCulture),
            config.Color2Argb?.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) ?? "-",
            config.AltColorArgb?.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) ?? "-",
            config.Alt2Argb?.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) ?? "-",
            config.AltGradientHorizontal ? "1" : "0",
            config.LetterGapDips.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            config.Enabled ? "1" : "0",
            config.Uppercase ? "1" : "0",
            scrolling ? "scroll" : "static");
    }

    private void EnsureDummyTexture()
    {
        if (_dummySrv is not null)
        {
            return;
        }

        var pixels = new byte[4];
        _dummyTexture = CreateImmutableTexture(1, 1, pixels, out var srv);
        _dummySrv = srv;
    }

    private void RepositionTextRects()
    {
        var overscan = (float)Math.Round(
            TextEdgeOverscanRefPx * (_textScale > 0.0 && double.IsFinite(_textScale) ? _textScale : 1.0));
        _nameRectX = IsScrolling
            ? 0f
            : MathF.Round((_pxWidth - _nameWidthPx) * 0.5f);
        _nameRectY = _pxHeight - _nameHeightPx + overscan + _nameOffsetY;
        _factionRectX = IsScrolling
            ? 0f
            : MathF.Round((_pxWidth - _factionWidthPx) * 0.5f);
        _factionRectY = -overscan + _factionOffsetY;
    }

    private void ReleaseTextResources()
    {
        TryRelease(_nameSrv, "name shader resource view");
        _nameSrv = null;
        TryRelease(_nameTexture, "name texture");
        _nameTexture = null;

        TryRelease(_factionAltSrv, "faction alt shader resource view");
        _factionAltSrv = null;
        TryRelease(_factionAltTexture, "faction alt texture");
        _factionAltTexture = null;

        TryRelease(_factionMainSrv, "faction main shader resource view");
        _factionMainSrv = null;
        TryRelease(_factionMainTexture, "faction main texture");
        _factionMainTexture = null;

        _nameWidthPx = 0;
        _nameHeightPx = 0;
        _factionWidthPx = 0;
        _factionHeightPx = 0;
        _nameRectX = 0f;
        _nameRectY = 0f;
        _factionRectX = 0f;
        _factionRectY = 0f;
        _textKey = null;
        _textRasterScale = 0.0;
    }

    private ID3D11Texture2D CreateImmutableTexture(
        int width,
        int height,
        byte[] pixels,
        out ID3D11ShaderResourceView srv)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                $"Texture dimensions must be positive: {width}x{height}.");
        }

        var stride = checked(width * 4);
        if (pixels.Length < checked(stride * height))
        {
            throw new ArgumentException(
                $"Pixel buffer is {pixels.Length} bytes; expected {stride * height}.",
                nameof(pixels));
        }

        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var description = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            };

            var data = new SubresourceData(
                handle.AddrOfPinnedObject(),
                (uint)stride,
                (uint)(stride * height));

            var texture = _device!.CreateTexture2D(description, data);
            try
            {
                srv = _device.CreateShaderResourceView(texture);
                return texture;
            }
            catch
            {
                texture.Dispose();
                throw;
            }
        }
        finally
        {
            handle.Free();
        }
    }

    internal bool IsInDesktopStack(IntPtr progman, IntPtr defView, IntPtr workerW)
    {
        return IsInDesktopStack(_hwnd, progman, defView, workerW);
    }

    /// <summary>
    /// Correct for every overlay in a healthy stack, not just the topmost one:
    /// DefView must be above the overlay and WorkerW below it, and both must be
    /// reachable in the Progman sibling z-order. The upward walk proves that
    /// DefView (never WorkerW) is reached first from this overlay; the sibling
    /// scan proves WorkerW is actually present below the overlay.
    /// </summary>
    internal static bool IsInDesktopStack(
        IntPtr hwnd,
        IntPtr progman,
        IntPtr defView,
        IntPtr workerW)
    {
        if (hwnd == IntPtr.Zero
            || progman == IntPtr.Zero
            || defView == IntPtr.Zero
            || workerW == IntPtr.Zero
            || !NativeMethods.IsWindow(hwnd)
            || !NativeMethods.IsWindow(progman)
            || !NativeMethods.IsWindow(defView)
            || !NativeMethods.IsWindow(workerW))
        {
            return false;
        }

        // The overlays are WS_POPUP windows reparented with SetParent, so
        // GetParent returns 0 even though GetAncestor(GA_PARENT) resolves to
        // Progman. Accept either form, but never a different parent.
        var parent = NativeMethods.GetParent(hwnd);
        if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_PARENT) != progman
            || (parent != progman && parent != IntPtr.Zero))
        {
            return false;
        }

        // WorkerW must be a direct child of Progman.
        if (NativeMethods.GetParent(workerW) != progman
            || NativeMethods.GetAncestor(workerW, NativeMethods.GA_PARENT) != progman)
        {
            return false;
        }

        var selfIndex = -1;
        var defIndex = -1;
        var workerIndex = -1;
        var current = NativeMethods.GetWindow(progman, NativeMethods.GW_CHILD);
        var index = 0;

        while (current != IntPtr.Zero && index < 4096)
        {
            if (current == hwnd)
            {
                selfIndex = index;
            }
            else if (current == defView)
            {
                defIndex = index;
            }
            else if (current == workerW)
            {
                workerIndex = index;
            }

            current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDNEXT);
            index++;
        }

        // All three windows must be in the same Progman sibling list.
        if (selfIndex < 0 || defIndex < 0 || workerIndex < 0)
        {
            return false;
        }

        // Top-to-bottom indices: DefView is above us and WorkerW is below us.
        if (selfIndex <= defIndex || selfIndex >= workerIndex)
        {
            return false;
        }

        // Walk up (GW_HWNDPREV): DefView must be reached and WorkerW must not
        // be encountered first. Running off the list is a failure.
        var cursor = NativeMethods.GetWindow(hwnd, NativeMethods.GW_HWNDPREV);
        var steps = 0;
        while (cursor != IntPtr.Zero && steps < 4096)
        {
            if (cursor == workerW)
            {
                return false;
            }

            if (cursor == defView)
            {
                return true;
            }

            cursor = NativeMethods.GetWindow(cursor, NativeMethods.GW_HWNDPREV);
            steps++;
        }

        return false;
    }

    internal bool RehostUnderDefView(IntPtr progman, IntPtr defView)
    {
        if (_hwnd == IntPtr.Zero
            || _monitor is null
            || progman == IntPtr.Zero
            || defView == IntPtr.Zero)
        {
            return false;
        }

        return InsertUnderDefView(progman, defView, _monitor);
    }

    internal bool HostInDesktop(
        WorkerWDiscovery discovery,
        MonitorInfo monitor)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (discovery.Progman == IntPtr.Zero || discovery.DefViewChild == IntPtr.Zero)
        {
            LogService.Error(
                $"DComp overlay hosting failed: Progman=0x{discovery.Progman.ToInt64():X}, " +
                $"DefView=0x{discovery.DefViewChild.ToInt64():X}.");
            _faulted = true;
            return false;
        }

        if (!InsertUnderDefView(discovery.Progman, discovery.DefViewChild, monitor))
        {
            LogService.Error("DComp overlay hosting verification failed.");
            _faulted = true;
            return false;
        }

        LogService.Info(
            $"DComp overlay hosted below DefView on {monitor.DeviceName} {monitor.Bounds}.");
        return true;
    }

    /// <summary>
    /// Keeps <paramref name="other"/> immediately below this overlay in the
    /// desktop sibling z-order. Used while both windows of a crossfade exist.
    /// </summary>
    internal bool PlaceDirectlyAbove(DCompRevealOverlay other)
    {
        if (other is null
            || ReferenceEquals(this, other)
            || _hwnd == IntPtr.Zero
            || other._hwnd == IntPtr.Zero
            || _disposed
            || other._disposed)
        {
            return false;
        }

        // This stays in place; other is placed immediately BELOW this.
        return NativeMethods.SetWindowPos(
            other._hwnd,
            _hwnd,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private bool InsertUnderDefView(
        IntPtr progman,
        IntPtr defView,
        MonitorInfo monitor)
    {
        var origin = new NativeMethods.POINT();
        var clientOk = NativeMethods.ClientToScreen(progman, ref origin);
        var childX = monitor.Bounds.Left - origin.X;
        var childY = monitor.Bounds.Top - origin.Y;

        var previousParent = NativeMethods.GetParent(_hwnd);
        var alreadyParented = previousParent == progman
            && NativeMethods.GetAncestor(_hwnd, NativeMethods.GA_PARENT) == progman;
        var parentError = 0;
        if (!alreadyParented)
        {
            previousParent = NativeMethods.SetParent(_hwnd, progman);
            parentError = Marshal.GetLastWin32Error();
        }

        var ancestor = NativeMethods.GetAncestor(_hwnd, NativeMethods.GA_PARENT);
        var parentOk = ancestor == progman;

        var flags = NativeMethods.SWP_NOACTIVATE;
        if (!NativeMethods.IsWindowVisible(_hwnd))
        {
            flags |= NativeMethods.SWP_SHOWWINDOW;
        }

        var positioned = NativeMethods.SetWindowPos(
            _hwnd,
            defView,
            childX,
            childY,
            Math.Max(1, monitor.Bounds.Width),
            Math.Max(1, monitor.Bounds.Height),
            flags);

        var actual = new NativeMethods.RECT();
        var rectOk = NativeMethods.GetWindowRect(_hwnd, out actual)
            && Math.Abs(actual.Left - monitor.Bounds.Left) <= 2
            && Math.Abs(actual.Top - monitor.Bounds.Top) <= 2
            && Math.Abs(actual.Width - monitor.Bounds.Width) <= 2
            && Math.Abs(actual.Height - monitor.Bounds.Height) <= 2;

        var above = NativeMethods.GetWindow(_hwnd, NativeMethods.GW_HWNDPREV);
        var below = NativeMethods.GetWindow(_hwnd, NativeMethods.GW_HWNDNEXT);
        LogService.Info(
            $"DComp desktop hosting: parent=0x{ancestor.ToInt64():X} (prev=0x{previousParent.ToInt64():X}, " +
            $"err={parentError}), parentOk={parentOk}, clientOk={clientOk}, " +
            $"clientOrigin=({origin.X},{origin.Y}), child=({childX},{childY}), " +
            $"setWindowPos={positioned}, rectOk={rectOk}, actual=" +
            $"({actual.Left},{actual.Top}) {actual.Width}x{actual.Height}, " +
            $"zPrev={GetClassName(above)}, zNext={GetClassName(below)}.");

        return rectOk;
    }

    private static string GetClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return "(none)";
        }

        var buffer = new System.Text.StringBuilder(256);
        var length = NativeMethods.GetClassName(hwnd, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : "(unknown)";
    }

    private void Fail(string stage, Exception exception)
    {
        _faulted = true;
        LogService.Error(
            $"{stage} EXCEPTION: HRESULT=0x{exception.HResult:X8}, " +
            $"{exception.GetType().Name}: {exception.Message}");
        LogService.Exception(stage, exception);
    }

    private void ReleaseGraphics()
    {
        TryRelease(_characterSrv, "character shader resource view");
        _characterSrv = null;
        TryRelease(_characterTexture, "character texture");
        _characterTexture = null;
        _characterPath = null;
        _spriteTexW = 0f;
        _spriteTexH = 0f;
        _hasCharacter = false;

        TryRelease(_revealSrv, "reveal shader resource view");
        _revealSrv = null;
        TryRelease(_revealTexture, "reveal texture");
        _revealTexture = null;
        _revealPath = null;
        _hasReveal = false;

        TryRelease(_c6Srv, "c6 shader resource view");
        _c6Srv = null;
        TryRelease(_c6Texture, "c6 texture");
        _c6Texture = null;
        _c6Path = null;
        _c6Available = false;
        _c6Style = false;
        _c6LoadedPath = null;
        _c6LoadedStyle = false;

        ReleaseBackgroundTexture();

        ReleaseTextResources();
        TryRelease(_dummySrv, "dummy shader resource view");
        _dummySrv = null;
        TryRelease(_dummyTexture, "dummy texture");
        _dummyTexture = null;

        TryRelease(_transitionSrv, "transition shader resource view");
        _transitionSrv = null;
        TryRelease(_transitionTexture, "transition texture");
        _transitionTexture = null;
        _transitionBlend = 1f;

        TryRelease(_visual, "composition visual");
        _visual = null;
        TryRelease(_opacityEffect, "composition opacity effect");
        _opacityEffect = null;
        _lastVisualOpacity = float.NaN;
        TryRelease(_target, "composition target");
        _target = null;
        TryRelease(_dcomp, "composition device");
        _dcomp = null;

        TryRelease(_rtv, "render target view");
        _rtv = null;
        _rtvArray = null;
        TryRelease(_swapChain, "swap chain");
        _swapChain = null;

        TryRelease(_rasterizer, "rasterizer state");
        _rasterizer = null;
        TryRelease(_sampler, "sampler state");
        _sampler = null;
        TryRelease(_constantBuffer, "constant buffer");
        _constantBuffer = null;
        TryRelease(_pixelShader, "pixel shader");
        _pixelShader = null;
        TryRelease(_vertexShader, "vertex shader");
        _vertexShader = null;

        TryRelease(_factory, "DXGI factory");
        _factory = null;
        TryRelease(_dxgiDevice, "DXGI device");
        _dxgiDevice = null;
        TryRelease(_context, "D3D11 device context");
        _context = null;
        TryRelease(_device, "D3D11 device");
        _device = null;
    }

    private static void TryRelease(IDisposable? resource, string label)
    {
        if (resource is null)
        {
            return;
        }

        try
        {
            resource.Dispose();
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"DComp overlay dispose of {label} failed: " +
                $"{exception.GetType().Name}: {exception.Message}.");
        }
    }

    private static double ReduceScrollPhase(double phasePx, double periodPx)
    {
        if (!double.IsFinite(phasePx)
            || !double.IsFinite(periodPx)
            || periodPx < 1.0)
        {
            return 0.0;
        }

        var reduced = phasePx - (Math.Floor(phasePx / periodPx) * periodPx);
        return double.IsFinite(reduced) ? reduced : 0.0;
    }

    private static void WriteColor(float[] constants, int index, uint argb)
    {
        constants[index] = ((argb >> 16) & 0xFF) / 255f;
        constants[index + 1] = ((argb >> 8) & 0xFF) / 255f;
        constants[index + 2] = (argb & 0xFF) / 255f;
        constants[index + 3] = 1f;
    }

    /// <summary>
    /// Writes straight (non-premultiplied) RGBA from an #AARRGGBB value. Unlike
    /// <see cref="WriteColor"/> this preserves the source alpha, which the
    /// screen-anchored text gradient needs.
    /// </summary>
    private static void WriteColorArgb(float[] constants, int index, uint argb)
    {
        constants[index] = ((argb >> 16) & 0xFF) / 255f;
        constants[index + 1] = ((argb >> 8) & 0xFF) / 255f;
        constants[index + 2] = (argb & 0xFF) / 255f;
        constants[index + 3] = ((argb >> 24) & 0xFF) / 255f;
    }

    private static TextGradientMode ToGradientMode(int mode) => mode switch
    {
        1 => TextGradientMode.Horizontal,
        2 => TextGradientMode.Diagonal,
        _ => TextGradientMode.Solid,
    };

    private static bool IsDeviceLost(int hr)
    {
        // DXGI_ERROR_DEVICE_REMOVED (0x887A0005),
        // DXGI_ERROR_DEVICE_RESET (0x887A0006),
        // DXGI_ERROR_DEVICE_HUNG (0x887A0007).
        return hr is unchecked((int)0x887A0005)
            or unchecked((int)0x887A0006)
            or unchecked((int)0x887A0007);
    }

    private static bool EnsureClassRegistered()
    {
        lock (ClassGate)
        {
            if (_classRegistered)
            {
                return true;
            }

            _moduleHandle = NativeMethods.GetModuleHandle(null);
            _wndProc ??= StaticWndProc;

            var windowClass = new NativeMethods.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                style = NativeMethods.CS_HREDRAW | NativeMethods.CS_VREDRAW,
                lpfnWndProc = _wndProc,
                hInstance = _moduleHandle,
                lpszClassName = WindowClassName,
            };

            var atom = NativeMethods.RegisterClassEx(ref windowClass);
            if (atom == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == NativeMethods.ERROR_CLASS_ALREADY_EXISTS)
                {
                    _classRegistered = true;
                    return true;
                }

                LogService.Error(
                    $"DComp overlay RegisterClassEx failed, Win32Error={error}, class={WindowClassName}.");
                return false;
            }

            _classRegistered = true;
            return true;
        }
    }

    private static IntPtr StaticWndProc(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam)
    {
        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }
}
