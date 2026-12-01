using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Reveal;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Read-only diagnostics paths. Neither mode creates windows, tray icons,
/// timers or mutexes, and neither calls SetWallpaper.
/// </summary>
internal static class DiagnosticsService
{
    public static int Run(
        string? libraryArgument,
        ConfigService configService,
        LibraryService libraryService,
        MonitorService monitorService)
    {
        var report = new StringBuilder();
        try
        {
            BuildReport(report, libraryArgument, configService, libraryService, monitorService);
        }
        catch (Exception exception)
        {
            report.AppendLine();
            report.AppendLine("[FATAL] Diagnostics failed before completing:");
            report.AppendLine(exception.ToString());
        }

        var tempPath = Path.Combine(Path.GetTempPath(), "zenless-wallpaper-diagnostics.txt");
        WriteReport(tempPath, report);
        return 0;
    }

    public static int RunWallpaperMap(MonitorService monitorService)
    {
        var report = new StringBuilder();
        report.AppendLine("Zenless Wallpaper - wallpaper map (read-only)");
        report.AppendLine("=============================================");
        report.AppendLine($"Generated: {DateTimeOffset.Now:O}");
        report.AppendLine($"Process: {Environment.ProcessPath ?? "(unknown)"}");
        report.AppendLine($"Process id: {Environment.ProcessId}; session id: {TryGetSessionId()}");
        report.AppendLine($"OS: {Environment.OSVersion.VersionString}");
        report.AppendLine("No SetWallpaper call is made by this mode.");
        report.AppendLine();

        IReadOnlyList<MonitorInfo> monitors = Array.Empty<MonitorInfo>();
        try
        {
            monitors = monitorService.GetMonitors();
            report.AppendLine("[Display monitors]");
            report.AppendLine($"Count: {monitors.Count}");
            foreach (var monitor in monitors)
            {
                report.AppendLine(
                    $"  {monitor.DeviceName} | primary={(monitor.IsPrimary ? "yes" : "no")} | " +
                    $"bounds=({monitor.Bounds.Left},{monitor.Bounds.Top}) " +
                    $"{monitor.Bounds.Width}x{monitor.Bounds.Height} | " +
                    $"dpi={monitor.DpiX}x{monitor.DpiY} | scale={monitor.ScaleLabel} | " +
                    $"refresh={monitor.RefreshHz}Hz");
            }

            var snapshot = new WallpaperService().GetSnapshot(monitors);
            AppendWallpaperSection(report, snapshot);
        }
        catch (Exception exception)
        {
            report.AppendLine();
            report.AppendLine("[FATAL] Wallpaper map failed:");
            report.AppendLine(exception.ToString());
        }

        var tempPath = Path.Combine(Path.GetTempPath(), "zenless-wallpaper-map.txt");
        WriteReport(tempPath, report);
        return 0;
    }

    private static void BuildReport(
        StringBuilder report,
        string? libraryArgument,
        ConfigService configService,
        LibraryService libraryService,
        MonitorService monitorService)
    {
        report.AppendLine("Zenless Wallpaper - diagnostics (v2)");
        report.AppendLine("====================================");
        report.AppendLine($"Generated: {DateTimeOffset.Now:O}");
        report.AppendLine($"Process: {Environment.ProcessPath ?? "(unknown)"}");
        report.AppendLine($"Process id: {Environment.ProcessId}; session id: {TryGetSessionId()}");
        report.AppendLine($"Base directory: {AppContext.BaseDirectory}");
        report.AppendLine($"OS: {Environment.OSVersion.VersionString}");
        report.AppendLine($"64-bit process: {Environment.Is64BitProcess}; interactive: {Environment.UserInteractive}");
        report.AppendLine();

        // Configuration -----------------------------------------------------
        var config = configService.Load();
        var configExists = File.Exists(configService.ConfigPath);
        report.AppendLine("[Config]");
        report.AppendLine($"Path: {configService.ConfigPath}");
        report.AppendLine($"Exists: {(configExists ? "yes" : "no")}");

        if (configExists)
        {
            try
            {
                var info = new FileInfo(configService.ConfigPath);
                report.AppendLine($"Bytes: {info.Length}; last write: {info.LastWriteTime:O}");

                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(configService.ConfigPath));
                    report.AppendLine("JSON parse: OK");
                }
                catch (Exception exception)
                {
                    report.AppendLine($"JSON parse: FAILED ({exception.Message})");
                }
            }
            catch (Exception exception)
            {
                report.AppendLine($"File metadata unavailable: {exception.Message}");
            }
        }

        report.AppendLine($"Version: {config.Version}");
        report.AppendLine($"LibraryFolder (config): {config.LibraryFolder ?? "(null)"}");
        report.AppendLine($"RadiusUnits: {config.RadiusUnits:0.#}");
        report.AppendLine($"EdgeBlurUnits: {config.EdgeBlurUnits:0.##}");
        if (config.MonitorDiagonalInches.Count == 0)
        {
            report.AppendLine(
                $"MonitorDiagonalInches: (default {AppConfig.DefaultMonitorDiagonalInches:0.##}in)");
        }
        else
        {
            report.AppendLine("MonitorDiagonalInches:");
            foreach (var pair in config.MonitorDiagonalInches
                         .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                report.AppendLine($"  {pair.Key} => {pair.Value:0.##}in");
            }
        }

        report.AppendLine($"TrailSpeed: {config.TrailSpeed:0.00}");
        report.AppendLine($"StartWithWindows: {config.StartWithWindows.ToString().ToLowerInvariant()}");
        report.AppendLine($"Assignments: {config.Assignments.Count}");

        if (config.Assignments.Count > 0)
        {
            foreach (var assignment in config.Assignments
                         .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                report.AppendLine(
                    $"  {assignment.Key} => {(string.IsNullOrWhiteSpace(assignment.Value) ? "(None)" : assignment.Value)}");
            }
        }

        report.AppendLine();
        report.AppendLine($"CLI --library: {libraryArgument ?? "(not supplied)"}");

        // Library -----------------------------------------------------------
        var resolution = libraryService.Resolve(libraryArgument, config.LibraryFolder);
        var statuses = resolution.Path is null
            ? Array.Empty<CharacterFolderStatus>()
            : libraryService.Inspect(resolution.Path).ToArray();
        var completePairs = statuses.Count(status => status.HasPair);

        report.AppendLine();
        report.AppendLine("[Library]");
        report.AppendLine($"Source: {resolution.Source}");
        report.AppendLine($"Effective path: {resolution.Path ?? "(none)"}");
        report.AppendLine($"Exists: {(resolution.Path is not null && Directory.Exists(resolution.Path) ? "yes" : "no")}");
        report.AppendLine($"Characters with complete image-c0/image-c3 pairs: {completePairs}");

        if (statuses.Length == 0)
        {
            report.AppendLine("No character folders found.");
        }
        else
        {
            report.AppendLine("Folders containing image-c0.png and/or image-c3.png:");
            foreach (var status in statuses)
            {
                report.AppendLine(
                    $"  {status.Name,-16} " +
                    $"image-c0={(status.HasBase ? "OK" : "MISSING")} ({status.BaseBytes} B), " +
                    $"image-c3={(status.HasReveal ? "OK" : "MISSING")} ({status.RevealBytes} B), " +
                    $"pair={(status.HasPair ? "OK" : "INCOMPLETE")}");
            }
        }

        // Monitors ----------------------------------------------------------
        var monitors = monitorService.GetMonitors();
        report.AppendLine();
        report.AppendLine("[Monitors]");
        report.AppendLine($"Count: {monitors.Count}");

        foreach (var monitor in monitors)
        {
            var diagonalInches = config.GetMonitorDiagonalInches(monitor.DeviceName);
            var pxPerUnit = RevealManager.ResolvePixelsPerUnit(monitor, diagonalInches);
            var (radiusPx, featherPx) = RevealManager.ResolveCircleMetrics(
                monitor,
                config.RadiusUnits,
                config.EdgeBlurUnits,
                diagonalInches);

            var width = (double)monitor.Bounds.Width;
            var height = (double)monitor.Bounds.Height;
            var ppi = Math.Sqrt((width * width) + (height * height)) / diagonalInches;

            var hasExplicitDiagonal = false;
            if (config.MonitorDiagonalInches is not null)
            {
                foreach (var key in config.MonitorDiagonalInches.Keys)
                {
                    if (string.Equals(
                            key?.Trim(),
                            monitor.DeviceName,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        hasExplicitDiagonal = true;
                        break;
                    }
                }
            }

            report.AppendLine(
                $"  {monitor.DeviceName} | primary={(monitor.IsPrimary ? "yes" : "no")} | " +
                $"bounds=({monitor.Bounds.Left},{monitor.Bounds.Top}) {monitor.Bounds.Width}x{monitor.Bounds.Height} | " +
                $"work=({monitor.WorkArea.Left},{monitor.WorkArea.Top}) {monitor.WorkArea.Width}x{monitor.WorkArea.Height} | " +
                $"dpi={monitor.DpiX}x{monitor.DpiY} | scale={monitor.ScaleLabel} | " +
                $"refresh={monitor.RefreshHz}Hz | diag={diagonalInches:0.##}in" +
                $"{(hasExplicitDiagonal ? string.Empty : " (default)")} | " +
                $"pxPerUnit={pxPerUnit:0.###} | ppi={ppi:0.#} | " +
                $"reveal={radiusPx:0.#}px/{featherPx:0.#}px");
            report.AppendLine($"MonitorRefresh: {monitor.DeviceName}={monitor.RefreshHz}Hz");
        }

        if (monitors.Count == 0)
        {
            report.AppendLine("  (none - the process may not be in an interactive desktop session)");
        }

        // Wallpaper ---------------------------------------------------------
        var wallpaperSnapshot = new WallpaperService().GetSnapshot(monitors);
        AppendWallpaperSection(report, wallpaperSnapshot);

        // Summary -----------------------------------------------------------
        var mapped = wallpaperSnapshot.Bindings.Count(binding => binding.Display is not null);
        report.AppendLine();
        report.AppendLine("[Summary]");
        report.AppendLine("Base layer: real Windows wallpaper via IDesktopWallpaper (no full-screen overlay).");
        report.AppendLine($"Characters (complete c0/c3 pairs): {completePairs}");
        report.AppendLine($"Monitors enumerated: {monitors.Count}");
        report.AppendLine($"Wallpaper COM available: {(wallpaperSnapshot.ComAvailable ? "yes" : "no")}");
        report.AppendLine(
            $"Wallpaper monitors mapped: {mapped}/{wallpaperSnapshot.Bindings.Count}");
        report.AppendLine($"Assigned monitors in config: {config.Assignments.Count}");
        report.AppendLine(
            $"Ready for wallpaper mode: " +
            $"{(completePairs > 0 && monitors.Count > 0 && wallpaperSnapshot.ComAvailable && mapped == wallpaperSnapshot.Bindings.Count && wallpaperSnapshot.Bindings.Count > 0 ? "yes" : "no")}");
        report.AppendLine("No windows were created and the real wallpaper was not modified.");
    }

    private static void AppendWallpaperSection(StringBuilder report, WallpaperSnapshot snapshot)
    {
        report.AppendLine();
        report.AppendLine("[Wallpaper]");
        report.AppendLine($"COM available: {(snapshot.ComAvailable ? "yes" : "no")}");

        if (!string.IsNullOrWhiteSpace(snapshot.Error))
        {
            report.AppendLine($"Error: {snapshot.Error}");
        }

        report.AppendLine($"Monitor count: {snapshot.MonitorCount}");
        report.AppendLine($"Position: {FormatPosition(snapshot.Position)}");
        report.AppendLine($"Background color: {FormatColor(snapshot.BackgroundColor)}");

        if (!string.IsNullOrWhiteSpace(snapshot.PositionError))
        {
            report.AppendLine($"Position error: {snapshot.PositionError}");
        }

        if (!string.IsNullOrWhiteSpace(snapshot.BackgroundColorError))
        {
            report.AppendLine($"Background color error: {snapshot.BackgroundColorError}");
        }

        report.AppendLine($"Originals file: {snapshot.OriginalsPath}");
        report.AppendLine($"Originals exists: {(snapshot.OriginalsFileExists ? "yes" : "no")}");
        report.AppendLine($"Originals saved entries: {snapshot.SavedOriginalCount?.ToString() ?? "(unknown)"}");
        report.AppendLine($"Saved original position: {FormatSavedPosition(snapshot.SavedOriginalPosition)}");
        report.AppendLine($"Saved original background color: {FormatColor(snapshot.SavedOriginalBackgroundColor)}");

        if (!string.IsNullOrWhiteSpace(snapshot.OriginalsReadError))
        {
            report.AppendLine($"Originals read error: {snapshot.OriginalsReadError}");
        }

        if (snapshot.Bindings.Count == 0)
        {
            report.AppendLine("No wallpaper monitors were returned.");
        }
        else
        {
            report.AppendLine("Wallpaper monitors:");
            for (var index = 0; index < snapshot.Bindings.Count; index++)
            {
                var binding = snapshot.Bindings[index];
                report.AppendLine(
                    $"  [{index}] ID='{binding.Monitor.MonitorId}' " +
                    $"rect={(binding.Monitor.Rect?.ToString() ?? "(unknown)")} -> " +
                    $"{(binding.Display is null ? "(unmatched)" : binding.Display.DeviceName)} " +
                    $"[{binding.Mapping}]");
                report.AppendLine(
                    $"       current wallpaper: {binding.Monitor.CurrentWallpaper ?? "(unknown)"}");

                if (!string.IsNullOrWhiteSpace(binding.Monitor.RectError))
                {
                    report.AppendLine($"       rect error: {binding.Monitor.RectError}");
                }

                if (!string.IsNullOrWhiteSpace(binding.Monitor.WallpaperError))
                {
                    report.AppendLine($"       wallpaper error: {binding.Monitor.WallpaperError}");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(snapshot.MappingNotes))
        {
            report.AppendLine($"Mapping notes: {snapshot.MappingNotes}");
        }
    }

    private static string FormatPosition(DESKTOP_WALLPAPER_POSITION? position)
    {
        return position is null
            ? "(unknown)"
            : $"{position.Value} ({(int)position.Value})";
    }

    private static string FormatSavedPosition(int? position)
    {
        return position is null
            ? "(none/unknown)"
            : $"{(DESKTOP_WALLPAPER_POSITION)position.Value} ({position.Value})";
    }

    private static string FormatColor(uint? color)
    {
        return color is { } value ? $"0x{value:X8}" : "(unknown)";
    }

    private static void WriteReport(string tempPath, StringBuilder report)
    {
        try
        {
            File.WriteAllText(tempPath, report.ToString(), AppPaths.Utf8);
        }
        catch (Exception exception)
        {
            TryWriteConsole($"Could not write {tempPath}: {exception}{Environment.NewLine}");
        }

        var footer = new StringBuilder();
        footer.AppendLine();
        footer.AppendLine($"Report file: {tempPath}");
        try
        {
            footer.AppendLine($"Report bytes: {new FileInfo(tempPath).Length}");
        }
        catch
        {
            // Ignore.
        }

        TryWriteConsole(report.ToString() + footer);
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
                using var writer = new StreamWriter(stream, AppPaths.Utf8) { AutoFlush = true };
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
            // Console output is best-effort; the temp file is authoritative.
        }
    }
}
