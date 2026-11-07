using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace DynamicIsland.App.Services
{
    public sealed class InstalledAppEntry
    {
        public required string DisplayName { get; init; }
        public required string NormalizedName { get; init; }
        public required string LaunchTarget { get; init; }
        public string? AppUserModelId { get; init; }
        public bool IsUwp => !string.IsNullOrEmpty(AppUserModelId);
    }

    public enum AppMatchResultType
    {
        ExactMatch,
        SingleBestMatch,
        AmbiguousMatch,
        NoMatch
    }

    public sealed class AppLookupResult
    {
        public required AppMatchResultType ResultType { get; init; }
        public InstalledAppEntry? MatchedApp { get; init; }
        public double MatchScore { get; init; }
        public IReadOnlyList<InstalledAppEntry> CandidateMatches { get; init; } = Array.Empty<InstalledAppEntry>();
        public required string NameHeard { get; init; }
    }

    /// <summary>
    /// Service that discovers and indexes installed desktop applications from Start Menu (.lnk)
    /// and Microsoft Store/UWP apps (AppUserModelID). Provides high-speed fuzzy and exact matching.
    /// </summary>
    public sealed class InstalledAppFinderService
    {
        private static readonly Lazy<InstalledAppFinderService> _instance = new(() => new InstalledAppFinderService());
        public static InstalledAppFinderService Instance => _instance.Value;

        private readonly object _lock = new();
        private List<InstalledAppEntry> _cachedApps = new();
        private bool _isInitialized;
        private bool _isScanning;
        private bool _isTestMode;

        // Mock hook for unit tests to simulate launching without spawning real desktop processes
        public static Func<InstalledAppEntry, bool>? LaunchAppHandler { get; set; }

        public InstalledAppFinderService()
        {
            // Background scan on startup
            Task.Run(InitializeAsync);
        }

        public bool IsInitialized
        {
            get { lock (_lock) return _isInitialized; }
        }

        public IReadOnlyList<InstalledAppEntry> CachedApps
        {
            get { lock (_lock) return _cachedApps.ToList(); }
        }

        public void SetAppsForTesting(IEnumerable<InstalledAppEntry> apps)
        {
            lock (_lock)
            {
                _cachedApps = apps.ToList();
                _isInitialized = true;
                _isTestMode = true;
            }
        }

        public void ResetForTesting()
        {
            lock (_lock)
            {
                _cachedApps.Clear();
                _isInitialized = false;
                _isTestMode = false;
                LaunchAppHandler = null;
            }
        }

        public async Task InitializeAsync()
        {
            lock (_lock)
            {
                if (_isScanning) return;
                _isScanning = true;
            }

            try
            {
                var discovered = await Task.Run(ScanInstalledApps).ConfigureAwait(false);
                lock (_lock)
                {
                    _cachedApps = discovered;
                    _isInitialized = true;
                }
                BuddyDiagnostics.Log("InstalledAppFinder", $"Discovered and cached {_cachedApps.Count} installed applications.");
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("InstalledAppFinder", $"Failed during app scanning: {ex.Message}");
            }
            finally
            {
                lock (_lock)
                {
                    _isScanning = false;
                }
            }
        }

        public static bool IsIgnoredAppName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            return name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)
                || name.Contains("setup", StringComparison.OrdinalIgnoreCase)
                || name.Contains("readme", StringComparison.OrdinalIgnoreCase);
        }

        public static string NormalizeAppName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            string lower = name.Trim().ToLowerInvariant();
            var sb = new StringBuilder(lower.Length);
            foreach (char c in lower)
            {
                if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c))
                {
                    sb.Append(c);
                }
            }
            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        public static List<InstalledAppEntry> ScanInstalledApps()
        {
            var apps = new Dictionary<string, InstalledAppEntry>(StringComparer.OrdinalIgnoreCase);

            // 1. Scan Start Menu .lnk shortcuts (All Users and Current User)
            var startMenuFolders = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
            };

            foreach (var folder in startMenuFolders.Where(Directory.Exists))
            {
                try
                {
                    foreach (var lnk in Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileNameWithoutExtension(lnk);
                        if (IsIgnoredAppName(name)) continue;

                        string norm = NormalizeAppName(name);
                        if (string.IsNullOrEmpty(norm)) continue;

                        if (!apps.ContainsKey(norm))
                        {
                            apps[norm] = new InstalledAppEntry
                            {
                                DisplayName = name,
                                NormalizedName = norm,
                                LaunchTarget = lnk
                            };
                        }
                    }
                }
                catch (Exception ex)
                {
                    BuddyDiagnostics.Log("InstalledAppFinder", $"Error scanning folder '{folder}': {ex.Message}");
                }
            }

            // 2. Scan Microsoft Store / UWP apps (shell:AppsFolder)
            try
            {
                Type? shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType != null)
                {
                    dynamic? shell = Activator.CreateInstance(shellType);
                    dynamic? appsFolder = shell?.NameSpace("shell:AppsFolder");
                    if (appsFolder != null)
                    {
                        foreach (var item in appsFolder.Items())
                        {
                            try
                            {
                                string name = item.Name;
                                string path = item.Path; // AppUserModelID

                                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) continue;
                                if (IsIgnoredAppName(name)) continue;

                                string norm = NormalizeAppName(name);
                                if (string.IsNullOrEmpty(norm)) continue;

                                string launchTarget = path.StartsWith("shell:AppsFolder", StringComparison.OrdinalIgnoreCase)
                                    ? path
                                    : "shell:AppsFolder\\" + path;

                                if (!apps.ContainsKey(norm))
                                {
                                    apps[norm] = new InstalledAppEntry
                                    {
                                        DisplayName = name,
                                        NormalizedName = norm,
                                        LaunchTarget = launchTarget,
                                        AppUserModelId = path
                                    };
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("InstalledAppFinder", $"Error enumerating shell:AppsFolder: {ex.Message}");
            }

            return apps.Values.ToList();
        }

        public AppLookupResult FindApp(string rawAppName, bool allowRefresh = true)
        {
            if (string.IsNullOrWhiteSpace(rawAppName))
            {
                return new AppLookupResult
                {
                    ResultType = AppMatchResultType.NoMatch,
                    NameHeard = rawAppName ?? ""
                };
            }

            // Security check: reject unsafe command characters (&, ;, |, `, $)
            if (rawAppName.Contains('&') || rawAppName.Contains(';') || rawAppName.Contains('|') || rawAppName.Contains('`') || rawAppName.Contains('$'))
            {
                BuddyDiagnostics.Log("InstalledAppFinder", $"Rejected unsafe application name: '{rawAppName}'");
                return new AppLookupResult
                {
                    ResultType = AppMatchResultType.NoMatch,
                    NameHeard = rawAppName
                };
            }

            string normInput = NormalizeAppName(rawAppName);
            if (string.IsNullOrEmpty(normInput))
            {
                return new AppLookupResult
                {
                    ResultType = AppMatchResultType.NoMatch,
                    NameHeard = rawAppName
                };
            }

            List<InstalledAppEntry> currentList;
            lock (_lock)
            {
                currentList = _cachedApps.ToList();
            }

            // 1. Exact match
            var exactMatch = currentList.FirstOrDefault(a => string.Equals(a.NormalizedName, normInput, StringComparison.OrdinalIgnoreCase));
            if (exactMatch != null)
            {
                return new AppLookupResult
                {
                    ResultType = AppMatchResultType.ExactMatch,
                    MatchedApp = exactMatch,
                    MatchScore = 1.0,
                    NameHeard = rawAppName
                };
            }

            // 2. Score all candidates using fuzzy & partial similarity
            var scored = new List<(InstalledAppEntry App, double Score)>();
            foreach (var app in currentList)
            {
                double score = CalculateSimilarity(normInput, app.NormalizedName);
                if (score > 0.0)
                {
                    scored.Add((app, score));
                }
            }

            scored.Sort((a, b) => b.Score.CompareTo(a.Score));

            if (scored.Count > 0)
            {
                var best = scored[0];
                var secondBest = scored.Count > 1 ? scored[1] : default;

                // One clearly best match: similarity >= 0.90, and at least 0.10 higher than second-best match
                if (best.Score >= 0.90 && (secondBest.App == null || (best.Score - secondBest.Score) >= 0.10))
                {
                    return new AppLookupResult
                    {
                        ResultType = AppMatchResultType.SingleBestMatch,
                        MatchedApp = best.App,
                        MatchScore = Math.Round(best.Score, 3),
                        NameHeard = rawAppName
                    };
                }

                // Several close matches: top score >= 0.75 and close candidate within 0.10
                if (secondBest.App != null && best.Score >= 0.75 && (best.Score - secondBest.Score) < 0.10)
                {
                    return new AppLookupResult
                    {
                        ResultType = AppMatchResultType.AmbiguousMatch,
                        MatchedApp = null,
                        MatchScore = Math.Round(best.Score, 3),
                        CandidateMatches = new[] { best.App, secondBest.App },
                        NameHeard = rawAppName
                    };
                }
            }

            // If lookup missed and allowRefresh is true, refresh once and retry (unless running in unit test mode)
            if (allowRefresh && !_isTestMode)
            {
                BuddyDiagnostics.Log("InstalledAppFinder", $"Missed app '{rawAppName}'. Refreshing installed apps cache once...");
                try
                {
                    var refreshed = ScanInstalledApps();
                    lock (_lock)
                    {
                        _cachedApps = refreshed;
                        _isInitialized = true;
                    }
                    return FindApp(rawAppName, allowRefresh: false);
                }
                catch { }
            }

            return new AppLookupResult
            {
                ResultType = AppMatchResultType.NoMatch,
                MatchScore = scored.Count > 0 ? Math.Round(scored[0].Score, 3) : 0.0,
                NameHeard = rawAppName
            };
        }

        public static bool LaunchApp(InstalledAppEntry app)
        {
            if (LaunchAppHandler != null)
            {
                return LaunchAppHandler(app);
            }

            try
            {
                Process.Start(new ProcessStartInfo(app.LaunchTarget)
                {
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("InstalledAppFinder", $"Failed to launch '{app.DisplayName}' via '{app.LaunchTarget}': {ex.Message}");
                return false;
            }
        }

        public static double CalculateSimilarity(string s1, string s2)
        {
            if (string.Equals(s1, s2, StringComparison.OrdinalIgnoreCase)) return 1.0;
            if (string.IsNullOrWhiteSpace(s1) || string.IsNullOrWhiteSpace(s2)) return 0.0;

            int maxLen = Math.Max(s1.Length, s2.Length);
            int dist = LevenshteinDistance(s1, s2);
            double levSim = 1.0 - ((double)dist / maxLen);

            double jwSim = JaroWinklerSimilarity(s1, s2);
            double baseSim = Math.Max(levSim, jwSim);

            // Whole-word or leading-word prefix match:
            // e.g. "chatgpt" matches "chatgpt classic" or "openai chatgpt"
            // "visual studio" matches "visual studio code" or "visual studio 2022"
            if (s1.Length >= 4 && (s2.StartsWith(s1 + " ", StringComparison.OrdinalIgnoreCase) ||
                                   s2.EndsWith(" " + s1, StringComparison.OrdinalIgnoreCase) ||
                                   s2.Contains(" " + s1 + " ", StringComparison.OrdinalIgnoreCase) ||
                                   s1.StartsWith(s2 + " ", StringComparison.OrdinalIgnoreCase)))
            {
                baseSim = Math.Max(baseSim, 0.92);
            }

            return baseSim;
        }

        public static int LevenshteinDistance(string s1, string s2)
        {
            if (string.Equals(s1, s2, StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.IsNullOrEmpty(s1)) return s2.Length;
            if (string.IsNullOrEmpty(s2)) return s1.Length;

            int[,] d = new int[s1.Length + 1, s2.Length + 1];
            for (int i = 0; i <= s1.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= s2.Length; j++) d[0, j] = j;

            for (int i = 1; i <= s1.Length; i++)
            {
                for (int j = 1; j <= s2.Length; j++)
                {
                    int cost = char.ToLowerInvariant(s1[i - 1]) == char.ToLowerInvariant(s2[j - 1]) ? 0 : 1;
                    d[i, j] = Math.Min(
                        Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                        d[i - 1, j - 1] + cost);
                }
            }
            return d[s1.Length, s2.Length];
        }

        public static double JaroWinklerSimilarity(string s1, string s2)
        {
            if (string.Equals(s1, s2, StringComparison.OrdinalIgnoreCase)) return 1.0;
            if (string.IsNullOrEmpty(s1) || string.IsNullOrEmpty(s2)) return 0.0;

            int l1 = s1.Length;
            int l2 = s2.Length;
            int matchDistance = Math.Max(l1, l2) / 2 - 1;
            if (matchDistance < 0) matchDistance = 0;

            bool[] s1Matches = new bool[l1];
            bool[] s2Matches = new bool[l2];

            int matches = 0;
            for (int i = 0; i < l1; i++)
            {
                int start = Math.Max(0, i - matchDistance);
                int end = Math.Min(i + matchDistance + 1, l2);

                for (int j = start; j < end; j++)
                {
                    if (s2Matches[j]) continue;
                    if (char.ToLowerInvariant(s1[i]) != char.ToLowerInvariant(s2[j])) continue;
                    s1Matches[i] = true;
                    s2Matches[j] = true;
                    matches++;
                    break;
                }
            }

            if (matches == 0) return 0.0;

            double t = 0;
            int k = 0;
            for (int i = 0; i < l1; i++)
            {
                if (!s1Matches[i]) continue;
                while (!s2Matches[k]) k++;
                if (char.ToLowerInvariant(s1[i]) != char.ToLowerInvariant(s2[k])) t++;
                k++;
            }
            t /= 2.0;

            double jaro = ((double)matches / l1 + (double)matches / l2 + (matches - t) / matches) / 3.0;

            int prefix = 0;
            for (int i = 0; i < Math.Min(4, Math.Min(l1, l2)); i++)
            {
                if (char.ToLowerInvariant(s1[i]) == char.ToLowerInvariant(s2[i])) prefix++;
                else break;
            }

            return jaro + prefix * 0.1 * (1.0 - jaro);
        }
    }
}
