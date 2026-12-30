using System.IO;
using System.Text.Json;
using MiniCam.Models;

namespace MiniCam.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public AppSettings Settings { get; private set; } = new();

    public SettingsService()
    {
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MiniCam");
        Directory.CreateDirectory(appDataDir);
        _settingsPath = Path.Combine(appDataDir, "settings.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    Settings = loaded;
                }
            }
        }
        catch
        {
            Settings = new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(Settings.OutputDirectory))
        {
            Settings.OutputDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "MiniCam");
        }

        Settings.FrameRate = Settings.FrameRate switch
        {
            15 or 30 or 60 or 120 => Settings.FrameRate,
            _ => 60
        };

        // Direct GIF recording has been replaced by post-recording media editing
        if (Settings.OutputFormat == OutputFormat.Gif)
        {
            Settings.OutputFormat = OutputFormat.Mp4;
        }

        Settings.SystemAudioVolume = Math.Clamp(Settings.SystemAudioVolume, 0f, 2f);
        Settings.MicrophoneVolume = Math.Clamp(Settings.MicrophoneVolume, 0f, 2f);
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(Settings, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
            // Ignore transient IO failures when persisting preferences
        }
    }
}
