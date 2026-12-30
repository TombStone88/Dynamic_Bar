using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Learning.Services
{
    public sealed record RepeatedFailurePattern(string ToolName, string Message, int Count);
    public sealed record SuccessfulPattern(string ToolName, int Count);

    public sealed class LogAnalysisReport
    {
        public int TotalToolCalls { get; init; }
        public int TotalFailures { get; init; }
        public List<RepeatedFailurePattern> RepeatedFailures { get; init; } = new();
        public List<string> MisunderstoodInstructions { get; init; } = new();
        public List<string> RepeatedCorrections { get; init; } = new();
        public List<SuccessfulPattern> SuccessfulPatterns { get; init; } = new();
        public List<string> SuggestedImprovements { get; init; } = new();
    }

    /// <summary>
    /// Phase 4: Parses existing brain_trace.log and feedback_history.jsonl into structured
    /// failure/success insights without feeding raw logs into the LLM.
    /// </summary>
    public static class LogAnalyzerService
    {
        private static readonly Regex ToolLineRegex = new(
            @"Tool='(?<tool>[^']+)'\s+Args=(?<args>.*?)\s+=>\s+Success=(?<ok>True|False),\s+Msg='(?<msg>.*)'$",
            RegexOptions.Compiled);

        private static readonly Regex AsrLineRegex = new(
            @"\[ASR\]\s+Raw='(?<raw>[^']*)'\s+Normalized='(?<norm>[^']*)'\s+Confidence=(?<conf>[0-9\.]+)",
            RegexOptions.Compiled);

        public static LogAnalysisReport Analyze(string? brainTracePath = null, string? feedbackPath = null)
        {
            string traceFile = brainTracePath ?? AppPaths.BrainTraceLogPath;
            string fbFile = feedbackPath ?? AppPaths.FeedbackHistoryFilePath;

            int totalTools = 0;
            int totalFailures = 0;
            var failureCounts = new Dictionary<(string Tool, string Msg), int>();
            var successCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var lowConfAsr = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var corrections = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            if (File.Exists(traceFile))
            {
                try
                {
                    foreach (var line in File.ReadLines(traceFile).TakeLast(1500))
                    {
                        var tm = ToolLineRegex.Match(line);
                        if (tm.Success)
                        {
                            totalTools++;
                            string tool = tm.Groups["tool"].Value;
                            bool ok = string.Equals(tm.Groups["ok"].Value, "True", StringComparison.OrdinalIgnoreCase);
                            string msg = tm.Groups["msg"].Value;

                            if (ok)
                            {
                                successCounts.TryGetValue(tool, out int c);
                                successCounts[tool] = c + 1;
                            }
                            else
                            {
                                totalFailures++;
                                var key = (tool, msg.Length > 100 ? msg[..100] : msg);
                                failureCounts.TryGetValue(key, out int c);
                                failureCounts[key] = c + 1;
                            }
                            continue;
                        }

                        var am = AsrLineRegex.Match(line);
                        if (am.Success && double.TryParse(am.Groups["conf"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double conf))
                        {
                            string raw = am.Groups["raw"].Value.Trim();
                            if (conf < 0.40 && !string.IsNullOrEmpty(raw))
                            {
                                lowConfAsr.TryGetValue(raw, out int c);
                                lowConfAsr[raw] = c + 1;
                            }
                        }
                    }
                }
                catch { }
            }

            if (File.Exists(fbFile))
            {
                try
                {
                    var fbSvc = new FeedbackLearningService(fbFile, LongTermMemoryService.Instance);
                    foreach (var rec in fbSvc.GetRecentRecords(200))
                    {
                        if (!string.IsNullOrWhiteSpace(rec.UserCorrection))
                        {
                            corrections.TryGetValue(rec.UserCorrection!, out int c);
                            corrections[rec.UserCorrection!] = c + 1;
                        }
                    }
                }
                catch { }
            }

            var repeatedFailures = failureCounts
                .OrderByDescending(kv => kv.Value)
                .Take(10)
                .Select(kv => new RepeatedFailurePattern(kv.Key.Tool, LearningSafetyGuard.RedactSensitiveData(kv.Key.Msg), kv.Value))
                .ToList();

            var successful = successCounts
                .OrderByDescending(kv => kv.Value)
                .Take(10)
                .Select(kv => new SuccessfulPattern(kv.Key, kv.Value))
                .ToList();

            var misunderstood = lowConfAsr
                .OrderByDescending(kv => kv.Value)
                .Take(10)
                .Select(kv => LearningSafetyGuard.RedactSensitiveData(kv.Key))
                .ToList();

            var repeatedCorrections = corrections
                .OrderByDescending(kv => kv.Value)
                .Take(10)
                .Select(kv => LearningSafetyGuard.RedactSensitiveData(kv.Key))
                .ToList();

            var suggestions = new List<string>();
            foreach (var rf in repeatedFailures.Where(r => r.Count >= 2))
            {
                suggestions.Add($"Investigate repeated '{rf.ToolName}' failure ({rf.Count}x): {rf.Message}");
            }
            if (misunderstood.Count > 0)
            {
                suggestions.Add($"Low-confidence ASR phrases detected ({misunderstood.Count}); consider Whisper hotwords or phonetic tuning.");
            }

            return new LogAnalysisReport
            {
                TotalToolCalls = totalTools,
                TotalFailures = totalFailures,
                RepeatedFailures = repeatedFailures,
                MisunderstoodInstructions = misunderstood,
                RepeatedCorrections = repeatedCorrections,
                SuccessfulPatterns = successful,
                SuggestedImprovements = suggestions
            };
        }
    }
}
