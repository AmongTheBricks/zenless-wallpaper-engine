using System.Text.Json;
using System.Text;
using ZenlessWallpaper.Models;

namespace ZenlessWallpaper.Services;

internal sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly object SaveGate = new();

    public ConfigService()
    {
        ConfigDirectory = AppPaths.ConfigDirectory;
        ConfigPath = AppPaths.ConfigPath;
    }

    public string ConfigDirectory { get; }

    public string ConfigPath { get; }

    public AppConfig Load()
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
        }
        catch (Exception exception)
        {
            LogService.Exception("Could not create config directory", exception);
        }

        if (!File.Exists(ConfigPath))
        {
            LogService.Info($"Config not found at {ConfigPath}; using defaults.");
            return new AppConfig();
        }

        try
        {
            var json = File.ReadAllText(ConfigPath, Encoding.UTF8);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            config.Normalize();
            LogService.Info(
                $"Config loaded: version={config.Version}, library={(config.LibraryFolder ?? "(none)")}, " +
                $"radius={config.RadiusUnits:0.#}u, edgeBlur={config.EdgeBlurUnits:0.##}u, " +
                $"monitorSizes={config.MonitorDiagonalInches.Count}, " +
                $"assignments={config.Assignments.Count}, " +
                $"startWithWindows={config.StartWithWindows}");
            return config;
        }
        catch (Exception exception)
        {
            LogService.Exception($"Config is unreadable at {ConfigPath}; using defaults", exception);
            BackupCorruptConfig();
            return new AppConfig();
        }
    }

    public void Save(AppConfig config)
    {
        config.Normalize();

        lock (SaveGate)
        {
            var tempPath = Path.Combine(
                ConfigDirectory,
                $"config.json.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");

            try
            {
                Directory.CreateDirectory(ConfigDirectory);
                var json = JsonSerializer.Serialize(config, JsonOptions);
                File.WriteAllText(tempPath, json, AppPaths.Utf8);
                File.Move(tempPath, ConfigPath, overwrite: true);
                LogService.Info($"Config saved atomically to {ConfigPath}.");
            }
            catch (Exception exception)
            {
                LogService.Exception("Config save failed", exception);
                throw;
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

    private void BackupCorruptConfig()
    {
        try
        {
            var backupPath = Path.Combine(
                ConfigDirectory,
                $"config.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(ConfigPath, backupPath, overwrite: false);
            LogService.Info($"Corrupt config backed up to {backupPath}.");
        }
        catch (Exception exception)
        {
            LogService.Exception("Could not back up corrupt config", exception);
        }
    }
}
