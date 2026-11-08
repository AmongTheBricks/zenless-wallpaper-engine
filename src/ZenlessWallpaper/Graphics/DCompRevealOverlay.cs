using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    internal const int ConstantBufferBytes = 192;
    internal const int ConstantFloatCount = 48;
    private const double TextReferenceHeightPx = 1080.0;
    private const double TextEdgeOverscanRefPx = 2.0;

    private static readonly object ClassGate = new();
    private static NativeMethods.WndProc? _wndProc;
    private static bool _classRegistered;
    private static IntPtr _moduleHandle;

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

    private ID3D11Texture2D? _baseTexture;
    private ID3D11ShaderResourceView? _baseSrv;
    private string? _basePath;
    private ID3D11Texture2D? _revealTexture;
    private ID3D11ShaderResourceView? _revealSrv;
    private string? _revealPath;
    private ID3D11Texture2D? _backgroundTexture;
    private ID3D11ShaderResourceView? _backgroundSrv;
    private string? _backgroundTexturePath;

    private ID3D11Texture2D? _nameTexture;
    private ID3D11ShaderResourceView? _nameSrv;
    private ID3D11Texture2D? _factionAltTexture;
    private ID3D11ShaderResourceView? _factionAltSrv;
    private ID3D11Texture2D? _factionMainTexture;
    private ID3D11ShaderResourceView? _factionMainSrv;
    private ID3D11Texture2D? _dummyTexture;
    private ID3D11ShaderResourceView? _dummySrv;
    private string? _textKey;
    private double _textRasterScale;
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
        double radiusDips)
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

            if (!EnsureTextures(character))
            {
                return false;
            }

            EnsureTextOverlay(character);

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

    public bool Render(float centerLocalXPx, float centerLocalYPx, float opacity01)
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
            var monitorScale = _monitor is null ? 1.0 : _monitor.DpiX / 96.0;
            var metricsSet = _radiusPx > 0f;

            _constants[0] = centerLocalXPx;
            _constants[1] = centerLocalYPx;
            _constants[2] = _width;
            _constants[3] = _height;
            _constants[4] = metricsSet ? _radiusPx : (float)(_radiusDips * monitorScale);
            _constants[5] = metricsSet ? _featherPx : (float)(DefaultEdgeBlurDips * monitorScale);
            _constants[6] = Math.Clamp(opacity01, 0f, 1f);
            _constants[7] = 0.0f;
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
            _constants[23] = _backgroundMode == 3 && _backgroundSrv is not null ? 1f : 0f;
            _constants[24] = Math.Max(0f, _backgroundBlurPx);
            _constants[25] = 0f;
            _constants[26] = 0f;
            _constants[27] = 0f;
            WriteColor(_constants, 28, _bgGradTlArgb);
            WriteColor(_constants, 32, _bgGradTrArgb);
            WriteColor(_constants, 36, _bgGradBlArgb);
            WriteColor(_constants, 40, _bgGradBrArgb);
            _constants[44] = _backgroundMode;
            _constants[45] = 0f;
            _constants[46] = 0f;
            _constants[47] = 0f;

            var mapped = _context.Map(
                _constantBuffer!,
                MapMode.WriteDiscard,
                Vortice.Direct3D11.MapFlags.None);
            Marshal.Copy(_constants, 0, mapped.DataPointer, _constants.Length);
            _context.Unmap(_constantBuffer!);

            _context.OMSetRenderTargets(1, _rtvArray, null);
            _context.RSSetViewport(new Viewport(0, 0, _width, _height, 0.0f, 1.0f));
            _context.ClearRenderTargetView(_rtv!, new Color4(0.0f, 0.0f, 0.0f, 1.0f));

            _context.VSSetShader(_vertexShader!);
            _context.PSSetShader(_pixelShader!);
            _context.PSSetConstantBuffer(0, _constantBuffer!);
            _context.PSSetShaderResource(0, _baseSrv!);
            _context.PSSetShaderResource(1, _revealSrv!);
            // The dummy keeps a valid SRV bound when a line is absent; the
            // shader never samples it because the matching rect has zero size.
            _context.PSSetShaderResource(2, _nameSrv ?? _dummySrv ?? _baseSrv!);
            _context.PSSetShaderResource(3, _factionAltSrv ?? _dummySrv ?? _baseSrv!);
            _context.PSSetShaderResource(4, _factionMainSrv ?? _dummySrv ?? _baseSrv!);
            _context.PSSetShaderResource(5, _backgroundSrv ?? _dummySrv ?? _baseSrv!);
            _context.PSSetSampler(0, _sampler!);
            _context.RSSetState(_rasterizer!);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.Draw(3, 0);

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
            var vsBytes = Compiler.Compile(
                RevealShader.Source,
                "VSMain",
                "zenless-dcomp-overlay.hlsl",
                "vs_5_0");
            var psBytes = Compiler.Compile(
                RevealShader.Source,
                "PS",
                "zenless-dcomp-overlay.hlsl",
                "ps_5_0");

            _vertexShader = _device!.CreateVertexShader(vsBytes.Span, null);
            _pixelShader = _device.CreatePixelShader(psBytes.Span, null);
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
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None,
            };

            _swapChain = _factory!.CreateSwapChainForComposition(_device!, description);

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
                "2 buffers, FlipSequential, AlphaMode.Ignore (opaque shader output).");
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

    private bool EnsureTextures(CharacterEntry character)
    {
        if (_baseSrv is not null
            && _revealSrv is not null
            && string.Equals(_basePath, character.BaseImagePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(_revealPath, character.RevealImagePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ID3D11Texture2D? newBaseTexture = null;
        ID3D11ShaderResourceView? newBaseSrv = null;
        ID3D11Texture2D? newRevealTexture = null;
        ID3D11ShaderResourceView? newRevealSrv = null;

        try
        {
            newBaseTexture = LoadTexture(character.BaseImagePath, out newBaseSrv);
            newRevealTexture = LoadTexture(character.RevealImagePath, out newRevealSrv);

            _baseSrv?.Dispose();
            _baseTexture?.Dispose();
            _revealSrv?.Dispose();
            _revealTexture?.Dispose();

            _baseTexture = newBaseTexture;
            _baseSrv = newBaseSrv;
            _basePath = character.BaseImagePath;
            _revealTexture = newRevealTexture;
            _revealSrv = newRevealSrv;
            _revealPath = character.RevealImagePath;

            LogService.Info(
                $"DComp textures loaded for '{character.Name}': " +
                $"base={character.BaseImagePath}, reveal={character.RevealImagePath}.");
            return true;
        }
        catch (Exception exception)
        {
            newBaseSrv?.Dispose();
            newBaseTexture?.Dispose();
            newRevealSrv?.Dispose();
            newRevealTexture?.Dispose();
            Fail("Load base/reveal textures", exception);
            return false;
        }
    }

    private ID3D11Texture2D LoadTexture(
        string path,
        out ID3D11ShaderResourceView srv)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();

        var converted = new FormatConvertedBitmap(
            bitmap,
            PixelFormats.Bgra32,
            null,
            0.0);
        converted.Freeze();

        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"Texture has zero dimensions: {path}");
        }

        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);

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
            srv = _device.CreateShaderResourceView(texture);
            return texture;
        }
        catch
        {
            srv = null!;
            throw;
        }
        finally
        {
            handle.Free();
        }
    }

    private void EnsureTextOverlay(CharacterEntry character)
    {
        try
        {
            var directory = Path.GetDirectoryName(character.BaseImagePath) ?? string.Empty;
            _ = CharacterOverlayConfig.TryLoad(
                directory,
                character.Name,
                out var config,
                out var configWarning);

            if (!string.IsNullOrWhiteSpace(configWarning))
            {
                LogService.Warn(configWarning);
            }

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

            if (config.Enabled && config.Background && config.BackgroundMode == 3)
            {
                EnsureBackgroundTexture(character, config.BackgroundVersion);
            }
            else
            {
                ReleaseBackgroundTexture();
            }

            var textScale = _textScale > 0.0 && double.IsFinite(_textScale)
                ? _textScale
                : 1.0;
            var key = BuildTextKey(directory, config);

            if (!config.Enabled)
            {
                if (!string.Equals(_textKey, key, StringComparison.Ordinal))
                {
                    ReleaseTextResources();
                    _textKey = key;
                    _textRasterScale = textScale;
                }

                RepositionTextRects();
                return;
            }

            var needsRaster = !string.Equals(_textKey, key, StringComparison.Ordinal)
                || Math.Abs(_textRasterScale - textScale) > 0.0001;

            if (needsRaster)
            {
                ReleaseTextResources();

                var nameStrip = TextLineRasterizer.Rasterize(
                    config.Name,
                    config.NameFontSizeDips,
                    textScale,
                    config.FontFamily,
                    config.ColorArgb,
                    config.Color2Argb,
                    config.Color2Argb is not null
                        ? TextGradientMode.Diagonal
                        : TextGradientMode.Solid,
                    config.LetterGapDips,
                    _pxWidth,
                    _pxHeight,
                    TextVerticalAnchor.Bottom,
                    out var nameWarning);
                if (!string.IsNullOrWhiteSpace(nameWarning))
                {
                    LogService.Warn($"Name text for '{character.Name}': {nameWarning}");
                }

                var factionAltStrip = TextLineRasterizer.Rasterize(
                    config.Faction,
                    config.FactionFontSizeDips,
                    textScale,
                    config.FontFamily,
                    config.AltColorArgb ?? config.ColorArgb,
                    config.Alt2Argb,
                    config.AltGradientHorizontal
                        ? TextGradientMode.Horizontal
                        : config.Alt2Argb is not null
                            ? TextGradientMode.Diagonal
                            : TextGradientMode.Solid,
                    config.LetterGapDips,
                    _pxWidth,
                    _pxHeight,
                    TextVerticalAnchor.Top,
                    out var factionAltWarning);
                if (!string.IsNullOrWhiteSpace(factionAltWarning))
                {
                    LogService.Warn(
                        $"Faction alt text for '{character.Name}': {factionAltWarning}");
                }

                var factionMainStrip = TextLineRasterizer.Rasterize(
                    config.Faction,
                    config.FactionFontSizeDips,
                    textScale,
                    config.FontFamily,
                    config.ColorArgb,
                    config.Color2Argb,
                    config.Color2Argb is not null
                        ? TextGradientMode.Diagonal
                        : TextGradientMode.Solid,
                    config.LetterGapDips,
                    _pxWidth,
                    _pxHeight,
                    TextVerticalAnchor.Top,
                    out var factionMainWarning);
                if (!string.IsNullOrWhiteSpace(factionMainWarning))
                {
                    LogService.Warn(
                        $"Faction main text for '{character.Name}': {factionMainWarning}");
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
        }
    }

    private static string? ResolveBackgroundTexturePath(
        CharacterEntry character,
        int version)
    {
        var fileName = $"mindscape_v{version}.png";
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            try
            {
                var candidate = Path.GetFullPath(
                    Path.Combine(directory, "backgrounds", fileName));
                if (seen.Add(candidate))
                {
                    candidates.Add(candidate);
                }
            }
            catch
            {
                // Invalid candidate path; skip it.
            }
        }

        var characterDirectory = Path.GetDirectoryName(character.BaseImagePath);
        var libraryRoot = string.IsNullOrWhiteSpace(characterDirectory)
            ? null
            : Path.GetDirectoryName(characterDirectory);
        var libraryRootParent = string.IsNullOrWhiteSpace(libraryRoot)
            ? null
            : Path.GetDirectoryName(libraryRoot);

        AddCandidate(libraryRootParent);
        AddCandidate(libraryRoot);
        AddCandidate(AppContext.BaseDirectory);
        AddCandidate(Path.Combine(AppContext.BaseDirectory, ".."));
        AddCandidate(Environment.CurrentDirectory);

        try
        {
            DirectoryInfo? current = string.IsNullOrWhiteSpace(characterDirectory)
                ? null
                : new DirectoryInfo(characterDirectory);
            for (var depth = 0; depth < 8 && current is not null; depth++)
            {
                AddCandidate(current.FullName);
                current = current.Parent;
            }
        }
        catch
        {
            // Character-folder ancestor walk is best-effort.
        }

        try
        {
            DirectoryInfo? current = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 5 && current is not null; depth++)
            {
                current = current.Parent;
                if (current is not null)
                {
                    AddCandidate(current.FullName);
                }
            }
        }
        catch
        {
            // Parent walk is best-effort.
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Unreadable candidate; keep looking.
            }
        }

        return null;
    }

    private bool EnsureBackgroundTexture(CharacterEntry character, int version)
    {
        var resolved = ResolveBackgroundTexturePath(character, version);
        if (_backgroundSrv is not null
            && string.Equals(
                _backgroundTexturePath,
                resolved,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (resolved is null)
        {
            LogService.Warn(
                $"Background texture mindscape_v{version}.png was not found; " +
                "using a plain black background.");
            ReleaseBackgroundTexture();
            return false;
        }

        try
        {
            var texture = LoadTexture(resolved, out var srv);
            ReleaseBackgroundTexture();
            _backgroundTexture = texture;
            _backgroundSrv = srv;
            _backgroundTexturePath = resolved;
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
    }

    private static string BuildTextKey(
        string directory,
        CharacterOverlayConfig config)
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
            config.Uppercase ? "1" : "0");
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
        _nameRectX = MathF.Round((_pxWidth - _nameWidthPx) * 0.5f);
        _nameRectY = _pxHeight - _nameHeightPx + overscan + _nameOffsetY;
        _factionRectX = MathF.Round((_pxWidth - _factionWidthPx) * 0.5f);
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
        TryRelease(_baseSrv, "base shader resource view");
        _baseSrv = null;
        TryRelease(_baseTexture, "base texture");
        _baseTexture = null;
        _basePath = null;

        TryRelease(_revealSrv, "reveal shader resource view");
        _revealSrv = null;
        TryRelease(_revealTexture, "reveal texture");
        _revealTexture = null;
        _revealPath = null;

        ReleaseBackgroundTexture();

        ReleaseTextResources();
        TryRelease(_dummySrv, "dummy shader resource view");
        _dummySrv = null;
        TryRelease(_dummyTexture, "dummy texture");
        _dummyTexture = null;

        TryRelease(_visual, "composition visual");
        _visual = null;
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

    private static void WriteColor(float[] constants, int index, uint argb)
    {
        constants[index] = ((argb >> 16) & 0xFF) / 255f;
        constants[index + 1] = ((argb >> 8) & 0xFF) / 255f;
        constants[index + 2] = (argb & 0xFF) / 255f;
        constants[index + 3] = 1f;
    }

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
