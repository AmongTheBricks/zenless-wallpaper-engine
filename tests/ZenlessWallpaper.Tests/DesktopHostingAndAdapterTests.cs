using Vortice;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Rendering;
using ZenlessWallpaper.Services;

namespace ZenlessWallpaper.Tests;

public sealed class DesktopHostingAndAdapterTests
{
    private static MonitorInfo CreateMonitor(
        string deviceName,
        int left = 0,
        int top = 0,
        nint hMonitor = 0,
        string? friendlyName = null,
        long adapterLuid = 0)
    {
        return new MonitorInfo
        {
            DeviceName = deviceName,
            FriendlyName = friendlyName,
            Bounds = new PixelRect(left, top, 1920, 1080),
            WorkArea = new PixelRect(left, top, 1920, 1080),
            DpiX = 96,
            DpiY = 96,
            IsPrimary = left == 0 && top == 0,
            HMonitor = hMonitor,
            AdapterLuid = adapterLuid,
        };
    }

    [Fact]
    public void IsInDesktopStack_ZeroOrInvalidHandles_ReturnsFalseSafely()
    {
        var fakeHwnd = new IntPtr(0x12345678);
        var fakeProgman = new IntPtr(0x22345678);
        var fakeDefView = new IntPtr(0x32345678);
        var fakeWorkerW = new IntPtr(0x42345678);

        Assert.False(DCompRevealOverlay.IsInDesktopStack(IntPtr.Zero, fakeProgman, fakeDefView, IntPtr.Zero));
        Assert.False(DCompRevealOverlay.IsInDesktopStack(fakeHwnd, IntPtr.Zero, fakeDefView, IntPtr.Zero));
        Assert.False(DCompRevealOverlay.IsInDesktopStack(fakeHwnd, fakeProgman, IntPtr.Zero, IntPtr.Zero));
        Assert.False(DCompRevealOverlay.IsInDesktopStack(fakeHwnd, fakeProgman, fakeDefView, IntPtr.Zero));
        Assert.False(DCompRevealOverlay.IsInDesktopStack(fakeHwnd, fakeProgman, fakeDefView, fakeWorkerW));
    }

    [Theory]
    // Progman fallback (no WorkerW): overlay must sit strictly below DefView.
    [InlineData(1, 0, -1, false, false, true, true)]
    [InlineData(3, 1, -1, false, false, true, true)]
    [InlineData(0, 1, -1, false, false, true, false)]  // overlay above DefView
    [InlineData(1, 1, -1, false, false, true, false)]  // equal index invalid
    [InlineData(-1, 0, -1, false, false, true, false)] // overlay missing
    [InlineData(1, -1, -1, false, false, true, false)] // DefView missing
    // Child WorkerW under Progman: DefView < overlay < WorkerW.
    [InlineData(1, 0, 2, true, true, true, true)]
    [InlineData(2, 0, 4, true, true, true, true)]      // multiple overlays between DefView and WorkerW
    [InlineData(0, 1, 2, true, true, true, false)]     // overlay above DefView
    [InlineData(3, 0, 2, true, true, true, false)]     // overlay below WorkerW
    [InlineData(2, 0, 2, true, true, true, false)]     // equal index invalid
    [InlineData(1, 0, -1, true, true, true, false)]    // child WorkerW missing from Progman siblings
    // Top-level WorkerW (not a Progman child): WorkerW is absent from Progman's child list.
    [InlineData(1, 0, -1, true, false, true, true)]
    [InlineData(0, 1, -1, true, false, true, false)]
    [InlineData(1, 0, -1, true, false, false, false)] // classic top-level WorkerW ordered above host
    [InlineData(1, 0, -1, false, false, false, false)]
    [InlineData(1, 0, 2, true, true, false, false)]
    public void IsDesktopStackOrderValid_EvaluatesAllStackTopologies(
        int selfIndex,
        int defIndex,
        int workerIndex,
        bool hasWorkerW,
        bool workerWIsProgmanChild,
        bool topLevelOrderOk,
        bool expected)
    {
        var actual = DCompRevealOverlay.IsDesktopStackOrderValid(
            selfIndex,
            defIndex,
            workerIndex,
            hasWorkerW,
            workerWIsProgmanChild,
            topLevelOrderOk);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void WorkerWService_BuildHostTargets_OrdersProgmanBeforeWorkerW_AndHonorsPreferredHost()
    {
        var progman = new IntPtr(0x1001);
        var defViewHost = new IntPtr(0x1002);
        var defViewChild = new IntPtr(0x1003);
        var workerW = new IntPtr(0x1004);

        var fullDiscovery = new WorkerWDiscovery(
            progman,
            defViewHost,
            defViewChild,
            workerW,
            new PixelRect(0, 0, 1920, 1080),
            1,
            HostingFeasible: true,
            Source: "child WorkerW",
            Notes: string.Empty);

        var defaultTargets = WorkerWService.BuildHostTargets(fullDiscovery, IntPtr.Zero);
        Assert.Equal(2, defaultTargets.Count);
        Assert.Equal("Progman", defaultTargets[0].HostName);
        Assert.Equal(progman, defaultTargets[0].Hwnd);
        Assert.Equal(defViewChild, defaultTargets[0].InsertAfter);
        Assert.Equal("WorkerW", defaultTargets[1].HostName);
        Assert.Equal(workerW, defaultTargets[1].Hwnd);
        Assert.Equal(IntPtr.Zero, defaultTargets[1].InsertAfter);

        // Preferred host pins to only that host.
        var preferredProgman = WorkerWService.BuildHostTargets(fullDiscovery, progman);
        var progmanTarget = Assert.Single(preferredProgman);
        Assert.Equal(progman, progmanTarget.Hwnd);
        Assert.Equal(defViewChild, progmanTarget.InsertAfter);

        var preferredWorkerW = WorkerWService.BuildHostTargets(fullDiscovery, workerW);
        var workerTarget = Assert.Single(preferredWorkerW);
        Assert.Equal(workerW, workerTarget.Hwnd);
        Assert.Equal(IntPtr.Zero, workerTarget.InsertAfter);

        // If WorkerW == Progman, do not emit duplicate target.
        var sameHandleDiscovery = fullDiscovery with { WorkerW = progman };
        var deduplicated = WorkerWService.BuildHostTargets(sameHandleDiscovery, IntPtr.Zero);
        Assert.Single(deduplicated);

        // Preferred Progman without DefViewChild yields no host target.
        var noDefViewDiscovery = fullDiscovery with { DefViewChild = IntPtr.Zero };
        Assert.Empty(WorkerWService.BuildHostTargets(noDefViewDiscovery, progman));
    }

    [Theory]
    [InlineData(0, 0u, 0L)]
    [InlineData(0x12345678, 0x9ABCDEF0u, 0x12345678_9ABCDEF0L)]
    [InlineData(0, 0x80000001u, 0x00000000_80000001L)] // LowPart bit 31 must not sign-extend
    [InlineData(-1, 0x00000042u, unchecked((long)0xFFFFFFFF_00000042UL))]
    public void ToLuid64_PreservesHighAndUnsignedLowParts_Consistently(
        int highPart,
        uint lowPart,
        long expected)
    {
        var nativeLuid = new NativeMethods.LUID
        {
            HighPart = highPart,
            LowPart = lowPart,
        };
        var vorticeLuid = (Luid)expected;

        Assert.Equal(highPart, vorticeLuid.HighPart);
        Assert.Equal(lowPart, vorticeLuid.LowPart);
        Assert.Equal(expected, MonitorService.ToLuid64(nativeLuid));
        Assert.Equal(expected, DCompRevealOverlay.ToLuid64(vorticeLuid));
    }

    [Fact]
    public void DCompRevealOverlay_IsAdapterDeviceReusable_ChecksDesiredAndBoundLuids()
    {
        Assert.True(DCompRevealOverlay.IsAdapterDeviceReusable(0, 0x1111, 0x2222));
        Assert.True(DCompRevealOverlay.IsAdapterDeviceReusable(0x1111, 0x1111, 0x2222));
        Assert.True(DCompRevealOverlay.IsAdapterDeviceReusable(0x2222, 0x1111, 0x2222));
        Assert.False(DCompRevealOverlay.IsAdapterDeviceReusable(0x3333, 0x1111, 0x2222));
    }

    [Fact]
    public void DCompRevealOverlay_MatchesMonitorOutput_MatchesByHandleOrCaseInsensitiveDeviceName()
    {
        var monitorWithHandle = CreateMonitor(@"\\.\DISPLAY2", hMonitor: 0xABCD);
        Assert.True(DCompRevealOverlay.MatchesMonitorOutput(monitorWithHandle, 0xABCD, @"\\.\DISPLAY9"));
        Assert.True(DCompRevealOverlay.MatchesMonitorOutput(monitorWithHandle, 0x9999, @"\\.\display2"));
        Assert.False(DCompRevealOverlay.MatchesMonitorOutput(monitorWithHandle, 0x9999, @"\\.\DISPLAY1"));

        // Zero HMonitor on MonitorInfo must not match outputMonitor == 0 unless DeviceName matches.
        var monitorWithoutHandle = CreateMonitor(@"\\.\DISPLAY2", hMonitor: 0);
        Assert.False(DCompRevealOverlay.MatchesMonitorOutput(monitorWithoutHandle, 0, @"\\.\DISPLAY1"));
        Assert.True(DCompRevealOverlay.MatchesMonitorOutput(monitorWithoutHandle, 0, @"\\.\DISPLAY2"));
    }

    [Fact]
    public void MonitorService_ApplyFriendlyNameSuffixes_DisambiguatesDuplicatesByPosition()
    {
        var monitors = new List<MonitorInfo>
        {
            CreateMonitor(@"\\.\DISPLAY2", left: 1920, top: 0, friendlyName: "DELL U2720Q"),
            CreateMonitor(@"\\.\DISPLAY1", left: 0, top: 0, friendlyName: "dell u2720q"),
            CreateMonitor(@"\\.\DISPLAY3", left: 3840, top: 0, friendlyName: "LG UltraGear"),
        };

        MonitorService.ApplyFriendlyNameSuffixes(monitors);

        Assert.Equal("DELL U2720Q (2)", monitors[0].FriendlyName);
        Assert.Equal("DELL U2720Q (1)", monitors[1].FriendlyName);
        Assert.Equal("LG UltraGear", monitors[2].FriendlyName);
    }

    [Fact]
    public void MonitorService_Signature_ChangesWhenAdapterLuidChanges()
    {
        var monitorA = CreateMonitor(@"\\.\DISPLAY1", adapterLuid: 0x0000_0001_0001_0001L);
        var monitorB = CreateMonitor(@"\\.\DISPLAY1", adapterLuid: 0x0000_0001_0001_0002L);
        var monitorASame = CreateMonitor(@"\\.\DISPLAY1", adapterLuid: 0x0000_0001_0001_0001L);

        var sigA = MonitorService.Signature(new[] { monitorA });
        var sigB = MonitorService.Signature(new[] { monitorB });
        var sigASame = MonitorService.Signature(new[] { monitorASame });

        Assert.Equal(sigA, sigASame);
        Assert.NotEqual(sigA, sigB);
    }
}
