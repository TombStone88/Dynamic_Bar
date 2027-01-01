using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DynamicIsland.App.Services
{
    public sealed record FocusTimerSnapshot(
        bool IsActive,
        TimeSpan Remaining,
        string Label,
        string FormattedRemaining,
        TimeSpan TotalDuration = default
    )
    {
        public double Progress => TotalDuration.TotalSeconds > 0
            ? Math.Clamp(Remaining.TotalSeconds / TotalDuration.TotalSeconds, 0.0, 1.0)
            : 0.0;
    }

    public sealed record ReminderEntry(
        string Id,
        string Label,
        DateTime DueUtc,
        double TotalSeconds = 0
    );

    /// <summary>
    /// Persistent countdown timer and reminder service integrated with the Dynamic Island pill and Buddy tools.
    /// Survives app restarts via reminders.json.
    /// </summary>
    public sealed class FocusTimerService
    {
        public static FocusTimerService Instance { get; } = new();

        private readonly object _lock = new();
        private readonly string _storagePath;
        private readonly List<ReminderEntry> _reminders = new();
        private int _nextId = 1;

        public event Action<string>? TimerCompleted;
        public event Action<FocusTimerSnapshot>? TimerStarted;
        public event Action? TimerCancelled;

        public FocusTimerService() : this(AppPaths.RemindersFilePath) { }

        public FocusTimerService(string storagePath)
        {
            _storagePath = storagePath;
            LoadLocked();
        }

        public FocusTimerSnapshot StartTimer(TimeSpan duration, string? label = null)
        {
            TryStartTimer(duration, label, replaceExisting: true, out var snapshot, out _);
            return snapshot;
        }

        public bool TryStartTimer(
            TimeSpan duration,
            string? label,
            bool replaceExisting,
            out FocusTimerSnapshot snapshot,
            out FocusTimerSnapshot? existing)
        {
            if (duration < TimeSpan.FromSeconds(5))
                duration = TimeSpan.FromSeconds(5);
            if (duration > TimeSpan.FromHours(24))
                duration = TimeSpan.FromHours(24);

            string cleanLabel = string.IsNullOrWhiteSpace(label) ? "Timer" : label.Trim();
            var dueUtc = DateTime.UtcNow.Add(duration);

            lock (_lock)
            {
                if (_reminders.Count > 0 && !replaceExisting)
                {
                    var cur = _reminders[0];
                    var curRem = cur.DueUtc - DateTime.UtcNow;
                    if (curRem < TimeSpan.Zero) curRem = TimeSpan.Zero;
                    var curTotal = cur.TotalSeconds > 0 ? TimeSpan.FromSeconds(cur.TotalSeconds) : curRem;
                    existing = BuildSnapshotLocked(cur.Label, curRem, curTotal);
                    snapshot = existing;
                    return false;
                }

                if (replaceExisting)
                {
                    _reminders.Clear();
                }

                string id = $"r{_nextId++}";
                _reminders.Add(new ReminderEntry(id, cleanLabel, dueUtc, duration.TotalSeconds));
                _reminders.Sort((a, b) => a.DueUtc.CompareTo(b.DueUtc));
                SaveLocked();
                snapshot = BuildSnapshotLocked(cleanLabel, duration, duration);
                existing = null;
            }

            TimerStarted?.Invoke(snapshot);
            return true;
        }

        public IReadOnlyList<ReminderEntry> ListReminders()
        {
            lock (_lock)
            {
                return _reminders.OrderBy(r => r.DueUtc).ToList();
            }
        }

        public bool CancelTimer(string? labelOrId = null)
        {
            bool removed = false;
            lock (_lock)
            {
                if (_reminders.Count == 0) return false;

                if (string.IsNullOrWhiteSpace(labelOrId))
                {
                    _reminders.RemoveAt(0);
                    SaveLocked();
                    removed = true;
                }
                else
                {
                    string query = labelOrId.Trim();
                    if (string.Equals(query, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        _reminders.Clear();
                        SaveLocked();
                        removed = true;
                    }
                    else
                    {
                        int idx = _reminders.FindIndex(r =>
                            string.Equals(r.Id, query, StringComparison.OrdinalIgnoreCase) ||
                            r.Label.Contains(query, StringComparison.OrdinalIgnoreCase));

                        if (idx >= 0)
                        {
                            _reminders.RemoveAt(idx);
                            SaveLocked();
                            removed = true;
                        }
                    }
                }
            }

            if (removed)
            {
                TimerCancelled?.Invoke();
            }
            return removed;
        }

        public FocusTimerSnapshot GetStatus()
        {
            lock (_lock)
            {
                if (_reminders.Count == 0)
                {
                    return new FocusTimerSnapshot(false, TimeSpan.Zero, "Timer", "00:00");
                }

                var next = _reminders[0];
                var remaining = next.DueUtc - DateTime.UtcNow;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                var total = next.TotalSeconds > 0 ? TimeSpan.FromSeconds(next.TotalSeconds) : remaining;
                return BuildSnapshotLocked(next.Label, remaining, total);
            }
        }

        /// <summary>
        /// Updates active timers once per second and fires TimerCompleted outside the lock for due reminders.
        /// </summary>
        public FocusTimerSnapshot TickCheck()
        {
            List<string>? completedLabels = null;
            FocusTimerSnapshot snapshot;

            lock (_lock)
            {
                if (_reminders.Count == 0)
                {
                    return new FocusTimerSnapshot(false, TimeSpan.Zero, "Timer", "00:00");
                }

                var now = DateTime.UtcNow;
                for (int i = _reminders.Count - 1; i >= 0; i--)
                {
                    if (_reminders[i].DueUtc <= now)
                    {
                        completedLabels ??= new List<string>();
                        completedLabels.Add(_reminders[i].Label);
                        _reminders.RemoveAt(i);
                    }
                }

                if (completedLabels != null)
                {
                    SaveLocked();
                }

                if (_reminders.Count == 0)
                {
                    string lastLabel = completedLabels != null && completedLabels.Count > 0
                        ? completedLabels[0]
                        : "Timer";
                    snapshot = new FocusTimerSnapshot(false, TimeSpan.Zero, lastLabel, "00:00");
                }
                else
                {
                    var next = _reminders[0];
                    var remaining = next.DueUtc - now;
                    if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                    var total = next.TotalSeconds > 0 ? TimeSpan.FromSeconds(next.TotalSeconds) : remaining;
                    snapshot = BuildSnapshotLocked(next.Label, remaining, total);
                }
            }

            if (completedLabels != null)
            {
                for (int i = completedLabels.Count - 1; i >= 0; i--)
                {
                    TimerCompleted?.Invoke(completedLabels[i]);
                }
            }

            return snapshot;
        }

        private static FocusTimerSnapshot BuildSnapshotLocked(string label, TimeSpan remaining, TimeSpan totalDuration)
        {
            int totalSeconds = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
            int hours = totalSeconds / 3600;
            int mins = (totalSeconds % 3600) / 60;
            int secs = totalSeconds % 60;

            string formatted = hours > 0
                ? $"{hours}:{mins:D2}:{secs:D2}"
                : $"{mins:D2}:{secs:D2}";

            return new FocusTimerSnapshot(true, remaining, label, formatted, totalDuration);
        }

        private void LoadLocked()
        {
            try
            {
                if (!File.Exists(_storagePath)) return;
                string json = File.ReadAllText(_storagePath);
                var loaded = JsonSerializer.Deserialize<List<ReminderEntry>>(json);
                if (loaded == null) return;

                _reminders.Clear();
                _reminders.AddRange(loaded.Where(r => !string.IsNullOrWhiteSpace(r.Label)));
                _reminders.Sort((a, b) => a.DueUtc.CompareTo(b.DueUtc));
                _nextId = _reminders.Count + 1;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FocusTimerService", $"Failed to load reminders: {ex.Message}");
            }
        }

        private void SaveLocked()
        {
            try
            {
                string? dir = Path.GetDirectoryName(_storagePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(_reminders);
                File.WriteAllText(_storagePath, json);
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FocusTimerService", $"Failed to save reminders: {ex.Message}");
            }
        }
    }
}
