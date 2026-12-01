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
using ZenlessWallpaper.Reveal;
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
    internal const float ScrollGapRefPx = 600.0f;
    internal const int ConstantBufferBytes = 352;
    internal const int ConstantFloatCount = 88;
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
    private long _deviceAdapterLuid;
    private long _deviceRequestedLuid;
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
    private bool _hasC0;
    private int _c0WidthPx;
    private int _c0HeightPx;
    private ID3D11Texture2D? _revealTexture;
    private ID3D11ShaderResourceView? _revealSrv;
    private string? _revealPath;
    private bool _hasC3;
    private int _c3WidthPx;
    private int _c3HeightPx;
    private LayerVariant _frontLayer = AppConfig.DefaultFrontLayer;
    private LayerVariant _backLayer = AppConfig.DefaultBackLayer;
    private string? _c6Path;
    private ID3D11Texture2D? _c6Texture;
    private ID3D11ShaderResourceView? _c6Srv;
    private bool _hasC6;
    private int _c6WidthPx;
    private int _c6HeightPx;
    private string? _c6LoadedPath;
    private LayerVariant _loadedFrontLayer;
    private LayerVariant _loadedBackLayer;
    private ID3D11Texture2D? _backgroundTexture;
    private ID3D11ShaderResourceView? _backgroundSrv;
    private string? _backgroundTexturePath;
    private float _backgroundTexW;
    private float _backgroundTexH;
    private ID3D11Texture2D? _mindscapeTexture;
    private ID3D11ShaderResourceView? _mindscapeSrv;
    private string? _mindscapeTexturePath;
    private float _mindscapeTexW;
    private float _mindscapeTexH;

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
    private double _radiusUnits = AppConfig.DefaultRadiusUnits;
    private double _edgeBlurUnits = AppConfig.DefaultEdgeBlurUnits;
    private double _diagonalInches = AppConfig.DefaultMonitorDiagonalInches;
    private int _width;
    private int _height;
    private float _radiusPx;
    private float _featherPx;

    public IntPtr Handle => _hwnd;

    internal IntPtr WindowHandle => _hwnd;

    public bool Faulted => _faulted;

    /// <summary>True when the C6 artwork has been decoded and uploaded.</summary>
    internal bool HasC6Loaded => _hasC6;

    /// <summary>True when the C6 mindscape background has been uploaded.</summary>
    internal bool HasMindscapeLoaded => _mindscapeSrv is not null;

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
        if (!float.IsFinite(radiusPx) || !float.IsFinite(featherPx))
        {
            return;
        }

        _featherPx = Math.Max(0f, featherPx);
        _radiusPx = Math.Max(0.5f, radiusPx);
        if (_radiusPx <= _featherPx)
        {
            _radiusPx = _featherPx + 1f;
        }
    }

    internal void SetTextOffsets(float nameOffsetY, float factionOffsetY)
    {
        if (_disposed || _faulted)
        {
            return;
        }

        _nameOffsetY = nameOffsetY;
        _factionOffsetY = factionOffsetY;
        RepositionTextRects();
    }

    /// <summary>
    /// Rebuilds the text strips/rects in place from the current sidecars,
    /// optionally reusing an already-loaded shared layout instead of re-reading
    /// <c>overlay.shared.toml</c> for every monitor.
    /// </summary>
    internal void RefreshTextOverlay(
        CharacterEntry character,
        CharacterOverlayConfig.SharedOverlayConfig? sharedOverride = null)
    {
        if (_disposed || _faulted)
        {
            return;
        }

        _textCharacter = character;
        EnsureTextOverlay(character, preloaded: null, sharedOverride);
    }

    public bool Ensure(
        MonitorInfo monitor,
        CharacterEntry character,
        double radiusUnits,
        LayerVariant frontLayer,
        LayerVariant backLayer,
        PreloadedAssets? preloaded = null,
        double diagonalInches = AppConfig.DefaultMonitorDiagonalInches,
        double edgeBlurUnits = AppConfig.DefaultEdgeBlurUnits)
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
            _radiusUnits = radiusUnits;
            _edgeBlurUnits = edgeBlurUnits;
            _diagonalInches = diagonalInches;
            _width = width;
            _height = height;
            _pxWidth = width;
            _pxHeight = height;
            _textScale = textScale;

            if (!EnsureWindow(monitor))
            {
                return false;
            }

            if (!EnsureDevice(monitor))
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

            _frontLayer = frontLayer;
            _backLayer = backLayer;
            _c6Path = NormalizePathOrNull(character.C6ImagePath);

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
        var revealRadiusPx = _radiusPx;
        var revealFeatherPx = _featherPx;
        if (_radiusPx <= 0f)
        {
            var fallbackMetrics = RevealManager.ResolveCircleMetrics(
                _monitor,
                _radiusUnits,
                _edgeBlurUnits,
                _diagonalInches);
            revealRadiusPx = fallbackMetrics.RadiusPx;
            revealFeatherPx = fallbackMetrics.FeatherPx;
        }

        _constants[0] = centerLocalXPx;
        _constants[1] = centerLocalYPx;
        _constants[2] = _width;
        _constants[3] = _height;
        _constants[4] = revealRadiusPx;
        _constants[5] = revealFeatherPx;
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
            _backgroundMode == 4
            && _backgroundSrv is not null
                ? 1f
                : 0f;
        _constants[24] = Math.Max(0f, _backgroundBlurPx);
        _constants[25] = _backgroundTexW;
        _constants[26] = _backgroundTexH;
        _constants[27] = 0f;
        WriteColor(_constants, 28, _bgGradTlArgb);
        WriteColor(_constants, 32, _bgGradTrArgb);
        WriteColor(_constants, 36, _bgGradBlArgb);
        WriteColor(_constants, 40, _bgGradBrArgb);
        _constants[44] = _backgroundMode;
        _constants[45] = _spriteTexW;
        _constants[46] = _spriteTexH;
        _constants[47] = _hasCharacter ? 1f : 0f;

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

        // Indices 80..87: layer selection, mindscape texture size and the
        // per-layer availability flags consumed by EvalLayerBg/HasLayerSprite.
        _constants[80] = (float)(int)_frontLayer;
        _constants[81] = (float)(int)_backLayer;
        _constants[82] = _mindscapeTexW;
        _constants[83] = _mindscapeTexH;
        _constants[84] = _hasC0 ? 1f : 0f;
        _constants[85] = _hasC3 ? 1f : 0f;
        _constants[86] = _hasC6 ? 1f : 0f;
        _constants[87] = _mindscapeSrv is not null ? 1f : 0f;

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
        _context.PSSetShaderResource(8, _mindscapeSrv ?? _dummySrv!);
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

            if (_context is not null && _rtvArray is not null)
            {
                try
                {
                    _context.OMSetRenderTargets(1, _rtvArray, null);
                }
                catch
                {
                    // Restoring the default render target is best-effort.
                }
            }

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

    /// <summary>
    /// Renders the current blended scene straight into a GPU texture and keeps
    /// it as the crossfade source. Unlike <see cref="CaptureFrame"/> this never
    /// stages or maps pixels, so a layer switch costs no CPU readback and no
    /// large-object-heap allocation.
    /// </summary>
    internal bool CaptureTransitionFrameOnGpu(
        float centerLocalXPx,
        float centerLocalYPx,
        float opacity01,
        float scrollPhaseRefPx)
    {
        if (_disposed
            || _faulted
            || _device is null
            || _context is null
            || _rtv is null
            || _rtvArray is null
            || _width <= 0
            || _height <= 0)
        {
            return false;
        }

        var savedRtv = _rtv;
        var savedArray = _rtvArray;
        ID3D11Texture2D? offscreen = null;
        ID3D11RenderTargetView? offscreenRtv = null;
        ID3D11ShaderResourceView? offscreenSrv = null;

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
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            });
            offscreenRtv = _device.CreateRenderTargetView(offscreen);
            offscreenSrv = _device.CreateShaderResourceView(offscreen);

            _rtv = offscreenRtv;
            _rtvArray = new[] { offscreenRtv };

            if (!RenderScene(centerLocalXPx, centerLocalYPx, opacity01, scrollPhaseRefPx))
            {
                return false;
            }

            _rtv = savedRtv;
            _rtvArray = savedArray;
            _context.OMSetRenderTargets(1, _rtvArray, null);

            TryRelease(offscreenRtv, "transition capture render target view");
            offscreenRtv = null;

            ClearTransitionFrame();
            _transitionTexture = offscreen;
            _transitionSrv = offscreenSrv;
            _transitionBlend = 0f;
            offscreen = null;
            offscreenSrv = null;
            return true;
        }
        catch (Exception exception)
        {
            LogService.Exception("Capturing the DComp transition frame on the GPU failed", exception);
            return false;
        }
        finally
        {
            _rtv = savedRtv;
            _rtvArray = savedArray;
            TryRelease(offscreenSrv, "transition capture shader resource view");
            TryRelease(offscreenRtv, "transition capture render target view");
            TryRelease(offscreen, "transition capture texture");

            if (_context is not null && _rtvArray is not null)
            {
                try
                {
                    _context.OMSetRenderTargets(1, _rtvArray, null);
                }
                catch
                {
                    // Restoring the default render target is best-effort.
                }
            }
        }
    }

    /// <summary>
    /// Switches the front/back artwork layers of an already-hosted overlay in
    /// place. Textures are reused where possible, so a C0 -> C3 -> C6 toggle
    /// never rebuilds the window, device, composition tree or desktop hosting.
    /// </summary>
    internal bool SetLayers(
        CharacterEntry character,
        LayerVariant frontLayer,
        LayerVariant backLayer,
        PreloadedAssets? preloaded = null)
    {
        if (_disposed || _faulted || _device is null || _context is null)
        {
            return false;
        }

        if (_frontLayer == frontLayer && _backLayer == backLayer)
        {
            return true;
        }

        try
        {
            _frontLayer = frontLayer;
            _backLayer = backLayer;
            _c6Path = NormalizePathOrNull(character.C6ImagePath);

            var wantsC6 = frontLayer == LayerVariant.C6 || backLayer == LayerVariant.C6;
            if (wantsC6 && !_hasC6)
            {
                EnsureC6Texture(character, preloaded);
            }

            UpdateSpriteReferenceRect(character.Name);

            if (wantsC6 && _mindscapeSrv is null)
            {
                _ = CharacterOverlayConfig.TryLoad(
                    character.FolderPath,
                    character.Name,
                    out var overlayConfig,
                    out _);
                if (overlayConfig.Enabled)
                {
                    var version = Math.Clamp(overlayConfig.BackgroundVersion, 1, 3);
                    var mindscapePath = ResolveMindscapePath(character.FolderPath, version);
                    if (mindscapePath is not null)
                    {
                        EnsureMindscapeTextureFromPath(mindscapePath, preloaded);
                    }
                }
            }

            _loadedFrontLayer = frontLayer;
            _loadedBackLayer = backLayer;

            LogService.Info(
                $"DComp overlay layers switched in place for '{character.Name}': " +
                $"front={frontLayer}, back={backLayer}, c6Loaded={_hasC6}, " +
                $"mindscapeLoaded={_mindscapeSrv is not null}.");
            return true;
        }
        catch (Exception exception)
        {
            Fail("SetLayers", exception);
            return false;
        }
    }

    /// <summary>
    /// Decodes and uploads the C6 sprite on demand, replacing the 1x1
    /// placeholder left by <see cref="EnsureTextures"/>. Returns false when the
    /// artwork is missing; the placeholder then keeps the overlay renderable.
    /// </summary>
    private bool EnsureC6Texture(CharacterEntry character, PreloadedAssets? preloaded)
    {
        var c6Path = NormalizePathOrNull(character.C6ImagePath);
        if (c6Path is null)
        {
            LogService.Warn(
                $"C6 layer for '{character.Name}': image-c6.png is not configured.");
            return false;
        }

        if (!TryDecodeLayer(
                character.Name,
                "image-c6.png",
                c6Path,
                preloaded,
                out var pixels,
                out var width,
                out var height)
            || pixels is null)
        {
            LogService.Warn(
                $"C6 layer for '{character.Name}': image-c6.png could not be loaded; " +
                "the reveal will fall back to the other layer.");
            return false;
        }

        var texture = CreateImmutableTexture(width, height, pixels, out var srv);
        TryRelease(_c6Srv, "c6 shader resource view");
        TryRelease(_c6Texture, "c6 texture");
        _c6Texture = texture;
        _c6Srv = srv;
        _hasC6 = true;
        _c6WidthPx = width;
        _c6HeightPx = height;
        _c6LoadedPath = c6Path;
        return true;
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

    private bool EnsureDevice(MonitorInfo monitor)
    {
        var desiredLuid = monitor.AdapterLuid;
        if (_device is not null && _context is not null)
        {
            if (IsAdapterDeviceReusable(desiredLuid, _deviceRequestedLuid, _deviceAdapterLuid))
            {
                return true;
            }

            LogService.Info(
                $"DComp overlay adapter changed on {monitor.DeviceName}: " +
                $"device=0x{_deviceAdapterLuid:X}, monitor=0x{desiredLuid:X}; " +
                "recreating the D3D11 device.");
            ReleaseGraphics();
        }

        var featureLevels = new[]
        {
            FeatureLevel.Level_11_1,
            FeatureLevel.Level_11_0,
        };

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDXGIAdapter1? matchedAdapter = null;
        var matchedAdapterLuid = 0L;
        var featureLevel = FeatureLevel.Level_11_0;
        var result = default(Result);

        try
        {
            matchedAdapter = FindAdapterForMonitor(monitor, out matchedAdapterLuid);
            result = CreateDevice(
                matchedAdapter,
                featureLevels,
                out device,
                out featureLevel,
                out context);

            if (result.Failure)
            {
                LogService.Warn(
                    $"DComp overlay D3D11 creation with 11_1/11_0 failed: " +
                    $"adapter={(matchedAdapter is null ? "default" : "monitor")}, " +
                    $"HRESULT=0x{result.Code:X8} ({result.Description}); retrying 11_0.");
                device?.Dispose();
                context?.Dispose();
                device = null;
                context = null;

                result = CreateDevice(
                    matchedAdapter,
                    new[] { FeatureLevel.Level_11_0 },
                    out device,
                    out featureLevel,
                    out context);
            }

            if (result.Failure && matchedAdapter is not null)
            {
                LogService.Warn(
                    $"DComp overlay adapter-pinned D3D11 creation failed: " +
                    $"HRESULT=0x{result.Code:X8} ({result.Description}); " +
                    "falling back to the default adapter.");
                device?.Dispose();
                context?.Dispose();
                device = null;
                context = null;
                matchedAdapterLuid = 0;

                result = CreateDevice(
                    null,
                    featureLevels,
                    out device,
                    out featureLevel,
                    out context);

                if (result.Failure)
                {
                    device?.Dispose();
                    context?.Dispose();
                    device = null;
                    context = null;
                    result = CreateDevice(
                        null,
                        new[] { FeatureLevel.Level_11_0 },
                        out device,
                        out featureLevel,
                        out context);
                }
            }
        }
        finally
        {
            // D3D11CreateDevice holds its own reference; the lookup reference
            // is not needed after creation.
            TryRelease(matchedAdapter, "matched DXGI adapter");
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
        _deviceAdapterLuid = matchedAdapterLuid;
        LogService.Info(
            $"DComp overlay D3D11 device: featureLevel={featureLevel}, " +
            $"BgraSupport, adapterLuid=0x{_deviceAdapterLuid:X}.");

        try
        {
            _dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = _dxgiDevice.GetAdapter();
            _factory = adapter.GetParent<IDXGIFactory2>();

            var description = adapter.Description;
            _deviceAdapterLuid = ToLuid64(description.Luid);
            _deviceRequestedLuid = desiredLuid != 0 ? desiredLuid : _deviceAdapterLuid;
            LogService.Info(
                $"DComp overlay adapter: {description.Description}, " +
                $"VendorId=0x{description.VendorId:X4}, DeviceId=0x{description.DeviceId:X4}, " +
                $"luid=0x{_deviceAdapterLuid:X}.");
        }
        catch (Exception exception)
        {
            Fail("Query DXGI device/adapter", exception);
            return false;
        }

        return true;
    }

    private static Result CreateDevice(
        IDXGIAdapter1? adapter,
        FeatureLevel[] featureLevels,
        out ID3D11Device? device,
        out FeatureLevel featureLevel,
        out ID3D11DeviceContext? context)
    {
        // A non-null adapter requires DriverType.Unknown; DriverType.Hardware
        // is only valid for the default adapter.
        return D3D11.D3D11CreateDevice(
            adapter,
            adapter is null ? DriverType.Hardware : DriverType.Unknown,
            DeviceCreationFlags.BgraSupport,
            featureLevels,
            out device,
            out featureLevel,
            out context);
    }

    /// <summary>
    /// Finds the DXGI adapter whose output drives <paramref name="monitor"/>.
    /// Matching prefers the Win32 monitor handle and falls back to the GDI
    /// device name. Returns null when no output matches.
    /// </summary>
    private static IDXGIAdapter1? FindAdapterForMonitor(
        MonitorInfo monitor,
        out long adapterLuid)
    {
        adapterLuid = 0;
        IDXGIFactory1? factory = null;

        try
        {
            factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            if (factory is null)
            {
                return null;
            }

            for (uint adapterIndex = 0; adapterIndex < 64; adapterIndex++)
            {
                if (factory.EnumAdapters1(adapterIndex, out var adapter).Failure
                    || adapter is null)
                {
                    return null;
                }

                var matched = false;
                try
                {
                    for (uint outputIndex = 0; outputIndex < 64; outputIndex++)
                    {
                        if (adapter.EnumOutputs(outputIndex, out var output).Failure
                            || output is null)
                        {
                            break;
                        }

                        try
                        {
                            var outputDescription = output.Description;
                            if (MatchesMonitorOutput(
                                    monitor,
                                    outputDescription.Monitor,
                                    outputDescription.DeviceName))
                            {
                                matched = true;
                            }
                        }
                        finally
                        {
                            output.Dispose();
                        }

                        if (matched)
                        {
                            break;
                        }
                    }
                }
                catch
                {
                    adapter.Dispose();
                    throw;
                }

                if (!matched)
                {
                    adapter.Dispose();
                    continue;
                }

                try
                {
                    adapterLuid = ToLuid64(adapter.Description.Luid);
                }
                catch
                {
                    // The adapter matched but its description could not be read;
                    // release the lookup reference before propagating.
                    adapter.Dispose();
                    throw;
                }

                return adapter;
            }
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"DComp overlay DXGI adapter lookup failed for {monitor.DeviceName}: " +
                $"{exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            TryRelease(factory, "DXGI factory during adapter lookup");
        }

        return null;
    }

    internal static bool IsAdapterDeviceReusable(
        long desiredLuid,
        long deviceRequestedLuid,
        long deviceAdapterLuid) =>
        desiredLuid == 0
        || deviceRequestedLuid == desiredLuid
        || deviceAdapterLuid == desiredLuid;

    internal static bool MatchesMonitorOutput(
        MonitorInfo monitor,
        nint outputMonitor,
        string? outputDeviceName) =>
        (monitor.HMonitor != 0 && outputMonitor == monitor.HMonitor)
        || string.Equals(
            outputDeviceName,
            monitor.DeviceName,
            StringComparison.OrdinalIgnoreCase);

    internal static long ToLuid64(Vortice.Luid luid) =>
        ((long)unchecked((int)luid.HighPart) << 32) | luid.LowPart;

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

    /// <summary>
    /// Mirrors the shader's sprite selection so the reference sprite rect
    /// always comes from a layer that will actually be sampled. Shared by the
    /// initial texture upload and the in-place layer switch.
    /// </summary>
    private (int Width, int Height, string Layer) UpdateSpriteReferenceRect(string characterName)
    {
        bool HasSprite(LayerVariant layer) => layer switch
        {
            LayerVariant.C0 => _hasC0,
            LayerVariant.C3 => _hasC3,
            LayerVariant.C6 => _hasC6,
            _ => false,
        };

        (int Width, int Height) SizeOf(LayerVariant layer) => layer switch
        {
            LayerVariant.C0 => (_c0WidthPx, _c0HeightPx),
            LayerVariant.C3 => (_c3WidthPx, _c3HeightPx),
            _ => (_c6WidthPx, _c6HeightPx),
        };

        string LabelOf(LayerVariant layer) => layer switch
        {
            LayerVariant.C0 => "image-c0",
            LayerVariant.C3 => "image-c3",
            _ => "image-c6",
        };

        // A missing Front sprite (C3 or C6) falls back with the same
        // C0 -> C3 -> C6 priority as the shader.
        var frontSpriteLayer = _frontLayer;
        if (!HasSprite(frontSpriteLayer))
        {
            frontSpriteLayer = HasSprite(LayerVariant.C0)
                ? LayerVariant.C0
                : HasSprite(LayerVariant.C3)
                    ? LayerVariant.C3
                    : LayerVariant.C6;
        }

        var backSpriteLayer = _backLayer;
        if (!HasSprite(frontSpriteLayer) && !HasSprite(backSpriteLayer))
        {
            var fallbackLayer = HasSprite(LayerVariant.C0)
                ? LayerVariant.C0
                : HasSprite(LayerVariant.C3)
                    ? LayerVariant.C3
                    : LayerVariant.C6;
            frontSpriteLayer = fallbackLayer;
            backSpriteLayer = fallbackLayer;
        }

        // The sprite rect comes from the first loaded layer in display
        // priority so a missing Front sprite does not disable a valid Back
        // layer: front -> back -> C0 -> C3 -> C6.
        var referenceWidth = 0;
        var referenceHeight = 0;
        var referenceLayer = "(none)";

        if (HasSprite(frontSpriteLayer))
        {
            (referenceWidth, referenceHeight) = SizeOf(frontSpriteLayer);
            referenceLayer = LabelOf(frontSpriteLayer);
        }
        else if (HasSprite(backSpriteLayer))
        {
            (referenceWidth, referenceHeight) = SizeOf(backSpriteLayer);
            referenceLayer = LabelOf(backSpriteLayer);
        }
        else if (_hasC0)
        {
            (referenceWidth, referenceHeight) = (_c0WidthPx, _c0HeightPx);
            referenceLayer = "image-c0";
        }
        else if (_hasC3)
        {
            (referenceWidth, referenceHeight) = (_c3WidthPx, _c3HeightPx);
            referenceLayer = "image-c3";
        }
        else if (_hasC6)
        {
            (referenceWidth, referenceHeight) = (_c6WidthPx, _c6HeightPx);
            referenceLayer = "image-c6";
        }

        if (referenceWidth > 0 && referenceHeight > 0)
        {
            _spriteTexW = referenceWidth;
            _spriteTexH = referenceHeight;
            _hasCharacter = true;
            LogService.Info(
                $"Sprite rect for '{characterName}': {referenceWidth}x{referenceHeight} " +
                $"from {referenceLayer} (front={_frontLayer}, back={_backLayer}).");
        }
        else
        {
            _spriteTexW = 0f;
            _spriteTexH = 0f;
            _hasCharacter = false;
        }

        return (referenceWidth, referenceHeight, referenceLayer);
    }

    private bool EnsureTextures(CharacterEntry character, PreloadedAssets? preloaded)
    {
        var characterImagePath = NormalizePathOrNull(character.BaseImagePath);
        var revealImagePath = NormalizePathOrNull(character.RevealImagePath);
        var c6Path = _c6Path ?? NormalizePathOrNull(character.C6ImagePath);

        if (_characterSrv is not null
            && _revealSrv is not null
            && _c6Srv is not null
            && string.Equals(_characterPath, characterImagePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_revealPath, revealImagePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_c6LoadedPath, c6Path, StringComparison.OrdinalIgnoreCase)
            && _loadedFrontLayer == _frontLayer
            && _loadedBackLayer == _backLayer)
        {
            return true;
        }

        ID3D11Texture2D? newCharacterTexture = null;
        ID3D11ShaderResourceView? newCharacterSrv = null;
        ID3D11Texture2D? newRevealTexture = null;
        ID3D11ShaderResourceView? newRevealSrv = null;
        ID3D11Texture2D? newC6Texture = null;
        ID3D11ShaderResourceView? newC6Srv = null;

        var placeholderPixels = new byte[] { 0, 0, 0, 0 };

        try
        {
            // Every layer is resolved independently; missing or corrupt files
            // are logged and treated as absent so a bad replacement asset
            // cannot fault the whole overlay.
            byte[]? characterPixels = null;
            var characterWidth = 0;
            var characterHeight = 0;
            if (characterImagePath is not null)
            {
                TryDecodeLayer(
                    character.Name,
                    "image-c0.png",
                    characterImagePath,
                    preloaded,
                    out characterPixels,
                    out characterWidth,
                    out characterHeight);
            }

            byte[]? revealPixels = null;
            var revealWidth = 0;
            var revealHeight = 0;
            if (revealImagePath is not null)
            {
                TryDecodeLayer(
                    character.Name,
                    "image-c3.png",
                    revealImagePath,
                    preloaded,
                    out revealPixels,
                    out revealWidth,
                    out revealHeight);
            }

            // image-c6.png is only needed when a C6 layer is selected, or
            // as the last-resort sprite when neither image-c0 nor image-c3
            // could be loaded.
            var wantsC6 = _frontLayer == LayerVariant.C6 || _backLayer == LayerVariant.C6;
            byte[]? c6Pixels = null;
            var c6Width = 0;
            var c6Height = 0;
            if (c6Path is not null && (wantsC6 || (characterPixels is null && revealPixels is null)))
            {
                _ = TryDecodeLayer(
                    character.Name,
                    wantsC6 ? "image-c6.png" : "image-c6.png (fallback)",
                    c6Path,
                    preloaded,
                    out c6Pixels,
                    out c6Width,
                    out c6Height);
                if (wantsC6 && c6Pixels is null)
                {
                    LogService.Warn(
                        $"C6 layer for '{character.Name}': image-c6.png was not found; " +
                        "the inside reveal will fall back to the other layer.");
                }
            }

            var hasC0 = characterPixels is not null;
            var hasC3 = revealPixels is not null;
            var hasC6 = c6Pixels is not null;

            if (characterPixels is not null)
            {
                // All layers share one canvas; upload the sprite in full.
                newCharacterTexture = CreateImmutableTexture(
                    characterWidth,
                    characterHeight,
                    characterPixels,
                    out newCharacterSrv);
            }
            else
            {
                newCharacterTexture = CreateImmutableTexture(
                    1,
                    1,
                    placeholderPixels,
                    out newCharacterSrv);
                LogService.Info(
                    $"Overlay textures: no image-c0.png for '{character.Name}'; " +
                    "using a transparent placeholder.");
            }

            if (revealPixels is not null)
            {
                newRevealTexture = CreateImmutableTexture(
                    revealWidth,
                    revealHeight,
                    revealPixels,
                    out newRevealSrv);
            }
            else
            {
                newRevealTexture = CreateImmutableTexture(
                    1,
                    1,
                    placeholderPixels,
                    out newRevealSrv);
                LogService.Info(
                    $"Overlay textures: no image-c3.png for '{character.Name}'; " +
                    "using a transparent placeholder.");
            }

            if (c6Pixels is not null)
            {
                // image-c6.png is uploaded uncropped; the shader samples
                // every layer with the single reference sprite rect.
                newC6Texture = CreateImmutableTexture(
                    c6Width,
                    c6Height,
                    c6Pixels,
                    out newC6Srv);
            }
            else
            {
                newC6Texture = CreateImmutableTexture(
                    1,
                    1,
                    placeholderPixels,
                    out newC6Srv);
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
            _c6LoadedPath = c6Path;
            _loadedFrontLayer = _frontLayer;
            _loadedBackLayer = _backLayer;
            _hasC0 = hasC0;
            _hasC3 = hasC3;
            _hasC6 = hasC6;
            _c0WidthPx = hasC0 ? characterWidth : 0;
            _c0HeightPx = hasC0 ? characterHeight : 0;
            _c3WidthPx = hasC3 ? revealWidth : 0;
            _c3HeightPx = hasC3 ? revealHeight : 0;
            _c6WidthPx = hasC6 ? c6Width : 0;
            _c6HeightPx = hasC6 ? c6Height : 0;

            var (referenceWidth, referenceHeight, referenceLayer) =
                UpdateSpriteReferenceRect(character.Name);

            if (referenceWidth > 0 && referenceHeight > 0)
            {
                WarnIfMisaligned(
                    character.Name,
                    "image-c3",
                    revealPixels,
                    revealWidth,
                    revealHeight,
                    referenceLayer,
                    referenceWidth,
                    referenceHeight);
                WarnIfMisaligned(
                    character.Name,
                    "image-c6",
                    c6Pixels,
                    c6Width,
                    c6Height,
                    referenceLayer,
                    referenceWidth,
                    referenceHeight);
                WarnIfMisaligned(
                    character.Name,
                    "image-c0",
                    characterPixels,
                    characterWidth,
                    characterHeight,
                    referenceLayer,
                    referenceWidth,
                    referenceHeight);
            }

            LogService.Info(
                $"DComp textures loaded for '{character.Name}': " +
                $"front={_frontLayer}, back={_backLayer}, " +
                $"character={characterImagePath ?? "(none)"}, " +
                $"reveal={revealImagePath ?? "(none)"}, " +
                $"c6={c6Path ?? "(none)"}.");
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

    /// <summary>
    /// Decodes one artwork layer defensively. A missing file or a corrupt image
    /// is logged and treated as absent instead of faulting the whole overlay, so
    /// one bad replacement asset cannot blank every monitor.
    /// </summary>
    private static bool TryDecodeLayer(
        string characterName,
        string layerLabel,
        string path,
        PreloadedAssets? preloaded,
        out byte[]? pixels,
        out int width,
        out int height)
    {
        pixels = null;
        width = 0;
        height = 0;

        try
        {
            if (!File.Exists(path))
            {
                LogService.Warn(
                    $"Overlay textures for '{characterName}': {layerLabel} was not found at " +
                    $"{path}; treating it as absent.");
                return false;
            }

            var decoded = LoadDecodedImage(path, preloaded);
            if (decoded.Pixels is null
                || decoded.Pixels.Length == 0
                || decoded.Width <= 0
                || decoded.Height <= 0)
            {
                LogService.Warn(
                    $"Overlay textures for '{characterName}': {layerLabel} decoded to an " +
                    "empty image; treating it as absent.");
                return false;
            }

            pixels = decoded.Pixels;
            width = decoded.Width;
            height = decoded.Height;
            return true;
        }
        catch (Exception exception)
        {
            LogService.Warn(
                $"Overlay textures for '{characterName}': {layerLabel} could not be decoded " +
                $"({exception.GetType().Name}: {exception.Message}); treating it as absent.");
            return false;
        }
    }

    private static void WarnIfMisaligned(
        string characterName,
        string layerName,
        byte[]? pixels,
        int width,
        int height,
        string referenceLayer,
        int referenceWidth,
        int referenceHeight)
    {
        if (pixels is null
            || (width == referenceWidth && height == referenceHeight)
            || string.Equals(layerName, referenceLayer, StringComparison.Ordinal))
        {
            return;
        }

        LogService.Warn(
            $"Sprite alignment for '{characterName}': {layerName} is " +
            $"{width}x{height} but {referenceLayer} is " +
            $"{referenceWidth}x{referenceHeight}; using {referenceLayer}'s sprite rect.");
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

    private static bool IsMissingPath(string? path)
    {
        var normalized = NormalizePathOrNull(path);
        if (normalized is null)
        {
            return true;
        }

        try
        {
            return !File.Exists(normalized);
        }
        catch
        {
            return true;
        }
    }

    private void EnsureTextOverlay(
        CharacterEntry character,
        PreloadedAssets? preloaded,
        CharacterOverlayConfig.SharedOverlayConfig? sharedOverride = null)
    {
        try
        {
            var directory = character.FolderPath;
            _ = CharacterOverlayConfig.TryLoad(
                directory,
                character.Name,
                out var config,
                out var configWarning,
                sharedOverride);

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
            _backgroundEnabled = config.Enabled && config.Background;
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
                _frontLayer,
                _backLayer,
                config,
                out var mindscapePath,
                out var backgroundPath);

            // C6 mindscape keeps the previous behavior: it loads whenever the
            // overlay is enabled and either layer is C6.
            var wantsMindscape = config.Enabled
                && (_frontLayer == LayerVariant.C6 || _backLayer == LayerVariant.C6);
            if (wantsMindscape)
            {
                var version = Math.Clamp(config.BackgroundVersion, 1, 3);
                if (mindscapePath is not null
                    && EnsureMindscapeTextureFromPath(mindscapePath, preloaded))
                {
                    // Loaded; the C6 layer samples it from t8.
                }
                else
                {
                    LogService.Warn(
                        $"C6 layer for '{character.Name}': " +
                        $"backgrounds/mindscape_v{version}.png was not found or " +
                        "could not be loaded; the C6 background will fall back to C0.");
                    ReleaseMindscapeTexture();
                }
            }
            else
            {
                ReleaseMindscapeTexture();
            }

            if (backgroundPath is not null)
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
            ReleaseMindscapeTexture();
            ReleaseTextResources();
            RepositionTextRects();
            _textReloadPending = false;
        }
    }

    internal readonly record struct AssetRequest(
        CharacterEntry Character,
        LayerVariant FrontLayer,
        LayerVariant BackLayer);

    /// <summary>
    /// Resolves every image file that an overlay may need for the given
    /// character/layer selection. Build and preload share these helpers so
    /// their resolved paths cannot drift.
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

        // image-c0 is always preloaded: even with Front=C6 it is the first
        // fallback when image-c6.png is missing, which keeps the shader
        // and EnsureTextures sampling the same layer.
        Add(character.BaseImagePath);
        Add(character.RevealImagePath);

        // image-c6 is needed when either layer is C6. It is also the
        // last-resort sprite when neither image-c0 nor image-c3 is available
        // (see EnsureTextures), so preload it in that case too.
        var wantsC6 = request.FrontLayer == LayerVariant.C6
            || request.BackLayer == LayerVariant.C6;
        var c6Fallback = !wantsC6
            && IsMissingPath(character.BaseImagePath)
            && IsMissingPath(character.RevealImagePath);

        if (wantsC6 || c6Fallback)
        {
            try
            {
                var c6Path = NormalizePathOrNull(character.C6ImagePath);
                if (c6Path is not null && File.Exists(c6Path))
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
            request.FrontLayer,
            request.BackLayer,
            config,
            out var mindscapePath,
            out var backgroundPath);
        Add(mindscapePath);
        Add(backgroundPath);
        return paths;
    }

    private static void ResolveBackgroundPaths(
        CharacterEntry character,
        LayerVariant frontLayer,
        LayerVariant backLayer,
        CharacterOverlayConfig config,
        out string? mindscapePath,
        out string? backgroundPath)
    {
        mindscapePath = null;
        backgroundPath = null;

        if (config.Enabled
            && (frontLayer == LayerVariant.C6 || backLayer == LayerVariant.C6))
        {
            var version = Math.Clamp(config.BackgroundVersion, 1, 3);
            mindscapePath = NormalizePathOrNull(
                ResolveMindscapePath(character.FolderPath, version));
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

    private bool EnsureMindscapeTextureFromPath(
        string resolved,
        PreloadedAssets? preloaded)
    {
        if (_mindscapeSrv is not null
            && string.Equals(
                _mindscapeTexturePath,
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
            ReleaseMindscapeTexture();
            _mindscapeTexture = texture;
            _mindscapeSrv = srv;
            _mindscapeTexturePath = resolved;
            _mindscapeTexW = textureWidth;
            _mindscapeTexH = textureHeight;
            LogService.Info($"Mindscape texture loaded: {resolved}");
            return true;
        }
        catch (Exception exception)
        {
            LogService.Error(
                $"Mindscape texture load failed for {resolved}: " +
                $"{exception.GetType().Name}: {exception.Message}");
            ReleaseMindscapeTexture();
            return false;
        }
    }

    private void ReleaseMindscapeTexture()
    {
        TryRelease(_mindscapeSrv, "mindscape shader resource view");
        _mindscapeSrv = null;
        TryRelease(_mindscapeTexture, "mindscape texture");
        _mindscapeTexture = null;
        _mindscapeTexturePath = null;
        _mindscapeTexW = 0f;
        _mindscapeTexH = 0f;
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
    /// Correct for every overlay in a healthy stack, not just the topmost one.
    /// The overlay must be a child of the DefView host (Progman on Windows 11
    /// 24H2+, the top-level WorkerW on classic builds), below DefView in both
    /// index order and the upward sibling walk, and above WorkerW when WorkerW is
    /// a sibling in the same host.
    /// </summary>
    internal static bool IsInDesktopStack(
        IntPtr hwnd,
        IntPtr progman,
        IntPtr defView,
        IntPtr workerW,
        IntPtr defViewHost = default)
    {
        if (hwnd == IntPtr.Zero
            || progman == IntPtr.Zero
            || defView == IntPtr.Zero
            || !NativeMethods.IsWindow(hwnd)
            || !NativeMethods.IsWindow(progman)
            || !NativeMethods.IsWindow(defView))
        {
            return false;
        }

        var expectedHost = ResolveExpectedHost(progman, workerW, defViewHost);
        if (expectedHost == IntPtr.Zero || !NativeMethods.IsWindow(expectedHost))
        {
            return false;
        }

        // The overlays are WS_POPUP windows reparented with SetParent, so
        // GetParent returns 0 even though GetAncestor(GA_PARENT) resolves to
        // the host. Accept either form, but never a different parent.
        var parent = NativeMethods.GetParent(hwnd);
        if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_PARENT) != expectedHost
            || (parent != expectedHost && parent != IntPtr.Zero))
        {
            return false;
        }

        var selfIndex = -1;
        var defIndex = -1;
        var workerIndex = -1;
        var current = NativeMethods.GetWindow(expectedHost, NativeMethods.GW_CHILD);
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
            else if (workerW != IntPtr.Zero && current == workerW)
            {
                workerIndex = index;
            }

            current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDNEXT);
            index++;
        }

        if (workerW == IntPtr.Zero)
        {
            // Progman fallback: no WorkerW exists, so only the DefView side of
            // the stack can be verified.
            return IsDesktopStackOrderValid(
                    selfIndex,
                    defIndex,
                    workerIndex,
                    hasWorkerW: false,
                    workerWIsProgmanChild: false)
                && WalkUpToDefView(hwnd, defView, IntPtr.Zero);
        }

        if (!NativeMethods.IsWindow(workerW))
        {
            return false;
        }

        // A WorkerW that is not a child of the expected host is the classic
        // top-level WorkerW (or a Win11 top-level sibling). Its position in the
        // top-level z-order must still be below the host, or the overlay cannot
        // be reliably behind the icons.
        var workerWIsHostChild = NativeMethods.GetParent(workerW) == expectedHost;
        var topLevelOrderOk = workerWIsHostChild
            || IsTopLevelOrderedAbove(expectedHost, workerW);
        if (!IsDesktopStackOrderValid(
                selfIndex,
                defIndex,
                workerIndex,
                hasWorkerW: true,
                workerWIsProgmanChild: workerWIsHostChild,
                topLevelOrderOk: topLevelOrderOk))
        {
            return false;
        }

        return WalkUpToDefView(
            hwnd,
            defView,
            workerWIsHostChild ? workerW : IntPtr.Zero);
    }

    /// <summary>
    /// The window the overlay must be parented to: the DefView host when
    /// discovered (Progman on Windows 11, a top-level WorkerW on classic
    /// builds), otherwise Progman.
    /// </summary>
    internal static IntPtr ResolveExpectedHost(
        IntPtr progman,
        IntPtr workerW,
        IntPtr defViewHost)
    {
        if (defViewHost != IntPtr.Zero)
        {
            return defViewHost;
        }

        return workerW != IntPtr.Zero && NativeMethods.GetParent(workerW) != progman
            ? workerW
            : progman;
    }

    /// <summary>
    /// True when <paramref name="above"/> precedes <paramref name="below"/> in
    /// the top-level z-order (Enum top-level walk via GetTopWindow +
    /// GW_HWNDNEXT). Equal handles are trivially ordered.
    /// </summary>
    internal static bool IsTopLevelOrderedAbove(IntPtr above, IntPtr below)
    {
        if (above == IntPtr.Zero || below == IntPtr.Zero)
        {
            return false;
        }

        if (above == below)
        {
            return true;
        }

        var current = NativeMethods.GetTopWindow(IntPtr.Zero);
        var steps = 0;
        while (current != IntPtr.Zero && steps < 4096)
        {
            if (current == above)
            {
                return true;
            }

            if (current == below)
            {
                return false;
            }

            current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDNEXT);
            steps++;
        }

        return false;
    }

    internal static bool IsDesktopStackOrderValid(
        int selfIndex,
        int defIndex,
        int workerIndex,
        bool hasWorkerW,
        bool workerWIsProgmanChild,
        bool topLevelOrderOk = true)
    {
        if (selfIndex < 0 || defIndex < 0 || selfIndex <= defIndex)
        {
            return false;
        }

        if (!topLevelOrderOk)
        {
            return false;
        }

        if (!hasWorkerW || !workerWIsProgmanChild)
        {
            return true;
        }

        return workerIndex >= 0 && selfIndex < workerIndex;
    }

    /// <summary>
    /// Walks up (GW_HWNDPREV) and requires DefView to be reached before
    /// <paramref name="stopBefore"/> (when non-zero). Running off the sibling
    /// list is a failure.
    /// </summary>
    private static bool WalkUpToDefView(
        IntPtr hwnd,
        IntPtr defView,
        IntPtr stopBefore)
    {
        var cursor = NativeMethods.GetWindow(hwnd, NativeMethods.GW_HWNDPREV);
        var steps = 0;
        while (cursor != IntPtr.Zero && steps < 4096)
        {
            if (cursor == stopBefore)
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

    internal bool RehostUnderDefView(IntPtr host, IntPtr defView)
    {
        if (_hwnd == IntPtr.Zero
            || _monitor is null
            || host == IntPtr.Zero
            || defView == IntPtr.Zero)
        {
            return false;
        }

        return InsertUnderDefView(host, defView, _monitor);
    }

    internal bool HostInDesktop(
        WorkerWDiscovery discovery,
        MonitorInfo monitor)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return false;
        }

        var expectedHost = ResolveExpectedHost(
            discovery.Progman,
            discovery.WorkerW,
            discovery.DefViewHost);

        if (expectedHost == IntPtr.Zero
            || discovery.DefViewChild == IntPtr.Zero
            || !NativeMethods.IsWindow(expectedHost)
            || !NativeMethods.IsWindow(discovery.DefViewChild))
        {
            LogService.Error(
                $"DComp overlay hosting failed: host=0x{expectedHost.ToInt64():X}, " +
                $"Progman=0x{discovery.Progman.ToInt64():X}, " +
                $"DefView=0x{discovery.DefViewChild.ToInt64():X}.");
            _faulted = true;
            return false;
        }

        if (!InsertUnderDefView(expectedHost, discovery.DefViewChild, monitor))
        {
            LogService.Error("DComp overlay hosting verification failed.");
            _faulted = true;
            return false;
        }

        LogService.Info(
            $"DComp overlay hosted below DefView on {monitor.DeviceName} {monitor.Bounds} " +
            $"(host=0x{expectedHost.ToInt64():X}).");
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
        IntPtr host,
        IntPtr defView,
        MonitorInfo monitor)
    {
        var origin = new NativeMethods.POINT();
        var clientOk = NativeMethods.ClientToScreen(host, ref origin);
        var childX = monitor.Bounds.Left - origin.X;
        var childY = monitor.Bounds.Top - origin.Y;

        var previousParent = NativeMethods.GetParent(_hwnd);
        var alreadyParented = previousParent == host
            && NativeMethods.GetAncestor(_hwnd, NativeMethods.GA_PARENT) == host;
        var parentError = 0;
        if (!alreadyParented)
        {
            previousParent = NativeMethods.SetParent(_hwnd, host);
            parentError = Marshal.GetLastWin32Error();
        }

        var ancestor = NativeMethods.GetAncestor(_hwnd, NativeMethods.GA_PARENT);
        var parentOk = ancestor == host;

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
        var visible = NativeMethods.IsWindowVisible(_hwnd);
        var ordered = IsOrderedBelowDefView(host, defView, _hwnd);
        LogService.Info(
            $"DComp desktop hosting: parent=0x{ancestor.ToInt64():X} (prev=0x{previousParent.ToInt64():X}, " +
            $"err={parentError}), parentOk={parentOk}, clientOk={clientOk}, " +
            $"clientOrigin=({origin.X},{origin.Y}), child=({childX},{childY}), " +
            $"setWindowPos={positioned}, rectOk={rectOk}, visible={visible}, ordered={ordered}, actual=" +
            $"({actual.Left},{actual.Top}) {actual.Width}x{actual.Height}, " +
            $"zPrev={GetClassName(above)}, zNext={GetClassName(below)}.");

        return parentOk && positioned && rectOk && visible && ordered;
    }

    /// <summary>
    /// True when <paramref name="hwnd"/> is a direct child of the DefView host
    /// below <paramref name="defView"/> in both index order and the upward
    /// sibling walk. Checking the actual child list (not just the last
    /// SetWindowPos result) is what keeps the overlay from silently landing
    /// above the icons.
    /// </summary>
    private static bool IsOrderedBelowDefView(
        IntPtr host,
        IntPtr defView,
        IntPtr hwnd)
    {
        if (host == IntPtr.Zero || defView == IntPtr.Zero || hwnd == IntPtr.Zero)
        {
            return false;
        }

        var selfIndex = -1;
        var defIndex = -1;
        var current = NativeMethods.GetWindow(host, NativeMethods.GW_CHILD);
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

            current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDNEXT);
            index++;
        }

        return selfIndex >= 0
            && defIndex >= 0
            && selfIndex > defIndex
            && WalkUpToDefView(hwnd, defView, IntPtr.Zero);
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
        _hasC0 = false;
        _c0WidthPx = 0;
        _c0HeightPx = 0;

        TryRelease(_revealSrv, "reveal shader resource view");
        _revealSrv = null;
        TryRelease(_revealTexture, "reveal texture");
        _revealTexture = null;
        _revealPath = null;

        TryRelease(_c6Srv, "c6 shader resource view");
        _c6Srv = null;
        TryRelease(_c6Texture, "c6 texture");
        _c6Texture = null;
        _c6Path = null;
        _hasC3 = false;
        _c3WidthPx = 0;
        _c3HeightPx = 0;
        _hasC6 = false;
        _c6WidthPx = 0;
        _c6HeightPx = 0;
        _c6LoadedPath = null;
        _loadedFrontLayer = AppConfig.DefaultFrontLayer;
        _loadedBackLayer = AppConfig.DefaultBackLayer;
        _frontLayer = AppConfig.DefaultFrontLayer;
        _backLayer = AppConfig.DefaultBackLayer;

        ReleaseBackgroundTexture();
        ReleaseMindscapeTexture();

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
        _deviceAdapterLuid = 0;
        _deviceRequestedLuid = 0;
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
