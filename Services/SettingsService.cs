using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using SnapCraft.Models;

namespace SnapCraft.Services;

public sealed class SettingsService
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryValue = "SnapCraft";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public AppSettings Settings { get; private set; }

    public SettingsService()
    {
        string appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SnapCraft");
        Directory.CreateDirectory(appData);
        _settingsPath = Path.Combine(appData, "settings.json");
        Settings = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.DefaultSaveDirectory))
                    {
                        loaded.DefaultSaveDirectory = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                            "SnapCraft");
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Fallback to defaults if config is corrupted
        }

        return new AppSettings();
    }

    public (bool Success, string? ErrorMessage) Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            string json = JsonSerializer.Serialize(Settings, JsonOptions);
            File.WriteAllText(_settingsPath, json);
            ApplyLaunchOnStartup(Settings.LaunchOnStartup);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static void ApplyLaunchOnStartup(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
            if (key is null) return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppRegistryValue, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(AppRegistryValue, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Non-fatal
        }
    }
}
