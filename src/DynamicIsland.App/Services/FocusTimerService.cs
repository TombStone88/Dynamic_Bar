using System;

namespace DynamicIsland.App.Services
{
    public sealed record FocusTimerSnapshot(
        bool IsActive,
        TimeSpan Remaining,
        string Label,
        string FormattedRemaining
    );

    /// <summary>
    /// Lightweight native countdown / Pomodoro timer integrated directly into the Dynamic Island resting pill.
    /// </summary>
    public sealed class FocusTimerService
    {
        public static FocusTimerService Instance { get; } = new();

        private readonly object _lock = new();
        private DateTime _endUtc = DateTime.MinValue;
        private string _label = "Timer";
        private bool _isActive;

        public event Action<string>? TimerCompleted;

        public FocusTimerSnapshot StartTimer(TimeSpan duration, string? label = null)
        {
            if (duration < TimeSpan.FromSeconds(5))
                duration = TimeSpan.FromSeconds(5);
            if (duration > TimeSpan.FromHours(24))
                duration = TimeSpan.FromHours(24);

            lock (_lock)
            {
                _endUtc = DateTime.UtcNow.Add(duration);
                _label = string.IsNullOrWhiteSpace(label) ? "Timer" : label.Trim();
                _isActive = true;
                return BuildSnapshotLocked(duration);
            }
        }

        public bool CancelTimer()
        {
            lock (_lock)
            {
                if (!_isActive) return false;
                _isActive = false;
                _endUtc = DateTime.MinValue;
                return true;
            }
        }

        public FocusTimerSnapshot GetStatus()
        {
            lock (_lock)
            {
                if (!_isActive)
                {
                    return new FocusTimerSnapshot(false, TimeSpan.Zero, _label, "00:00");
                }

                var remaining = _endUtc - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    remaining = TimeSpan.Zero;
                }
                return BuildSnapshotLocked(remaining);
            }
        }

        /// <summary>
        /// Polled once per second by the existing RestingPill clock timer.
        /// Fires TimerCompleted outside the lock when the countdown reaches zero.
        /// </summary>
        public FocusTimerSnapshot TickCheck()
        {
            string? completedLabel = null;
            FocusTimerSnapshot snapshot;

            lock (_lock)
            {
                if (!_isActive)
                {
                    return new FocusTimerSnapshot(false, TimeSpan.Zero, _label, "00:00");
                }

                var remaining = _endUtc - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    _isActive = false;
                    _endUtc = DateTime.MinValue;
                    completedLabel = _label;
                    snapshot = new FocusTimerSnapshot(false, TimeSpan.Zero, completedLabel, "00:00");
                }
                else
                {
                    snapshot = BuildSnapshotLocked(remaining);
                }
            }

            if (completedLabel != null)
            {
                TimerCompleted?.Invoke(completedLabel);
            }

            return snapshot;
        }

        private FocusTimerSnapshot BuildSnapshotLocked(TimeSpan remaining)
        {
            int totalSeconds = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
            int hours = totalSeconds / 3600;
            int mins = (totalSeconds % 3600) / 60;
            int secs = totalSeconds % 60;

            string formatted = hours > 0
                ? $"{hours}:{mins:D2}:{secs:D2}"
                : $"{mins:D2}:{secs:D2}";

            return new FocusTimerSnapshot(true, remaining, _label, formatted);
        }
    }
}
