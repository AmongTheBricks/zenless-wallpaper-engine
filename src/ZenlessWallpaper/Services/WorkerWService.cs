using System.Runtime.InteropServices;
using System.Text;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Services;

internal sealed record WorkerWDiscovery(
    IntPtr Progman,
    IntPtr DefViewHost,
    IntPtr DefViewChild,
    IntPtr WorkerW,
    PixelRect? WorkerWRect,
    int WorkerWCandidates,
    bool HostingFeasible,
    string Source,
    string Notes);

internal sealed record HostAttempt(
    string HostName,
    IntPtr Host,
    IntPtr InsertAfter,
    IntPtr PreviousParent,
    int SetParentError,
    bool ClientToScreenOk,
    int ClientOriginX,
    int ClientOriginY,
    int RequestedX,
    int RequestedY,
    bool SetWindowPosOk,
    int SetWindowPosError,
    uint SetWindowPosFlags,
    IntPtr Ancestor,
    IntPtr GetParentResult,
    PixelRect? ActualRect,
    bool AncestorOk,
    bool Visible,
    bool RectOk,
    bool Success);

internal sealed record HostChainResult(
    bool Success,
    IntPtr Host,
    string HostName,
    IReadOnlyList<HostAttempt> Attempts,
    string Detail);

/// <summary>
/// Locates Explorer's desktop host. The icon layer is always kept above the
/// overlay. Host order: Progman (inserted behind SHELLDLL_DefView), then the
/// desktop WorkerW (which may be a top-level sibling or a child of Progman).
/// </summary>
internal sealed class WorkerWService
{
    private const long MinimumUsableArea = 200_000;
    private const int RectTolerancePixels = 2;

    public WorkerWDiscovery Discover()
    {
        // Explorer only spawns a desktop WorkerW in response to WM_SPAWN_WORKER.
        // The Progman/DefView fallback alone cannot leave room for overlays
        // below DefView when Explorer has not created the WorkerW, so try to
        // spawn it when none exists. The invariant is strict: never send the
        // message while a WorkerW handle is already present, because that
        // makes Explorer reshuffle/recreate WorkerW and breaks the cached
        // handles the overlays were hosted against.
        var discovery = DiscoverCore();
        if (discovery.WorkerW != IntPtr.Zero || discovery.Progman == IntPtr.Zero)
        {
            return discovery;
        }

        var notes = new StringBuilder();
        var progman = discovery.Progman;

        SendSpawnMessage(progman, 0, 0, notes);
        LogService.Info(
            $"WorkerW missing; sent WM_SPAWN_WORKER (0,0) to progman=0x{progman.ToInt64():X}.");

        // Give Explorer a short window to create the WorkerW before trying the
        // Windows 11 24H2/26H2 (0x0D,0x01) parameter pair.
        var rechecked = WaitForWorkerW();
        if (rechecked.WorkerW == IntPtr.Zero)
        {
            SendSpawnMessage(progman, 0x0D, 0x01, notes);
            LogService.Info(
                "WorkerW still missing after (0,0); sent WM_SPAWN_WORKER (0x0D,0x01).");
            rechecked = WaitForWorkerW();
        }

        var combinedNotes = $"{notes.ToString().Trim()} {rechecked.Notes}".Trim();
        return rechecked with { Notes = combinedNotes };
    }

    /// <summary>
    /// Re-runs discovery a few times with a short delay. Explorer creates the
    /// desktop WorkerW asynchronously, so the first recheck can legitimately
    /// still see nothing even after a successful spawn message.
    /// </summary>
    private WorkerWDiscovery WaitForWorkerW()
    {
        var result = DiscoverCore();
        for (var attempt = 0; attempt < 2 && result.WorkerW == IntPtr.Zero; attempt++)
        {
            try
            {
                Thread.Sleep(75);
            }
            catch
            {
                // A sleep interruption only ends the short wait; discovery is
                // still authoritative.
            }

            result = DiscoverCore();
        }

        return result;
    }

    private WorkerWDiscovery DiscoverCore()
    {
        var notes = new StringBuilder();
        var progman = NativeMethods.FindWindow("Progman", null);
        var defViewHost = IntPtr.Zero;
        var defViewChild = IntPtr.Zero;
        var workerW = IntPtr.Zero;
        var workerRect = (PixelRect?)null;
        var source = "none";
        var candidates = 0;

        if (progman == IntPtr.Zero)
        {
            notes.Append("Progman not found. ");
            LogService.Warn("WorkerW discovery: Progman not found.");
        }
        else
        {
            defViewHost = FindDefViewHost(out defViewChild);
            if (defViewHost != IntPtr.Zero)
            {
                var sibling = NativeMethods.FindWindowEx(
                    IntPtr.Zero,
                    defViewHost,
                    "WorkerW",
                    null);

                if (IsUsableWorkerW(sibling, out var siblingRect))
                {
                    workerW = sibling;
                    workerRect = siblingRect;
                    source = "top-level sibling";
                }
            }

            if (workerW == IntPtr.Zero)
            {
                notes.Append("Top-level sibling search failed. ");
            }
        }

        candidates = CountWorkerWWindows();

        if (workerW == IntPtr.Zero)
        {
            workerW = FindLargestUsableTopLevelWorkerW(out workerRect);
            if (workerW != IntPtr.Zero)
            {
                source = "top-level fallback";
                notes.Append("Used largest top-level WorkerW fallback. ");
            }
        }

        if (workerW == IntPtr.Zero && (defViewHost != IntPtr.Zero || progman != IntPtr.Zero))
        {
            var searchRoot = defViewHost != IntPtr.Zero ? defViewHost : progman;
            workerW = FindLargestUsableChildWorkerW(searchRoot, out workerRect);
            if (workerW == IntPtr.Zero && progman != IntPtr.Zero && progman != searchRoot)
            {
                workerW = FindLargestUsableChildWorkerW(progman, out workerRect);
            }

            if (workerW != IntPtr.Zero)
            {
                source = "child WorkerW of Progman/DefView host";
                notes.Append("Used desktop WorkerW nested under Progman (Windows 11 layout). ");
            }
        }

        var progmanFallback = progman != IntPtr.Zero && defViewChild != IntPtr.Zero;
        var feasible = workerW != IntPtr.Zero || progmanFallback;

        if (!feasible)
        {
            notes.Append(
                "Neither a desktop-sized WorkerW nor the Progman/DefView layer was found; " +
                "overlay hosting will be skipped. ");
            LogService.Warn(
                $"WorkerW discovery failed (progman=0x{progman.ToInt64():X}, " +
                $"defViewHost=0x{defViewHost.ToInt64():X}).");
        }
        else
        {
            if (workerW == IntPtr.Zero && progmanFallback)
            {
                source = "Progman (DefView z-order fallback)";
                notes.Append("No usable WorkerW; the Progman/DefView host chain will be used. ");
            }

            LogService.Info(
                $"WorkerW discovered ({source}): progman=0x{progman.ToInt64():X}, " +
                $"defViewHost=0x{defViewHost.ToInt64():X}, " +
                $"workerW=0x{workerW.ToInt64():X}, rect={(workerRect?.ToString() ?? "unknown")}, " +
                $"candidates={candidates}.");
        }

        return new WorkerWDiscovery(
            progman,
            defViewHost,
            defViewChild,
            workerW,
            workerRect,
            candidates,
            feasible,
            source,
            notes.ToString().Trim());
    }

    /// <summary>
    /// Attempts to host the window. When <paramref name="preferredHost"/> is
    /// supplied, only that host is attempted (one chosen host for the session).
    /// Otherwise the ordered chain starts with Progman/DefView, then WorkerW.
    /// The probe mode passes <paramref name="probeAllHosts"/> to exercise every
    /// host even after one succeeds.
    /// </summary>
    public HostChainResult TryHostOverlay(
        IntPtr overlayHwnd,
        WorkerWDiscovery discovery,
        PixelRect bounds,
        IntPtr preferredHost,
        bool probeAllHosts = false)
    {
        var attempts = new List<HostAttempt>();
        var targets = BuildHostTargets(discovery, preferredHost);
        var chosenHost = IntPtr.Zero;
        var chosenName = string.Empty;

        if (overlayHwnd == IntPtr.Zero)
        {
            return new HostChainResult(false, IntPtr.Zero, string.Empty, attempts, "overlay HWND is zero");
        }

        foreach (var target in targets)
        {
            var attempt = AttemptHost(overlayHwnd, target, bounds);
            attempts.Add(attempt);
            LogService.Info(FormatAttempt(attempt));

            if (attempt.Success && chosenHost == IntPtr.Zero)
            {
                chosenHost = target.Hwnd;
                chosenName = target.HostName;
            }

            if (attempt.Success && !probeAllHosts)
            {
                break;
            }
        }

        var detail = chosenHost != IntPtr.Zero
            ? $"{chosenName} accepted the overlay"
            : targets.Count == 0
                ? "no eligible desktop host"
                : "all desktop host attempts failed";

        LogService.Info(
            $"Host chain result: success={chosenHost != IntPtr.Zero}, " +
            $"chosen={(chosenHost != IntPtr.Zero ? $"0x{chosenHost.ToInt64():X} ({chosenName})" : "(none)")}, " +
            $"attempts={attempts.Count}, detail={detail}.");

        return new HostChainResult(
            chosenHost != IntPtr.Zero,
            chosenHost,
            chosenName,
            attempts,
            detail);
    }

    public bool IsHosted(IntPtr overlayHwnd, IntPtr hostHwnd)
    {
        if (overlayHwnd == IntPtr.Zero || hostHwnd == IntPtr.Zero)
        {
            return false;
        }

        return NativeMethods.IsWindow(overlayHwnd)
            && NativeMethods.IsWindow(hostHwnd)
            && NativeMethods.GetAncestor(overlayHwnd, NativeMethods.GA_PARENT) == hostHwnd;
    }

    public bool IsValid(IntPtr hwnd) => hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd);

    private static HostAttempt AttemptHost(IntPtr overlayHwnd, HostTarget target, PixelRect bounds)
    {
        Marshal.SetLastPInvokeError(0);
        var previousParent = NativeMethods.SetParent(overlayHwnd, target.Hwnd);
        var setParentError = Marshal.GetLastWin32Error();

        var origin = new NativeMethods.POINT();
        var clientToScreenOk = NativeMethods.ClientToScreen(target.Hwnd, ref origin);
        var requestedX = bounds.Left - origin.X;
        var requestedY = bounds.Top - origin.Y;

        var flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW;
        if (target.InsertAfter == IntPtr.Zero)
        {
            flags |= NativeMethods.SWP_NOZORDER;
        }

        Marshal.SetLastPInvokeError(0);
        var setWindowPosOk = NativeMethods.SetWindowPos(
            overlayHwnd,
            target.InsertAfter,
            requestedX,
            requestedY,
            bounds.Width,
            bounds.Height,
            flags);
        var setWindowPosError = Marshal.GetLastWin32Error();

        var ancestor = NativeMethods.GetAncestor(overlayHwnd, NativeMethods.GA_PARENT);
        var getParent = NativeMethods.GetParent(overlayHwnd);
        var visible = NativeMethods.IsWindowVisible(overlayHwnd);
        var actualRect = TryGetWindowRect(overlayHwnd);

        var ancestorOk = ancestor == target.Hwnd;
        var rectOk = actualRect is { } rect
            && Math.Abs(rect.Left - bounds.Left) <= RectTolerancePixels
            && Math.Abs(rect.Top - bounds.Top) <= RectTolerancePixels
            && Math.Abs(rect.Width - bounds.Width) <= RectTolerancePixels
            && Math.Abs(rect.Height - bounds.Height) <= RectTolerancePixels;
        var success = ancestorOk && visible && rectOk;

        return new HostAttempt(
            target.HostName,
            target.Hwnd,
            target.InsertAfter,
            previousParent,
            setParentError,
            clientToScreenOk,
            origin.X,
            origin.Y,
            requestedX,
            requestedY,
            setWindowPosOk,
            setWindowPosError,
            flags,
            ancestor,
            getParent,
            actualRect,
            ancestorOk,
            visible,
            rectOk,
            success);
    }

    private static string FormatAttempt(HostAttempt attempt)
    {
        var actual = attempt.ActualRect is { } rect
            ? $"({rect.Left},{rect.Top}) {rect.Width}x{rect.Height}"
            : "(unavailable)";

        return
            $"Host attempt '{attempt.HostName}':{Environment.NewLine}" +
            $"  hwnd host=0x{attempt.Host.ToInt64():X}, insertAfter=0x{attempt.InsertAfter.ToInt64():X}{Environment.NewLine}" +
            $"  SetParent previousParent=0x{attempt.PreviousParent.ToInt64():X}, lastError={attempt.SetParentError}{Environment.NewLine}" +
            $"  ClientToScreen ok={attempt.ClientToScreenOk}, origin=({attempt.ClientOriginX},{attempt.ClientOriginY}); " +
            $"requested child=({attempt.RequestedX},{attempt.RequestedY}){Environment.NewLine}" +
            $"  SetWindowPos ok={attempt.SetWindowPosOk}, lastError={attempt.SetWindowPosError}, " +
            $"flags=0x{attempt.SetWindowPosFlags:X}{Environment.NewLine}" +
            $"  GetAncestor(GA_PARENT)=0x{attempt.Ancestor.ToInt64():X}, " +
            $"GetParent=0x{attempt.GetParentResult.ToInt64():X}, ancestorOk={attempt.AncestorOk}{Environment.NewLine}" +
            $"  actualRect={actual}, rectOk={attempt.RectOk}, visible={attempt.Visible}, " +
            $"success={attempt.Success}";
    }

    internal static List<HostTarget> BuildHostTargets(WorkerWDiscovery discovery, IntPtr preferredHost)
    {
        var targets = new List<HostTarget>();

        if (preferredHost != IntPtr.Zero)
        {
            if (preferredHost == discovery.Progman)
            {
                if (discovery.DefViewChild != IntPtr.Zero)
                {
                    targets.Add(new HostTarget("Progman", preferredHost, discovery.DefViewChild));
                }
            }
            else if (preferredHost == discovery.WorkerW)
            {
                targets.Add(new HostTarget(GetWorkerWName(discovery), preferredHost, IntPtr.Zero));
            }
            else
            {
                targets.Add(new HostTarget("preferred host", preferredHost, IntPtr.Zero));
            }

            return targets;
        }

        if (discovery.Progman != IntPtr.Zero && discovery.DefViewChild != IntPtr.Zero)
        {
            // Place the overlay immediately behind SHELLDLL_DefView so icons
            // remain above it, without ever treating Progman as a wallpaper
            // WorkerW.
            targets.Add(new HostTarget("Progman", discovery.Progman, discovery.DefViewChild));
        }

        if (discovery.WorkerW != IntPtr.Zero && discovery.WorkerW != discovery.Progman)
        {
            targets.Add(new HostTarget(GetWorkerWName(discovery), discovery.WorkerW, IntPtr.Zero));
        }

        return targets;
    }

    private static string GetWorkerWName(WorkerWDiscovery discovery)
    {
        if (discovery.WorkerW == IntPtr.Zero)
        {
            return "WorkerW";
        }

        return NativeMethods.GetParent(discovery.WorkerW) == discovery.Progman
            ? "child WorkerW"
            : "WorkerW";
    }

    internal sealed record HostTarget(string HostName, IntPtr Hwnd, IntPtr InsertAfter);

    private static void SendSpawnMessage(IntPtr progman, int wParam, int lParam, StringBuilder notes)
    {
        try
        {
            var result = NativeMethods.SendMessageTimeout(
                progman,
                NativeMethods.WM_SPAWN_WORKER,
                new IntPtr(wParam),
                new IntPtr(lParam),
                NativeMethods.SMTO_NORMAL | NativeMethods.SMTO_ABORTIFHUNG,
                1000,
                out _);

            if (result == IntPtr.Zero)
            {
                notes.Append($"0x052C({wParam},{lParam}) returned no result. ");
            }
        }
        catch (Exception exception)
        {
            notes.Append($"0x052C({wParam},{lParam}) failed: {exception.Message}. ");
            LogService.Exception("WorkerW spawn message failed", exception);
        }
    }

    private static IntPtr FindDefViewHost(out IntPtr defViewChild)
    {
        var host = IntPtr.Zero;
        var child = IntPtr.Zero;

        NativeMethods.EnumWindows(
            (hwnd, _) =>
            {
                var candidate = NativeMethods.FindWindowEx(
                    hwnd,
                    IntPtr.Zero,
                    "SHELLDLL_DefView",
                    null);

                if (candidate == IntPtr.Zero)
                {
                    return true;
                }

                host = hwnd;
                child = candidate;
                return false;
            },
            IntPtr.Zero);

        defViewChild = child;
        return host;
    }

    private static IntPtr FindLargestUsableTopLevelWorkerW(out PixelRect? rect)
    {
        var best = IntPtr.Zero;
        var bestArea = -1L;
        PixelRect? bestRect = null;

        NativeMethods.EnumWindows(
            (hwnd, _) =>
            {
                if (!IsUsableWorkerW(hwnd, out var windowRect))
                {
                    return true;
                }

                var area = (long)windowRect.Width * windowRect.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = hwnd;
                    bestRect = windowRect;
                }

                return true;
            },
            IntPtr.Zero);

        rect = bestRect;
        return best;
    }

    private static IntPtr FindLargestUsableChildWorkerW(IntPtr parent, out PixelRect? rect)
    {
        var best = IntPtr.Zero;
        var bestArea = -1L;
        PixelRect? bestRect = null;

        NativeMethods.EnumChildWindows(
            parent,
            (hwnd, _) =>
            {
                if (!IsUsableWorkerW(hwnd, out var windowRect))
                {
                    return true;
                }

                var area = (long)windowRect.Width * windowRect.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = hwnd;
                    bestRect = windowRect;
                }

                return true;
            },
            IntPtr.Zero);

        rect = bestRect;
        return best;
    }

    private static bool IsUsableWorkerW(IntPtr hwnd, out PixelRect rect)
    {
        rect = default;

        if (hwnd == IntPtr.Zero
            || !string.Equals(GetClassName(hwnd), "WorkerW", StringComparison.Ordinal))
        {
            return false;
        }

        if (NativeMethods.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(hwnd, out var windowRect))
        {
            return false;
        }

        var width = Math.Max(0, windowRect.Width);
        var height = Math.Max(0, windowRect.Height);
        if ((long)width * height < MinimumUsableArea)
        {
            return false;
        }

        rect = new PixelRect(windowRect.Left, windowRect.Top, width, height);
        return true;
    }

    private static int CountWorkerWWindows()
    {
        var count = 0;
        NativeMethods.EnumWindows(
            (hwnd, _) =>
            {
                if (string.Equals(GetClassName(hwnd), "WorkerW", StringComparison.Ordinal))
                {
                    count++;
                }

                return true;
            },
            IntPtr.Zero);

        return count;
    }

    private static PixelRect? TryGetWindowRect(IntPtr hwnd)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return null;
        }

        return new PixelRect(
            rect.Left,
            rect.Top,
            Math.Max(0, rect.Width),
            Math.Max(0, rect.Height));
    }

    private static string GetClassName(IntPtr hwnd)
    {
        var buffer = new StringBuilder(256);
        var length = NativeMethods.GetClassName(hwnd, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : string.Empty;
    }
}
