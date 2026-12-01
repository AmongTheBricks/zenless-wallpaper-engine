using System.Linq;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Overlay;

namespace ZenlessWallpaper.Services;

internal sealed record LibraryResolution(string? Path, string Source, bool ShouldPersist);

internal sealed record CharacterFolderStatus(
    string Name,
    string Path,
    bool HasBase,
    bool HasReveal,
    long BaseBytes,
    long RevealBytes)
{
    public bool HasPair => HasBase && HasReveal;
}

internal sealed class LibraryService
{
    // A character folder qualifies for image rendering when it contains any
    // artwork layer (base, reveal or C6), or an overlay.toml sidecar. Only the
    // canonical filenames below are recognized: any other image-cN.png is
    // ignored, so a misnamed layer surfaces as missing artwork.
    private const string BaseFileName = "image-c0.png";
    private const string RevealFileName = "image-c3.png";
    private const string C6FileName = "image-c6.png";
    private const string PreferredRootName = "ZZZ Mindscape Cinema Wallpapers";

    private static readonly HashSet<string> SkippedDirectoryNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "bin",
            "obj",
            ".git",
            "node_modules",
        };

    /// <summary>
    /// Recursively finds character folders containing any artwork layer, or an
    /// overlay.toml sidecar. Folders with only an overlay sidecar still
    /// qualify, but report no images.
    /// </summary>
    public IReadOnlyList<CharacterEntry> Scan(string? root)
    {
        return Scan(root, CancellationToken.None);
    }

    /// <summary>
    /// Cancellable variant. Cancellation is observed between directories.
    /// </summary>
    public IReadOnlyList<CharacterEntry> Scan(string? root, CancellationToken cancellationToken)
    {
        var entries = new List<CharacterEntry>();
        if (!TryNormalizeDirectory(root, out var normalizedRoot))
        {
            LogService.Warn($"Library scan skipped: directory does not exist ({root ?? "(null)"}).");
            return entries;
        }

        var skipped = 0;
        Walk(normalizedRoot, (directory, basePath, revealPath, c6Path) =>
        {
            var name = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            var hasImages = basePath is not null || revealPath is not null || c6Path is not null;
            var hasOverlay = HasOverlaySidecar(directory);
            if (!hasImages && !hasOverlay)
            {
                return;
            }

            var parsed = CharacterOverlayConfig.TryLoad(
                directory,
                name,
                out var overlay,
                out _);
            var displayName = parsed ? TrimOverlayDisplayName(overlay.Name) : string.Empty;
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = name;
            }

            var relative = Path.GetRelativePath(normalizedRoot, directory);
            var segments = relative.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);
            var faction = segments.Length >= 2 ? segments[0] : string.Empty;
            var folderSegments = segments.Length >= 2
                ? segments[..^1]
                : Array.Empty<string>();

            entries.Add(new CharacterEntry(
                name,
                basePath,
                revealPath,
                directory,
                displayName,
                faction,
                hasImages)
            {
                FolderSegments = folderSegments,
                HasBaseImage = basePath is not null,
                HasRevealImage = revealPath is not null,
                HasC6Image = c6Path is not null,
                C6ImagePath = c6Path,
                HasSidecar = hasOverlay,
                MissingArtwork = BuildMissingArtwork(basePath, revealPath, c6Path),
            });
        }, ref skipped, cancellationToken);

        entries.Sort((left, right) =>
        {
            var byFaction = StringComparer.OrdinalIgnoreCase.Compare(left.Faction, right.Faction);
            return byFaction != 0
                ? byFaction
                : StringComparer.OrdinalIgnoreCase.Compare(left.DisplayName, right.DisplayName);
        });

        if (skipped > 0)
        {
            LogService.Warn($"Library scan skipped {skipped} inaccessible director{(skipped == 1 ? "y" : "ies")}.");
        }

        var coverage = CountArtworkCoverage(entries);
        LogService.Info($"Library scan found {coverage.Total} characters in {normalizedRoot} ({coverage.Complete}/{coverage.Total} with complete artwork, {coverage.Missing} missing artwork).");
        return entries;
    }

    /// <summary>
    /// Counts artwork coverage across scanned entries. Total is the number of
    /// character folders that carry an overlay sidecar; Complete is those with all
    /// three required images. If no sidecar was found but entries exist, both are
    /// computed over every entry so the UI never reports N/0.
    /// </summary>
    public static (int Complete, int Total, int Missing) CountArtworkCoverage(
        IReadOnlyList<CharacterEntry> entries)
    {
        var sidecarEntries = entries.Where(entry => entry.HasSidecar).ToList();
        var counted = sidecarEntries.Count > 0 ? sidecarEntries : entries.ToList();
        var complete = counted.Count(entry => entry.IsArtworkComplete);
        return (complete, counted.Count, counted.Count - complete);
    }

    /// <summary>
    /// Enumerates every folder containing at least one artwork file (base,
    /// reveal or C6). Used by diagnostics to report incomplete matches.
    /// </summary>
    public IReadOnlyList<CharacterFolderStatus> Inspect(string? root)
    {
        var results = new List<CharacterFolderStatus>();
        if (!TryNormalizeDirectory(root, out var normalizedRoot))
        {
            return results;
        }

        var skipped = 0;
        Walk(normalizedRoot, (directory, basePath, revealPath, c6Path) =>
        {
            if (basePath is null && revealPath is null && c6Path is null)
            {
                return;
            }

            var name = Path.GetFileName(directory);
            results.Add(new CharacterFolderStatus(
                string.IsNullOrWhiteSpace(name) ? directory : name,
                directory,
                basePath is not null,
                revealPath is not null,
                SafeLength(basePath),
                SafeLength(revealPath)));
        }, ref skipped, CancellationToken.None);

        results.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        return results;
    }

    public LibraryResolution Resolve(string? explicitPath, string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (TryNormalizeDirectory(explicitPath, out var explicitRoot))
            {
                LogService.Info($"Using --library path: {explicitRoot}");
                return new LibraryResolution(explicitRoot, "argument", ShouldPersist: true);
            }

            LogService.Warn($"--library path does not exist: {explicitPath}");
        }

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            if (TryNormalizeDirectory(configuredPath, out var configuredRoot))
            {
                LogService.Info($"Using configured library: {configuredRoot}");
                return new LibraryResolution(configuredRoot, "config", ShouldPersist: false);
            }

            LogService.Warn($"Configured library folder is missing: {configuredPath}");
        }

        var detected = AutoDetectLibrary();
        if (detected is not null)
        {
            LogService.Info($"Auto-detected library: {detected}");
            return new LibraryResolution(detected, "auto-detect", ShouldPersist: true);
        }

        LogService.Warn("No character library could be resolved.");
        return new LibraryResolution(null, "none", ShouldPersist: false);
    }

    /// <summary>
    /// Walks up to seven parents from the app directory looking for the wallpaper
    /// collection or a folder whose direct children are character folders.
    /// </summary>
    public string? AutoDetectLibrary()
    {
        DirectoryInfo? current;
        try
        {
            current = new DirectoryInfo(AppContext.BaseDirectory);
        }
        catch (Exception exception)
        {
            LogService.Exception("Library auto-detect could not start", exception);
            return null;
        }

        for (var depth = 0; depth <= 7 && current is not null; depth++, current = current.Parent)
        {
            string directory;
            try
            {
                directory = current.FullName;
            }
            catch
            {
                continue;
            }

            var preferred = FindChildDirectory(directory, PreferredRootName);
            if (preferred is not null && CountImmediatePairFolders(preferred) > 0)
            {
                return preferred;
            }

            if (CountImmediatePairFolders(directory) > 0)
            {
                return directory;
            }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    if (IsSkippedDirectory(child) || IsReparsePoint(child))
                    {
                        continue;
                    }

                    if (CountImmediatePairFolders(child) > 0)
                    {
                        return child;
                    }
                }
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                // Keep walking upwards.
            }
        }

        return null;
    }

    internal static int CountImmediatePairFolders(string directory)
    {
        try
        {
            var count = 0;
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (IsSkippedDirectory(child))
                {
                    continue;
                }

                try
                {
                    FindArtworkFiles(child, out var basePath, out var revealPath, out var c6Path);
                    if (basePath is not null
                        || revealPath is not null
                        || c6Path is not null
                        || HasOverlaySidecar(child))
                    {
                        count++;
                    }
                }
                catch (Exception exception) when (
                    exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    // Ignore this child.
                }
            }

            return count;
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return 0;
        }
    }

    private static void Walk(
        string root,
        Action<string, string?, string?, string?> visitor,
        ref int skippedDirectories,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            string? basePath;
            string? revealPath;
            string? c6Path;

            try
            {
                FindArtworkFiles(directory, out basePath, out revealPath, out c6Path);
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                skippedDirectories++;
                continue;
            }

            visitor(directory, basePath, revealPath, c6Path);

            try
            {
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    if (IsSkippedDirectory(child) || IsReparsePoint(child))
                    {
                        continue;
                    }

                    pending.Push(child);
                }
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                skippedDirectories++;
            }
        }
    }

    private static void FindArtworkFiles(
        string directory,
        out string? basePath,
        out string? revealPath,
        out string? c6Path)
    {
        basePath = null;
        revealPath = null;
        c6Path = null;

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(file);

            if (basePath is null && IsCanonicalName(BaseFileName, name))
            {
                basePath = Path.GetFullPath(file);
            }
            else if (revealPath is null && IsCanonicalName(RevealFileName, name))
            {
                revealPath = Path.GetFullPath(file);
            }
            else if (c6Path is null && IsCanonicalName(C6FileName, name))
            {
                c6Path = Path.GetFullPath(file);
            }

            if (basePath is not null && revealPath is not null && c6Path is not null)
            {
                return;
            }
        }
    }

    private static bool IsCanonicalName(string canonicalName, string fileName)
    {
        return string.Equals(canonicalName, fileName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasOverlaySidecar(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, CharacterOverlayConfig.SidecarTomlName));
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException
                or IOException
                or System.Security.SecurityException
                or ArgumentException
                or NotSupportedException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> BuildMissingArtwork(
        string? basePath, string? revealPath, string? c6Path)
    {
        var missing = new List<string>(3);
        if (basePath is null) { missing.Add(BaseFileName); }
        if (revealPath is null) { missing.Add(RevealFileName); }
        if (c6Path is null) { missing.Add(C6FileName); }
        return missing.Count == 0 ? Array.Empty<string>() : missing;
    }

    private static string TrimOverlayDisplayName(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var start = 0;
        var end = value.Length - 1;
        while (start <= end
               && (char.IsWhiteSpace(value[start]) || value[start] is '\u201C' or '\u201D'))
        {
            start++;
        }

        while (end >= start
               && (char.IsWhiteSpace(value[end]) || value[end] is '\u201C' or '\u201D'))
        {
            end--;
        }

        return start > end ? string.Empty : value[start..(end + 1)];
    }

    private static string? FindChildDirectory(string parent, string name)
    {
        try
        {
            foreach (var child in Directory.EnumerateDirectories(parent))
            {
                if (string.Equals(Path.GetFileName(child), name, StringComparison.OrdinalIgnoreCase))
                {
                    return Path.GetFullPath(child);
                }
            }
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // Treat as absent.
        }

        return null;
    }

    private static bool TryNormalizeDirectory(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var candidate = Path.GetFullPath(path.Trim().Trim('"'));
            if (!Directory.Exists(candidate))
            {
                return false;
            }

            normalized = candidate;
            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    private static bool IsSkippedDirectory(string path)
    {
        var name = Path.GetFileName(path);
        return SkippedDirectoryNames.Contains(name);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static long SafeLength(string? path)
    {
        if (path is null)
        {
            return 0;
        }

        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }
}
