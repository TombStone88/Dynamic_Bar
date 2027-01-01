using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Automation;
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

        // Test mock hooks
        public static Func<string?>? ForegroundBrowserProcessHandler { get; set; }
        public static Func<bool>? IsBrowserElevatedHandler { get; set; }
        public static Func<Task>? DelayHandler { get; set; }

        public static void ResetForTesting()
        {
            ForegroundBrowserProcessHandler = null;
            IsBrowserElevatedHandler = null;
            DelayHandler = null;
            User32.KeyCombinationHandler = null;
            User32.KeyCombinationResultHandler = null;
        }

        public static bool IsProcessElevated(uint processId)
        {
            if (processId == 0) return false;

            IntPtr hProcess = IntPtr.Zero;
            IntPtr hToken = IntPtr.Zero;
            try
            {
                hProcess = User32.OpenProcess(User32.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
                if (hProcess == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    // Access denied trying to query a process usually indicates it is elevated
                    if (err == 5) return true;
                    return false;
                }

                if (!User32.OpenProcessToken(hProcess, User32.TOKEN_QUERY, out hToken))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 5) return true;
                    return false;
                }

                int elevationSize = Marshal.SizeOf<int>();
                IntPtr pElevation = Marshal.AllocHGlobal(elevationSize);
                try
                {
                    // TokenElevation = 20
                    if (User32.GetTokenInformation(hToken, 20, pElevation, (uint)elevationSize, out _))
                    {
                        int isElevated = Marshal.ReadInt32(pElevation);
                        return isElevated != 0;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pElevation);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hToken != IntPtr.Zero) User32.CloseHandle(hToken);
                if (hProcess != IntPtr.Zero) User32.CloseHandle(hProcess);
            }
            return false;
        }

        public static bool IsCurrentProcessElevated()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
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
        /// Synchronous wrapper for callers/tests that do not await.
        /// </summary>
        public static bool TryExecuteBrowserCommand(string rawSpeech, out bool wasHandled, out string message, out string shortcutSent)
        {
            try
            {
                var task = TryExecuteBrowserCommandAsync(rawSpeech);
                var result = task.GetAwaiter().GetResult();
                wasHandled = result.wasHandled;
                message = result.message;
                shortcutSent = result.shortcutSent;
                return result.isCommand;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("BrowserTabService", $"Error in TryExecuteBrowserCommand: {ex.Message}");
                wasHandled = false;
                message = "";
                shortcutSent = "";
                return false;
            }
        }

        /// <summary>
        /// Matches a spoken browser command, finds last foreground non-Buddy window, checks if it's a browser,
        /// re-focuses it (restoring if minimized), waits 150ms without blocking UI thread, checks elevation,
        /// sends the shortcut via SendInput, verifies all events accepted, and says "Done".
        /// </summary>
        public static async Task<(bool isCommand, bool wasHandled, string message, string shortcutSent)> TryExecuteBrowserCommandAsync(string rawSpeech)
        {
            if (string.IsNullOrWhiteSpace(rawSpeech)) return (false, false, "", "");

            try
            {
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

                if (!isBrowserCommand) return (false, false, "", "");

                // 1. Find the last foreground window that is not Buddy
                IntPtr targetHwnd = IntPtr.Zero;
                uint targetPid = 0;
                string targetProc = "";

                if (ForegroundBrowserProcessHandler != null)
                {
                    string? mock = ForegroundBrowserProcessHandler();
                    if (mock != null)
                    {
                        targetProc = mock.ToLowerInvariant();
                        targetPid = 9001;
                        targetHwnd = new IntPtr(9001);
                    }
                }
                else
                {
                    IntPtr fg = User32.GetForegroundWindow();
                    uint currentPid = (uint)Environment.ProcessId;

                    if (fg != IntPtr.Zero)
                    {
                        User32.GetWindowThreadProcessId(fg, out uint fgPid);
                        if (fgPid != 0 && fgPid != currentPid)
                        {
                            targetHwnd = fg;
                            targetPid = fgPid;
                        }
                    }

                    if (targetHwnd == IntPtr.Zero)
                    {
                        var prev = RunningWindowFinderService.Instance.PreviouslyFocusedWindow;
                        if (prev != null && prev.ProcessId != currentPid && User32.IsWindow(prev.Handle))
                        {
                            targetHwnd = prev.Handle;
                            targetPid = prev.ProcessId;
                        }
                        else
                        {
                            var topNonBuddy = RunningWindowFinderService.Instance.GetRunningWindows()
                                .FirstOrDefault(w => w.ProcessId != currentPid);
                            if (topNonBuddy != null && User32.IsWindow(topNonBuddy.Handle))
                            {
                                targetHwnd = topNonBuddy.Handle;
                                targetPid = topNonBuddy.ProcessId;
                            }
                        }
                    }

                    if (targetPid != 0)
                    {
                        try
                        {
                            using var p = Process.GetProcessById((int)targetPid);
                            targetProc = p.ProcessName.ToLowerInvariant();
                        }
                        catch { }
                    }
                }

                // 2. Check it is a browser
                bool isBrowser = !string.IsNullOrEmpty(targetProc) && BrowserProcesses.Contains(targetProc);
                if (!isBrowser)
                {
                    BuddyDiagnostics.Log("BrowserTabService", $"Browser tab command ignored: Target '{targetProc}' is not a recognized browser.");
                    BuddyDiagnostics.LogDebugCsv(rawSpeech, $"target_hwnd={targetHwnd};proc={targetProc};is_browser=false", "browser_tab", rawSpeech, "none", null);
                    return (true, true, "A browser isn't in front", "none");
                }

                // 3. Re-focus that browser window (restore it if minimized) and wait 150 ms with await Task.Delay
                if (ForegroundBrowserProcessHandler == null && targetHwnd != IntPtr.Zero)
                {
                    if (User32.IsIconic(targetHwnd))
                    {
                        User32.ShowWindow(targetHwnd, User32.SW_RESTORE);
                        User32.SetForegroundWindow(targetHwnd);
                    }
                    else if (User32.GetForegroundWindow() != targetHwnd)
                    {
                        RunningWindowFinderService.ForceForegroundWindow(targetHwnd);
                    }

                    if (DelayHandler != null)
                    {
                        await DelayHandler().ConfigureAwait(false);
                    }
                    else
                    {
                        await Task.Delay(150).ConfigureAwait(false);
                    }
                }

                // 4. Check if the browser process is running elevated and Buddy is not
                bool isElevated = IsBrowserElevatedHandler != null
                    ? IsBrowserElevatedHandler()
                    : (IsProcessElevated(targetPid) && !IsCurrentProcessElevated());

                if (isElevated)
                {
                    BuddyDiagnostics.Log("BrowserTabService", $"Browser process {targetProc} (PID: {targetPid}) is running elevated while Buddy is not.");
                    BuddyDiagnostics.LogDebugCsv(rawSpeech, $"target_hwnd={targetHwnd};proc={targetProc};browser_elevated=true", "browser_tab", rawSpeech, "none", null);
                    return (true, true, "Browser is running as administrator, can't send keys", "none");
                }

                // 5. Map command to key sequence
                ushort[] keys;
                string shortcutSent;
                if (clean is "new tab" or "open new tab" or "open a new tab")
                {
                    keys = new ushort[] { User32.VK_CONTROL, User32.VK_T };
                    shortcutSent = "Ctrl+T";
                }
                else if (clean is "close tab" or "close current tab" or "close this tab")
                {
                    keys = new ushort[] { User32.VK_CONTROL, User32.VK_W };
                    shortcutSent = "Ctrl+W";
                }
                else if (clean is "reopen tab" or "reopen closed tab" or "restore tab")
                {
                    keys = new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_T };
                    shortcutSent = "Ctrl+Shift+T";
                }
                else if (clean is "next tab" or "switch to next tab" or "go to next tab")
                {
                    keys = new ushort[] { User32.VK_CONTROL, User32.VK_TAB };
                    shortcutSent = "Ctrl+Tab";
                }
                else if (clean is "previous tab" or "prev tab" or "switch to previous tab" or "go to previous tab")
                {
                    keys = new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_TAB };
                    shortcutSent = "Ctrl+Shift+Tab";
                }
                else if (tabNumber > 0)
                {
                    ushort numKey = (ushort)(User32.VK_0 + tabNumber);
                    keys = new ushort[] { User32.VK_CONTROL, numKey };
                    shortcutSent = $"Ctrl+{tabNumber}";
                }
                else if (clean is "new window" or "open new window")
                {
                    keys = new ushort[] { User32.VK_CONTROL, User32.VK_N };
                    shortcutSent = "Ctrl+N";
                }
                else if (clean is "incognito" or "private window" or "new incognito window" or "new private window" or "open incognito")
                {
                    if (targetProc.Equals("firefox", StringComparison.OrdinalIgnoreCase))
                    {
                        keys = new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_P };
                        shortcutSent = "Ctrl+Shift+P";
                    }
                    else
                    {
                        keys = new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_N };
                        shortcutSent = "Ctrl+Shift+N";
                    }
                }
                else if (clean is "refresh" or "reload" or "refresh page")
                {
                    keys = new ushort[] { User32.VK_F5 };
                    shortcutSent = "F5";
                }
                else if (clean is "go back" or "back page" or "previous page")
                {
                    keys = new ushort[] { User32.VK_MENU, User32.VK_LEFT };
                    shortcutSent = "Alt+Left";
                }
                else if (clean is "go forward" or "forward page" or "next page")
                {
                    keys = new ushort[] { User32.VK_MENU, User32.VK_RIGHT };
                    shortcutSent = "Alt+Right";
                }
                else
                {
                    return (false, false, "", "");
                }

                // 6. SendInput and verify
                uint expectedInputs = (uint)(keys.Length * 2);
                var (sent, lastErr) = User32.SendKeyCombination(keys);
                bool verified = sent == expectedInputs;

                BuddyDiagnostics.Log("BrowserTabService",
                    $"[TabCommand] speech='{rawSpeech}', shortcut='{shortcutSent}', targetHwnd={targetHwnd.ToInt64()}({targetProc}), " +
                    $"sent={sent}/{expectedInputs}, lastErr={lastErr}, verified={verified}");

                BuddyDiagnostics.LogDebugCsv(
                    rawSpeech,
                    $"target_hwnd={targetHwnd.ToInt64()};proc={targetProc};shortcut={shortcutSent};sent={sent};expected={expectedInputs};lastErr={lastErr};verified={verified}",
                    "browser_tab",
                    shortcutSent,
                    targetProc,
                    verified ? 1.0 : 0.0);

                if (verified)
                {
                    return (true, true, "Done", shortcutSent);
                }
                else
                {
                    return (true, true, "Failed to send keys to browser.", shortcutSent);
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("BrowserTabService", $"Exception in TryExecuteBrowserCommandAsync: {ex.Message}");
                BuddyDiagnostics.LogDebugCsv(rawSpeech, $"error={ex.Message}", "browser_tab_error", rawSpeech, "error", null);
                return (true, false, "Error executing browser command.", "");
            }
        }

        public static Func<IntPtr, IReadOnlyList<string>>? TabTitlesOverrideForTesting { get; set; }

        public static async Task<(bool Success, string Message)> ExecuteTabActionAsync(
            string action,
            int? tabNumber = null,
            string? tabQuery = null)
        {
            string norm = (action ?? string.Empty).Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            if (string.IsNullOrEmpty(norm))
                return (false, "Specify a browser tab action.");

            var (hwnd, procName) = ResolveTargetBrowserWindow();
            if (hwnd == IntPtr.Zero)
                return (false, "No open browser window was found.");

            // Check elevation before acting
            User32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (IsProcessElevated(pid) && !IsCurrentProcessElevated())
            {
                return (false, $"'{procName}' is running as administrator, so Windows blocks tab control.");
            }

            // Focus target browser window if it's not already foreground
            if (User32.GetForegroundWindow() != hwnd)
            {
                User32.ShowWindow(hwnd, User32.SW_RESTORE);
                User32.SetForegroundWindow(hwnd);
                await (DelayHandler != null ? DelayHandler() : Task.Delay(120)).ConfigureAwait(false);
            }

            string beforeTitle = GetWindowTitle(hwnd);
            var tabItems = GetBrowserTabItems(hwnd);
            int beforeTabCount = tabItems.Count;

            if (norm == "switch_by_name")
            {
                if (string.IsNullOrWhiteSpace(tabQuery))
                    return (false, "Specify the tab name to switch to.");

                var matches = tabItems
                    .Where(t => t.Name.Contains(tabQuery.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (matches.Count == 0)
                    return (false, $"No open tab matching '{tabQuery}' was found in {procName}.");

                if (matches.Count > 1)
                {
                    string list = string.Join(", ", matches.Take(4).Select(m => $"\"{m.Name}\""));
                    return (false, $"Multiple tabs match '{tabQuery}': {list}. Ask the user which one.");
                }

                var targetTab = matches[0];
                bool selected = SelectTabElement(targetTab.Element);
                await (DelayHandler != null ? DelayHandler() : Task.Delay(150)).ConfigureAwait(false);
                string afterSwitchTitle = GetWindowTitle(hwnd);
                if (!selected && string.Equals(beforeTitle, afterSwitchTitle, StringComparison.Ordinal))
                    return (false, $"Could not verify switching to tab '{targetTab.Name}'.");

                return (true, $"Switched to tab '{targetTab.Name}'.");
            }

            if (norm == "close_tab")
            {
                // Never close the browser when only 1 tab is open
                if (beforeTabCount == 1)
                {
                    return (false, $"Only one tab is open in {procName}. Closing it would close the browser—ask the user if they want to close {procName}.");
                }
            }

            ushort[]? keys = norm switch
            {
                "close_tab" => new ushort[] { User32.VK_CONTROL, 0x57 },                       // Ctrl+W
                "reopen_tab" => new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, 0x54 },     // Ctrl+Shift+T
                "new_tab" => new ushort[] { User32.VK_CONTROL, 0x54 },                         // Ctrl+T
                "next_tab" => new ushort[] { User32.VK_CONTROL, User32.VK_TAB },               // Ctrl+Tab
                "previous_tab" => new ushort[] { User32.VK_CONTROL, User32.VK_SHIFT, User32.VK_TAB }, // Ctrl+Shift+Tab
                "tab_number" when tabNumber is >= 1 and <= 9 => new ushort[] { User32.VK_CONTROL, (ushort)(0x30 + tabNumber.Value) },
                _ => null
            };

            if (keys == null)
            {
                return (false, norm == "tab_number"
                    ? "Specify a tab number from 1 to 9."
                    : $"Unsupported browser_tab action '{action}'.");
            }

            uint expectedInputs = (uint)(keys.Length * 2);
            var (sent, _) = User32.SendKeyCombination(keys);
            if (sent != expectedInputs)
            {
                return (false, $"Failed to send {norm} shortcut to {procName}.");
            }

            await (DelayHandler != null ? DelayHandler() : Task.Delay(180)).ConfigureAwait(false);
            if (!User32.IsWindow(hwnd))
            {
                return (false, $"{procName} closed unexpectedly.");
            }

            string afterTitle = GetWindowTitle(hwnd);
            int afterTabCount = GetBrowserTabItems(hwnd).Count;

            bool verified = norm switch
            {
                "close_tab" => (beforeTabCount > 0 && afterTabCount < beforeTabCount) || !string.Equals(beforeTitle, afterTitle, StringComparison.Ordinal),
                "reopen_tab" or "new_tab" => (beforeTabCount > 0 && afterTabCount > beforeTabCount) || !string.Equals(beforeTitle, afterTitle, StringComparison.Ordinal),
                "next_tab" or "previous_tab" => beforeTabCount <= 1 || !string.Equals(beforeTitle, afterTitle, StringComparison.Ordinal),
                "tab_number" => !string.IsNullOrWhiteSpace(afterTitle),
                _ => true
            };

            if (!verified)
            {
                return (false, $"Sent {norm} to {procName}, but could not verify that the tab changed.");
            }

            return (true, string.IsNullOrWhiteSpace(afterTitle)
                ? $"Completed {norm} in {procName}."
                : $"Completed {norm} in {procName} (now '{afterTitle}').");
        }

        private static (IntPtr Handle, string ProcessName) ResolveTargetBrowserWindow()
        {
            uint currentPid = (uint)Environment.ProcessId;
            IntPtr fg = User32.GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                User32.GetWindowThreadProcessId(fg, out uint fgPid);
                if (fgPid != 0 && fgPid != currentPid)
                {
                    try
                    {
                        using var p = Process.GetProcessById((int)fgPid);
                        if (BrowserProcesses.Contains(p.ProcessName))
                            return (fg, p.ProcessName);
                    }
                    catch { }
                }
            }

            var browserWin = RunningWindowFinderService.Instance.GetRunningWindows()
                .FirstOrDefault(w => w.ProcessId != currentPid && BrowserProcesses.Contains(w.ProcessName));
            return browserWin != null ? (browserWin.Handle, browserWin.ProcessName) : (IntPtr.Zero, string.Empty);
        }

        private static string GetWindowTitle(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            User32.GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString().Trim();
        }

        private static List<(string Name, AutomationElement? Element)> GetBrowserTabItems(IntPtr hwnd)
        {
            var results = new List<(string, AutomationElement?)>();
            if (TabTitlesOverrideForTesting != null)
            {
                foreach (var t in TabTitlesOverrideForTesting(hwnd))
                    results.Add((t, null));
                return results;
            }

            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null) return results;
                var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
                var items = root.FindAll(TreeScope.Descendants, cond);
                int count = Math.Min(items.Count, 60);
                for (int i = 0; i < count; i++)
                {
                    string name = items[i].Current.Name?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(name))
                        results.Add((name, items[i]));
                }
            }
            catch { }
            return results;
        }

        private static bool SelectTabElement(AutomationElement? element)
        {
            if (element == null) return false;
            try
            {
                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
                {
                    sel.Select();
                    return true;
                }
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
                {
                    inv.Invoke();
                    return true;
                }
            }
            catch { }
            return false;
        }
    }
}
