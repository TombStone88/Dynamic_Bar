using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using DynamicIsland.App.Native;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Monitors the foreground window to detect when a recognized game is active.
    /// Uses strict identification via verified executable names and known installation
    /// directories, explicitly excluding ordinary system and productivity applications.
    /// Polls every 2 seconds with minimal overhead.
    /// </summary>
    public sealed class GameDetector : IDisposable
    {
        // ── Events ──────────────────────────────────────────────────────
        /// <summary>
        /// Raised when a recognized game becomes active (true, gameName) or exits (false, string.Empty).
        /// </summary>
        public event Action<bool, string>? GameStateChanged;

        // ── State ───────────────────────────────────────────────────────
        private readonly DispatcherTimer _timer;
        private bool _isGameActive;
        private string _currentGameName = string.Empty;
        private int _lastGameProcessId;
        private bool _disposed;

        // ── Explicit exclusions (ordinary applications, shells, launchers) ──
        private static readonly HashSet<string> ExcludedExes = new(StringComparer.OrdinalIgnoreCase)
        {
            // Explicitly requested exclusions
            "snippingtool",
            "screenclippinghost",
            "explorer",
            "chrome",
            "msedge",
            "code",
            "notepad",
            "taskmgr",
            "systemsettings",

            // Other common system and shell executables
            "systemsettingsadminflows",
            "applicationframehost",
            "shellexperiencehost",
            "searchhost",
            "startmenuexperiencehost",
            "lockapp",
            "textinputhost",
            "ctfmon",
            "smartscreen",
            "securityhealthsystray",
            "securityhealthservice",
            "rundll32",
            "cmd",
            "powershell",
            "pwsh",
            "windowsterminal",
            "conhost",
            "dwm",
            "csrss",
            "winlogon",
            "services",
            "lsass",

            // Common productivity, communication, and development tools
            "firefox",
            "brave",
            "opera",
            "notepad++",
            "devenv",
            "vlc",
            "mpc-hc64",
            "wmplayer",
            "spotify",
            "discord",
            "slack",
            "teams",
            "zoom",
            "obs64",
            "git-bash",

            // Game launchers and store clients (launchers are NOT games themselves)
            "steam",
            "steamwebhelper",
            "epicgameslauncher",
            "epicwebhelper",
            "riotclientservices",
            "riotclientux",
            "battle.net",
            "galaxyclient",
            "upc",
            "eadesktop",
            "origin",
            "xboxpcapp",

            // Self exclusion
            "dynamicisland"
        };

        // ── Verified game executable names ──────────────────────────────
        private static readonly HashSet<string> KnownGameExes = new(StringComparer.OrdinalIgnoreCase)
        {
            // Valve / Steam
            "csgo", "cs2", "dota2", "hl2", "left4dead2", "portal2", "tf2", "destiny2",

            // Riot Games
            "valorant", "valorant-win64-shipping", "leagueclient", "league of legends",

            // Blizzard
            "overwatch", "wow", "wowclassic", "hearthstone", "diablo iv", "diabloiv", "diablo3", "starcraft2",

            // Rockstar
            "gtav", "gta5", "rdr2",

            // Epic / Unreal / Fortnite
            "fortniteclient-win64-shipping",

            // CD Projekt Red
            "cyberpunk2077", "witcher3",

            // FromSoftware
            "eldenring", "darksoulsiii", "darksoulsii", "darksouls", "sekiro", "armoredcore6",

            // EA / Respawn
            "apex_legends", "fifa", "fifa23", "fc24", "fc25", "madden", "battlefield2042", "bfv", "bf1",

            // Minecraft
            "minecraft", "minecraft.windows", "javaw",

            // Psyonix
            "rocketleague",

            // Popular Titles
            "baldursgate3", "bg3", "bg3_dx11",
            "starfield",
            "hogwartslegacy",
            "palworld-win64-shipping", "palworld",
            "helldivers2",
            "enshrouded",
            "blackmythwukong-win64-shipping", "b1-win64-shipping",
            "monsterhunterworld", "monsterhunterrise",
            "pubg", "tslgame",
            "tarkov", "escapefromtarkov",
            "rust", "rustclient",
            "rainbowsix", "rainbowsix_vulkan",
            "warframe.x64", "warframe",
            "fallout4", "skyrimse", "forzahorizon5", "forzahorizon4",
            "genshinimpact", "honkaistarrail", "zenlesszonezero"
        };

        // ── Verified game directory tokens (inside installation root) ───
        private static readonly string[] KnownGameDirectories =
        {
            @"\steamapps\common\",
            @"\Epic Games\",
            @"\Riot Games\",
            @"\GOG Galaxy\Games\",
            @"\GOG Games\",
            @"\Battle.net\",
            @"\Ubisoft Game Launcher\games\",
            @"\EA Games\",
            @"\XboxGames\"
        };

        // Common installer or utility binaries located inside game directories to ignore
        private static readonly HashSet<string> IgnoredUtilities = new(StringComparer.OrdinalIgnoreCase)
        {
            "dxsetup", "vcredist_x86", "vcredist_x64", "vcredist",
            "crashmailer", "crashreporter", "unins000", "unins001",
            "unitycrashhandler64", "unitycrashhandler32",
            "easyanticheat", "easyanticheat_setup", "battleye"
        };

        /// <summary>
        /// Creates a new <see cref="GameDetector"/> with a 2-second polling interval.
        /// </summary>
        public GameDetector()
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(2),
            };
            _timer.Tick += OnTimerTick;
        }

        // ── Public API ──────────────────────────────────────────────────

        /// <summary>Starts foreground-window polling.</summary>
        public void Start() => _timer.Start();

        /// <summary>Stops foreground-window polling.</summary>
        public void Stop() => _timer.Stop();

        /// <summary>Whether a recognized game is currently detected in the foreground.</summary>
        public bool IsGameActive => _isGameActive;

        /// <summary>Display name of the currently detected game.</summary>
        public string CurrentGameName => _currentGameName;

        // ── Core logic ─────────────────────────────────────────────────

        private void OnTimerTick(object? sender, EventArgs e)
        {
            try
            {
                IntPtr hwnd = User32.GetForegroundWindow();
                if (hwnd == IntPtr.Zero)
                {
                    HandleGameExit();
                    return;
                }

                User32.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0)
                {
                    HandleGameExit();
                    return;
                }

                Process? proc = GetProcessSafe((int)pid);
                if (proc == null)
                {
                    HandleGameExit();
                    return;
                }

                using (proc)
                {
                    string? exePath = GetProcessPathSafe(proc);
                    string exeName = GetExeNameWithoutExtension(proc, exePath);

                    bool isGame = IsKnownGame(exePath, exeName, proc);

                    if (isGame)
                    {
                        string gameName = ExtractGameTitle(proc);
                        if (!_isGameActive || _lastGameProcessId != proc.Id || _currentGameName != gameName)
                        {
                            _isGameActive = true;
                            _currentGameName = gameName;
                            _lastGameProcessId = proc.Id;
                            GameStateChanged?.Invoke(true, gameName);
                        }
                    }
                    else
                    {
                        HandleGameExit();
                    }
                }
            }
            catch
            {
                // Never let a polling failure crash the app.
            }
        }

        /// <summary>
        /// Strictly identifies whether the process is a recognized game.
        /// Never classifies an application as a game simply because it is foreground or fullscreen.
        /// </summary>
        public static bool IsKnownGame(string? exePath, string exeName, Process proc)
        {
            if (string.IsNullOrWhiteSpace(exeName))
                return false;

            // 1. Check explicit exclusions
            if (ExcludedExes.Contains(exeName) || ExcludedExes.Contains(proc.ProcessName))
                return false;

            // Exclude Windows system directories
            if (!string.IsNullOrEmpty(exePath))
            {
                string lowerPath = exePath.ToLowerInvariant();
                if (lowerPath.Contains(@"\windows\system32\") ||
                    lowerPath.Contains(@"\windows\syswow64\") ||
                    lowerPath.Contains(@"\windows\systemapps\"))
                {
                    return false;
                }
            }

            // 2. Strict matching by verified game executable name
            if (KnownGameExes.Contains(exeName) || KnownGameExes.Contains(proc.ProcessName))
            {
                // Special check for Minecraft when running under javaw.exe
                if (exeName.Equals("javaw", StringComparison.OrdinalIgnoreCase) ||
                    proc.ProcessName.Equals("javaw", StringComparison.OrdinalIgnoreCase))
                {
                    return IsMinecraftJava(proc, exePath);
                }
                return true;
            }

            // 3. Strict matching by verified game installation directories
            if (!string.IsNullOrEmpty(exePath))
            {
                string normalizedPath = exePath.Replace('/', '\\');

                foreach (string gameDir in KnownGameDirectories)
                {
                    if (normalizedPath.Contains(gameDir, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!IgnoredUtilities.Contains(exeName))
                            return true;
                    }
                }
            }

            return false;
        }

        private static bool IsMinecraftJava(Process proc, string? exePath)
        {
            try
            {
                // Check if main window title mentions Minecraft
                if (!string.IsNullOrEmpty(proc.MainWindowTitle) &&
                    proc.MainWindowTitle.Contains("Minecraft", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Check path
                if (!string.IsNullOrEmpty(exePath) &&
                    (exePath.Contains(".minecraft", StringComparison.OrdinalIgnoreCase) ||
                     exePath.Contains("minecraft", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch
            {
                // Fall through
            }

            return false;
        }

        /// <summary>
        /// Extracts a human-readable game title, preferring FileDescription,
        /// then MainWindowTitle, falling back to process name.
        /// </summary>
        private static string ExtractGameTitle(Process proc)
        {
            try
            {
                string? desc = proc.MainModule?.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(desc) && desc.Length > 2)
                    return desc;
            }
            catch
            {
                // Access denied — fall through
            }

            try
            {
                string title = proc.MainWindowTitle;
                if (!string.IsNullOrWhiteSpace(title) && title.Length > 1)
                    return title;
            }
            catch
            {
                // Ignore
            }

            try
            {
                return proc.ProcessName;
            }
            catch
            {
                return "Game";
            }
        }

        // ── Helpers ────────────────────────────────────────────────────

        private void HandleGameExit()
        {
            if (_isGameActive)
            {
                _isGameActive = false;
                string previousGame = _currentGameName;
                _currentGameName = string.Empty;
                _lastGameProcessId = 0;
                GameStateChanged?.Invoke(false, string.Empty);
            }
        }

        private static Process? GetProcessSafe(int pid)
        {
            try
            {
                return Process.GetProcessById(pid);
            }
            catch
            {
                return null;
            }
        }

        private static string? GetProcessPathSafe(Process proc)
        {
            try
            {
                return proc.MainModule?.FileName;
            }
            catch
            {
                return null;
            }
        }

        private static string GetExeNameWithoutExtension(Process proc, string? exePath)
        {
            try
            {
                if (!string.IsNullOrEmpty(exePath))
                    return Path.GetFileNameWithoutExtension(exePath);

                return proc.ProcessName;
            }
            catch
            {
                return string.Empty;
            }
        }

        // ── IDisposable ────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
        }
    }
}
