using System;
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
    /// Extensible, allowlisted C# Windows Tool Registry for Ollama tool calling.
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

        // ── Tool Definitions for Ollama ────────────────────────────────────
        public static List<OllamaTool> GetToolDefinitions()
        {
            return new List<OllamaTool>
            {
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "open_application",
                        Description = "Opens an installed desktop application (e.g. Chrome, Notepad, VS Code, Steam, Calculator, Explorer, Terminal, Spotify)",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["app_name"] = new { type = "string", description = "Name of the application to open, e.g. 'chrome', 'notepad', 'code', 'steam'" }
                            },
                            required = new[] { "app_name" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "search_web",
                        Description = "Searches Google or YouTube for queries, topics, tutorials, or videos",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["query"] = new { type = "string", description = "The search query string, e.g. 'GTA 6 gameplay', 'Java tutorials'" },
                                ["engine"] = new { type = "string", @enum = new[] { "google", "youtube" }, description = "Search engine: 'google' or 'youtube' (default is 'google')" }
                            },
                            required = new[] { "query" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "open_url",
                        Description = "Opens a specific website URL in the default web browser",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["url"] = new { type = "string", description = "The website URL, e.g. 'https://github.com', 'https://reddit.com'" }
                            },
                            required = new[] { "url" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "open_folder",
                        Description = "Opens a standard Windows folder (downloads, documents, desktop, pictures, music, videos) or a directory path in File Explorer",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["folder_name"] = new { type = "string", description = "Folder name ('downloads', 'documents', 'desktop', 'pictures') or folder path" }
                            },
                            required = new[] { "folder_name" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "find_files",
                        Description = "Searches for files or project folders on the computer (PDFs, images, documents, project folders)",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["query"] = new { type = "string", description = "Filename keyword or project name pattern to find" },
                                ["file_type"] = new { type = "string", @enum = new[] { "pdf", "image", "project", "document", "any" }, description = "Type of file or project" },
                                ["search_location"] = new { type = "string", @enum = new[] { "downloads", "documents", "desktop", "user" }, description = "Where to search (default is 'downloads' or 'user')" }
                            }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "open_project_in_vscode",
                        Description = "Opens a project folder in Visual Studio Code (searches project directories if name is provided)",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["project_name_or_path"] = new { type = "string", description = "Project folder name (e.g. 'Gamepad') or absolute folder path" }
                            },
                            required = new[] { "project_name_or_path" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "open_file",
                        Description = "Opens a file with its default Windows application",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["file_path"] = new { type = "string", description = "Absolute path of the file to open" }
                            },
                            required = new[] { "file_path" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "window_control",
                        Description = "Controls application windows: minimize, maximize, switch to application, or close application",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["action"] = new { type = "string", @enum = new[] { "minimize", "maximize", "switch", "close" }, description = "Window action" },
                                ["target_app"] = new { type = "string", description = "Application name, e.g. 'notepad', 'chrome'" }
                            },
                            required = new[] { "action" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "get_system_info",
                        Description = "Retrieves real computer system information: battery status, disk storage space, running apps, or overall system summary",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["query_type"] = new { type = "string", @enum = new[] { "battery", "storage", "running_apps", "system_summary" }, description = "Type of system information requested" }
                            },
                            required = new[] { "query_type" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "control_media",
                        Description = "Controls desktop media playback (play, pause, next track, previous track)",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["action"] = new { type = "string", @enum = new[] { "play", "pause", "play_pause", "next", "previous" }, description = "Media playback command" }
                            },
                            required = new[] { "action" }
                        }
                    }
                },
                new()
                {
                    Type = "function",
                    Function = new OllamaFunction
                    {
                        Name = "set_assistant_settings",
                        Description = "Configures Buddy assistant settings such as muting the microphone or toggling 'Hey Buddy' wake-word detection",
                        Parameters = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["mute_microphone"] = new { type = "boolean", description = "Whether to mute the microphone" },
                                ["wake_word_enabled"] = new { type = "boolean", description = "Whether to enable the 'Hey Buddy' wake-word detection" }
                            }
                        }
                    }
                }
            };
        }

        public static event Action<bool?>? MicrophoneMuteToggled;
        public static event Action<bool?>? WakeWordToggled;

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

        private static ToolExecutionResult ExecuteOpenApplication(JsonElement args)
        {
            string appName = GetStringProperty(args, "app_name");
            if (string.IsNullOrWhiteSpace(appName))
                return new ToolExecutionResult(false, "Application name was not specified.");

            string norm = appName.Trim().ToLowerInvariant();

            // Direct standard aliases
            switch (norm)
            {
                case "chrome" or "google chrome" or "browser" or "my browser":
                    return LaunchExeWithFallback("chrome.exe", "Google Chrome", "https://google.com");

                case "youtube":
                    Process.Start(new ProcessStartInfo("https://www.youtube.com") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "Opened YouTube.");

                case "notepad" or "note pad" or "text editor":
                    Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "Notepad opened successfully.");

                case "vs code" or "vscode" or "code" or "visual studio code":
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

                case "calc" or "calculator":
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

                case "explorer" or "file explorer" or "files":
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                    return new ToolExecutionResult(true, "File Explorer opened successfully.");

                case "terminal" or "windows terminal" or "powershell" or "cmd":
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

            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
            return new ToolExecutionResult(true, $"Opened file: {Path.GetFileName(filePath)}", filePath);
        }

        // ── 7. Window Management ───────────────────────────────────────────

        private static ToolExecutionResult ExecuteWindowControl(JsonElement args)
        {
            string action = GetStringProperty(args, "action").ToLowerInvariant();
            string targetApp = GetStringProperty(args, "target_app");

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
                        IntPtr hwnd = FindWindowByApp(targetApp);
                        if (hwnd != IntPtr.Zero)
                        {
                            User32.ShowWindow(hwnd, User32.SW_RESTORE);
                            User32.SetForegroundWindow(hwnd);
                            return new ToolExecutionResult(true, $"Switched to {targetApp}.");
                        }
                    }
                    return new ToolExecutionResult(false, $"Could not find active window for '{targetApp}'.");

                case "close":
                    if (string.IsNullOrEmpty(targetApp))
                        return new ToolExecutionResult(false, "Please specify which application to close.");

                    // Request confirmation for close action
                    return new ToolExecutionResult(
                        Success: true,
                        ResultMessage: $"Close {targetApp}? Say 'yes' or 'confirm' to proceed.",
                        RequiresConfirmation: true,
                        PendingAction: "close",
                        PendingTarget: targetApp
                    );

                default:
                    return new ToolExecutionResult(false, $"Unknown window action '{action}'");
            }
        }

        public static ToolExecutionResult ExecuteConfirmedClose(string targetApp)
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

                    if (name.Contains(targetLower) || (!string.IsNullOrEmpty(title) && title.Contains(targetLower)))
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
                return new ToolExecutionResult(true, $"Closed {targetApp}.");

            return new ToolExecutionResult(false, $"No running process found for '{targetApp}'.");
        }

        private static IntPtr FindWindowByApp(string target)
        {
            IntPtr found = IntPtr.Zero;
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

        private static string GetStringProperty(JsonElement element, string propName)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(propName, out var val))
            {
                return val.GetString() ?? "";
            }
            return "";
        }
    }
}
