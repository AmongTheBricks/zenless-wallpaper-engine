using ZenlessWallpaper.Models;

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
    private const string BaseFileName = "image003.png";
    private const string RevealFileName = "image004.png";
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
    /// Recursively finds folders containing both image003.png and image004.png.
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
        Walk(normalizedRoot, (directory, basePath, revealPath) =>
        {
            if (basePath is null || revealPath is null)
            {
                return;
            }

            var name = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            entries.Add(new CharacterEntry(name, basePath, revealPath));
        }, ref skipped, cancellationToken);

        entries.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));

        if (skipped > 0)
        {
            LogService.Warn($"Library scan skipped {skipped} inaccessible director{(skipped == 1 ? "y" : "ies")}.");
        }

        LogService.Info($"Library scan found {entries.Count} characters in {normalizedRoot}.");
        return entries;
    }

    /// <summary>
    /// Enumerates every folder containing at least one of the two image files.
    /// Used by diagnostics to report incomplete pairs.
    /// </summary>
    public IReadOnlyList<CharacterFolderStatus> Inspect(string? root)
    {
        var results = new List<CharacterFolderStatus>();
        if (!TryNormalizeDirectory(root, out var normalizedRoot))
        {
            return results;
        }

        var skipped = 0;
        Walk(normalizedRoot, (directory, basePath, revealPath) =>
        {
            if (basePath is null && revealPath is null)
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

    private static int CountImmediatePairFolders(string directory)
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
                    FindPairFiles(child, out var basePath, out var revealPath);
                    if (basePath is not null && revealPath is not null)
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
        Action<string, string?, string?> visitor,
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

            try
            {
                FindPairFiles(directory, out basePath, out revealPath);
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                skippedDirectories++;
                continue;
            }

            visitor(directory, basePath, revealPath);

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

    private static void FindPairFiles(
        string directory,
        out string? basePath,
        out string? revealPath)
    {
        basePath = null;
        revealPath = null;

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(file);
            if (basePath is null
                && string.Equals(name, BaseFileName, StringComparison.OrdinalIgnoreCase))
            {
                basePath = Path.GetFullPath(file);
            }
            else if (revealPath is null
                     && string.Equals(name, RevealFileName, StringComparison.OrdinalIgnoreCase))
            {
                revealPath = Path.GetFullPath(file);
            }

            if (basePath is not null && revealPath is not null)
            {
                break;
            }
        }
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
