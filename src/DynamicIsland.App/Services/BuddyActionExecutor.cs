using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using DynamicIsland.App.Native;
using Microsoft.Win32;

namespace DynamicIsland.App.Services
{
    public record ExecutionResult(
        bool Success,
        string Message,
        bool RequiresConfirmation = false,
        string PendingAction = "",
        string PendingTarget = ""
    );

    /// <summary>
    /// Executes commands safely using Windows application discovery, safe process launching,
    /// and native Win32 window APIs. Never invokes command interpreters or shell strings.
    /// </summary>
    public static class BuddyActionExecutor
    {
        public static ExecutionResult Execute(BuddyCommand command, string? pendingAction = null, string? pendingTarget = null)
        {
            try
            {
                // Check if handling a pending confirmation
                if (!string.IsNullOrEmpty(pendingAction))
                {
                    if (command.Type == BuddyCommandType.Confirmation)
                    {
                        if (command.Confirmed)
                        {
                            return ExecuteConfirmedAction(pendingAction, pendingTarget ?? "");
                        }
                        else
                        {
                            return new ExecutionResult(true, "Action cancelled.");
                        }
                    }
                }

                return command.Type switch
                {
                    BuddyCommandType.AppLaunch => LaunchApplication(command.Parameter),
                    BuddyCommandType.WebSearch => ExecuteWebSearch(command.SearchEngine, command.Parameter),
                    BuddyCommandType.VoiceTyping => ExecuteVoiceTyping(command.Parameter),
                    BuddyCommandType.WindowMinimize => MinimizeCurrentWindow(),
                    BuddyCommandType.WindowSwitch => SwitchToApplication(command.Parameter),
                    BuddyCommandType.WindowClose => RequestCloseApplication(command.Parameter),
                    BuddyCommandType.WakeWordToggle => new ExecutionResult(true, command.Parameter == "off" ? "Wake word disabled (muted)" : "Wake word enabled"),
                    BuddyCommandType.Confirmation => new ExecutionResult(true, command.Confirmed ? "Acknowledged" : "Cancelled"),
                    _ => new ExecutionResult(false, $"Unknown command: \"{command.RawText}\"")
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BuddyActionExecutor] Execution error: {ex.Message}");
                return new ExecutionResult(false, $"Error: {ex.Message}");
            }
        }

        private static ExecutionResult LaunchApplication(string appName)
        {
            string normalized = appName.Trim().ToLowerInvariant();

            switch (normalized)
            {
                case "chrome":
                    return TryStartRegisteredApp("chrome.exe", "Chrome", "https://google.com");

                case "steam":
                    try
                    {
                        Process.Start(new ProcessStartInfo("steam://open/main") { UseShellExecute = true });
                        return new ExecutionResult(true, "Opening Steam...");
                    }
                    catch
                    {
                        return TryStartRegisteredApp("steam.exe", "Steam");
                    }

                case "visual studio code" or "code" or "vs code":
                    string localCode = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Programs", "Microsoft VS Code", "Code.exe");
                    if (File.Exists(localCode))
                    {
                        Process.Start(new ProcessStartInfo(localCode) { UseShellExecute = true });
                        return new ExecutionResult(true, "Opening Visual Studio Code...");
                    }
                    return TryStartRegisteredApp("code.exe", "Visual Studio Code");

                case "calculator" or "calc":
                    try
                    {
                        Process.Start(new ProcessStartInfo("calc.exe") { UseShellExecute = true });
                        return new ExecutionResult(true, "Opening Calculator...");
                    }
                    catch
                    {
                        Process.Start(new ProcessStartInfo("calculator:") { UseShellExecute = true });
                        return new ExecutionResult(true, "Opening Calculator...");
                    }

                case "notepad":
                    Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                    return new ExecutionResult(true, "Opening Notepad...");

                case "explorer":
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                    return new ExecutionResult(true, "Opening File Explorer...");

                case "terminal":
                    try
                    {
                        Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true });
                        return new ExecutionResult(true, "Opening Windows Terminal...");
                    }
                    catch
                    {
                        Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = true });
                        return new ExecutionResult(true, "Opening PowerShell...");
                    }

                case "settings":
                    Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true });
                    return new ExecutionResult(true, "Opening Settings...");

                default:
                    // Discover registered application in Windows Registry App Paths
                    return TryStartRegisteredApp($"{normalized}.exe", appName);
            }
        }

        private static ExecutionResult TryStartRegisteredApp(string exeName, string displayName, string? fallbackUrl = null)
        {
            // Look up registered App Path in Windows Registry (HKLM and HKCU)
            string? discoveredPath = FindAppPathInRegistry(exeName);
            if (!string.IsNullOrEmpty(discoveredPath) && File.Exists(discoveredPath))
            {
                Process.Start(new ProcessStartInfo(discoveredPath) { UseShellExecute = true });
                return new ExecutionResult(true, $"Opening {displayName}...");
            }

            // Attempt direct launch via shell
            try
            {
                Process.Start(new ProcessStartInfo(exeName) { UseShellExecute = true });
                return new ExecutionResult(true, $"Opening {displayName}...");
            }
            catch
            {
                if (!string.IsNullOrEmpty(fallbackUrl))
                {
                    Process.Start(new ProcessStartInfo(fallbackUrl) { UseShellExecute = true });
                    return new ExecutionResult(true, $"Opening {displayName} in browser...");
                }
                return new ExecutionResult(false, $"Could not locate \"{displayName}\" on this system.");
            }
        }

        private static string? FindAppPathInRegistry(string exeName)
        {
            string keyPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";

            // Check HKEY_CURRENT_USER
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
            {
                var val = key?.GetValue("") as string;
                if (!string.IsNullOrEmpty(val)) return val.Trim('\"');
            }

            // Check HKEY_LOCAL_MACHINE
            using (var key = Registry.LocalMachine.OpenSubKey(keyPath))
            {
                var val = key?.GetValue("") as string;
                if (!string.IsNullOrEmpty(val)) return val.Trim('\"');
            }

            return null;
        }

        private static ExecutionResult ExecuteWebSearch(SearchEngineType engine, string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return new ExecutionResult(false, "Search query was empty.");
            }

            string encoded = Uri.EscapeDataString(query.Trim());
            string url = engine switch
            {
                SearchEngineType.YouTube => $"https://www.youtube.com/results?search_query={encoded}",
                _ => $"https://www.google.com/search?q={encoded}"
            };

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            string engineName = engine == SearchEngineType.YouTube ? "YouTube" : "Google";
            return new ExecutionResult(true, $"Searching {engineName} for \"{query}\"...");
        }

        private static ExecutionResult ExecuteVoiceTyping(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return new ExecutionResult(false, "No text to type.");
            }

            User32.SendUnicodeString(text);
            return new ExecutionResult(true, $"Typed: \"{text}\"");
        }

        private static ExecutionResult MinimizeCurrentWindow()
        {
            IntPtr hwnd = User32.GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
            {
                return new ExecutionResult(false, "No active window found to minimize.");
            }

            User32.ShowWindow(hwnd, User32.SW_MINIMIZE);
            return new ExecutionResult(true, "Window minimized.");
        }

        private static ExecutionResult SwitchToApplication(string targetApp)
        {
            IntPtr targetHwnd = FindWindowByAppOrTitle(targetApp);
            if (targetHwnd == IntPtr.Zero)
            {
                return new ExecutionResult(false, $"Could not find an active window for \"{targetApp}\".");
            }

            User32.ShowWindow(targetHwnd, User32.SW_RESTORE);
            User32.SetForegroundWindow(targetHwnd);
            return new ExecutionResult(true, $"Switched to {targetApp}.");
        }

        private static ExecutionResult RequestCloseApplication(string targetApp)
        {
            // Prompt user for confirmation before closing applications containing unsaved work
            return new ExecutionResult(
                Success: true,
                Message: $"Close {targetApp}? Say 'yes' or 'confirm' to proceed.",
                RequiresConfirmation: true,
                PendingAction: "close",
                PendingTarget: targetApp
            );
        }

        private static ExecutionResult ExecuteConfirmedAction(string action, string target)
        {
            if (action == "close")
            {
                return CloseApplication(target);
            }
            return new ExecutionResult(false, "Unknown confirmation action.");
        }

        private static ExecutionResult CloseApplication(string targetApp)
        {
            string targetLower = targetApp.Trim().ToLowerInvariant();
            Process[] processes = Process.GetProcesses();
            int closedCount = 0;

            foreach (var proc in processes)
            {
                try
                {
                    string name = proc.ProcessName.ToLowerInvariant();
                    string title = proc.MainWindowTitle.ToLowerInvariant();

                    bool matches = name.Contains(targetLower) ||
                                  (!string.IsNullOrEmpty(title) && title.Contains(targetLower));

                    if (matches)
                    {
                        proc.CloseMainWindow();
                        closedCount++;
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }

            if (closedCount > 0)
            {
                return new ExecutionResult(true, $"Closed {targetApp}.");
            }

            return new ExecutionResult(false, $"No running process found for \"{targetApp}\".");
        }

        private static IntPtr FindWindowByAppOrTitle(string target)
        {
            IntPtr foundHwnd = IntPtr.Zero;
            string targetLower = target.Trim().ToLowerInvariant();

            User32.EnumWindows((hWnd, lParam) =>
            {
                if (!User32.IsWindowVisible(hWnd)) return true;

                var sb = new StringBuilder(256);
                User32.GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString().ToLowerInvariant();

                User32.GetWindowThreadProcessId(hWnd, out uint pid);
                string procName = "";
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName.ToLowerInvariant();
                }
                catch { }

                if ((!string.IsNullOrEmpty(title) && title.Contains(targetLower)) ||
                    (!string.IsNullOrEmpty(procName) && procName.Contains(targetLower)))
                {
                    foundHwnd = hWnd;
                    return false; // Stop searching
                }

                return true;
            }, IntPtr.Zero);

            return foundHwnd;
        }
    }
}
