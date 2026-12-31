using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DynamicIsland.App.Learning.Services
{
    public sealed record AutoCorrectionResult(
        string RawTranscript,
        string CorrectedTranscript,
        bool WasCorrected,
        bool SkippedDueToLowConfidence,
        IReadOnlyList<string> AppliedSources
    );

    /// <summary>
    /// Standalone, STT-provider-independent local auto-correction service.
    /// Combines verified personal rules from AsrCorrectionService with context-guarded
    /// common transcription fixes, while refusing to auto-rewrite low-confidence transcripts.
    /// </summary>
    public sealed class AutoCorrectionService
    {
        public const double DefaultMinimumConfidence = 0.45;

        private static readonly Lazy<AutoCorrectionService> _lazy = new(() => new AutoCorrectionService(AsrCorrectionService.Instance));
        public static AutoCorrectionService Instance => _lazy.Value;

        private sealed record CommonMistakeRule(
            string WrongPhrase,
            string CorrectPhrase,
            string[] RequiredContextTokens);

        private static readonly IReadOnlyList<CommonMistakeRule> CommonRules = new[]
        {
            new CommonMistakeRule("not bad", "notepad", new[] { "open", "launch", "start", "close", "switch" }),
            new CommonMistakeRule("not paid", "notepad", new[] { "open", "launch", "start", "close", "switch" }),
            new CommonMistakeRule("not pad", "notepad", new[] { "open", "launch", "start", "close", "switch" }),
            new CommonMistakeRule("knot pad", "notepad", new[] { "open", "launch", "start", "close", "switch" }),
            new CommonMistakeRule("you tube", "youtube", new[] { "open", "search", "play", "find", "watch" }),
            new CommonMistakeRule("u tube", "youtube", new[] { "open", "search", "play", "find", "watch" }),
            new CommonMistakeRule("vs code", "vscode", new[] { "open", "launch", "start", "close", "switch" })
        };

        private static readonly Regex WordRegex = new(@"[a-zA-Z0-9']+", RegexOptions.Compiled);

        private readonly AsrCorrectionService _asrCorrectionService;

        public AutoCorrectionService(AsrCorrectionService? asrCorrectionService = null)
        {
            _asrCorrectionService = asrCorrectionService ?? AsrCorrectionService.Instance;
        }

        public AutoCorrectionResult Correct(
            string? transcript,
            double confidence = 1.0,
            double minimumConfidence = DefaultMinimumConfidence,
            bool useCommonRules = true)
        {
            string raw = transcript ?? string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new AutoCorrectionResult(raw, raw, false, false, Array.Empty<string>());
            }

            // Never automatically alter commands when ASR confidence is low
            if (confidence < minimumConfidence)
            {
                return new AutoCorrectionResult(raw, raw, false, true, Array.Empty<string>());
            }

            string working = raw;
            var sources = new List<string>();

            // 1. Apply verified personal rules via AsrCorrectionService
            var personal = _asrCorrectionService.ApplyCorrections(working);
            if (personal.WasCorrected)
            {
                working = personal.CorrectedTranscript;
                foreach (var id in personal.AppliedRuleIds)
                {
                    sources.Add($"personal:{id}");
                }
            }

            // 2. Apply context-guarded common transcription fixes
            if (useCommonRules)
            {
                var tokens = WordRegex.Matches(working.ToLowerInvariant())
                    .Select(m => m.Value)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var rule in CommonRules)
                {
                    if (rule.RequiredContextTokens.Length > 0 &&
                        !rule.RequiredContextTokens.Any(ctx => tokens.Contains(ctx)))
                    {
                        continue;
                    }

                    string pattern = $@"\b{Regex.Escape(rule.WrongPhrase)}\b";
                    if (!Regex.IsMatch(working, pattern, RegexOptions.IgnoreCase))
                        continue;

                    string updated = Regex.Replace(working, pattern, rule.CorrectPhrase, RegexOptions.IgnoreCase);
                    if (!string.Equals(updated, working, StringComparison.Ordinal))
                    {
                        working = updated;
                        sources.Add($"common:{rule.WrongPhrase}");
                    }
                }
            }

            return new AutoCorrectionResult(
                RawTranscript: raw,
                CorrectedTranscript: working,
                WasCorrected: !string.Equals(raw, working, StringComparison.Ordinal),
                SkippedDueToLowConfidence: false,
                AppliedSources: sources);
        }
    }
}
