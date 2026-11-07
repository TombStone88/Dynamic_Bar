using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using DynamicIsland.App.Native;

namespace DynamicIsland.App.Services
{
    public class DictationService
    {
        private static readonly Lazy<DictationService> _lazy = new(() => new DictationService());
        public static DictationService Instance => _lazy.Value;

        // Named constant and boolean flag per specification
        public const double DictationLowConfidenceThreshold = 0.5;
        public static bool DictationMarkLowConfidence { get; set; } = true;

        // Test hooks
        public static Action<IntPtr>? FocusWindowHandler { get; set; }
        public static Func<Task>? DelayHandler { get; set; }

        public bool IsActive { get; private set; }
        public IntPtr TargetWindowHandle { get; set; } = IntPtr.Zero;

        public void Start(IntPtr targetHwnd, string reason = "user_command_start_dictation")
        {
            IsActive = true;
            TargetWindowHandle = targetHwnd;
            BuddyDiagnostics.Log("DictationService", $"Dictation started. Target HWND: {targetHwnd}. Reason: {reason}");
            BuddyDiagnostics.LogDebugCsv("start dictation", "start dictation", "dictation_on", reason, targetHwnd.ToString(), 1.0);
        }

        public void Stop(string reason = "manual_stop")
        {
            if (!IsActive) return;
            IsActive = false;
            TargetWindowHandle = IntPtr.Zero;
            BuddyDiagnostics.Log("DictationService", $"Dictation stopped. Reason: {reason}");
            BuddyDiagnostics.LogDebugCsv("stop dictation", "stop dictation", "dictation_off", reason, "none", 1.0);
        }

        public void ResetForTesting()
        {
            Stop();
            DictationMarkLowConfidence = true;
            FocusWindowHandler = null;
            DelayHandler = null;
        }

        public static string FormatUtterance(string rawText, IReadOnlyList<WhisperWordInfo>? words)
        {
            if (string.IsNullOrWhiteSpace(rawText)) return "";

            if (!DictationMarkLowConfidence || words == null || words.Count == 0)
            {
                return rawText.Trim();
            }

            var sb = new StringBuilder();
            for (int i = 0; i < words.Count; i++)
            {
                var wInfo = words[i];
                string w = wInfo.Word;
                if (string.IsNullOrEmpty(w)) continue;

                // Extract leading whitespace
                int start = 0;
                while (start < w.Length && char.IsWhiteSpace(w[start])) start++;
                string leading = start > 0 ? w.Substring(0, start) : "";
                string core = w.Substring(start);

                // Extract trailing punctuation / whitespace
                int end = core.Length;
                while (end > 0 && (char.IsWhiteSpace(core[end - 1]) || char.IsPunctuation(core[end - 1]))) end--;
                string trailing = core.Substring(end);
                string wordOnly = core.Substring(0, end);

                if (i > 0 && sb.Length > 0 && !char.IsWhiteSpace(sb[sb.Length - 1]) && string.IsNullOrEmpty(leading))
                {
                    sb.Append(' ');
                }

                sb.Append(leading);
                if (wInfo.Probability < DictationLowConfidenceThreshold && !string.IsNullOrEmpty(wordOnly))
                {
                    sb.Append($"[[{wordOnly}]]{trailing}");
                }
                else
                {
                    sb.Append(core);
                }
            }

            string formatted = sb.ToString().Trim();
            return string.IsNullOrEmpty(formatted) ? rawText.Trim() : formatted;
        }

        public async Task<uint> TypeUtteranceAsync(string textToType)
        {
            if (string.IsNullOrEmpty(textToType)) return 0;

            bool refocusNeeded = false;
            string refocusAction = "none";

            // Re-focus that window first and wait about 150 ms if refocus was needed
            if (TargetWindowHandle != IntPtr.Zero)
            {
                if (FocusWindowHandler != null)
                {
                    FocusWindowHandler(TargetWindowHandle);
                    refocusNeeded = true;
                    refocusAction = "mock_handler";
                }
                else
                {
                    (refocusNeeded, refocusAction) = RefocusTargetWindow(TargetWindowHandle);
                }

                if (DelayHandler != null)
                {
                    await DelayHandler();
                }
                else if (refocusNeeded)
                {
                    await Task.Delay(150);
                }
            }

            uint sendInputResult = User32.SendUnicodeString(textToType);

            BuddyDiagnostics.Log("DictationService", $"Typed utterance. Target HWND: {TargetWindowHandle}, refocusNeeded: {refocusNeeded} ({refocusAction}), SendInput return: {sendInputResult}");
            BuddyDiagnostics.LogDebugCsv(
                rawText: textToType.Trim(),
                normalizedText: $"target={TargetWindowHandle};refocus_needed={refocusNeeded};refocus_action={refocusAction};send_input_result={sendInputResult}",
                action: "dictation_typed",
                appHeard: $"target_hwnd:{TargetWindowHandle}",
                appMatched: $"refocus_needed:{refocusNeeded}",
                matchScore: (double)sendInputResult
            );

            return sendInputResult;
        }

        public static (bool refocusNeeded, string actionTaken) RefocusTargetWindow(IntPtr targetHwnd)
        {
            if (targetHwnd == IntPtr.Zero)
            {
                return (false, "no_target");
            }

            IntPtr fgHwnd = User32.GetForegroundWindow();
            // If the target window is already the foreground window, do nothing.
            if (fgHwnd == targetHwnd)
            {
                return (false, "already_foreground");
            }

            // If it is minimized, restore it with SW_RESTORE.
            if (User32.IsIconic(targetHwnd))
            {
                User32.ShowWindow(targetHwnd, User32.SW_RESTORE);
                User32.SetForegroundWindow(targetHwnd);
                return (true, "restored_sw_restore");
            }

            // Otherwise use the existing foreground workaround. Never call anything that can minimize it.
            uint fgThread = User32.GetWindowThreadProcessId(fgHwnd, out _);
            uint currentThread = User32.GetCurrentThreadId();
            uint targetThread = User32.GetWindowThreadProcessId(targetHwnd, out _);

            bool attachedFg = false;
            bool attachedTarget = false;

            try
            {
                if (fgThread != 0 && fgThread != currentThread)
                {
                    attachedFg = User32.AttachThreadInput(currentThread, fgThread, true);
                }
                if (targetThread != 0 && targetThread != currentThread)
                {
                    attachedTarget = User32.AttachThreadInput(currentThread, targetThread, true);
                }

                User32.BringWindowToTop(targetHwnd);
                User32.ShowWindow(targetHwnd, User32.SW_SHOW);
                User32.SetForegroundWindow(targetHwnd);
            }
            finally
            {
                if (attachedFg) User32.AttachThreadInput(currentThread, fgThread, false);
                if (attachedTarget) User32.AttachThreadInput(currentThread, targetThread, false);
            }

            return (true, "foreground_workaround");
        }
    }
}
