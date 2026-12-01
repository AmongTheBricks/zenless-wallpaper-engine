using System.Security;
using System.Text;
using Tomlyn;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Overlay;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Reads and atomically writes the library-root <c>overlay.shared.toml</c>
/// ("Background letters") without ever creating a library folder or file just
/// by loading, and without leaving a half-written file behind.
/// </summary>
internal sealed class OverlaySharedTomlService
{
    private static readonly object SaveGate = new();

    internal SharedOverlayLoadResult Load(string? libraryFolder)
    {
        var defaults = SharedOverlaySettings.Default;

        if (string.IsNullOrWhiteSpace(libraryFolder))
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.Unavailable,
                null,
                null,
                defaults,
                "The library folder is not configured.");
        }

        string folder;
        try
        {
            folder = Path.GetFullPath(libraryFolder.Trim());
        }
        catch (Exception exception) when (IsPathException(exception))
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.Unavailable,
                null,
                null,
                defaults,
                $"The library folder is invalid: {exception.Message}");
        }

        if (!Directory.Exists(folder))
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.Unavailable,
                folder,
                null,
                defaults,
                $"The library folder '{folder}' does not exist.");
        }

        string path;
        try
        {
            path = Path.Combine(folder, CharacterOverlayConfig.SharedTomlName);
        }
        catch (Exception exception) when (IsPathException(exception))
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.Unavailable,
                folder,
                null,
                defaults,
                $"The shared overlay path is invalid: {exception.Message}");
        }

        if (!File.Exists(path))
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.MissingFile,
                folder,
                path,
                defaults,
                null);
        }

        long length;
        try
        {
            length = new FileInfo(path).Length;
        }
        catch (Exception exception) when (IsIoException(exception))
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.IoError,
                folder,
                path,
                defaults,
                BuildWarning(path, exception));
        }

        if (length > CharacterOverlayConfig.MaxSidecarBytes)
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.InvalidToml,
                folder,
                path,
                defaults,
                $"Shared overlay sidecar '{path}' is {length} bytes; the limit is " +
                $"{CharacterOverlayConfig.MaxSidecarBytes} bytes. Using defaults.");
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception exception) when (IsIoException(exception))
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.IoError,
                folder,
                path,
                defaults,
                BuildWarning(path, exception));
        }

        SharedOverlayDocument document;
        try
        {
            document = OverlayTomlReader.ReadShared(text);
        }
        catch (Exception exception) when (exception is TomlException or FormatException)
        {
            return new SharedOverlayLoadResult(
                SharedOverlayLoadStatus.InvalidToml,
                folder,
                path,
                defaults,
                BuildWarning(path, exception));
        }

        var settings = new SharedOverlaySettings(
            document.NameFontSize ?? defaults.NameFontSize,
            document.FactionFontSize ?? defaults.FactionFontSize,
            document.FontFamily ?? defaults.FontFamily,
            document.LetterGap ?? defaults.LetterGap,
            document.NameOffsetY ?? defaults.NameOffsetY,
            document.FactionOffsetY ?? defaults.FactionOffsetY)
            .Normalize();

        return new SharedOverlayLoadResult(
            SharedOverlayLoadStatus.Loaded,
            folder,
            path,
            settings,
            null);
    }

    internal SharedOverlaySaveResult Save(
        string libraryFolder,
        SharedOverlaySettings settings)
    {
        if (string.IsNullOrWhiteSpace(libraryFolder))
        {
            return new SharedOverlaySaveResult(
                Success: false,
                FilePath: null,
                ErrorMessage: "The library folder is not configured.");
        }

        var normalized = settings.Normalize();

        string folder;
        try
        {
            folder = Path.GetFullPath(libraryFolder.Trim());
        }
        catch (Exception exception) when (IsPathException(exception))
        {
            return new SharedOverlaySaveResult(false, null, exception.Message);
        }

        lock (SaveGate)
        {
            if (!Directory.Exists(folder))
            {
                return new SharedOverlaySaveResult(
                    Success: false,
                    FilePath: null,
                    ErrorMessage: $"The library folder '{folder}' does not exist.");
            }

            string targetPath;
            try
            {
                targetPath = Path.Combine(folder, CharacterOverlayConfig.SharedTomlName);
            }
            catch (Exception exception) when (IsPathException(exception))
            {
                return new SharedOverlaySaveResult(false, null, exception.Message);
            }

            var existingText = ReadExistingForUpdate(targetPath, out var readError);
            if (readError is not null)
            {
                return new SharedOverlaySaveResult(false, targetPath, readError);
            }

            string text;
            try
            {
                text = OverlaySharedTomlCodec.UpdateText(existingText, normalized);
            }
            catch (Exception exception) when (
                exception is TomlException or FormatException or IOException)
            {
                LogService.Exception(
                    $"Building the shared overlay TOML for '{targetPath}' failed",
                    exception);
                return new SharedOverlaySaveResult(false, targetPath, exception.Message);
            }

            var tempPath = Path.Combine(
                folder,
                $"overlay.shared.toml.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");

            try
            {
                File.WriteAllText(tempPath, text, AppPaths.Utf8);
                File.Move(tempPath, targetPath, overwrite: true);
                LogService.Info($"Shared overlay settings saved atomically to {targetPath}.");
                return new SharedOverlaySaveResult(true, targetPath, null);
            }
            catch (Exception exception) when (IsIoException(exception))
            {
                LogService.Exception("Shared overlay save failed", exception);
                return new SharedOverlaySaveResult(false, targetPath, exception.Message);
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
                    // Best effort cleanup.
                }
            }
        }
    }

    /// <summary>
    /// Returns the current file text when it can be updated in place, or null
    /// when a fresh template must be generated. A malformed/oversized existing
    /// file is backed up first; an unreadable file is reported as an error so
    /// its contents are never silently overwritten.
    /// </summary>
    private static string? ReadExistingForUpdate(string path, out string? error)
    {
        error = null;

        if (!File.Exists(path))
        {
            return null;
        }

        string text;
        try
        {
            var length = new FileInfo(path).Length;
            if (length > CharacterOverlayConfig.MaxSidecarBytes)
            {
                BackupCorrupt(path);
                return null;
            }

            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception exception) when (IsIoException(exception))
        {
            error =
                $"The existing shared overlay sidecar '{path}' could not be read: " +
                $"{exception.GetType().Name}: {exception.Message}.";
            return null;
        }

        try
        {
            _ = OverlayTomlReader.ReadShared(text);
            return text;
        }
        catch (Exception exception) when (exception is TomlException or FormatException)
        {
            LogService.Warn(
                $"Shared overlay sidecar '{path}' is malformed; generating fresh text. " +
                $"{exception.GetType().Name}: {exception.Message}");
            BackupCorrupt(path);
            return null;
        }
    }

    private static void BackupCorrupt(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(path) ?? ".";
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupPath = Path.Combine(
                folder,
                $"{CharacterOverlayConfig.SharedTomlName}.corrupt-{stamp}.bak");

            var suffix = 1;
            while (File.Exists(backupPath))
            {
                backupPath = Path.Combine(
                    folder,
                    $"{CharacterOverlayConfig.SharedTomlName}.corrupt-{stamp}-{suffix++}.bak");
            }

            File.Copy(path, backupPath, overwrite: false);
            LogService.Warn($"Corrupt shared overlay sidecar backed up to {backupPath}.");
        }
        catch (Exception exception)
        {
            LogService.Exception(
                $"Could not back up the corrupt shared overlay sidecar '{path}'",
                exception);
        }
    }

    private static string BuildWarning(string path, Exception exception) =>
        $"Shared overlay sidecar '{path}' is unreadable: " +
        $"{exception.GetType().Name}: {exception.Message}. Using defaults.";

    private static bool IsIoException(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or SecurityException
            or ArgumentException
            or NotSupportedException;

    private static bool IsPathException(Exception exception) =>
        exception is ArgumentException
            or NotSupportedException
            or PathTooLongException
            or IOException
            or SecurityException;
}
