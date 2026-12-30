using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Learning.Services
{
    /// <summary>
    /// Thread-safe persistent User Profile manager.
    /// Strictly distinguishes explicitly provided user rules from inferred usage statistics.
    /// </summary>
    public sealed class UserProfileService
    {
        private static readonly Lazy<UserProfileService> _lazy = new(() => new UserProfileService());
        public static UserProfileService Instance => _lazy.Value;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private readonly string _profileFilePath;
        private readonly object _lock = new();
        private UserProfile _profile;

        private UserProfileService()
            : this(AppPaths.UserProfileFilePath)
        {
        }

        public UserProfileService(string profileFilePath)
        {
            _profileFilePath = profileFilePath;
            EnsureDirectory();
            _profile = LoadInternal();
        }

        public UserProfile GetSnapshot()
        {
            lock (_lock)
            {
                string json = JsonSerializer.Serialize(_profile, JsonOptions);
                return JsonSerializer.Deserialize<UserProfile>(json, JsonOptions) ?? new UserProfile();
            }
        }

        public void Update(Action<UserProfile> mutator)
        {
            if (mutator == null) return;
            lock (_lock)
            {
                mutator(_profile);
                _profile.UpdatedUtc = DateTime.UtcNow;
                SaveInternal();
            }
        }

        public bool AddExplicitInstruction(string rule)
        {
            if (string.IsNullOrWhiteSpace(rule)) return false;
            string clean = LearningSafetyGuard.RedactSensitiveData(rule.Trim());

            lock (_lock)
            {
                if (_profile.ExplicitInstructions.Any(i =>
                    string.Equals(i.Rule, clean, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                _profile.ExplicitInstructions.Add(new ProfileInstruction
                {
                    Rule = clean,
                    IsExplicit = true,
                    CreatedUtc = DateTime.UtcNow
                });
                _profile.UpdatedUtc = DateTime.UtcNow;
                SaveInternal();
                return true;
            }
        }

        public bool RemoveExplicitInstruction(string idOrRule)
        {
            if (string.IsNullOrWhiteSpace(idOrRule)) return false;
            string target = idOrRule.Trim();

            lock (_lock)
            {
                int removed = _profile.ExplicitInstructions.RemoveAll(i =>
                    string.Equals(i.Id, target, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(i.Rule, target, StringComparison.OrdinalIgnoreCase));

                if (removed > 0)
                {
                    _profile.UpdatedUtc = DateTime.UtcNow;
                    SaveInternal();
                    return true;
                }
                return false;
            }
        }

        public void SetPreferredBrowser(string browserName, bool isExplicit)
        {
            if (string.IsNullOrWhiteSpace(browserName)) return;
            string clean = browserName.Trim();

            lock (_lock)
            {
                // Inferred updates must never overwrite an explicit user browser choice.
                if (!isExplicit && _profile.Execution.PreferredBrowserIsExplicit)
                {
                    return;
                }

                _profile.Execution.PreferredBrowser = clean;
                _profile.Execution.PreferredBrowserIsExplicit = isExplicit;
                _profile.UpdatedUtc = DateTime.UtcNow;
                SaveInternal();
            }
        }

        public void RecordInferredAppUsage(string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return;
            string clean = appName.Trim();

            lock (_lock)
            {
                var existing = _profile.FrequentlyUsedApps.FirstOrDefault(a =>
                    string.Equals(a.AppName, clean, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.LaunchCount++;
                    existing.LastUsedUtc = DateTime.UtcNow;
                    existing.Confidence = Math.Min(0.95, 0.30 + (existing.LaunchCount * 0.10));
                }
                else
                {
                    _profile.FrequentlyUsedApps.Add(new FrequentAppStat
                    {
                        AppName = clean,
                        LaunchCount = 1,
                        LastUsedUtc = DateTime.UtcNow,
                        IsExplicit = false,
                        Confidence = 0.30
                    });
                }

                _profile.UpdatedUtc = DateTime.UtcNow;
                SaveInternal();
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _profile = new UserProfile();
                SaveInternal();
            }
        }

        /// <summary>
        /// Builds a compact, token-budgeted profile summary for LLM context injection.
        /// Explicitly separates confirmed user instructions from inferred patterns.
        /// </summary>
        public string BuildPromptSummary(int maxChars = 450)
        {
            lock (_lock)
            {
                var sb = new StringBuilder();
                sb.Append($"Style: {_profile.Communication.ResponseStyle}");

                if (!string.IsNullOrWhiteSpace(_profile.Execution.PreferredBrowser))
                {
                    string tag = _profile.Execution.PreferredBrowserIsExplicit ? "explicit" : "inferred";
                    sb.Append($"; PreferredBrowser({tag}): {_profile.Execution.PreferredBrowser}");
                }

                var safeInstructions = _profile.ExplicitInstructions
                    .Where(i => LearningSafetyGuard.IsSafeForPromptInjection(i.Rule))
                    .Take(5)
                    .ToList();

                if (safeInstructions.Count > 0)
                {
                    sb.Append("\nExplicit user rules:");
                    foreach (var instr in safeInstructions)
                    {
                        string line = $"\n- {LearningSafetyGuard.RedactSensitiveData(instr.Rule)}";
                        if (sb.Length + line.Length > maxChars) break;
                        sb.Append(line);
                    }
                }

                var topApps = _profile.FrequentlyUsedApps
                    .OrderByDescending(a => a.LaunchCount)
                    .Take(4)
                    .Select(a => $"{a.AppName}({a.LaunchCount})")
                    .ToList();

                if (topApps.Count > 0 && sb.Length + 30 < maxChars)
                {
                    string appsLine = $"\nInferred frequent apps: {string.Join(", ", topApps)}";
                    if (sb.Length + appsLine.Length <= maxChars)
                    {
                        sb.Append(appsLine);
                    }
                }

                return sb.ToString();
            }
        }

        private void EnsureDirectory()
        {
            try
            {
                string? dir = Path.GetDirectoryName(_profileFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch { }
        }

        private UserProfile LoadInternal()
        {
            try
            {
                if (File.Exists(_profileFilePath))
                {
                    string json = File.ReadAllText(_profileFilePath);
                    var loaded = JsonSerializer.Deserialize<UserProfile>(json, JsonOptions);
                    if (loaded != null) return loaded;
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("UserProfileService", $"Failed to load user profile: {ex.Message}");
            }

            return new UserProfile();
        }

        private void SaveInternal()
        {
            try
            {
                EnsureDirectory();
                string json = JsonSerializer.Serialize(_profile, JsonOptions);
                File.WriteAllText(_profileFilePath, json);
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("UserProfileService", $"Failed to save user profile: {ex.Message}");
            }
        }
    }
}
