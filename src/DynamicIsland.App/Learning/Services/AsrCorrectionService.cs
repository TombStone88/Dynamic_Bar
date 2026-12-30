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
    public sealed class AsrCorrectionRule
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string WrongPhrase { get; set; } = string.Empty;
        public string CorrectPhrase { get; set; } = string.Empty;
        public List<string> ContextKeywords { get; set; } = new();
        public bool RequireContext { get; set; } = true;
        public bool IsVerified { get; set; } = true;
        public int AppliedCount { get; set; }
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed record AsrCorrectionResult(
        string RawTranscript,
        string CorrectedTranscript,
        bool WasCorrected,
        IReadOnlyList<string> AppliedRuleIds
    );

    /// <summary>
    /// Lightweight, local-only ASR post-correction layer between STT transcription and BuddyBrain.
    /// Applies verified, context-guarded word/phrase replacements without altering Faster-Whisper
    /// or exporting personal corrections into Qwen model training.
    /// </summary>
    public sealed class AsrCorrectionService
    {
        private static readonly Lazy<AsrCorrectionService> _lazy = new(() => new AsrCorrectionService());
        public static AsrCorrectionService Instance => _lazy.Value;

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private static readonly Regex WordRegex = new(@"[a-zA-Z0-9']+", RegexOptions.Compiled);
        private static readonly Regex InsteadOfRegex = new(
            @"^(?:i\s+(?:said|meant)\s+)?(?<correct>[a-zA-Z0-9'\-\s]{1,30}?)\s+instead\s+of\s+(?<wrong>[a-zA-Z0-9'\-\s]{1,30})$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "a", "an", "is", "are", "was", "were", "my", "your", "i", "you", "me", "to", "for", "and", "or",
            "in", "on", "at", "can", "could", "please", "said", "meant", "u", "ur"
        };

        private readonly string _filePath;
        private readonly object _lock = new();
        private List<AsrCorrectionRule> _rules;

        private AsrCorrectionService()
            : this(AppPaths.AsrCorrectionsFilePath)
        {
            try
            {
                SyncFromFeedbackRecords(FeedbackLearningService.Instance.GetRecentRecords(500));
            }
            catch { }
        }

        public AsrCorrectionService(string filePath)
        {
            _filePath = filePath;
            EnsureDirectory();
            _rules = LoadInternal();
        }

        public IReadOnlyList<AsrCorrectionRule> GetAllRules()
        {
            lock (_lock)
            {
                return _rules.Select(CloneRule).ToList();
            }
        }

        public AsrCorrectionRule? AddOrUpdateRule(
            string wrongPhrase,
            string correctPhrase,
            IEnumerable<string>? contextKeywords = null,
            bool requireContext = true,
            bool isVerified = true)
        {
            if (string.IsNullOrWhiteSpace(wrongPhrase) || string.IsNullOrWhiteSpace(correctPhrase))
                return null;

            string wrong = wrongPhrase.Trim().ToLowerInvariant();
            string correct = correctPhrase.Trim();
            if (string.Equals(wrong, correct, StringComparison.OrdinalIgnoreCase))
                return null;

            if (LearningSafetyGuard.ContainsSensitiveData(wrong) ||
                LearningSafetyGuard.ContainsSensitiveData(correct) ||
                !LearningSafetyGuard.IsSafeForPromptInjection(correct))
            {
                return null;
            }

            var ctxList = (contextKeywords ?? Array.Empty<string>())
                .Where(k => !string.IsNullOrWhiteSpace(k) && k.Trim().Length >= 2)
                .Select(k => k.Trim().ToLowerInvariant())
                .Where(k => !string.Equals(k, wrong, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToList();

            lock (_lock)
            {
                var existing = _rules.FirstOrDefault(r =>
                    string.Equals(r.WrongPhrase, wrong, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.CorrectPhrase, correct, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.ContextKeywords = existing.ContextKeywords
                        .Concat(ctxList)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(6)
                        .ToList();
                    existing.RequireContext = requireContext;
                    existing.IsVerified = existing.IsVerified || isVerified;
                    existing.LastUsedUtc = DateTime.UtcNow;
                    SaveInternal();
                    return CloneRule(existing);
                }

                var rule = new AsrCorrectionRule
                {
                    WrongPhrase = wrong,
                    CorrectPhrase = correct,
                    ContextKeywords = ctxList,
                    RequireContext = requireContext,
                    IsVerified = isVerified
                };
                _rules.Add(rule);
                SaveInternal();
                return CloneRule(rule);
            }
        }

        public bool DeleteRule(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            lock (_lock)
            {
                int removed = _rules.RemoveAll(r => string.Equals(r.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                {
                    SaveInternal();
                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Applies verified, context-guarded ASR corrections to a transcript while preserving
        /// the original raw transcript for diagnostics.
        /// </summary>
        public AsrCorrectionResult ApplyCorrections(string? transcript)
        {
            if (string.IsNullOrWhiteSpace(transcript))
            {
                return new AsrCorrectionResult(transcript ?? string.Empty, transcript ?? string.Empty, false, Array.Empty<string>());
            }

            string raw = transcript;
            string working = transcript;
            var appliedIds = new List<string>();
            var transcriptTokens = WordRegex.Matches(transcript.ToLowerInvariant())
                .Select(m => m.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            lock (_lock)
            {
                bool modifiedAny = false;
                foreach (var rule in _rules.Where(r => r.IsVerified && !string.IsNullOrWhiteSpace(r.WrongPhrase)))
                {
                    if (rule.RequireContext && rule.ContextKeywords.Count > 0)
                    {
                        bool hasContext = rule.ContextKeywords.Any(kw => transcriptTokens.Contains(kw));
                        if (!hasContext) continue;
                    }

                    string pattern = $@"\b{Regex.Escape(rule.WrongPhrase)}\b";
                    if (!Regex.IsMatch(working, pattern, RegexOptions.IgnoreCase))
                        continue;

                    string updated = Regex.Replace(working, pattern, m =>
                    {
                        string replacement = rule.CorrectPhrase;
                        if (m.Value.Length > 0 && char.IsUpper(m.Value[0]) &&
                            replacement.Length > 0 && char.IsLower(replacement[0]))
                        {
                            return char.ToUpper(replacement[0]) + replacement[1..];
                        }
                        return replacement;
                    }, RegexOptions.IgnoreCase);
                    if (!string.Equals(updated, working, StringComparison.Ordinal))
                    {
                        working = updated;
                        appliedIds.Add(rule.Id);
                        rule.AppliedCount++;
                        rule.LastUsedUtc = DateTime.UtcNow;
                        modifiedAny = true;
                    }
                }

                if (modifiedAny)
                {
                    SaveInternal();
                }
            }

            return new AsrCorrectionResult(
                raw,
                working,
                !string.Equals(raw, working, StringComparison.Ordinal),
                appliedIds);
        }

        /// <summary>
        /// Extracts a structured (wrongPhrase -> correctPhrase, contextKeywords) rule
        /// from a UI feedback correction when unambiguous.
        /// </summary>
        public bool TryRegisterFromUiCorrection(
            string originalInstruction,
            string userCorrection,
            out AsrCorrectionRule? rule)
        {
            rule = null;
            if (string.IsNullOrWhiteSpace(originalInstruction) || string.IsNullOrWhiteSpace(userCorrection))
                return false;

            string origClean = originalInstruction.Trim();
            string corrClean = userCorrection.Trim().TrimEnd('.', '!', '?');

            // 1. Explicit "X instead of Y"
            var insteadMatch = InsteadOfRegex.Match(corrClean);
            if (insteadMatch.Success)
            {
                string c = insteadMatch.Groups["correct"].Value.Trim();
                string w = insteadMatch.Groups["wrong"].Value.Trim();
                var ctx = ExtractContextWords(origClean, w);
                rule = AddOrUpdateRule(w, c, ctx, requireContext: ctx.Count > 0, isVerified: true);
                return rule != null;
            }

            var origWords = WordRegex.Matches(origClean.ToLowerInvariant()).Select(m => m.Value).ToList();
            var corrWords = WordRegex.Matches(corrClean.ToLowerInvariant()).Select(m => m.Value).ToList();
            if (origWords.Count == 0 || corrWords.Count == 0) return false;

            // 2. Single-word replacement (e.g. "nirav" for "type my name is niro")
            if (corrWords.Count == 1)
            {
                string targetWord = corrWords[0];
                if (StopWords.Contains(targetWord) || targetWord.Length < 3) return false;

                string? bestWrong = null;
                double bestScore = 0;
                foreach (var ow in origWords)
                {
                    if (StopWords.Contains(ow) || ow.Length < 3) continue;
                    double sim = InstalledAppFinderService.CalculateSimilarity(ow, targetWord);
                    if (sim > bestScore)
                    {
                        bestScore = sim;
                        bestWrong = ow;
                    }
                }

                if (bestWrong != null && bestScore >= 0.40 && !string.Equals(bestWrong, targetWord, StringComparison.OrdinalIgnoreCase))
                {
                    var ctx = ExtractContextWords(origClean, bestWrong);
                    rule = AddOrUpdateRule(bestWrong, targetWord, ctx, requireContext: ctx.Count > 0, isVerified: true);
                    return rule != null;
                }
                return false;
            }

            // 3. Phrase alignment (e.g. "i said my name is nirav" vs "type, my name is nero")
            var origContent = origWords.Where(w => !StopWords.Contains(w)).ToList();
            var corrContent = corrWords.Where(w => !StopWords.Contains(w)).ToList();

            var shared = origContent.Intersect(corrContent, StringComparer.OrdinalIgnoreCase).ToList();
            var onlyInOrig = origContent.Except(corrContent, StringComparer.OrdinalIgnoreCase).ToList();
            var onlyInCorr = corrContent.Except(origContent, StringComparer.OrdinalIgnoreCase).ToList();

            if (shared.Count >= 1 && onlyInOrig.Count >= 1 && onlyInCorr.Count == 1)
            {
                string c = onlyInCorr[0];
                string? bestWrong = null;
                double bestSim = 0;
                foreach (var ow in onlyInOrig)
                {
                    double sim = InstalledAppFinderService.CalculateSimilarity(ow, c);
                    if (sim > bestSim)
                    {
                        bestSim = sim;
                        bestWrong = ow;
                    }
                }

                if (bestWrong != null && bestSim >= 0.40)
                {
                    var ctx = shared
                        .Concat(ExtractContextWords(origClean, bestWrong))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(6)
                        .ToList();
                    rule = AddOrUpdateRule(bestWrong, c, ctx, requireContext: true, isVerified: true);
                    return rule != null;
                }
            }

            return false;
        }

        /// <summary>
        /// Backfills verified ASR correction rules from existing feedback history records
        /// that contain unambiguous user corrections.
        /// </summary>
        public int SyncFromFeedbackRecords(IEnumerable<InteractionFeedbackRecord>? records)
        {
            if (records == null) return 0;

            int added = 0;
            foreach (var record in records)
            {
                if (string.IsNullOrWhiteSpace(record.OriginalInstruction) ||
                    string.IsNullOrWhiteSpace(record.UserCorrection))
                {
                    continue;
                }

                if (TryRegisterFromUiCorrection(record.OriginalInstruction, record.UserCorrection, out var rule) && rule != null)
                {
                    added++;
                }
            }
            return added;
        }

        private static List<string> ExtractContextWords(string text, string excludedWord)
        {
            return WordRegex.Matches(text.ToLowerInvariant())
                .Select(m => m.Value)
                .Where(w => w.Length >= 3 &&
                            !StopWords.Contains(w) &&
                            !string.Equals(w, excludedWord, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();
        }

        private static AsrCorrectionRule CloneRule(AsrCorrectionRule src) => new()
        {
            Id = src.Id,
            WrongPhrase = src.WrongPhrase,
            CorrectPhrase = src.CorrectPhrase,
            ContextKeywords = new List<string>(src.ContextKeywords),
            RequireContext = src.RequireContext,
            IsVerified = src.IsVerified,
            AppliedCount = src.AppliedCount,
            CreatedUtc = src.CreatedUtc,
            LastUsedUtc = src.LastUsedUtc
        };

        private void EnsureDirectory()
        {
            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            catch { }
        }

        private List<AsrCorrectionRule> LoadInternal()
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    var loaded = JsonSerializer.Deserialize<List<AsrCorrectionRule>>(File.ReadAllText(_filePath), JsonOptions);
                    if (loaded != null) return loaded;
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("AsrCorrectionService", $"Failed to load ASR corrections: {ex.Message}");
            }
            return new List<AsrCorrectionRule>();
        }

        private void SaveInternal()
        {
            try
            {
                EnsureDirectory();
                File.WriteAllText(_filePath, JsonSerializer.Serialize(_rules, JsonOptions));
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("AsrCorrectionService", $"Failed to save ASR corrections: {ex.Message}");
            }
        }
    }
}
