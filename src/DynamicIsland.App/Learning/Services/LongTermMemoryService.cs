using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Learning.Services
{
    /// <summary>
    /// Persistent Long-Term Memory store with deduplication, outdated-info updates,
    /// confidence scoring, relevance-ranked top-K retrieval, and inspect/edit/delete support.
    /// </summary>
    public sealed class LongTermMemoryService
    {
        private static readonly Lazy<LongTermMemoryService> _lazy = new(() => new LongTermMemoryService());
        public static LongTermMemoryService Instance => _lazy.Value;

        private const int MaxMemories = 200;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private static readonly Regex TokenSplitRegex = new(@"[^a-z0-9]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly string _memoriesFilePath;
        private readonly object _lock = new();
        private List<MemoryEntry> _memories;

        private LongTermMemoryService()
            : this(AppPaths.MemoriesFilePath)
        {
        }

        public LongTermMemoryService(string memoriesFilePath)
        {
            _memoriesFilePath = memoriesFilePath;
            EnsureDirectory();
            _memories = LoadInternal();
        }

        public IReadOnlyList<MemoryEntry> GetAll()
        {
            lock (_lock)
            {
                string json = JsonSerializer.Serialize(_memories, JsonOptions);
                return JsonSerializer.Deserialize<List<MemoryEntry>>(json, JsonOptions) ?? new List<MemoryEntry>();
            }
        }

        /// <summary>
        /// Inserts a new memory or updates an existing matching memory (by Key or identical Category+Content)
        /// so outdated preferences are replaced instead of duplicated.
        /// </summary>
        public MemoryEntry UpsertMemory(
            MemoryCategory category,
            string content,
            IEnumerable<string>? triggerKeywords = null,
            string? key = null,
            double confidence = 0.65,
            bool isVerified = false)
        {
            if (string.IsNullOrWhiteSpace(content))
                throw new ArgumentException("Memory content cannot be empty.", nameof(content));

            string cleanContent = LearningSafetyGuard.RedactSensitiveData(content.Trim());
            if (cleanContent.Length > 320)
                cleanContent = cleanContent[..320];

            string cleanKey = (key ?? string.Empty).Trim().ToLowerInvariant();
            double clampedConf = Math.Clamp(confidence, 0.0, 1.0);
            var keywords = (triggerKeywords ?? Array.Empty<string>())
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim().ToLowerInvariant())
                .Distinct()
                .Take(12)
                .ToList();

            lock (_lock)
            {
                MemoryEntry? existing = null;
                if (!string.IsNullOrEmpty(cleanKey))
                {
                    existing = _memories.FirstOrDefault(m =>
                        m.Category == category &&
                        string.Equals(m.Key, cleanKey, StringComparison.OrdinalIgnoreCase));
                }

                existing ??= _memories.FirstOrDefault(m =>
                    m.Category == category &&
                    string.Equals(m.Content, cleanContent, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.Content = cleanContent;
                    if (keywords.Count > 0)
                    {
                        existing.TriggerKeywords = existing.TriggerKeywords
                            .Concat(keywords)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Take(12)
                            .ToList();
                    }
                    existing.Confidence = Math.Max(existing.Confidence, clampedConf);
                    existing.IsVerified = existing.IsVerified || isVerified;
                    existing.UseCount++;
                    existing.LastUsedUtc = DateTime.UtcNow;
                    SaveInternal();
                    return CloneEntry(existing);
                }

                var entry = new MemoryEntry
                {
                    Category = category,
                    Key = cleanKey,
                    Content = cleanContent,
                    TriggerKeywords = keywords,
                    Confidence = clampedConf,
                    IsVerified = isVerified,
                    UseCount = 1,
                    CreatedUtc = DateTime.UtcNow,
                    LastUsedUtc = DateTime.UtcNow
                };

                _memories.Add(entry);
                EnforceCapacityLocked();
                SaveInternal();
                return CloneEntry(entry);
            }
        }

        /// <summary>
        /// Retrieves only the most relevant memories for the given user request.
        /// </summary>
        public IReadOnlyList<MemoryEntry> RetrieveRelevant(string query, int maxResults = 5, double minConfidence = 0.35)
        {
            if (string.IsNullOrWhiteSpace(query) || maxResults <= 0)
                return Array.Empty<MemoryEntry>();

            var queryTokens = Tokenize(query);
            if (queryTokens.Count == 0)
                return Array.Empty<MemoryEntry>();

            lock (_lock)
            {
                var scored = new List<(MemoryEntry Entry, double Score)>();
                foreach (var mem in _memories)
                {
                    if (mem.Confidence < minConfidence) continue;

                    double overlap = ComputeRelevanceScore(queryTokens, mem);
                    if (overlap <= 0.0) continue;

                    double verifiedBoost = mem.IsVerified ? 0.25 : 0.0;
                    double totalScore = (overlap * 0.65) + (mem.Confidence * 0.25) + verifiedBoost;
                    scored.Add((mem, totalScore));
                }

                return scored
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.Entry.LastUsedUtc)
                    .Take(maxResults)
                    .Select(x => CloneEntry(x.Entry))
                    .ToList();
            }
        }

        public bool UpdateMemory(string id, string newContent, double? confidence = null, bool? isVerified = null)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(newContent))
                return false;

            lock (_lock)
            {
                var mem = _memories.FirstOrDefault(m => string.Equals(m.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
                if (mem == null) return false;

                mem.Content = LearningSafetyGuard.RedactSensitiveData(newContent.Trim());
                if (confidence.HasValue) mem.Confidence = Math.Clamp(confidence.Value, 0.0, 1.0);
                if (isVerified.HasValue) mem.IsVerified = isVerified.Value;
                mem.LastUsedUtc = DateTime.UtcNow;
                SaveInternal();
                return true;
            }
        }

        public bool DeleteMemory(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;

            lock (_lock)
            {
                int removed = _memories.RemoveAll(m => string.Equals(m.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                {
                    SaveInternal();
                    return true;
                }
                return false;
            }
        }

        public void ClearAll()
        {
            lock (_lock)
            {
                _memories.Clear();
                SaveInternal();
            }
        }

        private static double ComputeRelevanceScore(HashSet<string> queryTokens, MemoryEntry mem)
        {
            int hits = 0;
            foreach (var kw in mem.TriggerKeywords)
            {
                if (queryTokens.Contains(kw)) hits += 2;
            }

            var contentTokens = Tokenize(mem.Content);
            foreach (var qt in queryTokens)
            {
                if (qt.Length >= 3 && contentTokens.Contains(qt))
                {
                    hits++;
                }
            }

            if (hits == 0) return 0.0;
            return Math.Min(1.0, hits / (double)Math.Max(2, queryTokens.Count));
        }

        private static HashSet<string> Tokenize(string text)
        {
            return TokenSplitRegex.Split(text.ToLowerInvariant())
                .Where(t => t.Length >= 2)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private void EnforceCapacityLocked()
        {
            while (_memories.Count > MaxMemories)
            {
                var victim = _memories
                    .OrderBy(m => m.IsVerified ? 1 : 0)
                    .ThenBy(m => m.Confidence)
                    .ThenBy(m => m.LastUsedUtc)
                    .First();
                _memories.Remove(victim);
            }
        }

        private static MemoryEntry CloneEntry(MemoryEntry src) => new()
        {
            Id = src.Id,
            Category = src.Category,
            Key = src.Key,
            Content = src.Content,
            TriggerKeywords = new List<string>(src.TriggerKeywords),
            Confidence = src.Confidence,
            UseCount = src.UseCount,
            IsVerified = src.IsVerified,
            CreatedUtc = src.CreatedUtc,
            LastUsedUtc = src.LastUsedUtc
        };

        private void EnsureDirectory()
        {
            try
            {
                string? dir = Path.GetDirectoryName(_memoriesFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch { }
        }

        private List<MemoryEntry> LoadInternal()
        {
            try
            {
                if (File.Exists(_memoriesFilePath))
                {
                    string json = File.ReadAllText(_memoriesFilePath);
                    var loaded = JsonSerializer.Deserialize<List<MemoryEntry>>(json, JsonOptions);
                    if (loaded != null) return loaded;
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("LongTermMemoryService", $"Failed to load memories: {ex.Message}");
            }

            return new List<MemoryEntry>();
        }

        private void SaveInternal()
        {
            try
            {
                EnsureDirectory();
                string json = JsonSerializer.Serialize(_memories, JsonOptions);
                File.WriteAllText(_memoriesFilePath, json);
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("LongTermMemoryService", $"Failed to save memories: {ex.Message}");
            }
        }
    }
}
