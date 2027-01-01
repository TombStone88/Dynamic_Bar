using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using DynamicIsland.App.Native;

namespace DynamicIsland.App.Services
{
    public sealed class RunningWindowInfo
    {
        public required IntPtr Handle { get; init; }
        public required string Title { get; init; }
        public required string ProcessName { get; init; }
        public required uint ProcessId { get; init; }
        public string? AppDisplayName { get; init; }
        public int ZOrderIndex { get; init; }

        public override string ToString() => $"{ProcessName} (PID: {ProcessId}, Z: {ZOrderIndex}) - \"{Title}\"";
    }

    public enum WindowMatchResultType
    {
        SingleBestMatch,
        AmbiguousMatch,
        NoMatch
    }

    public sealed class WindowLookupResult
    {
        public required WindowMatchResultType ResultType { get; init; }
        public RunningWindowInfo? MatchedWindow { get; init; }
        public IReadOnlyList<RunningWindowInfo> Candidates { get; init; } = Array.Empty<RunningWindowInfo>();
        public double MatchScore { get; init; }
        public required string TargetHeard { get; init; }
    }

    /// <summary>
    /// Service that discovers running visible desktop windows using EnumWindows.
    /// Provides live window matching, robust foreground switching, and graceful closing.
    /// Rebuilt dynamically on every request without caching.
    /// </summary>
    public sealed class RunningWindowFinderService
    {
        private static readonly Lazy<RunningWindowFinderService> _instance = new(() => new RunningWindowFinderService());
        public static RunningWindowFinderService Instance => _instance.Value;

        // Remember previously focused app for "switch back" / "go back to the last app"
        private RunningWindowInfo? _previouslyFocusedWindow;
        private readonly object _focusLock = new();

        // ── Test Mocking Hooks ─────────────────────────────────────────────
        public static Func<IReadOnlyList<RunningWindowInfo>>? MockWindowsHandler { get; set; }
        public static Action<RunningWindowInfo>? MockSwitchWindowHandler { get; set; }
        public static Func<RunningWindowInfo, bool>? MockCloseWindowHandler { get; set; }
        public static Func<RunningWindowInfo?>? MockForegroundWindowHandler { get; set; }
        public static Func<int, System.Threading.Tasks.Task>? CloseDelayHandler { get; set; }

        public static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer",
            "dwm",
            "csrss",
            "services",
            "lsass",
            "smss",
            "wininit",
            "winlogon",
            "system",
            "idle",
            "svchost",
            "fontdrvhost",
            "sihost",
            "taskhostw"
        };

        public void ResetForTesting()
        {
            lock (_focusLock)
            {
                _previouslyFocusedWindow = null;
            }
            MockWindowsHandler = null;
            MockSwitchWindowHandler = null;
            MockCloseWindowHandler = null;
            MockForegroundWindowHandler = null;
            CloseDelayHandler = null;
        }

        public void SetPreviouslyFocusedForTesting(RunningWindowInfo info)
        {
            lock (_focusLock)
            {
                _previouslyFocusedWindow = info;
            }
        }

        public RunningWindowInfo? PreviouslyFocusedWindow
        {
            get
            {
                lock (_focusLock) return _previouslyFocusedWindow;
            }
        }

        /// <summary>
        /// Builds a live list of visible top-level windows using EnumWindows.
        /// Rebuilt on every invocation (never cached).
        /// </summary>
        public IReadOnlyList<RunningWindowInfo> GetRunningWindows()
        {
            if (MockWindowsHandler != null)
            {
                return MockWindowsHandler();
            }

            var windows = new List<RunningWindowInfo>();
            uint currentProcessId = (uint)Environment.ProcessId;
            int zOrder = 0;

            User32.EnumWindows((hWnd, lParam) =>
            {
                zOrder++;

                // 1. Must be visible
                if (!User32.IsWindowVisible(hWnd)) return true;

                // 2. Must have a title
                var sbTitle = new StringBuilder(512);
                User32.GetWindowText(hWnd, sbTitle, sbTitle.Capacity);
                string title = sbTitle.ToString().Trim();
                if (string.IsNullOrWhiteSpace(title)) return true;

                // 3. Process ID and name
                User32.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0 || pid == currentProcessId) return true;

                // 4. Skip tool windows
                long exStyle = (long)User32.GetWindowLongPtr(hWnd, User32.GWL_EXSTYLE);
                if ((exStyle & User32.WS_EX_TOOLWINDOW) != 0) return true;

                // 5. Skip cloaked windows (e.g. windows on other virtual desktops, suspended UWP)
                if (DwmApi.DwmGetWindowAttribute(hWnd, DwmApi.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                {
                    return true;
                }

                // 6. Skip taskbar and Windows shell components
                var sbClass = new StringBuilder(256);
                User32.GetClassName(hWnd, sbClass, sbClass.Capacity);
                string className = sbClass.ToString();

                if (className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow")
                {
                    return true;
                }

                string procName = "";
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName;
                }
                catch
                {
                    return true;
                }

                if (string.IsNullOrWhiteSpace(procName)) return true;

                // For explorer.exe, only allow file explorer windows (CabinetWClass), skip shell surfaces
                if (procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                    !className.Equals("CabinetWClass", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Map to installed application display name if available
                string? appDisplayName = null;
                var installedApps = InstalledAppFinderService.Instance.CachedApps;
                if (installedApps.Count > 0)
                {
                    var match = installedApps.FirstOrDefault(a =>
                        a.NormalizedName.Equals(procName, StringComparison.OrdinalIgnoreCase) ||
                        (a.LaunchTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                         Path.GetFileNameWithoutExtension(a.LaunchTarget).Equals(procName, StringComparison.OrdinalIgnoreCase)));
                    if (match != null)
                    {
                        appDisplayName = match.DisplayName;
                    }
                }

                windows.Add(new RunningWindowInfo
                {
                    Handle = hWnd,
                    Title = title,
                    ProcessName = procName,
                    ProcessId = pid,
                    AppDisplayName = appDisplayName,
                    ZOrderIndex = zOrder
                });

                return true;
            }, IntPtr.Zero);

            return windows;
        }

        /// <summary>
        /// Normalizes names for comparison: lowercase, alphanumeric characters only (no spaces, punctuation).
        /// </summary>
        public static string NormalizeForMatching(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return Regex.Replace(text.ToLowerInvariant(), @"[^a-z0-9]", "");
        }

        /// <summary>
        /// Matches a spoken target against running windows.
        /// Returns SingleBestMatch, AmbiguousMatch, or NoMatch according to strict rules.
        /// </summary>
        public WindowLookupResult FindMatchingWindows(string spokenTarget)
        {
            if (string.IsNullOrWhiteSpace(spokenTarget))
            {
                return new WindowLookupResult
                {
                    ResultType = WindowMatchResultType.NoMatch,
                    TargetHeard = spokenTarget ?? ""
                };
            }

            string normTarget = NormalizeForMatching(spokenTarget);
            if (string.IsNullOrEmpty(normTarget))
            {
                return new WindowLookupResult
                {
                    ResultType = WindowMatchResultType.NoMatch,
                    TargetHeard = spokenTarget
                };
            }

            var allWindows = GetRunningWindows();
            if (allWindows.Count == 0)
            {
                return new WindowLookupResult
                {
                    ResultType = WindowMatchResultType.NoMatch,
                    TargetHeard = spokenTarget
                };
            }

            // Score windows and group by application (ProcessName)
            // Rule: "Several windows of one app: pick the most recently used one" (lowest ZOrderIndex)
            var scoredWindows = new List<(RunningWindowInfo Window, double Score)>();

            foreach (var win in allWindows)
            {
                double score = CalculateWindowMatchScore(normTarget, win);
                if (score >= 0.85)
                {
                    scoredWindows.Add((win, score));
                }
            }

            if (scoredWindows.Count == 0)
            {
                return new WindowLookupResult
                {
                    ResultType = WindowMatchResultType.NoMatch,
                    TargetHeard = spokenTarget
                };
            }

            // Group by application process name to select the most recently used window per app
            var appGroups = scoredWindows
                .GroupBy(w => w.Window.ProcessName, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    // Pick the most recently used (lowest ZOrderIndex)
                    var bestWindow = g.OrderBy(w => w.Window.ZOrderIndex).First();
                    // Highest score in group
                    double maxScore = g.Max(w => w.Score);
                    return (Window: bestWindow.Window, Score: maxScore);
                })
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Window.ZOrderIndex)
                .ToList();

            if (appGroups.Count == 0)
            {
                return new WindowLookupResult
                {
                    ResultType = WindowMatchResultType.NoMatch,
                    TargetHeard = spokenTarget
                };
            }

            var best = appGroups[0];
            var second = appGroups.Count > 1 ? appGroups[1] : default;

            // Rule: "Several different apps match: ask 'Did you mean X or Y?' and open nothing."
            if (second.Window != null && (best.Score - second.Score) < 0.10)
            {
                return new WindowLookupResult
                {
                    ResultType = WindowMatchResultType.AmbiguousMatch,
                    MatchScore = Math.Round(best.Score, 3),
                    Candidates = new[] { best.Window, second.Window },
                    TargetHeard = spokenTarget
                };
            }

            // Rule: "One clear best match: bring that window to the front."
            return new WindowLookupResult
            {
                ResultType = WindowMatchResultType.SingleBestMatch,
                MatchedWindow = best.Window,
                MatchScore = Math.Round(best.Score, 3),
                TargetHeard = spokenTarget
            };
        }

        private static double CalculateWindowMatchScore(string normTarget, RunningWindowInfo win)
        {
            string normProc = NormalizeForMatching(win.ProcessName);
            string normTitle = NormalizeForMatching(win.Title);
            string normAppDisplay = win.AppDisplayName != null ? NormalizeForMatching(win.AppDisplayName) : "";

            // 1. Exact match on process name or app display name
            if (normProc == normTarget || (!string.IsNullOrEmpty(normAppDisplay) && normAppDisplay == normTarget))
            {
                return 1.0;
            }

            // 2. Exact match on window title
            if (normTitle == normTarget)
            {
                return 0.99;
            }

            // 3. Title word exact match (e.g. "Antigravity" in "DynamicIsland - Antigravity")
            var titleWords = Regex.Split(win.Title, @"[\s\-_\|\.\(\)\[\]:]+")
                .Select(NormalizeForMatching)
                .Where(w => !string.IsNullOrEmpty(w))
                .ToList();

            if (titleWords.Any(w => w == normTarget))
            {
                return 0.98;
            }

            // 4. Prefix match (e.g. "anti" matches "antigravity")
            if (normProc.StartsWith(normTarget, StringComparison.OrdinalIgnoreCase))
            {
                return 0.95;
            }

            if (!string.IsNullOrEmpty(normAppDisplay) && normAppDisplay.StartsWith(normTarget, StringComparison.OrdinalIgnoreCase))
            {
                return 0.95;
            }

            if (titleWords.Any(w => w.StartsWith(normTarget, StringComparison.OrdinalIgnoreCase)))
            {
                return 0.94;
            }

            // Target starts with process name (e.g. "chrome browser" starts with "chrome")
            if (normTarget.StartsWith(normProc, StringComparison.OrdinalIgnoreCase) && normProc.Length >= 3)
            {
                return 0.93;
            }

            // 5. Title substring match (if target >= 3 characters)
            if (normTarget.Length >= 3 && normTitle.Contains(normTarget, StringComparison.OrdinalIgnoreCase))
            {
                return 0.88;
            }

            return 0.0;
        }

        /// <summary>
        /// Brings a window to the front safely.
        /// Restores minimized windows and uses the standard AttachThreadInput foreground workaround.
        /// Records the previous foreground window for "switch back".
        /// </summary>
        public bool SwitchToWindow(RunningWindowInfo window)
        {
            if (window == null || window.Handle == IntPtr.Zero) return false;

            // Remember previously focused window before switching
            var currentFg = GetCurrentForegroundApp();
            if (currentFg != null && currentFg.Handle != window.Handle)
            {
                lock (_focusLock)
                {
                    _previouslyFocusedWindow = currentFg;
                }
            }

            if (MockSwitchWindowHandler != null)
            {
                MockSwitchWindowHandler(window);
                return true;
            }

            ForceForegroundWindow(window.Handle);
            return true;
        }

        /// <summary>
        /// Returns to the previously focused application.
        /// Allows toggling back and forth between two applications.
        /// </summary>
        public (bool Success, string Message, RunningWindowInfo? SwitchedTo) SwitchBack()
        {
            RunningWindowInfo? target;
            lock (_focusLock)
            {
                target = _previouslyFocusedWindow;
            }

            if (target == null)
            {
                return (false, "No previous app to switch back to.", null);
            }

            // If not mocked, verify window still exists
            if (MockSwitchWindowHandler == null && !User32.IsWindow(target.Handle))
            {
                lock (_focusLock)
                {
                    _previouslyFocusedWindow = null;
                }
                return (false, $"{target.AppDisplayName ?? target.ProcessName} is no longer running.", null);
            }

            // Swap previously focused window with current so repeated calls toggle back and forth
            var currentFg = GetCurrentForegroundApp();
            lock (_focusLock)
            {
                _previouslyFocusedWindow = currentFg;
            }

            if (MockSwitchWindowHandler != null)
            {
                MockSwitchWindowHandler(target);
                return (true, $"Switched back to {target.AppDisplayName ?? target.ProcessName}.", target);
            }

            ForceForegroundWindow(target.Handle);
            return (true, $"Switched back to {target.AppDisplayName ?? target.ProcessName}.", target);
        }

        public RunningWindowInfo? GetCurrentForegroundApp()
        {
            if (MockForegroundWindowHandler != null)
            {
                return MockForegroundWindowHandler();
            }

            IntPtr fg = User32.GetForegroundWindow();
            if (fg == IntPtr.Zero) return null;

            User32.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return null;

            var sbTitle = new StringBuilder(256);
            User32.GetWindowText(fg, sbTitle, sbTitle.Capacity);

            string procName = "";
            try
            {
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
            }
            catch { }

            return new RunningWindowInfo
            {
                Handle = fg,
                Title = sbTitle.ToString(),
                ProcessName = procName,
                ProcessId = pid,
                ZOrderIndex = 0
            };
        }

        private static async System.Threading.Tasks.Task DelayAsync(int ms)
        {
            if (CloseDelayHandler != null)
            {
                await CloseDelayHandler(ms).ConfigureAwait(false);
            }
            else
            {
                await System.Threading.Tasks.Task.Delay(ms).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Gracefully closes an application window.
        /// Sends WM_CLOSE. If still present after ~1.5s, tries WM_SYSCOMMAND (SC_CLOSE) and CloseMainWindow().
        /// Returns (true, "Closed") only if the window is gone; otherwise ("<app> is asking to save").
        /// Never kills the process and never closes protected processes or Buddy itself.
        /// </summary>
        public static Func<uint, IntPtr, bool>? SavePromptDetectorHandler { get; set; }

        public async System.Threading.Tasks.Task<(bool Success, string Message)> CloseWindowGracefullyAsync(RunningWindowInfo window)
        {
            var res = await CloseWindowWithSaveCheckAsync(window).ConfigureAwait(false);
            return (res.Success, res.Message);
        }

        public async System.Threading.Tasks.Task<(bool Success, string Message, bool SavePromptDetected)> CloseWindowWithSaveCheckAsync(RunningWindowInfo window)
        {
            if (window == null || window.Handle == IntPtr.Zero)
            {
                return (false, "Invalid window target.", false);
            }

            string appName = window.AppDisplayName ?? window.ProcessName;

            // Safety check: protect this app and core system processes
            if (window.ProcessId == (uint)Environment.ProcessId ||
                string.Equals(window.ProcessName, Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(window.ProcessName, "DynamicIsland", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(window.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase) ||
                ProtectedProcesses.Contains(window.ProcessName))
            {
                BuddyDiagnostics.Log("RunningWindowFinder", $"Blocked attempt to close protected process: '{window.ProcessName}'");
                return (false, $"Cannot close system process {window.ProcessName}.", false);
            }

            if (MockCloseWindowHandler != null)
            {
                bool ok = MockCloseWindowHandler(window);
                return (ok, ok ? "Closed" : $"{appName} is asking to save", !ok);
            }

            try
            {
                // 1. Send WM_CLOSE once
                BuddyDiagnostics.Log("RunningWindowFinder", $"Sending WM_CLOSE to HWND {window.Handle} (PID: {window.ProcessId}, {appName})");
                User32.PostMessage(window.Handle, User32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

                const int initialWaitMs = 1500;
                const int pollIntervalMs = 100;
                int elapsed = 0;
                bool savePromptOpen = false;

                while (elapsed < initialWaitMs)
                {
                    if (!User32.IsWindow(window.Handle))
                    {
                        break;
                    }
                    if (HasSavePromptDialog(window.ProcessId, window.Handle))
                    {
                        savePromptOpen = true;
                        BuddyDiagnostics.Log("RunningWindowFinder", $"Save prompt detected for {appName} (PID {window.ProcessId}); halting further close messages.");
                        break;
                    }
                    await DelayAsync(pollIntervalMs).ConfigureAwait(false);
                    elapsed += pollIntervalMs;
                }

                // Do NOT send SC_CLOSE or CloseMainWindow while a save prompt is open!
                if (!savePromptOpen && User32.IsWindow(window.Handle))
                {
                    BuddyDiagnostics.Log("RunningWindowFinder", $"Window {window.Handle} still open after 1.5s; attempting WM_SYSCOMMAND/SC_CLOSE and CloseMainWindow()");
                    User32.PostMessage(window.Handle, User32.WM_SYSCOMMAND, (IntPtr)User32.SC_CLOSE, IntPtr.Zero);

                    try
                    {
                        using var proc = Process.GetProcessById((int)window.ProcessId);
                        proc.CloseMainWindow();
                    }
                    catch (Exception ex)
                    {
                        BuddyDiagnostics.Log("RunningWindowFinder", $"CloseMainWindow error for PID {window.ProcessId}: {ex.Message}");
                    }

                    int secondWaitElapsed = 0;
                    while (secondWaitElapsed < 1000)
                    {
                        if (!User32.IsWindow(window.Handle))
                        {
                            break;
                        }
                        if (HasSavePromptDialog(window.ProcessId, window.Handle))
                        {
                            savePromptOpen = true;
                            break;
                        }
                        await DelayAsync(pollIntervalMs).ConfigureAwait(false);
                        secondWaitElapsed += pollIntervalMs;
                    }
                }

                bool isGone = !User32.IsWindow(window.Handle);
                BuddyDiagnostics.Log("RunningWindowFinder", $"Close outcome for {appName} (HWND {window.Handle}): isGone={isGone}, savePromptOpen={savePromptOpen}");

                if (isGone)
                {
                    return (true, "Closed", false);
                }
                if (savePromptOpen)
                {
                    return (false, $"{appName} is asking to save", true);
                }
                return (false, $"{appName} is asking to save", false);
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("RunningWindowFinder", $"Exception in CloseWindowWithSaveCheckAsync for {appName}: {ex.Message}");
                return (false, $"{appName} is asking to save", false);
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        private const uint GW_ENABLEDPOPUP = 6;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildWindowProc lpEnumFunc, IntPtr lParam);

        private delegate bool EnumChildWindowProc(IntPtr hWnd, IntPtr lParam);

        public static bool HasSavePromptDialog(uint processId, IntPtr mainHwnd)
        {
            if (SavePromptDetectorHandler != null)
            {
                return SavePromptDetectorHandler(processId, mainHwnd);
            }

            try
            {
                if (mainHwnd == IntPtr.Zero || !User32.IsWindow(mainHwnd)) return false;

                // Fast Win32 check: see if an enabled modal popup (e.g. Save / Don't Save dialog) owns the window
                IntPtr popup = GetWindow(mainHwnd, GW_ENABLEDPOPUP);
                IntPtr scanHwnd = (popup != IntPtr.Zero && popup != mainHwnd && User32.IsWindowVisible(popup))
                    ? popup
                    : mainHwnd;

                bool hasSave = false;
                bool hasDontSaveOrNo = false;
                EnumChildWindows(scanHwnd, (childHwnd, _) =>
                {
                    if (!User32.IsWindowVisible(childHwnd)) return true;
                    var sb = new StringBuilder(64);
                    User32.GetWindowText(childHwnd, sb, sb.Capacity);
                    string text = sb.ToString().Replace("&", string.Empty).Trim().ToLowerInvariant();
                    if (text == "save") hasSave = true;
                    if (text is "don't save" or "dont save" or "do not save" or "no") hasDontSaveOrNo = true;
                    return !(hasSave && hasDontSaveOrNo);
                }, IntPtr.Zero);

                if (hasSave && hasDontSaveOrNo) return true;

                // Fallback for modern WinUI/Store Notepad ContentDialog: inspect only direct/popup children if popup exists
                if (popup != IntPtr.Zero && popup != mainHwnd)
                {
                    var root = System.Windows.Automation.AutomationElement.FromHandle(popup);
                    if (root != null)
                    {
                        var buttons = root.FindAll(
                            System.Windows.Automation.TreeScope.Descendants,
                            new System.Windows.Automation.PropertyCondition(
                                System.Windows.Automation.AutomationElement.ControlTypeProperty,
                                System.Windows.Automation.ControlType.Button));
                        foreach (System.Windows.Automation.AutomationElement btn in buttons)
                        {
                            string name = (btn.Current.Name ?? string.Empty).Trim().ToLowerInvariant();
                            if (name is "save") hasSave = true;
                            if (name is "don't save" or "dont save" or "do not save" or "no") hasDontSaveOrNo = true;
                            if (hasSave && hasDontSaveOrNo) return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Synchronous wrapper for closing a window.
        /// </summary>
        public (bool Success, string Message) CloseWindowGracefully(RunningWindowInfo window)
        {
            try
            {
                return System.Threading.Tasks.Task.Run(() => CloseWindowGracefullyAsync(window)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("RunningWindowFinder", $"Error in CloseWindowGracefully: {ex.Message}");
                return (false, "Failed to close window.");
            }
        }

        /// <summary>
        /// Standard Win32 foreground workaround using AttachThreadInput and ShowWindow(SW_RESTORE).
        /// Prevents Windows taskbar flashing and guarantees foreground activation.
        /// </summary>
        public static void ForceForegroundWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return;

            if (User32.IsIconic(hWnd))
            {
                User32.ShowWindow(hWnd, User32.SW_RESTORE);
            }

            IntPtr fgHwnd = User32.GetForegroundWindow();
            if (fgHwnd == hWnd) return;

            uint fgThread = User32.GetWindowThreadProcessId(fgHwnd, out _);
            uint currentThread = User32.GetCurrentThreadId();
            uint targetThread = User32.GetWindowThreadProcessId(hWnd, out _);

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

                User32.BringWindowToTop(hWnd);
                User32.ShowWindow(hWnd, User32.SW_SHOW);
                User32.SetForegroundWindow(hWnd);
            }
            finally
            {
                if (attachedFg) User32.AttachThreadInput(currentThread, fgThread, false);
                if (attachedTarget) User32.AttachThreadInput(currentThread, targetThread, false);
            }
        }
    }
}
