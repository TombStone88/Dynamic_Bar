using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DynamicIsland.App.Native;

namespace DynamicIsland.App.Services
{
    public static class BrowserTabService
    {
        public static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "chrome",
            "msedge",
            "firefox",
            "brave",
            "opera",
            "vivaldi"
        };

        // Test mock hook to simulate foreground window process name
        public static Func<string?>? ForegroundBrowserProcessHandler { get; set; }

        public static void ResetForTesting()
        {
            ForegroundBrowserProcessHandler = null;
        }

        public static string? GetForegroundProcessName()
        {
            if (ForegroundBrowserProcessHandler != null)
            {
                return ForegroundBrowserProcessHandler();
            }

            IntPtr fg = User32.GetForegroundWindow();
            if (fg == IntPtr.Zero) return null;

            User32.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0) return null;

            try
            {
                using var p = Process.GetProcessById((int)pid);
                return p.ProcessName.ToLowerInvariant();
            }
            catch
            {
                return null;
            }
        }

        public static bool IsBrowserForeground(out string browserName)
        {
            browserName = GetForegroundProcessName() ?? "";
            return !string.IsNullOrEmpty(browserName) && BrowserProcesses.Contains(browserName);
        }

        /// <summary>
        /// Matches a spoken browser command and sends the corresponding SendInput keyboard shortcut.
        /// If foreground window is not a browser, returns false with "A browser isn't in front".
        /// </summary>
        public static bool TryExecuteBrowserCommand(string rawSpeech, out bool wasHandled, out string message, out string shortcutSent)
        {
            wasHandled = false;
            message = "";
            shortcutSent = "";

            if (string.IsNullOrWhiteSpace(rawSpeech)) return false;

            string clean = rawSpeech.Trim().ToLowerInvariant();
            clean = Regex.Replace(clean, @"^[,\.\?!\s]+|[,\.\?!\s]+$", "");
            clean = Regex.Replace(clean, @"^(can you please|please can you|could you please|please could you|can you|could you|please|buddy|hey buddy)\s+", "");
            clean = Regex.Replace(clean, @"\s+(please|for me|now|right now)$", "");
            clean = clean.Trim();

            // Match tab number variation: "tab 1" through "tab 9", or "tab one" through "tab nine"
            int tabNumber = -1;
            var tabMatch = Regex.Match(clean, @"^(?:switch\s+to\s+)?tab\s+(?<num>[0-9]|one|two|three|four|five|six|seven|eight|nine)$", RegexOptions.IgnoreCase);
            if (tabMatch.Success)
            {
                string numStr = tabMatch.Groups["num"].Value.ToLowerInvariant();
                tabNumber = numStr switch
                {
                    "1" or "one" => 1,
                    "2" or "two" => 2,
                    "3" or "three" => 3,
                    "4" or "four" => 4,
                    "5" or "five" => 5,
                    "6" or "six" => 6,
                    "7" or "seven" => 7,
                    "8" or "eight" => 8,
                    "9" or "nine" => 9,
                    _ => -1
                };
            }

            bool isBrowserCommand = clean is "new tab" or "open new tab" or "open a new tab"
                or "close tab" or "close current tab" or "close this tab"
                or "reopen tab" or "reopen closed tab" or "restore tab"
                or "next tab" or "switch to next tab" or "go to next tab"
                or "previous tab" or "prev tab" or "switch to previous tab" or "go to previous tab"
                or "new window" or "open new window"
                or "incognito" or "private window" or "new incognito window" or "new private window" or "open incognito"
                or "refresh" or "reload" or "refresh page"
                or "go back" or "back page" or "previous page"
                or "go forward" or "forward page" or "next page"
                || tabNumber > 0;

            if (!isBrowserCommand) return false;

            wasHandled = true;

            // Check if foreground window is a browser
            if (!IsBrowserForeground(out string browser))
            {
                message = "A browser isn't in front";
                shortcutSent = "none";
                return true;
            }

            // Foreground IS a browser: send keyboard shortcut
            if (clean is "new tab" or "open new tab" or "open a new tab")
            {
                User32.SendKeyCombination(User32.VK_CONTROL, User32.VK_T);
                message = "Opened new tab.";
                shortcutSent = "Ctrl+T";
                return true;
            }

            if (clean is "close tab" or "close current tab" or "close this tab")
            {
                User32.SendKeyCombination(User32.VK_CONTROL, User32.VK_W);
                message = "Closed current tab.";
                shortcutSent = "Ctrl+W";
                return true;
            }

            if (clean is "reopen tab" or "reopen closed tab" or "restore tab")
            {
                User32.SendKeyCombination(User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_T);
                message = "Reopened closed tab.";
                shortcutSent = "Ctrl+Shift+T";
                return true;
            }

            if (clean is "next tab" or "switch to next tab" or "go to next tab")
            {
                User32.SendKeyCombination(User32.VK_CONTROL, User32.VK_TAB);
                message = "Switched to next tab.";
                shortcutSent = "Ctrl+Tab";
                return true;
            }

            if (clean is "previous tab" or "prev tab" or "switch to previous tab" or "go to previous tab")
            {
                User32.SendKeyCombination(User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_TAB);
                message = "Switched to previous tab.";
                shortcutSent = "Ctrl+Shift+Tab";
                return true;
            }

            if (tabNumber > 0)
            {
                ushort numKey = (ushort)(User32.VK_0 + tabNumber);
                User32.SendKeyCombination(User32.VK_CONTROL, numKey);
                message = $"Switched to tab {tabNumber}.";
                shortcutSent = $"Ctrl+{tabNumber}";
                return true;
            }

            if (clean is "new window" or "open new window")
            {
                User32.SendKeyCombination(User32.VK_CONTROL, User32.VK_N);
                message = "Opened new window.";
                shortcutSent = "Ctrl+N";
                return true;
            }

            if (clean is "incognito" or "private window" or "new incognito window" or "new private window" or "open incognito")
            {
                if (browser.Equals("firefox", StringComparison.OrdinalIgnoreCase))
                {
                    User32.SendKeyCombination(User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_P);
                    shortcutSent = "Ctrl+Shift+P";
                }
                else
                {
                    User32.SendKeyCombination(User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_N);
                    shortcutSent = "Ctrl+Shift+N";
                }
                message = "Opened private window.";
                return true;
            }

            if (clean is "refresh" or "reload" or "refresh page")
            {
                User32.SendKeyCombination(User32.VK_F5);
                message = "Refreshed page.";
                shortcutSent = "F5";
                return true;
            }

            if (clean is "go back" or "back page" or "previous page")
            {
                User32.SendKeyCombination(User32.VK_MENU, User32.VK_LEFT);
                message = "Navigated back.";
                shortcutSent = "Alt+Left";
                return true;
            }

            if (clean is "go forward" or "forward page" or "next page")
            {
                User32.SendKeyCombination(User32.VK_MENU, User32.VK_RIGHT);
                message = "Navigated forward.";
                shortcutSent = "Alt+Right";
                return true;
            }

            return false;
        }
    }
}
