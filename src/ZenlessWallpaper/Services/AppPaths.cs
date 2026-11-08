using System.Text;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Centralized filesystem locations and the single UTF-8 encoding used by the
/// app. Paths are byte-identical to the literals they replace so existing
/// files continue to be found.
/// </summary>
internal static class AppPaths
{
    internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    internal static string ConfigDirectory { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ZenlessWallpaper");

    internal static string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    internal static string LogDirectory { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ZenlessWallpaper",
            "logs");

    internal static string LogPath => Path.Combine(LogDirectory, "app.log");
}
