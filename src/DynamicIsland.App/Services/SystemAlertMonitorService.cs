using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DynamicIsland.App.Services
{
    public static class GreetingPolicy
    {
        public static bool TryGetGreeting(
            DateTime localNow,
            string? lastPeriodKey,
            out string greeting,
            out string periodKey)
        {
            int hour = localNow.Hour;
            string period;
            if (hour >= 5 && hour < 12)
            {
                period = "morning";
                greeting = "Good morning";
            }
            else if (hour >= 12 && hour < 17)
            {
                period = "afternoon";
                greeting = "Good afternoon";
            }
            else
            {
                period = "evening";
                greeting = "Good evening";
            }

            periodKey = $"{localNow:yyyy-MM-dd}_{period}";
            return !string.Equals(lastPeriodKey, periodKey, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Lightweight, event-driven monitor for battery <= 30% (SystemEvents.PowerModeChanged)
    /// and completed browser downloads in Edge/Chrome/Brave (FileSystemWatcher).
    /// </summary>
    public sealed class SystemAlertMonitorService : IDisposable
    {
        public const int BatteryThresholdPercent = 30;

        private static readonly HashSet<string> PartialExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".crdownload", ".part", ".tmp", ".opdownload", ".download", ".partial", ".!ut", ".ini"
        };

        private FileSystemWatcher? _downloadsWatcher;
        private readonly ConcurrentDictionary<string, DateTime> _recentDownloadAlerts = new(StringComparer.OrdinalIgnoreCase);
        private bool _batteryAlertSentForCurrentCycle;
        private bool _started;
        private bool _disposed;

        public event Action<int>? BatteryLowAlert;
        public event Action<string>? DownloadCompleted;

        public void Start(string? downloadsFolderOverride = null)
        {
            if (_started || _disposed) return;
            _started = true;

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            CheckBatteryStatus();

            string downloadsPath = downloadsFolderOverride ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads");

            if (Directory.Exists(downloadsPath))
            {
                try
                {
                    _downloadsWatcher = new FileSystemWatcher(downloadsPath)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime
                    };
                    _downloadsWatcher.Created += OnDownloadFileEvent;
                    _downloadsWatcher.Renamed += OnDownloadRenamedEvent;
                    _downloadsWatcher.EnableRaisingEvents = true;
                }
                catch (Exception ex)
                {
                    BuddyDiagnostics.Log("SystemAlertMonitor", $"Downloads watcher failed: {ex.Message}");
                }
            }
        }

        public static bool IsPartialDownloadFile(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return true;
            string name = Path.GetFileName(fileName).Trim();
            if (string.IsNullOrEmpty(name)) return true;
            if (name.StartsWith("~$", StringComparison.Ordinal) ||
                name.StartsWith(".", StringComparison.Ordinal) ||
                string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string ext = Path.GetExtension(name);
            return PartialExtensions.Contains(ext);
        }

        public static bool ShouldTriggerBatteryAlert(bool isOnBattery, int percent, ref bool alreadyAlertedInCycle)
        {
            if (!isOnBattery)
            {
                alreadyAlertedInCycle = false;
                return false;
            }

            if (percent > 35)
            {
                alreadyAlertedInCycle = false;
                return false;
            }

            if (percent <= BatteryThresholdPercent && percent <= 100 && !alreadyAlertedInCycle)
            {
                alreadyAlertedInCycle = true;
                return true;
            }

            return false;
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.StatusChange || e.Mode == PowerModes.Resume)
            {
                CheckBatteryStatus();
            }
        }

        private void CheckBatteryStatus()
        {
            if (!GetSystemPowerStatus(out var status)) return;
            // BatteryFlag 128 = no system battery (desktop PC)
            if ((status.BatteryFlag & 128) != 0 || status.BatteryLifePercent > 100) return;

            bool isOnBattery = status.ACLineStatus == 0;
            if (ShouldTriggerBatteryAlert(isOnBattery, status.BatteryLifePercent, ref _batteryAlertSentForCurrentCycle))
            {
                BatteryLowAlert?.Invoke(status.BatteryLifePercent);
            }
        }

        private void OnDownloadFileEvent(object sender, FileSystemEventArgs e)
        {
            HandleCandidateDownload(e.FullPath);
        }

        private void OnDownloadRenamedEvent(object sender, RenamedEventArgs e)
        {
            // Browsers (Edge, Chrome, Brave) rename .crdownload/.tmp -> final filename upon completion
            HandleCandidateDownload(e.FullPath);
        }

        private void HandleCandidateDownload(string fullPath)
        {
            string fileName = Path.GetFileName(fullPath);
            if (IsPartialDownloadFile(fileName)) return;

            var now = DateTime.UtcNow;
            if (_recentDownloadAlerts.TryGetValue(fullPath, out var last) && (now - last).TotalSeconds < 6)
                return;

            _recentDownloadAlerts[fullPath] = now;

            _ = Task.Run(async () =>
            {
                await Task.Delay(350).ConfigureAwait(false);
                if (_disposed || !File.Exists(fullPath)) return;
                if (!IsFileReadable(fullPath)) return;
                DownloadCompleted?.Invoke(fileName);
            });
        }

        private static bool IsFileReadable(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return true;
            }
            catch
            {
                return false;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _downloadsWatcher?.Dispose();
            _downloadsWatcher = null;
        }
    }
}
