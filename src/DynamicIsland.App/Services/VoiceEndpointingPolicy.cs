using System;
using System.Collections.Generic;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Centralized timing, adaptive pause endpointing, and session-exit thresholds.
    /// </summary>
    public static class VoiceEndpointingPolicy
    {
        public static readonly TimeSpan DefaultMaxRecordingDuration = TimeSpan.FromSeconds(25);
        public static readonly TimeSpan ShortSilenceAfterSpeech = TimeSpan.FromMilliseconds(600);
        public static readonly TimeSpan LongSilenceAfterSpeech = TimeSpan.FromMilliseconds(1500);
        public static readonly TimeSpan DefaultSilenceAfterSpeech = ShortSilenceAfterSpeech;

        public static readonly TimeSpan SleepIdleDelay = TimeSpan.FromSeconds(10.0);
        public static readonly TimeSpan DefaultNoSpeechTimeout = TimeSpan.FromSeconds(20.0);
        public static readonly TimeSpan ConfirmationNoSpeechTimeout = TimeSpan.FromSeconds(20.0);
        public static readonly TimeSpan ContinuousSessionIdleTimeout = TimeSpan.FromSeconds(20.0);
        public static readonly TimeSpan DictationSilenceTimeout = TimeSpan.FromSeconds(60);

        public const int CompactSpeechCharLimit = 34;
        public const int CompactResultCharLimit = 42;

        private static readonly object PauseLock = new();
        private static double _learnedPauseMs = ShortSilenceAfterSpeech.TotalMilliseconds;

        private static readonly HashSet<string> ContinuationTailWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "and", "then", "to", "or", "with", "for", "from", "into", "onto",
            "on", "in", "at", "by", "of", "the", "a", "an", "my", "your",
            "that", "which", "because", "if", "so", "but", "about", "like"
        };

        public static TimeSpan LearnedPauseDuration
        {
            get
            {
                lock (PauseLock)
                {
                    return TimeSpan.FromMilliseconds(Math.Clamp(_learnedPauseMs, 600.0, 1500.0));
                }
            }
        }

        public static void RecordObservedPause(TimeSpan pause)
        {
            if (pause < TimeSpan.FromMilliseconds(200) || pause > LongSilenceAfterSpeech)
                return;

            double clamped = Math.Clamp(pause.TotalMilliseconds, 600.0, 1500.0);
            lock (PauseLock)
            {
                _learnedPauseMs = _learnedPauseMs * 0.75 + clamped * 0.25;
            }
        }

        public static void ResetLearnedPause()
        {
            lock (PauseLock)
            {
                _learnedPauseMs = ShortSilenceAfterSpeech.TotalMilliseconds;
            }
        }

        public static bool IsUnfinishedSpeech(string? transcript)
        {
            if (string.IsNullOrWhiteSpace(transcript)) return false;

            string trimmed = transcript.Trim();
            if (trimmed.EndsWith(',') || trimmed.EndsWith("...", StringComparison.Ordinal))
                return true;

            string withoutTrailingPunct = trimmed.TrimEnd('.', '!', '?').Trim();
            if (string.IsNullOrEmpty(withoutTrailingPunct)) return false;

            var words = withoutTrailingPunct.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return false;

            string lastWord = words[^1].Trim(',', '.', '!', '?');
            if (ContinuationTailWords.Contains(lastWord))
                return true;

            // Long mid-sentence utterance without terminal punctuation
            bool hasTerminalPunct = trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?');
            return words.Length >= 8 && !hasTerminalPunct;
        }

        public static TimeSpan ResolveAdaptiveSilenceAfterSpeech(string? partialTranscript, TimeSpan? learnedPauseOverride = null)
        {
            if (IsUnfinishedSpeech(partialTranscript))
                return LongSilenceAfterSpeech;

            var basePause = learnedPauseOverride ?? LearnedPauseDuration;
            double ms = Math.Clamp(basePause.TotalMilliseconds, 600.0, 1500.0);
            return TimeSpan.FromMilliseconds(ms);
        }

        public static TimeSpan ResolveMaxSessionTimeout(TimeSpan? requestedTimeout, bool isDictationActive)
        {
            var interval = requestedTimeout ?? DefaultMaxRecordingDuration;
            if (isDictationActive && interval < DictationSilenceTimeout)
            {
                return DictationSilenceTimeout;
            }
            return interval;
        }

        public static bool ShouldCountSilenceTimeout(bool isBrainWorking, bool isWaitingForAnswer = false) =>
            !isBrainWorking && !isWaitingForAnswer;

        public static bool IsStopDictationPhrase(string? spokenText)
        {
            string clean = (spokenText ?? string.Empty).Trim().TrimEnd('.', '!', '?', ',').Trim().ToLowerInvariant();
            return clean is "stop dictation" or "exit dictation";
        }

        public static bool IsManualSleepPhrase(string? spokenText)
        {
            string clean = (spokenText ?? string.Empty).Trim().TrimEnd('.', '!', '?', ',').Trim().ToLowerInvariant();
            return clean is "go to sleep" or "sleep mode";
        }

        public static bool IsManualWakePhrase(string? spokenText)
        {
            string clean = (spokenText ?? string.Empty).Trim().TrimEnd('.', '!', '?', ',').Trim().ToLowerInvariant();
            return clean is
                "wake up" or "hey wake up" or "wake up buddy" or "wake up lara" or "wake" or
                "woke up" or "wake app" or "way cup" or "weak up" or
                "hey buddy" or "hi buddy" or "ok buddy" or "okay buddy" or
                "hey body" or "hey paddy" or "hey teddy" or "hey badi";
        }

        public static bool IsSessionExitPhrase(string? spokenText)
        {
            string clean = (spokenText ?? string.Empty).Trim().TrimEnd('.', '!', '?', ',').Trim().ToLowerInvariant();
            return clean is
                "done" or "hey done" or "thanks" or "thank you" or
                "stop" or "stop listening" or "stop buddy" or "close buddy" or "exit buddy" or
                "close lara" or "exit lara" or "done lara" or "done laura" or "done lora" or
                "done clara" or "done sara" or "done tara" or
                "that's all" or "thats all" or
                "goodbye" or "bye buddy" or "bye" or "close yourself";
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
