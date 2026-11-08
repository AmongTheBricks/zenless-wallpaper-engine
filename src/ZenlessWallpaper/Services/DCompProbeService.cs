using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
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

namespace ZenlessWallpaper.Services;

/// <summary>
/// Hidden DirectComposition swap-chain probe. Creates a raw window but never
/// shows it. Verifies D3D11, shader compilation, composition swap chain,
/// DComp target/visual, and one Present(0,0).
/// </summary>
internal static class DCompProbeService
{
    private const string WindowClassName = "ZenlessWallpaperDCompProbe";
    private const int ProbeWidth = 320;
    private const int ProbeHeight = 200;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static int Run() => Run(hostInProgman: false);

    public static int RunProgman() => Run(hostInProgman: true);

    private static int Run(bool hostInProgman)
    {
        var report = new StringBuilder();
        var allOk = true;
        var probeWidth = ProbeWidth;
        var probeHeight = ProbeHeight;
        MonitorInfo? hostMonitor = null;

        if (hostInProgman)
        {
            var monitors = new MonitorService().GetMonitors();
            hostMonitor = monitors.FirstOrDefault(monitor => monitor.IsPrimary)
                ?? monitors.FirstOrDefault();

            if (hostMonitor is null)
            {
                allOk = false;
                report.AppendLine("Progman host: FAILED, no monitor was enumerated.");
            }
            else
            {
                probeWidth = Math.Max(1, hostMonitor.Bounds.Width);
                probeHeight = Math.Max(1, hostMonitor.Bounds.Height);
            }
        }

        report.AppendLine("Zenless Wallpaper - DirectComposition probe");
        report.AppendLine("===========================================");
        report.AppendLine($"Generated: {DateTimeOffset.Now:O}");
        report.AppendLine($"Process: {Environment.ProcessPath ?? "(unknown)"}");
        report.AppendLine($"PID: {Environment.ProcessId}; session: {TryGetSessionId()}");
        report.AppendLine($"OS: {Environment.OSVersion.VersionString}");
        report.AppendLine($"Framework: {RuntimeInformation.FrameworkDescription}");
        report.AppendLine($"Vortice.Direct3D11: {GetAssemblyVersion(typeof(D3D11))}");
        report.AppendLine($"Vortice.DXGI: {GetAssemblyVersion(typeof(DXGI))}");
        report.AppendLine($"Vortice.D3DCompiler: {GetAssemblyVersion(typeof(Compiler))}");
        report.AppendLine($"Vortice.DirectComposition: {GetAssemblyVersion(typeof(DComp))}");
        report.AppendLine($"Mode: {(hostInProgman ? "Progman-hosted" : "composition-only")}");
        report.AppendLine("Window: hidden raw HWND, never shown.");
        report.AppendLine();

        IntPtr hwnd = IntPtr.Zero;
        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDXGIDevice? dxgiDevice = null;
        IDXGIFactory2? factory = null;
        IDCompositionDevice? dcomp = null;
        IDCompositionTarget? target = null;
        IDCompositionVisual? visual = null;
        IDXGISwapChain1? swapChain = null;
        ID3D11RenderTargetView? rtv = null;
        ID3D11VertexShader? vertexShader = null;
        ID3D11PixelShader? pixelShader = null;

        try
        {
            if (!TryCreateWindow(out hwnd, report))
            {
                allOk = false;
            }

            report.AppendLine("[D3D11]");
            var featureLevels = new[]
            {
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
            };

            var createResult = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                featureLevels,
                out device,
                out var featureLevel,
                out context);

            if (createResult.Failure)
            {
                report.AppendLine(
                    $"Initial creation with 11_1/11_0 failed: HRESULT=0x{createResult.Code:X8} " +
                    $"({createResult.Description}); retrying 11_0.");
                device?.Dispose();
                context?.Dispose();
                device = null;
                context = null;

                createResult = D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    new[] { FeatureLevel.Level_11_0 },
                    out device,
                    out featureLevel,
                    out context);
            }

            if (createResult.Success && device is not null && context is not null)
            {
                report.AppendLine("Device creation: SUCCESS");
                report.AppendLine($"Feature level: {featureLevel}");
                report.AppendLine("BGRA support requested: BgraSupport");
            }
            else
            {
                allOk = false;
                report.AppendLine(
                    $"Device creation: FAILED HRESULT=0x{createResult.Code:X8} " +
                    $"({createResult.Description})");
            }

            if (device is not null)
            {
                report.AppendLine();
                report.AppendLine("[DXGI/DComp]");
                try
                {
                    dxgiDevice = device.QueryInterface<IDXGIDevice>();
                    using var adapter = dxgiDevice.GetAdapter();
                    factory = adapter.GetParent<IDXGIFactory2>();
                    var adapterDescription = adapter.Description;
                    report.AppendLine($"Adapter: {adapterDescription.Description}");
                    report.AppendLine($"Factory: {factory.GetType().Name}");
                }
                catch (Exception exception)
                {
                    allOk = false;
                    report.AppendLine(
                        $"Adapter/factory EXCEPTION: HRESULT=0x{exception.HResult:X8}, " +
                        $"{exception.GetType().Name}: {exception.Message}");
                }

                if (dxgiDevice is not null)
                {
                    var dcompResult = DComp.DCompositionCreateDevice(
                        dxgiDevice,
                        out IDCompositionDevice? dcompDevice);
                    if (dcompResult.Success && dcompDevice is not null)
                    {
                        dcomp = dcompDevice;
                        report.AppendLine("DComp device: SUCCESS");
                    }
                    else
                    {
                        allOk = false;
                        report.AppendLine(
                            $"DComp device: FAILED HRESULT=0x{dcompResult.Code:X8} " +
                            $"({dcompResult.Description})");
                    }
                }

                report.AppendLine();
                report.AppendLine("[Shaders]");
                if (!TryCompileShaders(report, device, out vertexShader, out pixelShader))
                {
                    allOk = false;
                }

                report.AppendLine();
                report.AppendLine("[Composition swap chain]");
                if (hwnd != IntPtr.Zero && dcomp is not null && factory is not null)
                {
                    var targetResult = dcomp.CreateTargetForHwnd(
                        hwnd,
                        new RawBool(true),
                        out IDCompositionTarget? dcompTarget);
                    if (targetResult.Success && dcompTarget is not null)
                    {
                        target = dcompTarget;
                        report.AppendLine("CreateTargetForHwnd: SUCCESS");
                    }
                    else
                    {
                        allOk = false;
                        report.AppendLine(
                            $"CreateTargetForHwnd: FAILED HRESULT=0x{targetResult.Code:X8} " +
                            $"({targetResult.Description})");
                    }

                    if (target is not null)
                    {
                        try
                        {
                            visual = dcomp.CreateVisual();
                            report.AppendLine("CreateVisual: SUCCESS");
                        }
                        catch (Exception exception)
                        {
                            allOk = false;
                            report.AppendLine(
                                $"CreateVisual EXCEPTION: HRESULT=0x{exception.HResult:X8}, " +
                                $"{exception.GetType().Name}: {exception.Message}");
                        }
                    }

                    if (target is not null && visual is not null)
                    {
                        try
                        {
                            var description = new SwapChainDescription1
                            {
                                Width = (uint)probeWidth,
                                Height = (uint)probeHeight,
                                Format = Format.B8G8R8A8_UNorm,
                                Stereo = false,
                                SampleDescription = new SampleDescription(1, 0),
                                BufferUsage = Usage.RenderTargetOutput,
                                BufferCount = 2,
                                Scaling = Scaling.Stretch,
                                SwapEffect = SwapEffect.FlipSequential,
                                AlphaMode = hostInProgman
                                    ? AlphaMode.Ignore
                                    : AlphaMode.Premultiplied,
                                Flags = SwapChainFlags.None,
                            };

                            swapChain = factory.CreateSwapChainForComposition(device, description);
                report.AppendLine(
                    $"CreateSwapChainForComposition: SUCCESS, {probeWidth}x{probeHeight}, " +
                    $"B8G8R8A8_UNorm, 2 buffers, FlipSequential, " +
                    $"AlphaMode={(hostInProgman ? "Ignore" : "Premultiplied")}.");

                            var contentResult = visual.SetContent(swapChain);
                            if (contentResult.Success)
                            {
                                report.AppendLine("visual.SetContent(swapChain): SUCCESS");
                            }
                            else
                            {
                                allOk = false;
                                report.AppendLine(
                                    $"visual.SetContent: FAILED HRESULT=0x{contentResult.Code:X8} " +
                                    $"({contentResult.Description})");
                            }

                            var rootResult = target.SetRoot(visual);
                            if (rootResult.Success)
                            {
                                report.AppendLine("target.SetRoot(visual): SUCCESS");
                            }
                            else
                            {
                                allOk = false;
                                report.AppendLine(
                                    $"target.SetRoot: FAILED HRESULT=0x{rootResult.Code:X8} " +
                                    $"({rootResult.Description})");
                            }

                            var commitResult = dcomp.Commit();
                            if (commitResult.Success)
                            {
                                report.AppendLine("DComp Commit: SUCCESS");
                            }
                            else
                            {
                                allOk = false;
                                report.AppendLine(
                                    $"DComp Commit: FAILED HRESULT=0x{commitResult.Code:X8} " +
                                    $"({commitResult.Description})");
                            }

                            if (hostInProgman && swapChain is not null)
                            {
                                report.AppendLine();
                                report.AppendLine("[Progman hosting]");
                                if (hostMonitor is null
                                    || !HostInProgman(hwnd, hostMonitor, report))
                                {
                                    allOk = false;
                                }
                            }
                        }
                        catch (Exception exception)
                        {
                            allOk = false;
                            report.AppendLine(
                                $"Composition swap chain EXCEPTION: HRESULT=0x{exception.HResult:X8}, " +
                                $"{exception.GetType().Name}: {exception.Message}");
                            report.AppendLine(exception.ToString());
                        }
                    }
                }
                else
                {
                    allOk = false;
                    report.AppendLine("Composition swap chain skipped: missing window/factory/DComp device.");
                }
            }
            else
            {
                allOk = false;
            }

            if (swapChain is not null && context is not null && device is not null)
            {
                report.AppendLine();
                report.AppendLine("[Present]");
                try
                {
                    using var backBuffer = swapChain.GetBuffer<ID3D11Texture2D>(0);
                    rtv = device.CreateRenderTargetView(backBuffer);
                    context.OMSetRenderTargets(1, new[] { rtv }, null);
                    context.RSSetViewport(new Viewport(0, 0, probeWidth, probeHeight, 0.0f, 1.0f));
                    context.ClearRenderTargetView(rtv, new Color4(0.0f, 0.0f, 0.0f, 0.0f));

                    var presentResult = swapChain.Present(0, PresentFlags.None);
                    if (presentResult.Success)
                    {
                        report.AppendLine("Present(0,0): SUCCESS");
                    }
                    else
                    {
                        allOk = false;
                        report.AppendLine(
                            $"Present(0,0): FAILED HRESULT=0x{presentResult.Code:X8} " +
                            $"({presentResult.Description})");
                    }
                }
                catch (Exception exception)
                {
                    allOk = false;
                    report.AppendLine(
                        $"Present EXCEPTION: HRESULT=0x{exception.HResult:X8}, " +
                        $"{exception.GetType().Name}: {exception.Message}");
                }
            }
            else
            {
                allOk = false;
                report.AppendLine();
                report.AppendLine("[Present] skipped: no composition swap chain.");
            }
        }
        catch (Exception exception)
        {
            allOk = false;
            report.AppendLine();
            report.AppendLine(
                $"[FATAL] HRESULT=0x{exception.HResult:X8}, " +
                $"{exception.GetType().Name}: {exception.Message}");
            report.AppendLine(exception.ToString());
        }
        finally
        {
            rtv?.Dispose();
            swapChain?.Dispose();
            visual?.Dispose();
            target?.Dispose();
            dcomp?.Dispose();
            factory?.Dispose();
            dxgiDevice?.Dispose();
            pixelShader?.Dispose();
            vertexShader?.Dispose();
            context?.Dispose();
            device?.Dispose();

            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(hwnd);
            }

            UnregisterProbeClass();
        }

        report.AppendLine();
        report.AppendLine($"[Summary] RESULT: {(allOk ? "PASS" : "FAIL")}");

        var tempPath = Path.Combine(
            Path.GetTempPath(),
            hostInProgman ? "zenless-progman-probe.txt" : "zenless-dcomp-probe.txt");
        try
        {
            File.WriteAllText(tempPath, report.ToString(), Utf8NoBom);
        }
        catch (Exception exception)
        {
            TryWriteConsole($"DComp probe could not write {tempPath}: {exception}{Environment.NewLine}");
        }

        report.AppendLine($"Report file: {tempPath}");
        TryWriteConsole(report.ToString());
        return allOk ? 0 : 1;
    }

    private static bool HostInProgman(
        IntPtr hwnd,
        MonitorInfo monitor,
        StringBuilder report)
    {
        var discovery = new WorkerWService().Discover();
        report.AppendLine(
            $"Discovery: Progman=0x{discovery.Progman.ToInt64():X}, " +
            $"DefViewHost=0x{discovery.DefViewHost.ToInt64():X}, " +
            $"DefViewChild=0x{discovery.DefViewChild.ToInt64():X}, " +
            $"WorkerW=0x{discovery.WorkerW.ToInt64():X}, source={discovery.Source}.");

        if (discovery.Progman == IntPtr.Zero || discovery.DefViewChild == IntPtr.Zero)
        {
            report.AppendLine("Hosting: FAILED, Progman or SHELLDLL_DefView is missing.");
            return false;
        }

        var origin = new NativeMethods.POINT();
        var clientOk = NativeMethods.ClientToScreen(discovery.Progman, ref origin);
        var childX = monitor.Bounds.Left - origin.X;
        var childY = monitor.Bounds.Top - origin.Y;

        var previousParent = NativeMethods.SetParent(hwnd, discovery.Progman);
        var parentError = Marshal.GetLastWin32Error();
        var ancestor = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_PARENT);
        var parentOk = ancestor == discovery.Progman;

        // Keep the probe window hidden; the live overlay uses SWP_SHOWWINDOW.
        var positioned = NativeMethods.SetWindowPos(
            hwnd,
            discovery.DefViewChild,
            childX,
            childY,
            Math.Max(1, monitor.Bounds.Width),
            Math.Max(1, monitor.Bounds.Height),
            NativeMethods.SWP_NOACTIVATE);

        var actual = new NativeMethods.RECT();
        var rectOk = NativeMethods.GetWindowRect(hwnd, out actual)
            && Math.Abs(actual.Left - monitor.Bounds.Left) <= 2
            && Math.Abs(actual.Top - monitor.Bounds.Top) <= 2
            && Math.Abs(actual.Width - monitor.Bounds.Width) <= 2
            && Math.Abs(actual.Height - monitor.Bounds.Height) <= 2;

        var pushed = false;
        if (discovery.WorkerW != IntPtr.Zero)
        {
            pushed = NativeMethods.SetWindowPos(
                discovery.WorkerW,
                hwnd,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        var above = NativeMethods.GetWindow(hwnd, NativeMethods.GW_HWNDPREV);
        var below = NativeMethods.GetWindow(hwnd, NativeMethods.GW_HWNDNEXT);
        var defAbove = NativeMethods.GetWindow(discovery.DefViewChild, NativeMethods.GW_HWNDPREV);
        var defBelow = NativeMethods.GetWindow(discovery.DefViewChild, NativeMethods.GW_HWNDNEXT);
        var workerAbove = discovery.WorkerW != IntPtr.Zero
            ? NativeMethods.GetWindow(discovery.WorkerW, NativeMethods.GW_HWNDPREV)
            : IntPtr.Zero;
        var workerBelow = discovery.WorkerW != IntPtr.Zero
            ? NativeMethods.GetWindow(discovery.WorkerW, NativeMethods.GW_HWNDNEXT)
            : IntPtr.Zero;

        report.AppendLine(
            $"ClientToScreen: ok={clientOk}, origin=({origin.X},{origin.Y}), " +
            $"child=({childX},{childY}), size={monitor.Bounds.Width}x{monitor.Bounds.Height}");
        report.AppendLine(
            $"SetParent: previous=0x{previousParent.ToInt64():X}, lastError={parentError}, " +
            $"ancestor=0x{ancestor.ToInt64():X}, expected=0x{discovery.Progman.ToInt64():X}, " +
            $"parentOk={parentOk}");
        report.AppendLine(
            $"SetWindowPos(insertAfter=DefView): ok={positioned}, " +
            $"lastError={Marshal.GetLastWin32Error()}, " +
            $"actualRect=({actual.Left},{actual.Top}) {actual.Width}x{actual.Height}, rectOk={rectOk}");
        report.AppendLine(
            $"WorkerW push-behind: ok={pushed}, " +
            $"lastError={Marshal.GetLastWin32Error()}, workerW=0x{discovery.WorkerW.ToInt64():X}");
        report.AppendLine(
            $"Z-order around overlay: prev(above)={GetClassName(above)}, " +
            $"next(below)={GetClassName(below)}");
        report.AppendLine(
            $"Z-order around DefView: prev={GetClassName(defAbove)}, next={GetClassName(defBelow)}");
        report.AppendLine(
            $"Z-order around WorkerW: prev={GetClassName(workerAbove)}, next={GetClassName(workerBelow)}");

        var ok = clientOk && parentOk && positioned && rectOk;
        report.AppendLine($"Hosting: {(ok ? "PASS" : "FAIL")} (window kept hidden).");
        return ok;
    }

    private static string GetClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return "(none)";
        }

        var buffer = new StringBuilder(256);
        var length = NativeMethods.GetClassName(hwnd, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : "(unknown)";
    }

    private static bool TryCompileShaders(
        StringBuilder report,
        ID3D11Device device,
        out ID3D11VertexShader? vertexShader,
        out ID3D11PixelShader? pixelShader)
    {
        vertexShader = null;
        pixelShader = null;
        try
        {
            var vsBytes = Compiler.Compile(
                RevealShader.Source,
                "VSMain",
                "zenless-dcomp-probe.hlsl",
                "vs_5_0");
            var psBytes = Compiler.Compile(
                RevealShader.Source,
                "PS",
                "zenless-dcomp-probe.hlsl",
                "ps_5_0");

            vertexShader = device.CreateVertexShader(vsBytes.Span, null);
            pixelShader = device.CreatePixelShader(psBytes.Span, null);
            report.AppendLine($"VS compile: SUCCESS, {vsBytes.Length} bytes");
            report.AppendLine($"PS compile: SUCCESS, {psBytes.Length} bytes");
            return true;
        }
        catch (Exception exception)
        {
            report.AppendLine(
                $"Shader compile EXCEPTION: HRESULT=0x{exception.HResult:X8}, " +
                $"{exception.GetType().Name}: {exception.Message}");
            report.AppendLine(exception.ToString());
            return false;
        }
    }

    private static bool TryCreateWindow(out IntPtr hwnd, StringBuilder report)
    {
        hwnd = IntPtr.Zero;
        try
        {
            var module = NativeMethods.GetModuleHandle(null);
            _wndProc ??= StaticWndProc;
            var windowClass = new NativeMethods.WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                style = NativeMethods.CS_HREDRAW | NativeMethods.CS_VREDRAW,
                lpfnWndProc = _wndProc,
                hInstance = module,
                lpszClassName = WindowClassName,
            };

            var atom = NativeMethods.RegisterClassEx(ref windowClass);
            if (atom == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != NativeMethods.ERROR_CLASS_ALREADY_EXISTS)
                {
                    report.AppendLine($"RegisterClassEx: FAILED, Win32Error={error}");
                    return false;
                }
            }

            hwnd = NativeMethods.CreateWindowEx(
                (uint)(NativeMethods.WS_EX_NOREDIRECTIONBITMAP
                    | NativeMethods.WS_EX_TOOLWINDOW
                    | NativeMethods.WS_EX_NOACTIVATE
                    | NativeMethods.WS_EX_TRANSPARENT),
                WindowClassName,
                string.Empty,
                NativeMethods.WS_POPUP,
                0,
                0,
                ProbeWidth,
                ProbeHeight,
                IntPtr.Zero,
                IntPtr.Zero,
                module,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                report.AppendLine(
                    $"CreateWindowEx: FAILED, Win32Error={Marshal.GetLastWin32Error()}");
                return false;
            }

            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
            report.AppendLine(
                $"Hidden window: hwnd=0x{hwnd.ToInt64():X}, {ProbeWidth}x{ProbeHeight}, " +
                "WS_EX_NOREDIRECTIONBITMAP, never shown.");
            return true;
        }
        catch (Exception exception)
        {
            report.AppendLine(
                $"Window creation EXCEPTION: HRESULT=0x{exception.HResult:X8}, " +
                $"{exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    private static void UnregisterProbeClass()
    {
        try
        {
            var module = NativeMethods.GetModuleHandle(null);
            if (module != IntPtr.Zero)
            {
                NativeMethods.UnregisterClass(WindowClassName, module);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private static NativeMethods.WndProc? _wndProc;

    private static IntPtr StaticWndProc(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam)
    {
        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static string GetAssemblyVersion(Type type)
    {
        var assembly = type.Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        return informational ?? assembly.GetName().Version?.ToString() ?? "unknown";
    }

    private static int TryGetSessionId()
    {
        try
        {
            return Process.GetCurrentProcess().SessionId;
        }
        catch
        {
            return -1;
        }
    }

    private static void TryWriteConsole(string text)
    {
        try
        {
            if (!NativeMethods.AttachConsole(NativeMethods.ATTACH_PARENT_PROCESS))
            {
                return;
            }

            try
            {
                using var stream = Console.OpenStandardOutput();
                using var writer = new StreamWriter(stream, Utf8NoBom) { AutoFlush = true };
                writer.Write(text);
                writer.Flush();
            }
            finally
            {
                NativeMethods.FreeConsole();
            }
        }
        catch
        {
            // Report file is authoritative.
        }
    }
}
