using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace DynamicIsland.App.Services
{
    public enum IslandVisibilityMode
    {
        SmartAutoHide,
        AlwaysVisible,
        Hidden
    }

    public class DynamicIslandSettings
    {
        public IslandVisibilityMode VisibilityMode { get; set; } = IslandVisibilityMode.SmartAutoHide;
        public int AutoHideDelaySeconds { get; set; } = 10;
        public bool IsMicrophoneMuted { get; set; } = false;
        public bool IsWakeWordEnabled { get; set; } = true;
        public bool IsSpeakerVerificationEnabled { get; set; } = true;
        public string WhisperModel { get; set; } = "base.en";
        public string WhisperDevice { get; set; } = "auto";
        public string WhisperEndpoint { get; set; } = "http://localhost:11435";
        public string OllamaEndpoint { get; set; } = "http://localhost:11434";
        public string OllamaModel { get; set; } = "qwen3.5:4b";
        public int MaxToolIterations { get; set; } = 30;
    }

    /// <summary>
    /// Thread-safe settings manager with JSON persistence in %APPDATA%\DynamicIsland\settings.json.
    /// Preserves user preferences (visibility mode, auto-hide delay, microphone mute state) across sessions.
    /// </summary>
    public sealed class SettingsService
    {
        private static readonly Lazy<SettingsService> _lazy = new(() => new SettingsService());
        public static SettingsService Instance => _lazy.Value;

        private readonly string _settingsFilePath;
        private readonly object _lock = new();

        public DynamicIslandSettings Settings { get; private set; }

        public event Action? SettingsChanged;

        private SettingsService()
            : this(AppPaths.SettingsFilePath, AppPaths.LegacyRoamingSettingsPath)
        {
        }

        public SettingsService(string settingsFilePath, string? legacySettingsPath = null)
        {
            _settingsFilePath = settingsFilePath;

            try
            {
                string? folder = Path.GetDirectoryName(_settingsFilePath);
                if (!string.IsNullOrEmpty(folder))
                {
                    Directory.CreateDirectory(folder);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] Failed to create folder: {ex.Message}");
            }

            if (!string.IsNullOrEmpty(legacySettingsPath))
            {
                AppPaths.MigrateFileIfTargetMissing(legacySettingsPath, _settingsFilePath);
            }

            Settings = LoadSettings();
        }

        private DynamicIslandSettings LoadSettings()
        {
            try
            {
                if (File.Exists(_settingsFilePath))
                {
                    string json = File.ReadAllText(_settingsFilePath);
                    var loaded = JsonSerializer.Deserialize<DynamicIslandSettings>(json);
                    if (loaded != null)
                    {
                        if (loaded.AutoHideDelaySeconds != 5 && loaded.AutoHideDelaySeconds != 10)
                        {
                            loaded.AutoHideDelaySeconds = 10;
                        }
                        return loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] Failed to load settings: {ex.Message}");
            }

            return new DynamicIslandSettings();
        }

        public void Save()
        {
            lock (_lock)
            {
                try
                {
                    var options = new JsonSerializerOptions { WriteIndented = true };
                    string json = JsonSerializer.Serialize(Settings, options);
                    File.WriteAllText(_settingsFilePath, json);
                    SettingsChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SettingsService] Failed to save settings: {ex.Message}");
                }
            }
        }

        public void SetVisibilityMode(IslandVisibilityMode mode, int delaySeconds = 10)
        {
            Settings.VisibilityMode = mode;
            if (delaySeconds == 5 || delaySeconds == 10)
            {
                Settings.AutoHideDelaySeconds = delaySeconds;
            }
            Save();
        }

        public void SetMicrophoneMuted(bool isMuted)
        {
            Settings.IsMicrophoneMuted = isMuted;
            Settings.IsWakeWordEnabled = !isMuted;
            Save();
        }
    }
}
