using System;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Centralized timing and overflow thresholds for voice listening endpointing and compact pill display.
    /// </summary>
    public static class VoiceEndpointingPolicy
    {
        public static readonly TimeSpan DefaultMaxRecordingDuration = TimeSpan.FromSeconds(25);
        public static readonly TimeSpan DefaultSilenceAfterSpeech = TimeSpan.FromMilliseconds(750);
        public static readonly TimeSpan DefaultNoSpeechTimeout = TimeSpan.FromSeconds(6.0);
        public static readonly TimeSpan ConfirmationNoSpeechTimeout = TimeSpan.FromSeconds(8.0);
        public static readonly TimeSpan ContinuousSessionIdleTimeout = TimeSpan.FromSeconds(15.0);
        public static readonly TimeSpan DictationSilenceTimeout = TimeSpan.FromSeconds(60);

        public const int CompactSpeechCharLimit = 34;
        public const int CompactResultCharLimit = 42;

        public static TimeSpan ResolveMaxSessionTimeout(TimeSpan? requestedTimeout, bool isDictationActive)
        {
            var interval = requestedTimeout ?? DefaultMaxRecordingDuration;
            if (isDictationActive && interval < DictationSilenceTimeout)
            {
                return DictationSilenceTimeout;
            }
            return interval;
        }

        public static bool ShouldShowOverflowBubble(string? commandText, string? resultText)
        {
            if (!string.IsNullOrWhiteSpace(commandText))
            {
                string trimmed = commandText.Trim();
                if (trimmed.Length > CompactSpeechCharLimit || trimmed.Contains('\n'))
                    return true;
            }

            if (!string.IsNullOrWhiteSpace(resultText))
            {
                string trimmed = resultText.Trim();
                if (trimmed.Length > CompactResultCharLimit || trimmed.Contains('\n'))
                    return true;
            }

            return false;
        }
    }
}
