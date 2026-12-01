using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Rendering;
using ZenlessWallpaper.Reveal;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Hidden multi-monitor Progman hosting probe. Creates one hidden raw window
/// per monitor, hosts each below SHELLDLL_DefView and above WorkerW, creates a
/// composition swap chain and DComp visual per monitor, presents once, verifies
/// rect/ancestor/z-order, then destroys everything. Nothing is shown.
/// </summary>
internal static class ProgmanProbeService
{
    private const string WindowClassName = "ZenlessWallpaperProgmanProbe";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static NativeMethods.WndProc? _wndProc;

    public static int Run()
    {
        var report = new StringBuilder();
        var allOk = true;

        report.AppendLine("Zenless Wallpaper - Progman multi-monitor probe");
        report.AppendLine("================================================");
        report.AppendLine($"Generated: {DateTimeOffset.Now:O}");
        report.AppendLine($"Process: {Environment.ProcessPath ?? "(unknown)"}");
        report.AppendLine($"PID: {Environment.ProcessId}; session: {TryGetSessionId()}");
        report.AppendLine($"OS: {Environment.OSVersion.VersionString}");
        report.AppendLine($"Framework: {RuntimeInformation.FrameworkDescription}");
        report.AppendLine($"Vortice.Direct3D11: {GetAssemblyVersion(typeof(D3D11))}");
        report.AppendLine($"Vortice.DXGI: {GetAssemblyVersion(typeof(DXGI))}");
        report.AppendLine($"Vortice.DirectComposition: {GetAssemblyVersion(typeof(DComp))}");
        report.AppendLine("All probe windows are hidden and are never shown.");
        report.AppendLine();

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        IDXGIDevice? dxgiDevice = null;
        IDXGIFactory2? factory = null;
        IDCompositionDevice? dcomp = null;
        var hosts = new List<Host>();

        try
        {
            if (!EnsureWindowClass(report))
            {
                allOk = false;
            }

            report.AppendLine("[D3D11]");
            var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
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
                    $"Initial D3D11 creation failed: HRESULT=0x{createResult.Code:X8} " +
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

            if (createResult.Failure || device is null || context is null)
            {
                allOk = false;
                report.AppendLine(
                    $"Device creation: FAILED HRESULT=0x{createResult.Code:X8} " +
                    $"({createResult.Description})");
            }
            else
            {
                report.AppendLine($"Device creation: SUCCESS, feature level {featureLevel}");
            }

            if (device is not null)
            {
                try
                {
                    dxgiDevice = device.QueryInterface<IDXGIDevice>();
                    using var adapter = dxgiDevice.GetAdapter();
                    factory = adapter.GetParent<IDXGIFactory2>();
                    report.AppendLine($"Adapter: {adapter.Description.Description}");
                }
                catch (Exception exception)
                {
                    allOk = false;
                    report.AppendLine(
                        $"DXGI factory EXCEPTION: HRESULT=0x{exception.HResult:X8}, " +
                        $"{exception.GetType().Name}: {exception.Message}");
                }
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

            var discovery = new WorkerWService().Discover();
            report.AppendLine();
            report.AppendLine("[Discovery]");
            report.AppendLine(
                $"Progman=0x{discovery.Progman.ToInt64():X}, " +
                $"DefView=0x{discovery.DefViewChild.ToInt64():X}, " +
                $"WorkerW=0x{discovery.WorkerW.ToInt64():X}, source={discovery.Source}");

            var monitors = new MonitorService().GetMonitors();
            report.AppendLine($"Monitors enumerated: {monitors.Count}");
            foreach (var monitor in monitors)
            {
                report.AppendLine(
                    $"MonitorAdapter: {monitor.DeviceName}, " +
                    $"hMonitor=0x{monitor.HMonitor.ToInt64():X}, " +
                    $"adapterLuid=0x{monitor.AdapterLuid:X}");
            }
            report.AppendLine();

            report.AppendLine("[Refresh]");
            foreach (var monitor in monitors)
            {
                report.AppendLine($"MonitorRefresh: {monitor.DeviceName}={monitor.RefreshHz}Hz");
            }

            var refreshRangeOk = monitors.Count > 0;
            foreach (var monitor in monitors)
            {
                if (monitor.RefreshHz is < 24 or > 500)
                {
                    refreshRangeOk = false;
                    break;
                }
            }

            MonitorInfo? primaryRefresh = null;
            foreach (var monitor in monitors)
            {
                if (monitor.IsPrimary)
                {
                    primaryRefresh = monitor;
                    break;
                }
            }

            primaryRefresh ??= monitors.Count > 0 ? monitors[0] : null;

            var refreshIntervalOk = false;
            if (primaryRefresh is not null)
            {
                var primaryFlags = new bool[monitors.Count];
                for (var index = 0; index < monitors.Count; index++)
                {
                    primaryFlags[index] = string.Equals(
                        monitors[index].DeviceName,
                        primaryRefresh.DeviceName,
                        StringComparison.OrdinalIgnoreCase);
                }

                var resolvedHz = RevealManager.ResolveRefreshHz(monitors, primaryFlags, 0);
                var expectedHz = (int)Math.Clamp(primaryRefresh.RefreshHz, 24u, 240u);
                var expectedInterval = 1.0 / expectedHz;
                var resolvedInterval = 1.0 / resolvedHz;
                refreshIntervalOk = Math.Abs(resolvedInterval - expectedInterval) <= 1e-9;
                report.AppendLine(
                    $"ResolvedInterval: {primaryRefresh.DeviceName} " +
                    $"expected={expectedInterval:0.000000}s actual={resolvedInterval:0.000000}s " +
                    $"(resolved {resolvedHz}Hz)");
            }

            var refreshSyncOk = refreshRangeOk && refreshIntervalOk;
            report.AppendLine($"RefreshSync: {(refreshSyncOk ? "PASS" : "FAIL")}");

            var constantBufferOk = DCompRevealOverlay.ConstantBufferBytes == 352;
            var constantCountOk = DCompRevealOverlay.ConstantFloatCount == 88;
            var shaderContractOk = constantBufferOk && constantCountOk;
            report.AppendLine(
                $"ShaderContract: {(shaderContractOk ? "PASS" : "FAIL")} " +
                $"(ConstantBufferBytes={DCompRevealOverlay.ConstantBufferBytes}, " +
                $"ConstantsLength={DCompRevealOverlay.ConstantFloatCount})");
            report.AppendLine();

            if (!refreshSyncOk || !shaderContractOk)
            {
                allOk = false;
            }

            var fallbackPixelsPerUnit = RevealManager.ResolvePixelsPerUnit(
                null,
                AppConfig.DefaultMonitorDiagonalInches);
            var pixelsPerUnitOk =
                Math.Abs(fallbackPixelsPerUnit - AppConfig.DipsPerCm) <= 1e-6;
            var circleMetricsOk = true;
            foreach (var monitor in monitors)
            {
                var pxPerUnit = RevealManager.ResolvePixelsPerUnit(
                    monitor,
                    AppConfig.DefaultMonitorDiagonalInches);
                var metrics = RevealManager.ResolveCircleMetrics(
                    monitor,
                    8.0,
                    AppConfig.DefaultEdgeBlurUnits,
                    AppConfig.DefaultMonitorDiagonalInches);
                if (!double.IsFinite(pxPerUnit)
                    || pxPerUnit < RevealManager.MinPixelsPerUnit
                    || pxPerUnit > RevealManager.MaxPixelsPerUnit
                    || !float.IsFinite(metrics.RadiusPx)
                    || !float.IsFinite(metrics.FeatherPx)
                    || metrics.RadiusPx <= metrics.FeatherPx)
                {
                    circleMetricsOk = false;
                }

                report.AppendLine(
                    $"RevealMetrics: {monitor.DeviceName} " +
                    $"pxPerUnit={pxPerUnit:0.###} radiusPx={metrics.RadiusPx:0.###} " +
                    $"featherPx={metrics.FeatherPx:0.###}");
            }

            var display1 = FindDisplay(monitors, 1);
            var display2 = FindDisplay(monitors, 2);
            var display5 = FindDisplay(monitors, 5);
            var display6 = FindDisplay(monitors, 6);

            static (float RadiusPx, float FeatherPx) ResolveRevealMetrics(MonitorInfo? monitor) =>
                RevealManager.ResolveCircleMetrics(
                    monitor,
                    8.0,
                    AppConfig.DefaultEdgeBlurUnits,
                    AppConfig.DefaultMonitorDiagonalInches);

            var display1Metrics = ResolveRevealMetrics(display1);
            var display2Metrics = ResolveRevealMetrics(display2);
            var display5Metrics = ResolveRevealMetrics(display5);
            var display6Metrics = ResolveRevealMetrics(display6);

            var seam5 = display5 is not null
                && RevealManager.CircleIntersectsMonitor(
                    3840,
                    1000,
                    display5,
                    display5Metrics.RadiusPx,
                    display5Metrics.FeatherPx);
            var seam6 = display6 is not null
                && RevealManager.CircleIntersectsMonitor(
                    3840,
                    1000,
                    display6,
                    display6Metrics.RadiusPx,
                    display6Metrics.FeatherPx);
            var seam1 = display1 is not null
                && RevealManager.CircleIntersectsMonitor(
                    3840,
                    1000,
                    display1,
                    display1Metrics.RadiusPx,
                    display1Metrics.FeatherPx);
            var seam2 = display2 is not null
                && RevealManager.CircleIntersectsMonitor(
                    3840,
                    1000,
                    display2,
                    display2Metrics.RadiusPx,
                    display2Metrics.FeatherPx);
            var seamOk = seam5 && seam6 && !seam1 && !seam2;

            var interior1 = display1 is not null
                && RevealManager.CircleIntersectsMonitor(
                    -1280,
                    100,
                    display1,
                    display1Metrics.RadiusPx,
                    display1Metrics.FeatherPx);
            var interior2 = display2 is not null
                && RevealManager.CircleIntersectsMonitor(
                    -1280,
                    100,
                    display2,
                    display2Metrics.RadiusPx,
                    display2Metrics.FeatherPx);
            var interior5 = display5 is not null
                && RevealManager.CircleIntersectsMonitor(
                    -1280,
                    100,
                    display5,
                    display5Metrics.RadiusPx,
                    display5Metrics.FeatherPx);
            var interior6 = display6 is not null
                && RevealManager.CircleIntersectsMonitor(
                    -1280,
                    100,
                    display6,
                    display6Metrics.RadiusPx,
                    display6Metrics.FeatherPx);
            var interiorOk = interior1 && !interior2 && !interior5 && !interior6;

            report.AppendLine("[Cross-monitor]");
            report.AppendLine(
                $"PixelsPerUnit fallback={fallbackPixelsPerUnit:0.###}: " +
                $"{(pixelsPerUnitOk ? "PASS" : "FAIL")}");
            report.AppendLine($"RevealCircleMetrics: {(circleMetricsOk ? "PASS" : "FAIL")}");
            report.AppendLine($"CrossMonitor seam x=3840: {(seamOk ? "PASS" : "FAIL")}");
            report.AppendLine($"CrossMonitor interior DISPLAY1: {(interiorOk ? "PASS" : "FAIL")}");
            report.AppendLine();

            if (!pixelsPerUnitOk || !circleMetricsOk || !seamOk || !interiorOk)
            {
                allOk = false;
            }

            if (discovery.Progman == IntPtr.Zero
                || discovery.DefViewChild == IntPtr.Zero
                || device is null
                || context is null
                || factory is null
                || dcomp is null)
            {
                allOk = false;
                report.AppendLine("Hosting prerequisites missing; no monitors attempted.");
            }
            else
            {
                foreach (var monitor in monitors)
                {
                    var host = new Host(monitor);
                    hosts.Add(host);
                    if (!CreateHost(host, discovery, device, context, factory, dcomp, report))
                    {
                        allOk = false;
                    }
                }

                PushWorkerWToBottom(discovery, hosts.Count, report);

                // Regression guard for the 2 s repair loop: every sibling
                // overlay must be accepted by the same predicate the watchdog
                // uses, not only the topmost one.
                var stackOk = AllInDesktopStack(hosts, discovery);
                report.AppendLine();
                report.AppendLine($"AllOverlayStackCheck: {(stackOk ? "PASS" : "FAIL")}");
                if (!stackOk)
                {
                    allOk = false;
                }

                // A pure check must not mutate the stack: run it twice and
                // compare the WorkerW handle and every overlay parent.
                var workerBefore = discovery.WorkerW;
                var workerParentBefore = NativeMethods.GetParent(discovery.WorkerW);
                var parentsBefore = CaptureParents(hosts);
                var firstPass = AllInDesktopStack(hosts, discovery);
                var secondPass = AllInDesktopStack(hosts, discovery);
                var workerAfter = discovery.WorkerW;
                var workerParentAfter = NativeMethods.GetParent(discovery.WorkerW);
                var parentsAfter = CaptureParents(hosts);

                var parentsUnchanged = parentsBefore.Length == parentsAfter.Length;
                for (var index = 0; parentsUnchanged && index < parentsBefore.Length; index++)
                {
                    parentsUnchanged = parentsBefore[index] == parentsAfter[index];
                }

                var idempotent = firstPass
                    && secondPass
                    && workerBefore == workerAfter
                    && workerParentBefore == workerParentAfter
                    && parentsUnchanged;
                report.AppendLine($"StackCheckIdempotent: {(idempotent ? "PASS" : "FAIL")}");
                if (!idempotent)
                {
                    allOk = false;
                }

                var zOrder = EnumerateChildZOrder(
                    DCompRevealOverlay.ResolveExpectedHost(
                        discovery.Progman,
                        discovery.WorkerW,
                        discovery.DefViewHost));
                var defIndex = zOrder.IndexOf(discovery.DefViewChild);
                var workerIndex = discovery.WorkerW != IntPtr.Zero
                    ? zOrder.IndexOf(discovery.WorkerW)
                    : -1;

                report.AppendLine();
                report.AppendLine("[Z-order chain]");
                for (var index = 0; index < zOrder.Count; index++)
                {
                    report.AppendLine(
                        $"  [{index}] 0x{zOrder[index].ToInt64():X} {GetClassName(zOrder[index])}");
                }

                var workerChild = discovery.WorkerW != IntPtr.Zero
                    && NativeMethods.GetParent(discovery.WorkerW) ==
                        DCompRevealOverlay.ResolveExpectedHost(
                            discovery.Progman,
                            discovery.WorkerW,
                            discovery.DefViewHost);

                foreach (var host in hosts)
                {
                    if (!host.Created)
                    {
                        continue;
                    }

                    var hostIndex = zOrder.IndexOf(host.Hwnd);
                    var between = defIndex >= 0
                        && hostIndex > defIndex
                        && (!workerChild || hostIndex < workerIndex);
                    var above = NativeMethods.GetWindow(host.Hwnd, NativeMethods.GW_HWNDPREV);
                    var below = NativeMethods.GetWindow(host.Hwnd, NativeMethods.GW_HWNDNEXT);
                    host.ZOrderOk = between;

                    report.AppendLine();
                    report.AppendLine(
                        $"[{host.Monitor.DeviceName}] rect={host.Monitor.Bounds} " +
                        $"hwnd=0x{host.Hwnd.ToInt64():X}");
                    report.AppendLine(
                        $"  ancestor=0x{host.Ancestor.ToInt64():X}, parentOk={host.ParentOk}, " +
                        $"rectOk={host.RectOk}, present={(host.PresentOk ? "SUCCESS" : "FAILED")}");
                    report.AppendLine(
                        $"  zIndex={hostIndex}, DefViewIndex={defIndex}, WorkerWIndex={workerIndex}, " +
                        $"betweenDefViewAndWorkerW={between}, " +
                        $"above={GetClassName(above)}, below={GetClassName(below)}");

                    if (!between)
                    {
                        allOk = false;
                    }
                }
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
            foreach (var host in hosts)
            {
                host.Dispose();
            }

            dcomp?.Dispose();
            factory?.Dispose();
            dxgiDevice?.Dispose();
            context?.Dispose();
            device?.Dispose();

            var module = NativeMethods.GetModuleHandle(null);
            if (module != IntPtr.Zero)
            {
                NativeMethods.UnregisterClass(WindowClassName, module);
            }
        }

        report.AppendLine();
        report.AppendLine($"[Summary] RESULT: {(allOk ? "PASS" : "FAIL")}");

        var tempPath = Path.Combine(Path.GetTempPath(), "zenless-progman-probe.txt");
        try
        {
            File.WriteAllText(tempPath, report.ToString(), Utf8NoBom);
        }
        catch (Exception exception)
        {
            TryWriteConsole($"Progman probe could not write {tempPath}: {exception}{Environment.NewLine}");
        }

        report.AppendLine($"Report file: {tempPath}");
        TryWriteConsole(report.ToString());
        return allOk ? 0 : 1;
    }

    private static bool CreateHost(
        Host host,
        WorkerWDiscovery discovery,
        ID3D11Device device,
        ID3D11DeviceContext context,
        IDXGIFactory2 factory,
        IDCompositionDevice dcomp,
        StringBuilder report)
    {
        var monitor = host.Monitor;
        try
        {
            host.Hwnd = NativeMethods.CreateWindowEx(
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
                NativeMethods.GetModuleHandle(null),
                IntPtr.Zero);

            if (host.Hwnd == IntPtr.Zero)
            {
                report.AppendLine(
                    $"[{monitor.DeviceName}] CreateWindowEx FAILED, " +
                    $"Win32Error={Marshal.GetLastWin32Error()}");
                return false;
            }

            var targetResult = dcomp.CreateTargetForHwnd(
                host.Hwnd,
                new RawBool(true),
                out IDCompositionTarget? target);
            if (targetResult.Failure || target is null)
            {
                report.AppendLine(
                    $"[{monitor.DeviceName}] CreateTargetForHwnd FAILED, " +
                    $"HRESULT=0x{targetResult.Code:X8} ({targetResult.Description})");
                return false;
            }

            host.Target = target;
            host.Visual = dcomp.CreateVisual();

            var description = new SwapChainDescription1
            {
                Width = (uint)Math.Max(1, monitor.Bounds.Width),
                Height = (uint)Math.Max(1, monitor.Bounds.Height),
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

            host.SwapChain = factory.CreateSwapChainForComposition(device, description);
            var contentResult = host.Visual.SetContent(host.SwapChain);
            if (contentResult.Failure)
            {
                report.AppendLine(
                    $"[{monitor.DeviceName}] SetContent FAILED, " +
                    $"HRESULT=0x{contentResult.Code:X8} ({contentResult.Description})");
                return false;
            }

            var rootResult = host.Target.SetRoot(host.Visual);
            if (rootResult.Failure)
            {
                report.AppendLine(
                    $"[{monitor.DeviceName}] SetRoot FAILED, " +
                    $"HRESULT=0x{rootResult.Code:X8} ({rootResult.Description})");
                return false;
            }

            var commitResult = dcomp.Commit();
            if (commitResult.Failure)
            {
                report.AppendLine(
                    $"[{monitor.DeviceName}] Commit FAILED, " +
                    $"HRESULT=0x{commitResult.Code:X8} ({commitResult.Description})");
                return false;
            }

            var origin = new NativeMethods.POINT();
            var hostWindow = DCompRevealOverlay.ResolveExpectedHost(
                discovery.Progman,
                discovery.WorkerW,
                discovery.DefViewHost);
            if (!NativeMethods.ClientToScreen(hostWindow, ref origin))
            {
                report.AppendLine(
                    $"[{monitor.DeviceName}] ClientToScreen FAILED, " +
                    $"Win32Error={Marshal.GetLastWin32Error()}");
                return false;
            }

            var childX = monitor.Bounds.Left - origin.X;
            var childY = monitor.Bounds.Top - origin.Y;
            var previousParent = NativeMethods.SetParent(host.Hwnd, hostWindow);
            var parentError = Marshal.GetLastWin32Error();
            host.Ancestor = NativeMethods.GetAncestor(host.Hwnd, NativeMethods.GA_PARENT);
            host.ParentOk = host.Ancestor == hostWindow;

            var positioned = NativeMethods.SetWindowPos(
                host.Hwnd,
                discovery.DefViewChild,
                childX,
                childY,
                Math.Max(1, monitor.Bounds.Width),
                Math.Max(1, monitor.Bounds.Height),
                NativeMethods.SWP_NOACTIVATE);

            host.RectOk = NativeMethods.GetWindowRect(host.Hwnd, out var actual)
                && Math.Abs(actual.Left - monitor.Bounds.Left) <= 2
                && Math.Abs(actual.Top - monitor.Bounds.Top) <= 2
                && Math.Abs(actual.Width - monitor.Bounds.Width) <= 2
                && Math.Abs(actual.Height - monitor.Bounds.Height) <= 2;

            using (var backBuffer = host.SwapChain.GetBuffer<ID3D11Texture2D>(0))
            {
                host.Rtv = device.CreateRenderTargetView(backBuffer);
            }

            context.OMSetRenderTargets(1, new[] { host.Rtv }, null);
            context.RSSetViewport(new Viewport(
                0,
                0,
                monitor.Bounds.Width,
                monitor.Bounds.Height,
                0.0f,
                1.0f));
            context.ClearRenderTargetView(host.Rtv, new Color4(0, 0, 0, 1));
            var presentResult = host.SwapChain.Present(0, PresentFlags.None);
            host.PresentOk = presentResult.Success;
            if (presentResult.Failure)
            {
                report.AppendLine(
                    $"[{monitor.DeviceName}] Present FAILED, " +
                    $"HRESULT=0x{presentResult.Code:X8} ({presentResult.Description})");
            }

            host.Created = true;
            report.AppendLine(
                $"[{monitor.DeviceName}] host created: SetParent previous=0x{previousParent.ToInt64():X} " +
                $"err={parentError}, child=({childX},{childY}), positioned={positioned}, " +
                $"ancestor=0x{host.Ancestor.ToInt64():X}, parentOk={host.ParentOk}, " +
                $"rectOk={host.RectOk}, present={host.PresentOk}.");

            return host.ParentOk && positioned && host.RectOk && host.PresentOk;
        }
        catch (Exception exception)
        {
            report.AppendLine(
                $"[{monitor.DeviceName}] EXCEPTION HRESULT=0x{exception.HResult:X8}, " +
                $"{exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    private static bool AllInDesktopStack(
        IReadOnlyList<Host> hosts,
        WorkerWDiscovery discovery)
    {
        var checkedCount = 0;
        foreach (var host in hosts)
        {
            if (!host.Created)
            {
                continue;
            }

            checkedCount++;
            if (!DCompRevealOverlay.IsInDesktopStack(
                    host.Hwnd,
                    discovery.Progman,
                    discovery.DefViewChild,
                    discovery.WorkerW,
                    discovery.DefViewHost))
            {
                return false;
            }
        }

        // The probe creates one host per monitor; require that at least one
        // hosted overlay was actually checked.
        return checkedCount > 0;
    }

    private static IntPtr[] CaptureParents(IReadOnlyList<Host> hosts)
    {
        var parents = new IntPtr[hosts.Count];
        for (var index = 0; index < hosts.Count; index++)
        {
            // WS_POPUP overlays reparented with SetParent report GetParent=0;
            // GetAncestor(GA_PARENT) is the meaningful parent identity.
            parents[index] = hosts[index].Created
                ? NativeMethods.GetAncestor(hosts[index].Hwnd, NativeMethods.GA_PARENT)
                : IntPtr.Zero;
        }

        return parents;
    }

    private static void PushWorkerWToBottom(
        WorkerWDiscovery discovery,
        int overlayCount,
        StringBuilder report)
    {
        if (overlayCount == 0
            || discovery.WorkerW == IntPtr.Zero
            || NativeMethods.GetAncestor(discovery.WorkerW, NativeMethods.GA_PARENT)
                != discovery.Progman)
        {
            report.AppendLine();
            report.AppendLine("WorkerW push skipped: no WorkerW child of Progman.");
            return;
        }

        var pushed = NativeMethods.SetWindowPos(
            discovery.WorkerW,
            new IntPtr(1), // HWND_BOTTOM
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        report.AppendLine();
        report.AppendLine(
            $"WorkerW pushed to bottom after {overlayCount} overlay(s): ok={pushed}, " +
            $"Win32Error={Marshal.GetLastWin32Error()}, workerW=0x{discovery.WorkerW.ToInt64():X}.");
    }

    private static List<IntPtr> EnumerateChildZOrder(IntPtr parent)
    {
        var order = new List<IntPtr>();
        var current = NativeMethods.GetWindow(parent, NativeMethods.GW_CHILD);
        while (current != IntPtr.Zero)
        {
            order.Add(current);
            current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDNEXT);
        }

        return order;
    }

    private static bool EnsureWindowClass(StringBuilder report)
    {
        _wndProc ??= StaticWndProc;
        var module = NativeMethods.GetModuleHandle(null);
        var windowClass = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            style = NativeMethods.CS_HREDRAW | NativeMethods.CS_VREDRAW,
            lpfnWndProc = _wndProc,
            hInstance = module,
            lpszClassName = WindowClassName,
        };

        var atom = NativeMethods.RegisterClassEx(ref windowClass);
        if (atom == 0 && Marshal.GetLastWin32Error() != NativeMethods.ERROR_CLASS_ALREADY_EXISTS)
        {
            report.AppendLine(
                $"RegisterClassEx FAILED, Win32Error={Marshal.GetLastWin32Error()}");
            return false;
        }

        return true;
    }

    private static IntPtr StaticWndProc(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        IntPtr lParam)
    {
        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private static MonitorInfo? FindDisplay(
        IReadOnlyList<MonitorInfo> monitors,
        int number)
    {
        foreach (var monitor in monitors)
        {
            var name = monitor.DeviceName;
            var marker = name.LastIndexOf("DISPLAY", StringComparison.OrdinalIgnoreCase);
            if (marker < 0)
            {
                continue;
            }

            var tail = name[(marker + "DISPLAY".Length)..];
            if (int.TryParse(tail, out var parsed) && parsed == number)
            {
                return monitor;
            }
        }

        return null;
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

    private sealed class Host : IDisposable
    {
        public Host(MonitorInfo monitor)
        {
            Monitor = monitor;
        }

        public MonitorInfo Monitor { get; }

        public IntPtr Hwnd { get; set; }

        public IDCompositionTarget? Target { get; set; }

        public IDCompositionVisual? Visual { get; set; }

        public IDXGISwapChain1? SwapChain { get; set; }

        public ID3D11RenderTargetView? Rtv { get; set; }

        public IntPtr Ancestor { get; set; }

        public bool ParentOk { get; set; }

        public bool RectOk { get; set; }

        public bool PresentOk { get; set; }

        public bool Created { get; set; }

        public bool ZOrderOk { get; set; }

        public void Dispose()
        {
            Rtv?.Dispose();
            SwapChain?.Dispose();
            Visual?.Dispose();
            Target?.Dispose();

            if (Hwnd != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(Hwnd);
                Hwnd = IntPtr.Zero;
            }
        }
    }
}
