using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Native;
using Microsoft.Win32;

namespace DynamicIsland.App.Services
{
    public record ToolExecutionResult(
        bool Success,
        string ResultMessage,
        string? DiscoveredPath = null,
        bool RequiresConfirmation = false,
        string PendingAction = "",
        string PendingTarget = ""
    );

    /// <summary>
    /// Extensible, allowlisted C# Windows Tool Registry for native desktop actions.
    /// Safely interfaces with Windows APIs, process management, and file navigation.
    /// Strictly blocks arbitrary shell commands and executes structured desktop actions.
    /// </summary>
    public sealed class WindowsToolRegistry
    {
        // ── Win32 Battery Status API ───────────────────────────────────────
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

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        public static event Action<bool?>? MicrophoneMuteToggled;
        public static event Action<bool?>? WakeWordToggled;

        // ── Test Mocking / Execution Hooks ─────────────────────────────────

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts application launch / foregrounding.
        /// Prevents automated tests from launching or focusing real desktop applications.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? ApplicationExecutionHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts confirmed application closing.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? ConfirmedCloseHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts web searches and URL navigation.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? UrlLaunchHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts folder navigation.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? FolderLaunchHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts file opening.
        /// </summary>
        public static Func<string, ToolExecutionResult?>? FileLaunchHandler { get; set; }

        /// <summary>
        /// When set (e.g. during automated unit/integration tests), intercepts window control (minimize, maximize).
        /// </summary>
        public static Func<string, string, ToolExecutionResult?>? WindowControlHandler { get; set; }

        // ── Tool Dispatcher ────────────────────────────────────────────────

        public static async Task<ToolExecutionResult> ExecuteToolAsync(
            string toolName,
            JsonElement arguments,
            CancellationToken ct = default)
        {
            try
            {
                return toolName switch
                {
                    "open_application" => ExecuteOpenApplication(arguments),
                    "open_installed_app" => ExecuteOpenInstalledApp(arguments),
                    "search_web" => ExecuteSearchWeb(arguments),
                    "open_url" => ExecuteOpenUrl(arguments),
                    "open_folder" => ExecuteOpenFolder(arguments),
                    "find_files" => await Task.Run(() => ExecuteFindFiles(arguments), ct),
                    "open_project_in_vscode" => await Task.Run(() => ExecuteOpenProjectInVsCode(arguments), ct),
                    "open_file" => ExecuteOpenFile(arguments),
                    "window_control" => ExecuteWindowControl(arguments),
                    "get_system_info" => ExecuteGetSystemInfo(arguments),
                    "control_media" => ExecuteControlMedia(arguments),
                    "set_assistant_settings" => ExecuteSetAssistantSettings(arguments),
                    _ => new ToolExecutionResult(false, $"Unknown tool '{toolName}'")
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowsToolRegistry] Execution error in '{toolName}': {ex.Message}");
                return new ToolExecutionResult(false, $"Error executing {toolName}: {ex.Message}");
            }
        }

        // ── 1. Application Management ──────────────────────────────────────

        private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "system", "idle", "smss", "csrss", "wininit", "services", "lsass",
            "svchost", "fontdrvhost", "dwm", "explorer", "devenv", "taskmgr"
        };

        private static readonly ConcurrentDictionary<string, DateTime> _lastLaunchTimes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan LaunchCooldown = TimeSpan.FromSeconds(3);

        public static void ResetLaunchCooldowns() => _lastLaunchTimes.Clear();

        public static string NormalizeApplicationKey(string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return string.Empty;
            string clean = appName.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[..^4].Trim();
            }
            if (string.IsNullOrWhiteSpace(clean)) return string.Empty;

            string norm = clean.ToLowerInvariant();
            return norm switch
            {
                "google chrome" or "my browser" or "browser" => "chrome",
                "note pad" or "text editor" => "notepad",
                "vs code" or "visual studio code" or "code" => "vscode",
                "calculator" => "calc",
                "file explorer" or "files" => "explorer",
                "windows terminal" => "terminal",
                _ => norm
            };
        }

        public static HashSet<string> GetCandidateProcessNames(string appName)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(appName)) return candidates;

            string clean = appName.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[..^4].Trim();
            }
            if (string.IsNullOrWhiteSpace(clean)) return candidates;

            string norm = clean.ToLowerInvariant();
            switch (norm)
            {
                case "chrome" or "google chrome" or "browser" or "my browser":
                    candidates.Add("chrome");
                    break;
                case "msedge" or "edge" or "microsoft edge":
                    candidates.Add("msedge");
                    break;
                case "notepad" or "note pad" or "text editor":
                    candidates.Add("notepad");
                    break;
                case "calc" or "calculator":
                    candidates.Add("calculatorapp");
                    candidates.Add("calc");
                    candidates.Add("Calculator");
                    break;
                case "code" or "vscode" or "vs code" or "visual studio code":
                    candidates.Add("code");
                    break;
                case "spotify":
                    candidates.Add("spotify");
                    break;
                case "steam":
                    candidates.Add("steam");
                    break;
                case "word" or "microsoft word" or "winword":
                    candidates.Add("winword");
                    break;
                case "excel" or "microsoft excel":
                    candidates.Add("excel");
                    break;
                case "powerpoint" or "powerpnt" or "microsoft powerpoint":
                    candidates.Add("powerpnt");
                    break;
                case "terminal" or "windows terminal":
                    candidates.Add("windowsterminal");
                    candidates.Add("wt");
                    break;
                case "powershell":
                    candidates.Add("powershell");
                    candidates.Add("pwsh");
                    break;
                case "cmd" or "command prompt":
                    candidates.Add("cmd");
                    break;
                case "discord":
                    candidates.Add("discord");
                    break;
                case "slack":
                    candidates.Add("slack");
                    break;
                case "teams" or "ms-teams":
                    candidates.Add("teams");
                    candidates.Add("ms-teams");
                    break;
                default:
                    candidates.Add(clean);
                    break;
            }
            return candidates;
        }

        private static ToolExecutionResult ExecuteOpenApplication(JsonElement args)
        {
            string appName = GetStringProperty(args, "app_name");
            if (string.IsNullOrWhiteSpace(appName))
                return new ToolExecutionResult(false, "Application name was not specified.");

            string canonicalKey = NormalizeApplicationKey(appName);
            if (string.IsNullOrWhiteSpace(canonicalKey))
                return new ToolExecutionResult(false, "Application name was not specified.");

            // 1. Enforce cooldown to prevent rapid repeated launches (e.g. 42 notepad windows)
            if (_lastLaunchTimes.TryGetValue(canonicalKey, out DateTime lastLaunch))
            {
                var elapsed = DateTime.UtcNow - lastLaunch;
                if (elapsed < LaunchCooldown)
                {
                    BuddyDiagnostics.Log("WindowsToolRegistry", $"Launch of '{appName}' throttled by cooldown ({elapsed.TotalSeconds:F1}s < {LaunchCooldown.TotalSeconds}s).");
                    return new ToolExecutionResult(true, $"{appName} was just launched. Please wait a moment.");
                }
            }

            // 2. Automated test mocking hook:
            // If an application execution handler is installed, record cooldown and return mock result.
            // This guarantees automated tests never launch or foreground real desktop processes.
            if (ApplicationExecutionHandler != null)
            {
                var mockResult = ApplicationExecutionHandler(appName);
                if (mockResult != null)
                {
                    _lastLaunchTimes[canonicalKey] = DateTime.UtcNow;
                    BuddyDiagnostics.Log("WindowsToolRegistry", $"[Mock] Handled application launch for '{appName}'.");
                    return mockResult;
                }
            }

            // 3. Check whether application is already running before launching another instance
            // Note: Explorer is the desktop shell and always runs, so skip already-running check for it
            if (canonicalKey is not "explorer")
            {
                var candidates = GetCandidateProcessNames(canonicalKey);
                foreach (var cand in candidates)
                {
                    try
                    {
                        var running = Process.GetProcessesByName(cand);
                        if (running.Length > 0)
                        {
                            IntPtr hwnd = IntPtr.Zero;
                            foreach (var p in running)
                            {
                                if (p.MainWindowHandle != IntPtr.Zero)
                                {
                                    hwnd = p.MainWindowHandle;
                                    break;
                                }
                            }

                            if (hwnd == IntPtr.Zero)
                            {
                                hwnd = FindWindowByApp(cand);
                            }

                            if (hwnd != IntPtr.Zero)
                            {
                                User32.ShowWindow(hwnd, User32.SW_RESTORE);
                                User32.SetForegroundWindow(hwnd);
                            }

                            foreach (var p in running) p.Dispose();

                            _lastLaunchTimes[canonicalKey] = DateTime.UtcNow;
                            BuddyDiagnostics.Log("WindowsToolRegistry", $"Application '{appName}' is already running (process: {cand}). Brought to foreground.");
                            return new ToolExecutionResult(true, $"{appName} is already running and brought to focus.");
                        }
                    }
                    catch (Exception ex)
                    {
                        BuddyDiagnostics.Log("WindowsToolRegistry", $"Error checking running processes for '{cand}': {ex.Message}");
                    }
                }
            }

            // Record launch timestamp to enforce cooldown
            _lastLaunchTimes[canonicalKey] = DateTime.UtcNow;

            string norm = canonicalKey;

            // Direct standard aliases
            switch (norm)
            {
                case "chrome":
                    return LaunchExeWithFallback("chrome.exe", "Google Chrome", "https://google.com");

                case "youtube":
                    Process.Start(new ProcessStartInfo("https://www.youtube.com") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "Opened YouTube.");

                case "notepad":
                    Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "Notepad opened successfully.");

                case "vscode":
                    string localCode = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Programs", "Microsoft VS Code", "Code.exe");
                    if (File.Exists(localCode))
                    {
                        Process.Start(new ProcessStartInfo(localCode) { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Visual Studio Code opened successfully.");
                    }
                    return LaunchExeWithFallback("code.exe", "Visual Studio Code");

                case "steam":
                    try
                    {
                        Process.Start(new ProcessStartInfo("steam://open/main") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Steam opened successfully.");
                    }
                    catch
                    {
                        return LaunchExeWithFallback("steam.exe", "Steam");
                    }

                case "calc":
                    try
                    {
                        Process.Start(new ProcessStartInfo("calc.exe") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Calculator opened successfully.");
                    }
                    catch
                    {
                        Process.Start(new ProcessStartInfo("calculator:") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Calculator opened successfully.");
                    }

                case "explorer":
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "File Explorer opened successfully.");

                case "terminal":
                    try
                    {
                        Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "Windows Terminal opened successfully.");
                    }
                    catch
                    {
                        Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = true });
                        return new ToolExecutionResult(true, "PowerShell opened successfully.");
                    }

                case "spotify":
                    return LaunchExeWithFallback("spotify.exe", "Spotify", "https://open.spotify.com");

                default:
                    // Check InstalledAppFinderService first (Start Menu shortcuts & UWP apps)
                    var found = InstalledAppFinderService.Instance.FindApp(appName, allowRefresh: false);
                    if ((found.ResultType == AppMatchResultType.ExactMatch || found.ResultType == AppMatchResultType.SingleBestMatch) && found.MatchedApp != null)
                    {
                        bool ok = InstalledAppFinderService.LaunchApp(found.MatchedApp);
                        return new ToolExecutionResult(ok, ok ? $"{found.MatchedApp.DisplayName} opened successfully." : $"Failed to launch {found.MatchedApp.DisplayName}.");
                    }

                    // Look up in Windows Registry App Paths (HKCU & HKLM)
                    string? regPath = FindAppPathInRegistry($"{norm}.exe");
                    if (!string.IsNullOrEmpty(regPath) && File.Exists(regPath))
                    {
                        Process.Start(new ProcessStartInfo(regPath) { UseShellExecute = true });
                        return new ToolExecutionResult(true, $"{appName} opened successfully.");
                    }

                    // Look up Start Menu shortcuts
                    string? shortcutPath = FindStartMenuShortcut(norm);
                    if (!string.IsNullOrEmpty(shortcutPath))
                    {
                        Process.Start(new ProcessStartInfo(shortcutPath) { UseShellExecute = true });
                        return new ToolExecutionResult(true, $"{appName} opened successfully.");
                    }

                    // Attempt direct launch
                    try
                    {
                        Process.Start(new ProcessStartInfo(norm) { UseShellExecute = true });
                        return new ToolExecutionResult(true, $"{appName} opened successfully.");
                    }
                    catch
                    {
                        return new ToolExecutionResult(false, $"Could not locate application '{appName}' on this system.");
                    }
            }
        }

        private static ToolExecutionResult ExecuteOpenInstalledApp(JsonElement args)
        {
            string appName = GetStringProperty(args, "app_name");
            string launchTarget = GetStringProperty(args, "launch_target");
            string aumid = GetStringProperty(args, "aumid");

            if (ApplicationExecutionHandler != null)
            {
                var mockResult = ApplicationExecutionHandler(appName);
                if (mockResult != null) return mockResult;
            }

            var entry = new InstalledAppEntry
            {
                DisplayName = appName,
                NormalizedName = appName.ToLowerInvariant(),
                LaunchTarget = launchTarget,
                AppUserModelId = string.IsNullOrEmpty(aumid) ? null : aumid
            };

            bool launched = InstalledAppFinderService.LaunchApp(entry);
            return new ToolExecutionResult(launched, launched ? $"{appName} opened successfully." : $"Failed to launch {appName}.");
        }

        private static ToolExecutionResult LaunchExeWithFallback(string exeName, string displayName, string? fallbackUrl = null)
        {
            string? regPath = FindAppPathInRegistry(exeName);
            if (!string.IsNullOrEmpty(regPath) && File.Exists(regPath))
            {
                Process.Start(new ProcessStartInfo(regPath) { UseShellExecute = true });
                return new ToolExecutionResult(true, $"{displayName} opened successfully.");
            }

            try
            {
                Process.Start(new ProcessStartInfo(exeName) { UseShellExecute = true });
                return new ToolExecutionResult(true, $"{displayName} opened successfully.");
            }
            catch
            {
                if (!string.IsNullOrEmpty(fallbackUrl))
                {
                    Process.Start(new ProcessStartInfo(fallbackUrl) { UseShellExecute = true });
                    return new ToolExecutionResult(true, $"{displayName} opened in web browser.");
                }
                return new ToolExecutionResult(false, $"Could not find executable for '{displayName}'.");
            }
        }

        private static string? FindAppPathInRegistry(string exeName)
        {
            string keyPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
            {
                var val = key?.GetValue("") as string;
                if (!string.IsNullOrEmpty(val)) return val.Trim('\"');
            }
            using (var key = Registry.LocalMachine.OpenSubKey(keyPath))
            {
                var val = key?.GetValue("") as string;
                if (!string.IsNullOrEmpty(val)) return val.Trim('\"');
            }
            return null;
        }

        private static string? FindStartMenuShortcut(string appName)
        {
            string[] searchDirs =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs")
            };

            foreach (var dir in searchDirs)
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    var files = Directory.GetFiles(dir, "*.lnk", SearchOption.AllDirectories);
                    foreach (var file in files)
                    {
                        string fname = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                        if (fname.Contains(appName))
                        {
                            return file;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        // ── 2. Web & Browser ───────────────────────────────────────────────

        private static ToolExecutionResult ExecuteSearchWeb(JsonElement args)
        {
            string query = GetStringProperty(args, "query");
            string engine = GetStringProperty(args, "engine").ToLowerInvariant();

            if (string.IsNullOrWhiteSpace(query))
            {
                if (engine == "youtube")
                {
                    if (UrlLaunchHandler != null)
                    {
                        var mock = UrlLaunchHandler("https://www.youtube.com");
                        if (mock != null) return mock;
                    }
                    Process.Start(new ProcessStartInfo("https://www.youtube.com") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "Opened YouTube. What would you like to search for?");
                }
                return new ToolExecutionResult(false, "Search query is empty.");
            }

            string encoded = Uri.EscapeDataString(query.Trim());

            string url;
            string engineName;
            if (engine == "youtube")
            {
                url = $"https://www.youtube.com/results?search_query={encoded}";
                engineName = "YouTube";
            }
            else
            {
                url = $"https://www.google.com/search?q={encoded}";
                engineName = "Google";
            }

            if (UrlLaunchHandler != null)
            {
                var mock = UrlLaunchHandler(url);
                if (mock != null) return mock;
            }

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return new ToolExecutionResult(true, $"Searched {engineName} for \"{query}\".");
        }

        private static ToolExecutionResult ExecuteOpenUrl(JsonElement args)
        {
            string url = GetStringProperty(args, "url");
            if (string.IsNullOrWhiteSpace(url))
                return new ToolExecutionResult(false, "URL is empty.");

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url;
            }

            if (UrlLaunchHandler != null)
            {
                var mock = UrlLaunchHandler(url);
                if (mock != null) return mock;
            }

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return new ToolExecutionResult(true, $"Opened {url} in browser.");
        }

        // ── 3. Folder Navigation ───────────────────────────────────────────

        private static ToolExecutionResult ExecuteOpenFolder(JsonElement args)
        {
            string folderName = GetStringProperty(args, "folder_name").Trim().ToLowerInvariant();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            string targetPath = folderName switch
            {
                "downloads" or "download" => Path.Combine(userProfile, "Downloads"),
                "documents" or "document" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                "pictures" or "photos" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                "videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                _ => Directory.Exists(folderName) ? folderName : Path.Combine(userProfile, folderName)
            };

            if (Directory.Exists(targetPath))
            {
                if (FolderLaunchHandler != null)
                {
                    var mock = FolderLaunchHandler(targetPath);
                    if (mock != null) return mock;
                }

                Process.Start(new ProcessStartInfo("explorer.exe", targetPath) { UseShellExecute = true });
                return new ToolExecutionResult(true, $"Opened {Path.GetFileName(targetPath)} folder.", targetPath);
            }

            return new ToolExecutionResult(false, $"Folder not found: '{folderName}'");
        }

        // ── 4. File Search & Discovery ─────────────────────────────────────

        private static ToolExecutionResult ExecuteFindFiles(JsonElement args)
        {
            string query = GetStringProperty(args, "query");
            string fileType = GetStringProperty(args, "file_type").ToLowerInvariant();
            string location = GetStringProperty(args, "search_location").ToLowerInvariant();

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string searchRoot = location switch
            {
                "downloads" => Path.Combine(userProfile, "Downloads"),
                "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                _ => userProfile
            };

            if (!Directory.Exists(searchRoot)) searchRoot = userProfile;

            // Handle Project Folder Discovery
            if (fileType == "project" || (!string.IsNullOrEmpty(query) && query.Contains("project", StringComparison.OrdinalIgnoreCase)))
            {
                string cleanQuery = query.Replace("project", "", StringComparison.OrdinalIgnoreCase).Trim();
                var matchingDirs = FindProjectDirectories(cleanQuery);
                if (matchingDirs.Any())
                {
                    string primary = matchingDirs.First();
                    return new ToolExecutionResult(true,
                        $"Found project at {primary} (plus {matchingDirs.Count - 1} other matches)",
                        DiscoveredPath: primary);
                }
                return new ToolExecutionResult(false, $"No project folder matching '{query}' was found.");
            }

            // Handle File Discovery by Extension
            string[] patterns = fileType switch
            {
                "pdf" => new[] { "*.pdf" },
                "image" => new[] { "*.png", "*.jpg", "*.jpeg", "*.webp" },
                "document" => new[] { "*.docx", "*.txt", "*.md", "*.xlsx", "*.pptx" },
                _ => new[] { $"*{query}*" }
            };

            var matches = new List<FileInfo>();
            foreach (var pattern in patterns)
            {
                try
                {
                    var dirInfo = new DirectoryInfo(searchRoot);
                    var files = dirInfo.EnumerateFiles(pattern, new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 2,
                        IgnoreInaccessible = true
                    });

                    if (!string.IsNullOrWhiteSpace(query))
                    {
                        files = files.Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
                    }

                    matches.AddRange(files.Take(10));
                }
                catch { }
            }

            if (!matches.Any())
            {
                return new ToolExecutionResult(false, $"No files matching {fileType} '{query}' found in {Path.GetFileName(searchRoot)}.");
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Found {matches.Count} files:");
            foreach (var f in matches.Take(5))
            {
                sb.AppendLine($"- {f.Name} ({f.Length / 1024} KB) in {f.DirectoryName}");
            }

            return new ToolExecutionResult(true, sb.ToString().Trim(), DiscoveredPath: matches.First().FullName);
        }

        private static List<string> FindProjectDirectories(string queryName)
        {
            var results = new List<string>();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            string[] roots = { desktop, documents, Path.Combine(userProfile, "source", "repos"), Path.Combine(userProfile, "Projects"), userProfile };

            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    var dirs = Directory.GetDirectories(root, "*", SearchOption.TopDirectoryOnly);
                    foreach (var d in dirs)
                    {
                        string name = Path.GetFileName(d);
                        if (name.StartsWith(".")) continue;

                        bool matches = string.IsNullOrEmpty(queryName) || name.Contains(queryName, StringComparison.OrdinalIgnoreCase);
                        if (matches)
                        {
                            results.Add(d);
                        }
                    }
                }
                catch { }
            }

            return results.Distinct().ToList();
        }

        // ── 5. Open Project in VS Code ─────────────────────────────────────

        private static ToolExecutionResult ExecuteOpenProjectInVsCode(JsonElement args)
        {
            string projTarget = GetStringProperty(args, "project_name_or_path");
            if (string.IsNullOrWhiteSpace(projTarget))
                return new ToolExecutionResult(false, "Project name or path not specified.");

            string? finalPath = null;
            if (Directory.Exists(projTarget))
            {
                finalPath = projTarget;
            }
            else
            {
                var matches = FindProjectDirectories(projTarget);
                finalPath = matches.FirstOrDefault();
            }

            if (!string.IsNullOrEmpty(finalPath) && Directory.Exists(finalPath))
            {
                string localCode = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "Microsoft VS Code", "Code.exe");

                string exeToRun = File.Exists(localCode) ? localCode : "code";
                try
                {
                    Process.Start(new ProcessStartInfo(exeToRun, $"\"{finalPath}\"") { UseShellExecute = true });
                    return new ToolExecutionResult(true, $"Opened {Path.GetFileName(finalPath)} in VS Code.", finalPath);
                }
                catch
                {
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/c code \"{finalPath}\"") { CreateNoWindow = true, UseShellExecute = false });
                    return new ToolExecutionResult(true, $"Opened {Path.GetFileName(finalPath)} in VS Code.", finalPath);
                }
            }

            // Fallback: Just open VS Code
            ExecuteOpenApplication(JsonDocument.Parse("{\"app_name\":\"code\"}").RootElement);
            return new ToolExecutionResult(true, $"Could not find folder for '{projTarget}'. Opened VS Code.");
        }

        // ── 6. Open File ───────────────────────────────────────────────────

        private static ToolExecutionResult ExecuteOpenFile(JsonElement args)
        {
            string filePath = GetStringProperty(args, "file_path");
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new ToolExecutionResult(false, $"File not found: '{filePath}'");

            if (FileLaunchHandler != null)
            {
                var mock = FileLaunchHandler(filePath);
                if (mock != null) return mock;
            }

            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
            return new ToolExecutionResult(true, $"Opened file: {Path.GetFileName(filePath)}", filePath);
        }

        // ── 7. Window Management ───────────────────────────────────────────

        private static ToolExecutionResult ExecuteWindowControl(JsonElement args)
        {
            string action = GetStringProperty(args, "action").ToLowerInvariant();
            string targetApp = GetStringProperty(args, "target_app");

            if (DictationService.Instance.IsActive && (action is "minimize" or "maximize" or "switch" or "close"))
            {
                BuddyDiagnostics.Log("WindowsToolRegistry", $"Window action '{action}' blocked because DictationService is active.");
                return new ToolExecutionResult(false, "Window commands are disabled during dictation mode.");
            }

            if (WindowControlHandler != null && (action is "minimize" or "maximize" or "switch"))
            {
                var mock = WindowControlHandler(action, targetApp);
                if (mock != null) return mock;
            }

            switch (action)
            {
                case "minimize":
                    if (!string.IsNullOrEmpty(targetApp))
                    {
                        IntPtr hwnd = FindWindowByApp(targetApp);
                        if (hwnd != IntPtr.Zero)
                        {
                            User32.ShowWindow(hwnd, User32.SW_MINIMIZE);
                            return new ToolExecutionResult(true, $"Minimized {targetApp}.");
                        }
                    }
                    IntPtr fg = User32.GetForegroundWindow();
                    if (fg != IntPtr.Zero)
                    {
                        User32.ShowWindow(fg, User32.SW_MINIMIZE);
                        return new ToolExecutionResult(true, "Window minimized.");
                    }
                    return new ToolExecutionResult(false, "No window to minimize.");

                case "maximize":
                    if (!string.IsNullOrEmpty(targetApp))
                    {
                        IntPtr hwnd = FindWindowByApp(targetApp);
                        if (hwnd != IntPtr.Zero)
                        {
                            User32.ShowWindow(hwnd, User32.SW_MAXIMIZE);
                            return new ToolExecutionResult(true, $"Maximized {targetApp}.");
                        }
                    }
                    return new ToolExecutionResult(false, $"Could not find window for '{targetApp}'.");

                case "switch":
                    if (!string.IsNullOrEmpty(targetApp))
                    {
                        var lookup = RunningWindowFinderService.Instance.FindMatchingWindows(targetApp);
                        if (lookup.ResultType == WindowMatchResultType.SingleBestMatch && lookup.MatchedWindow != null)
                        {
                            RunningWindowFinderService.Instance.SwitchToWindow(lookup.MatchedWindow);
                            return new ToolExecutionResult(true, $"Switched to {lookup.MatchedWindow.AppDisplayName ?? lookup.MatchedWindow.ProcessName}.");
                        }
                    }
                    return new ToolExecutionResult(false, $"Could not find active window for '{targetApp}'.");

                case "close":
                    if (string.IsNullOrWhiteSpace(targetApp))
                        return new ToolExecutionResult(false, "Please specify which application to close.");

                    // Request confirmation for close action
                    return new ToolExecutionResult(
                        Success: true,
                        ResultMessage: $"Close {targetApp.Trim()}? Say 'yes' or 'confirm' to proceed.",
                        RequiresConfirmation: true,
                        PendingAction: "close",
                        PendingTarget: targetApp.Trim()
                    );

                default:
                    return new ToolExecutionResult(false, $"Unknown window action '{action}'");
            }
        }

        public static async Task<ToolExecutionResult> ExecuteConfirmedCloseAsync(string targetApp)
        {
            if (string.IsNullOrWhiteSpace(targetApp))
                return new ToolExecutionResult(false, "Cannot close application without a valid application name.");

            string targetTrimmed = targetApp.Trim();

            // Safety check: protect this app and core system processes
            if (RunningWindowFinderService.ProtectedProcesses.Contains(targetTrimmed) ||
                string.Equals(targetTrimmed, "explorer", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(targetTrimmed, "DynamicIsland", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(targetTrimmed, Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                BuddyDiagnostics.Log("WindowsToolRegistry", $"Ignoring request to close protected process '{targetTrimmed}'.");
                return new ToolExecutionResult(false, $"Cannot close system process {targetTrimmed}.");
            }

            if (ConfirmedCloseHandler != null)
            {
                var mock = ConfirmedCloseHandler(targetTrimmed);
                if (mock != null) return mock;
            }

            try
            {
                // Special handling for "current window", "this", "this window", "this app"
                if (targetTrimmed.Equals("current window", StringComparison.OrdinalIgnoreCase) ||
                    targetTrimmed.Equals("active window", StringComparison.OrdinalIgnoreCase) ||
                    targetTrimmed.Equals("this", StringComparison.OrdinalIgnoreCase) ||
                    targetTrimmed.Equals("this window", StringComparison.OrdinalIgnoreCase) ||
                    targetTrimmed.Equals("this app", StringComparison.OrdinalIgnoreCase))
                {
                    var fg = RunningWindowFinderService.Instance.GetCurrentForegroundApp();
                    if (fg != null)
                    {
                        var closeRes = await RunningWindowFinderService.Instance.CloseWindowGracefullyAsync(fg).ConfigureAwait(false);
                        return new ToolExecutionResult(closeRes.Success, closeRes.Message);
                    }
                    return new ToolExecutionResult(false, "No active window could be closed.");
                }

                var lookup = RunningWindowFinderService.Instance.FindMatchingWindows(targetTrimmed);
                if (lookup.ResultType == WindowMatchResultType.SingleBestMatch && lookup.MatchedWindow != null)
                {
                    var closeRes = await RunningWindowFinderService.Instance.CloseWindowGracefullyAsync(lookup.MatchedWindow).ConfigureAwait(false);
                    return new ToolExecutionResult(closeRes.Success, closeRes.Message);
                }

                return new ToolExecutionResult(false, $"Could not find open window for '{targetTrimmed}'.");
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("WindowsToolRegistry", $"Exception in ExecuteConfirmedCloseAsync: {ex.Message}");
                return new ToolExecutionResult(false, $"Failed to close {targetTrimmed}.");
            }
        }

        public static ToolExecutionResult ExecuteConfirmedClose(string targetApp)
        {
            try
            {
                return Task.Run(() => ExecuteConfirmedCloseAsync(targetApp)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("WindowsToolRegistry", $"Exception in ExecuteConfirmedClose: {ex.Message}");
                return new ToolExecutionResult(false, $"Failed to close {targetApp}.");
            }
        }

        private static IntPtr FindWindowByApp(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return IntPtr.Zero;

            IntPtr found = IntPtr.Zero;
            string targetLower = target.Trim().ToLowerInvariant();
            var candidates = GetCandidateProcessNames(targetLower);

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

                bool procMatches = !string.IsNullOrEmpty(procName) && (candidates.Contains(procName) || procName == targetLower);
                bool titleMatches = !string.IsNullOrEmpty(title) && targetLower.Length >= 3 && title.Contains(targetLower);

                if (procMatches || titleMatches)
                {
                    found = hWnd;
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            return found;
        }

        // ── 8. System Information ──────────────────────────────────────────

        private static ToolExecutionResult ExecuteGetSystemInfo(JsonElement args)
        {
            string qType = GetStringProperty(args, "query_type").ToLowerInvariant();

            switch (qType)
            {
                case "battery":
                    if (GetSystemPowerStatus(out var power))
                    {
                        string status = power.ACLineStatus == 1 ? "Plugged in (Charging)" : "On battery power";
                        byte pct = power.BatteryLifePercent;
                        return new ToolExecutionResult(true, $"Battery: {pct}% ({status})");
                    }
                    return new ToolExecutionResult(false, "Could not read battery status.");

                case "storage":
                    var drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed);
                    var sb = new StringBuilder("Storage: ");
                    foreach (var d in drives)
                    {
                        double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                        double totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                        sb.Append($"{d.Name} {freeGb:F1} GB free of {totalGb:F1} GB. ");
                    }
                    return new ToolExecutionResult(true, sb.ToString().Trim());

                case "running_apps":
                    var activeApps = Process.GetProcesses()
                        .Where(p => !string.IsNullOrWhiteSpace(p.MainWindowTitle) && p.MainWindowHandle != IntPtr.Zero)
                        .Select(p => p.ProcessName)
                        .Distinct()
                        .Take(8);
                    return new ToolExecutionResult(true, $"Active applications: {string.Join(", ", activeApps)}");

                case "system_summary":
                default:
                    string os = Environment.OSVersion.ToString();
                    int cores = Environment.ProcessorCount;
                    string machine = Environment.MachineName;
                    string batteryInfo = "";
                    if (GetSystemPowerStatus(out var pStatus))
                    {
                        batteryInfo = $", Battery: {pStatus.BatteryLifePercent}%";
                    }
                    return new ToolExecutionResult(true, $"System: {machine} | Windows 11 ({cores} CPU threads){batteryInfo}");
            }
        }

        // ── 9. Media Control ───────────────────────────────────────────────

        private static ToolExecutionResult ExecuteControlMedia(JsonElement args)
        {
            string action = GetStringProperty(args, "action").ToLowerInvariant();

            // Virtual key codes for multimedia controls
            const byte VK_MEDIA_NEXT_TRACK = 0xB0;
            const byte VK_MEDIA_PREV_TRACK = 0xB1;
            const byte VK_MEDIA_PLAY_PAUSE = 0xB3;

            byte vk = action switch
            {
                "next" => VK_MEDIA_NEXT_TRACK,
                "previous" => VK_MEDIA_PREV_TRACK,
                _ => VK_MEDIA_PLAY_PAUSE
            };

            SendVirtualKey(vk);
            return new ToolExecutionResult(true, $"Media command '{action}' executed.");
        }

        private static void SendVirtualKey(byte vk)
        {
            User32.INPUT[] inputs = new User32.INPUT[2];
            inputs[0] = new User32.INPUT
            {
                Type = User32.INPUT_KEYBOARD,
                U = new User32.INPUTUNION
                {
                    ki = new User32.KEYBDINPUT { wVk = vk }
                }
            };
            inputs[1] = new User32.INPUT
            {
                Type = User32.INPUT_KEYBOARD,
                U = new User32.INPUTUNION
                {
                    ki = new User32.KEYBDINPUT { wVk = vk, dwFlags = User32.KEYEVENTF_KEYUP }
                }
            };
            User32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<User32.INPUT>());
        }

        private static ToolExecutionResult ExecuteSetAssistantSettings(JsonElement args)
        {
            if (args.TryGetProperty("mute_microphone", out var muteVal))
            {
                bool mute = muteVal.GetBoolean();
                MicrophoneMuteToggled?.Invoke(mute);
                return new ToolExecutionResult(true, mute ? "Microphone is now muted." : "Microphone unmuted.");
            }
            if (args.TryGetProperty("wake_word_enabled", out var wakeVal))
            {
                bool wake = wakeVal.GetBoolean();
                WakeWordToggled?.Invoke(wake);
                return new ToolExecutionResult(true, wake ? "Wake-word detection enabled." : "Wake-word detection disabled.");
            }
            return new ToolExecutionResult(true, "Settings updated.");
        }

        // ── Helper ─────────────────────────────────────────────────────────

        internal static string GetStringProperty(JsonElement element, string propName)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(propName, out var val))
            {
                if (val.ValueKind == JsonValueKind.String)
                    return val.GetString() ?? "";
                return val.GetRawText().Trim('\"');
            }
            return "";
        }
    }
}
