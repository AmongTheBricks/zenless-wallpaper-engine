using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ZenlessWallpaper.Interop;
using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Services;

internal sealed record WallpaperMonitorData(
    string MonitorId,
    PixelRect? Rect,
    string? CurrentWallpaper,
    string? RectError,
    string? WallpaperError);

internal sealed record WallpaperBinding(
    WallpaperMonitorData Monitor,
    MonitorInfo? Display,
    string Mapping);

internal sealed record WallpaperSnapshot(
    bool ComAvailable,
    string? Error,
    uint MonitorCount,
    DESKTOP_WALLPAPER_POSITION? Position,
    string? PositionError,
    uint? BackgroundColor,
    string? BackgroundColorError,
    IReadOnlyList<WallpaperBinding> Bindings,
    string MappingNotes,
    string OriginalsPath,
    bool OriginalsFileExists,
    int? SavedOriginalCount,
    int? SavedOriginalPosition,
    uint? SavedOriginalBackgroundColor,
    string? OriginalsReadError);

internal sealed record WallpaperApplyResult(
    bool Success,
    string Message,
    int AssignedCount,
    int RestoredCount,
    int FailedCount);

/// <summary>
/// Uses IDesktopWallpaper to set image003.png as the real per-monitor
/// wallpaper and to restore the user's original wallpaper on exit.
/// </summary>
internal sealed class WallpaperService
{
    private const int RectTolerancePixels = 2;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public WallpaperService()
    {
        ConfigDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ZenlessWallpaper");
        OriginalsPath = Path.Combine(ConfigDirectory, "wallpaper-originals.json");
    }

    public string ConfigDirectory { get; }

    public string OriginalsPath { get; }

    public WallpaperSnapshot GetSnapshot(IReadOnlyList<MonitorInfo> displays)
    {
        var originalsExists = File.Exists(OriginalsPath);
        int? savedCount = null;
        int? savedPosition = null;
        uint? savedBackgroundColor = null;
        string? originalsReadError = null;

        if (originalsExists)
        {
            try
            {
                var document = LoadOriginalsDocument();
                savedCount = document.Wallpapers.Count;
                savedPosition = document.Position;
                savedBackgroundColor = document.BackgroundColor;
            }
            catch (Exception exception)
            {
                originalsReadError = $"{exception.GetType().Name}: {exception.Message}";
            }
        }

        if (!TryCreateCom(out var com, out var comError))
        {
            return new WallpaperSnapshot(
                false,
                comError,
                0,
                null,
                null,
                null,
                null,
                Array.Empty<WallpaperBinding>(),
                "COM unavailable.",
                OriginalsPath,
                originalsExists,
                savedCount,
                savedPosition,
                savedBackgroundColor,
                originalsReadError);
        }

        try
        {
            var position = ReadPosition(com, out var positionError);
            var backgroundColor = ReadBackgroundColor(com, out var backgroundColorError);
            var monitors = ReadWallpaperMonitors(com, out var count, out var monitorError);
            var notes = new StringBuilder();
            var bindings = MapMonitors(monitors, displays, notes);

            return new WallpaperSnapshot(
                true,
                monitorError,
                count,
                position,
                positionError,
                backgroundColor,
                backgroundColorError,
                bindings,
                notes.ToString().Trim(),
                OriginalsPath,
                originalsExists,
                savedCount,
                savedPosition,
                savedBackgroundColor,
                originalsReadError);
        }
        catch (Exception exception)
        {
            LogService.Exception("Wallpaper snapshot failed", exception);
            return new WallpaperSnapshot(
                false,
                $"{exception.GetType().Name}: {exception.Message}",
                0,
                null,
                null,
                null,
                null,
                Array.Empty<WallpaperBinding>(),
                "Snapshot failed.",
                OriginalsPath,
                originalsExists,
                savedCount,
                savedPosition,
                savedBackgroundColor,
                originalsReadError);
        }
        finally
        {
            ReleaseCom(com);
        }
    }

    public WallpaperApplyResult Apply(
        AppConfig config,
        IReadOnlyList<CharacterEntry> characters,
        IReadOnlyList<MonitorInfo> monitors)
    {
        if (!TryCreateCom(out var com, out var comError))
        {
            LogService.Warn($"Wallpaper apply skipped: {comError}");
            return new WallpaperApplyResult(false, comError ?? "Desktop wallpaper COM is unavailable.", 0, 0, 0);
        }

        try
        {
            var position = ReadPosition(com, out var positionError);
            var backgroundColor = ReadBackgroundColor(com, out var backgroundColorError);
            var wallpaperMonitors = ReadWallpaperMonitors(com, out _, out var monitorError);
            var notes = new StringBuilder();
            var bindings = MapMonitors(wallpaperMonitors, monitors, notes);

            if (!string.IsNullOrWhiteSpace(monitorError))
            {
                LogService.Warn($"Wallpaper monitor enumeration issue: {monitorError}");
            }

            if (bindings.Count == 0)
            {
                var message = "No wallpaper monitors were returned by IDesktopWallpaper.";
                LogService.Warn(message);
                return new WallpaperApplyResult(false, message, 0, 0, 0);
            }

            var unmapped = bindings.Where(binding => binding.Display is null).ToArray();
            if (unmapped.Length > 0)
            {
                var message =
                    $"Wallpaper monitor mapping failed for {unmapped.Length} monitor(s); " +
                    "the wallpaper was left untouched.";
                LogService.Warn(message);
                foreach (var binding in unmapped)
                {
                    LogService.Warn(
                        $"Unmapped wallpaper monitor '{binding.Monitor.MonitorId}' " +
                        $"rect={(binding.Monitor.Rect?.ToString() ?? "(unknown)")}.");
                }

                return new WallpaperApplyResult(false, message, 0, 0, 0);
            }

            LogBindingTable(bindings, notes.ToString());

            if (!EnsureOriginals(
                    com,
                    bindings,
                    position,
                    positionError,
                    backgroundColor,
                    backgroundColorError,
                    out var originals,
                    out var originalsError))
            {
                var message = $"Could not save wallpaper originals; wallpaper left untouched. {originalsError}";
                LogService.Warn(message);
                return new WallpaperApplyResult(false, message, 0, 0, 0);
            }

            var characterMap = new Dictionary<string, CharacterEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var character in characters)
            {
                characterMap[character.Name] = character;
            }

            var assigned = 0;
            var restored = 0;
            var failed = 0;

            foreach (var binding in bindings)
            {
                var monitor = binding.Display!;
                var monitorId = binding.Monitor.MonitorId;
                string? targetPath = null;
                var isAssignment = false;

                if (config.Assignments.TryGetValue(monitor.DeviceName, out var characterName)
                    && !string.IsNullOrWhiteSpace(characterName)
                    && characterMap.TryGetValue(characterName, out var character))
                {
                    if (File.Exists(character.BaseImagePath))
                    {
                        targetPath = character.BaseImagePath;
                        isAssignment = true;
                    }
                    else
                    {
                        LogService.Warn(
                            $"Assigned character '{character.Name}' is missing its base image: " +
                            character.BaseImagePath);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(characterName))
                {
                    LogService.Warn(
                        $"Monitor {monitor.DeviceName} is assigned missing character '{characterName}'.");
                }

                if (targetPath is null)
                {
                    if (!originals.Wallpapers.TryGetValue(monitorId, out var original))
                    {
                        LogService.Warn(
                            $"No original wallpaper is known for {monitor.DeviceName} ({monitorId}); leaving it unchanged.");
                        continue;
                    }

                    if (original is null)
                    {
                        LogService.Warn(
                            $"Original wallpaper is unknown for {monitor.DeviceName} ({monitorId}); leaving it unchanged.");
                        continue;
                    }

                    // An empty original is a known "no wallpaper path" state;
                    // passing NULL clears rather than restoring an arbitrary
                    // stale image.
                    targetPath = original.Length == 0 ? null : original;
                }

                var hr = com.SetWallpaper(monitorId, targetPath);
                if (hr < 0)
                {
                    failed++;
                    LogService.Warn(
                        $"SetWallpaper failed for {monitor.DeviceName} ({monitorId}): " +
                        $"0x{hr:X8} ({DescribeHResult(hr)}), path={(targetPath ?? "(clear)")}");
                }
                else if (isAssignment)
                {
                    assigned++;
                    LogService.Info(
                        $"Wallpaper set on {monitor.DeviceName} ({monitorId}): " +
                        $"HRESULT=0x{hr:X8}, character path={targetPath}");
                }
                else
                {
                    restored++;
                    LogService.Info(
                        $"Original wallpaper restored on {monitor.DeviceName} ({monitorId}): " +
                        $"HRESULT=0x{hr:X8}, {(targetPath ?? "(clear)")}");
                }
            }

            var positionToSet = DESKTOP_WALLPAPER_POSITION.Stretch;

            var positionHr = com.SetPosition(positionToSet);
            if (positionHr < 0)
            {
                failed++;
                LogService.Warn(
                    $"SetPosition({positionToSet}) failed: 0x{positionHr:X8} ({DescribeHResult(positionHr)}).");
            }
            else
            {
                LogService.Info(
                    $"Wallpaper position set to {positionToSet} (HRESULT=0x{positionHr:X8}).");
            }

            if (!string.IsNullOrWhiteSpace(positionError))
            {
                LogService.Warn($"Original wallpaper position was not readable: {positionError}");
            }

            var success = failed == 0;
            var summary =
                $"Wallpaper apply {(success ? "succeeded" : "completed with failures")}: " +
                $"assigned={assigned}, restored={restored}, failed={failed}, position={positionToSet}.";

            if (success)
            {
                LogService.Info(summary);
            }
            else
            {
                LogService.Warn(summary);
            }

            return new WallpaperApplyResult(success, summary, assigned, restored, failed);
        }
        catch (Exception exception)
        {
            LogService.Exception("Wallpaper apply failed", exception);
            return new WallpaperApplyResult(
                false,
                $"Wallpaper apply failed: {exception.GetType().Name}: {exception.Message}",
                0,
                0,
                0);
        }
        finally
        {
            ReleaseCom(com);
        }
    }

    /// <summary>
    /// Restores the saved wallpaper paths, position and solid background color,
    /// then deletes the originals file. Missing monitor IDs are skipped. If any
    /// COM call fails, the file is retained so a later run can retry.
    /// </summary>
    public bool RestoreOriginals()
    {
        if (!File.Exists(OriginalsPath))
        {
            LogService.Info("Wallpaper restore: no originals file exists.");
            return true;
        }

        OriginalsDocument document;
        try
        {
            document = LoadOriginalsDocument();
        }
        catch (Exception exception)
        {
            LogService.Exception($"Wallpaper restore could not read {OriginalsPath}", exception);
            return false;
        }

        if (!TryCreateCom(out var com, out var comError))
        {
            LogService.Warn($"Wallpaper restore skipped: {comError}");
            return false;
        }

        var failed = 0;
        try
        {
            var currentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var enumerationAvailable = false;
            var countHr = com.GetMonitorDevicePathCount(out var count);
            if (countHr < 0)
            {
                failed++;
                LogService.Warn(
                    $"Restore GetMonitorDevicePathCount failed: 0x{countHr:X8} " +
                    $"({DescribeHResult(countHr)}); saved monitor IDs will be attempted without existence checks.");
            }
            else
            {
                enumerationAvailable = true;
                for (uint index = 0; index < count; index++)
                {
                    var idHr = com.GetMonitorDevicePathAt(index, out var currentId);
                    if (idHr < 0)
                    {
                        failed++;
                        LogService.Warn(
                            $"Restore GetMonitorDevicePathAt({index}) failed: 0x{idHr:X8} " +
                            $"({DescribeHResult(idHr)}).");
                    }
                    else
                    {
                        currentIds.Add(currentId);
                    }
                }
            }

            var savedWallpapers = document.Wallpapers;
            var hasEmptyPath = savedWallpapers.Values.Any(
                value => value is not null && value.Length == 0);

            if (hasEmptyPath)
            {
                // Clearing all monitors at once is the supported way to return
                // to a solid-color desktop. Per-monitor SetWallpaper(id, null)
                // is not accepted by IDesktopWallpaper on this build.
                var clearHr = com.SetWallpaper(null, null);
                if (clearHr < 0)
                {
                    failed++;
                    LogService.Warn(
                        $"Restore SetWallpaper(null, null) clear-all failed: 0x{clearHr:X8} " +
                        $"({DescribeHResult(clearHr)}).");
                }
                else
                {
                    LogService.Info(
                        $"Restore cleared all wallpapers for solid-color original(s), " +
                        $"HRESULT=0x{clearHr:X8}.");
                }
            }

            if (document.BackgroundColor is { } backgroundColor)
            {
                var colorHr = com.SetBackgroundColor(backgroundColor);
                if (colorHr < 0)
                {
                    failed++;
                    LogService.Warn(
                        $"Restore SetBackgroundColor(0x{backgroundColor:X8}) failed: " +
                        $"0x{colorHr:X8} ({DescribeHResult(colorHr)}).");
                }
                else
                {
                    LogService.Info(
                        $"Restore background color set to 0x{backgroundColor:X8}, " +
                        $"HRESULT=0x{colorHr:X8}.");
                }
            }
            else
            {
                LogService.Warn("Restore background color is unknown; no color was set.");
            }

            if (document.Position is { } position)
            {
                var positionHr = com.SetPosition((DESKTOP_WALLPAPER_POSITION)position);
                if (positionHr < 0)
                {
                    failed++;
                    LogService.Warn(
                        $"Restore SetPosition({(DESKTOP_WALLPAPER_POSITION)position}) failed: " +
                        $"0x{positionHr:X8} ({DescribeHResult(positionHr)}).");
                }
                else
                {
                    LogService.Info(
                        $"Restore position set to {(DESKTOP_WALLPAPER_POSITION)position} " +
                        $"({position}), HRESULT=0x{positionHr:X8}.");
                }
            }
            else
            {
                LogService.Warn("Restore position is unknown; no position was set.");
            }

            foreach (var original in savedWallpapers)
            {
                if (original.Value is null)
                {
                    LogService.Warn(
                        $"Restore skipped for '{original.Key}': the original wallpaper path is unknown.");
                    continue;
                }

                if (original.Value.Length == 0)
                {
                    LogService.Info(
                        $"Restore for '{original.Key}' is covered by the global clear-all; " +
                        "no per-monitor clear call was made.");
                    continue;
                }

                if (enumerationAvailable && !currentIds.Contains(original.Key))
                {
                    LogService.Info(
                        $"Restore skipped for monitor '{original.Key}': the monitor ID no longer exists.");
                    continue;
                }

                var hr = com.SetWallpaper(original.Key, original.Value);
                if (hr < 0)
                {
                    failed++;
                    LogService.Warn(
                        $"Restore SetWallpaper failed for '{original.Key}': 0x{hr:X8} " +
                        $"({DescribeHResult(hr)}), path={original.Value}");
                }
                else
                {
                    LogService.Info(
                        $"Restored wallpaper for '{original.Key}': " +
                        $"HRESULT=0x{hr:X8}, {original.Value}");
                }
            }

            if (failed == 0)
            {
                try
                {
                    File.Delete(OriginalsPath);
                    LogService.Info($"Wallpaper originals restored and file deleted: {OriginalsPath}");
                }
                catch (Exception exception)
                {
                    LogService.Exception("Could not delete wallpaper originals file", exception);
                    return false;
                }

                return true;
            }

            LogService.Warn(
                $"Wallpaper restore completed with {failed} failure(s); originals file retained at {OriginalsPath}.");
            return false;
        }
        catch (Exception exception)
        {
            LogService.Exception("Wallpaper restore failed", exception);
            return false;
        }
        finally
        {
            ReleaseCom(com);
        }
    }

    private static bool TryCreateCom(out IDesktopWallpaper com, out string? error)
    {
        try
        {
            com = (IDesktopWallpaper)new DesktopWallpaper();
            error = null;
            return true;
        }
        catch (COMException exception)
        {
            error = $"IDesktopWallpaper COMException 0x{exception.HResult:X8}: {exception.Message}";
            LogService.Warn(error);
            com = null!;
            return false;
        }
        catch (Exception exception)
        {
            error = $"IDesktopWallpaper unavailable: {exception.GetType().Name}: {exception.Message}";
            LogService.Warn(error);
            com = null!;
            return false;
        }
    }

    private static DESKTOP_WALLPAPER_POSITION? ReadPosition(
        IDesktopWallpaper com,
        out string? error)
    {
        error = null;
        var hr = com.GetPosition(out var position);
        if (hr < 0)
        {
            error = $"GetPosition failed: 0x{hr:X8} ({DescribeHResult(hr)})";
            LogService.Warn(error);
            return null;
        }

        return position;
    }

    private static uint? ReadBackgroundColor(
        IDesktopWallpaper com,
        out string? error)
    {
        error = null;
        var hr = com.GetBackgroundColor(out var color);
        if (hr < 0)
        {
            error = $"GetBackgroundColor failed: 0x{hr:X8} ({DescribeHResult(hr)})";
            LogService.Warn(error);
            return null;
        }

        return color;
    }

    private static List<WallpaperMonitorData> ReadWallpaperMonitors(
        IDesktopWallpaper com,
        out uint count,
        out string? error)
    {
        error = null;
        count = 0;
        var monitors = new List<WallpaperMonitorData>();

        var countHr = com.GetMonitorDevicePathCount(out count);
        if (countHr < 0)
        {
            error = $"GetMonitorDevicePathCount failed: 0x{countHr:X8} ({DescribeHResult(countHr)})";
            LogService.Warn(error);
            return monitors;
        }

        for (uint index = 0; index < count; index++)
        {
            var idHr = com.GetMonitorDevicePathAt(index, out var monitorId);
            if (idHr < 0)
            {
                LogService.Warn(
                    $"GetMonitorDevicePathAt({index}) failed: 0x{idHr:X8} ({DescribeHResult(idHr)}).");
                monitors.Add(new WallpaperMonitorData(
                    $"(index {index} unavailable)",
                    null,
                    null,
                    $"GetMonitorDevicePathAt: 0x{idHr:X8}",
                    null));
                continue;
            }

            PixelRect? rect = null;
            string? rectError = null;
            var rectHr = com.GetMonitorRECT(monitorId, out var rawRect);
            if (rectHr < 0)
            {
                rectError = $"GetMonitorRECT: 0x{rectHr:X8} ({DescribeHResult(rectHr)})";
                LogService.Warn($"GetMonitorRECT failed for '{monitorId}': {rectError}");
            }
            else
            {
                rect = new PixelRect(
                    rawRect.Left,
                    rawRect.Top,
                    Math.Max(0, rawRect.Width),
                    Math.Max(0, rawRect.Height));
            }

            string? current = null;
            string? wallpaperError = null;
            var wallpaperHr = com.GetWallpaper(monitorId, out var wallpaper);
            if (wallpaperHr < 0)
            {
                wallpaperError = $"GetWallpaper: 0x{wallpaperHr:X8} ({DescribeHResult(wallpaperHr)})";
                LogService.Warn($"GetWallpaper failed for '{monitorId}': {wallpaperError}");
            }
            else
            {
                current = wallpaper;
            }

            monitors.Add(new WallpaperMonitorData(
                monitorId,
                rect,
                current,
                rectError,
                wallpaperError));

            LogService.Info(
                $"Wallpaper monitor [{index}]: id='{monitorId}', " +
                $"rect={(rect?.ToString() ?? "(unknown)")}, current='{current ?? "(unknown)"}'.");
        }

        return monitors;
    }

    private static List<WallpaperBinding> MapMonitors(
        IReadOnlyList<WallpaperMonitorData> wallpaperMonitors,
        IReadOnlyList<MonitorInfo> displays,
        StringBuilder notes)
    {
        var bindings = new List<WallpaperBinding>(wallpaperMonitors.Count);
        var usedDisplays = new bool[displays.Count];

        foreach (var wallpaperMonitor in wallpaperMonitors)
        {
            MonitorInfo? match = null;
            var mapping = "none";

            if (wallpaperMonitor.Rect is { } wallpaperRect)
            {
                for (var index = 0; index < displays.Count; index++)
                {
                    if (usedDisplays[index])
                    {
                        continue;
                    }

                    if (RectsMatch(wallpaperRect, displays[index].Bounds))
                    {
                        match = displays[index];
                        usedDisplays[index] = true;
                        mapping = "rect";
                        break;
                    }
                }
            }

            bindings.Add(new WallpaperBinding(wallpaperMonitor, match, mapping));
        }

        var matchedCount = bindings.Count(binding => binding.Display is not null);
        if (matchedCount == 0
            && wallpaperMonitors.Count == displays.Count
            && displays.Count > 0)
        {
            notes.Append("No rectangle matched; fell back to index mapping. ");
            for (var index = 0; index < bindings.Count; index++)
            {
                bindings[index] = bindings[index] with
                {
                    Display = displays[index],
                    Mapping = "index-fallback",
                };
            }

            LogService.Warn(
                $"Wallpaper monitor mapping used index fallback for {bindings.Count} monitor(s).");
        }
        else if (matchedCount < bindings.Count)
        {
            notes.Append($"{bindings.Count - matchedCount} wallpaper monitor(s) remained unmatched. ");
            LogService.Warn(
                $"Wallpaper monitor mapping left {bindings.Count - matchedCount} monitor(s) unmatched.");
        }
        else if (bindings.Count > 0)
        {
            notes.Append("All wallpaper monitors matched by physical rectangle. ");
        }

        return bindings;
    }

    private static bool RectsMatch(PixelRect left, PixelRect right)
    {
        return Math.Abs(left.Left - right.Left) <= RectTolerancePixels
            && Math.Abs(left.Top - right.Top) <= RectTolerancePixels
            && Math.Abs(left.Width - right.Width) <= RectTolerancePixels
            && Math.Abs(left.Height - right.Height) <= RectTolerancePixels;
    }

    private static void LogBindingTable(
        IReadOnlyList<WallpaperBinding> bindings,
        string notes)
    {
        LogService.Info($"Wallpaper monitor mapping ({bindings.Count}): {notes}");

        foreach (var binding in bindings)
        {
            LogService.Info(
                $"  ID='{binding.Monitor.MonitorId}' " +
                $"rect={(binding.Monitor.Rect?.ToString() ?? "(unknown)")} -> " +
                $"{(binding.Display is null ? "(unmatched)" : binding.Display.DeviceName)} " +
                $"[{binding.Mapping}]");
        }
    }

    private bool EnsureOriginals(
        IDesktopWallpaper com,
        IReadOnlyList<WallpaperBinding> bindings,
        DESKTOP_WALLPAPER_POSITION? currentPosition,
        string? positionError,
        uint? currentBackgroundColor,
        string? backgroundColorError,
        out OriginalsDocument document,
        out string? error)
    {
        error = null;
        document = new OriginalsDocument();

        if (File.Exists(OriginalsPath))
        {
            try
            {
                document = LoadOriginalsDocument();
                LogService.Info(
                    $"Wallpaper originals retained from first run (never overwritten): {OriginalsPath} " +
                    $"(monitors={document.Wallpapers.Count}, " +
                    $"position={document.Position?.ToString() ?? "(unknown)"}, " +
                    $"backgroundColor={FormatColor(document.BackgroundColor)}).");
                return true;
            }
            catch (Exception exception)
            {
                error = $"{exception.GetType().Name}: {exception.Message}";
                return false;
            }
        }

        document = new OriginalsDocument
        {
            Position = currentPosition is { } position ? (int)position : null,
            BackgroundColor = currentBackgroundColor,
        };

        if (currentPosition is null)
        {
            LogService.Warn($"Original wallpaper position unavailable: {positionError ?? "(unknown)"}");
        }

        if (currentBackgroundColor is null)
        {
            LogService.Warn($"Original background color unavailable: {backgroundColorError ?? "(unknown)"}");
        }

        foreach (var binding in bindings)
        {
            var monitorId = binding.Monitor.MonitorId;
            var current = binding.Monitor.CurrentWallpaper;
            var known = binding.Monitor.WallpaperError is null;
            if (!known)
            {
                var hr = com.GetWallpaper(monitorId, out var wallpaper);
                if (hr >= 0)
                {
                    current = wallpaper;
                    known = true;
                }
                else
                {
                    LogService.Warn(
                        $"Originals: GetWallpaper failed for '{monitorId}': " +
                        $"0x{hr:X8} ({DescribeHResult(hr)}).");
                }
            }

            // Empty string means GetWallpaper succeeded but no path exists
            // (solid color). Null means the value is unknown.
            document.Wallpapers[monitorId] = known ? (current ?? string.Empty) : null;
        }

        try
        {
            SaveOriginalsDocument(document);
            LogService.Info(
                $"Wallpaper originals saved: {OriginalsPath} " +
                $"(monitors={document.Wallpapers.Count}, " +
                $"position={document.Position?.ToString() ?? "(unknown)"}, " +
                $"backgroundColor={FormatColor(document.BackgroundColor)}).");
            return true;
        }
        catch (Exception exception)
        {
            error = $"{exception.GetType().Name}: {exception.Message}";
            LogService.Exception("Could not save wallpaper originals", exception);
            return false;
        }
    }

    private OriginalsDocument LoadOriginalsDocument()
    {
        if (!File.Exists(OriginalsPath))
        {
            return new OriginalsDocument();
        }

        var json = File.ReadAllText(OriginalsPath, Encoding.UTF8);
        var document = JsonSerializer.Deserialize<OriginalsDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Originals JSON produced null.");

        var normalized = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in document.Wallpapers)
        {
            normalized[entry.Key] = entry.Value;
        }

        document.Wallpapers = normalized;
        return document;
    }

    private void SaveOriginalsDocument(OriginalsDocument document)
    {
        Directory.CreateDirectory(ConfigDirectory);
        var tempPath = Path.Combine(
            ConfigDirectory,
            $"wallpaper-originals.json.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");

        try
        {
            var json = JsonSerializer.Serialize(document, JsonOptions);
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, OriginalsPath, overwrite: false);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private static void ReleaseCom(IDesktopWallpaper? com)
    {
        if (com is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(com))
            {
                Marshal.FinalReleaseComObject(com);
            }
        }
        catch (Exception exception)
        {
            LogService.Exception("Releasing IDesktopWallpaper COM object failed", exception);
        }
    }

    private static string DescribeHResult(int hr)
    {
        return hr switch
        {
            unchecked((int)0x80070005) => "E_ACCESSDENIED",
            unchecked((int)0x80070002) => "ERROR_FILE_NOT_FOUND",
            unchecked((int)0x80070003) => "ERROR_PATH_NOT_FOUND",
            unchecked((int)0x80070057) => "E_INVALIDARG",
            unchecked((int)0x80004005) => "E_FAIL",
            unchecked((int)0x80040154) => "REGDB_E_CLASSNOTREG",
            unchecked((int)0x800706BE) => "RPC_S_CALL_FAILED",
            _ => "HRESULT",
        };
    }

    private static string FormatColor(uint? color)
    {
        return color is { } value ? $"0x{value:X8}" : "(unknown)";
    }

    private sealed class OriginalsDocument
    {
        public int Version { get; set; } = 1;

        public int? Position { get; set; }

        public uint? BackgroundColor { get; set; }

        public Dictionary<string, string?> Wallpapers { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }
}
