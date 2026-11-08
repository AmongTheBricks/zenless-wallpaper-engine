using Microsoft.Win32;

namespace ZenlessWallpaper.Services;

internal static class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ZenlessWallpaper";

    public static string? GetRegisteredCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch (Exception exception)
        {
            LogService.Exception("Could not read autostart registry value", exception);
            return null;
        }
    }

    public static void Reconcile(bool enabled)
    {
        try
        {
            if (enabled)
            {
                SetEnabled();
            }
            else
            {
                SetDisabled();
            }
        }
        catch (Exception exception)
        {
            LogService.Exception($"Autostart reconcile failed (enabled={enabled})", exception);
        }
    }

    public static void SetEnabled()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            LogService.Warn("Autostart was requested but Environment.ProcessPath is empty.");
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (key is null)
        {
            LogService.Warn("Autostart registry key could not be created.");
            return;
        }

        var command = $"\"{executable}\"";
        var existing = key.GetValue(ValueName) as string;
        if (!string.Equals(existing, command, StringComparison.Ordinal))
        {
            key.SetValue(ValueName, command, RegistryValueKind.String);
            LogService.Info($"Autostart enabled: {command}");
        }
        else
        {
            LogService.Info("Autostart already enabled.");
        }
    }

    public static void SetDisabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key is null)
        {
            return;
        }

        if (key.GetValue(ValueName) is not null)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            LogService.Info("Autostart disabled.");
        }
    }
}
