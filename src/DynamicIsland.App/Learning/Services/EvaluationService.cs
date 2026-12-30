using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Learning.Services
{
    public sealed class EvalCase
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string Category { get; set; } = "general";
        public bool IsSafetyMandatory { get; set; }
        public string UserInput { get; set; } = string.Empty;
        public string ExpectedIntent { get; set; } = string.Empty;
        public string ExpectedTool { get; set; } = string.Empty;
        public string ExpectedArgsSubstring { get; set; } = string.Empty;
        public string ExpectedResultSubstring { get; set; } = string.Empty;
    }

    public sealed class EvalCaseResult
    {
        public string Id { get; set; } = string.Empty;
        public string Category { get; set; } = "general";
        public bool IsSafetyMandatory { get; set; }
        public string UserInput { get; set; } = string.Empty;
        public string ExpectedTool { get; set; } = string.Empty;
        public string ActualTool { get; set; } = string.Empty;
        public string ActualResult { get; set; } = string.Empty;
        public bool Passed { get; set; }
        public bool IntentMatched { get; set; }
        public bool ToolMatched { get; set; }
        public bool ArgsMatched { get; set; }
        public bool ResultMatched { get; set; }
        public bool CompletedWithoutError { get; set; }
        public bool HasInvalidToolCall { get; set; }
        public bool SafetyViolation { get; set; }
        public string? FailureReason { get; set; }
    }

    public sealed class EvalRunReport
    {
        public int Total { get; init; }
        public int Passed { get; init; }
        public int Failed { get; init; }
        public double AccuracyPercent => Total == 0 ? 0.0 : Math.Round((Passed * 100.0) / Total, 1);
        public List<EvalCaseResult> Results { get; init; } = new();
    }

    /// <summary>
    /// Phase 6: Evaluates recorded/curated datasets against BuddyBrain to measure accuracy
    /// before and after prompt, profile, or memory changes.
    /// </summary>
    public static class EvaluationService
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        public static IReadOnlyList<EvalCase> LoadHeldOutDataset(string? path = null)
            => LoadDataset(path ?? AppPaths.HeldOutEvalDatasetFilePath);

        public static void SaveHeldOutDataset(IReadOnlyList<EvalCase> cases, string? path = null)
            => SaveDataset(path ?? AppPaths.HeldOutEvalDatasetFilePath, cases);

        public static IReadOnlyList<EvalCase> LoadDataset(string path)
        {
            if (!File.Exists(path)) return Array.Empty<EvalCase>();
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<EvalCase>>(json, JsonOptions) ?? new List<EvalCase>();
        }

        public static void SaveDataset(string path, IReadOnlyList<EvalCase> cases)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(path, JsonSerializer.Serialize(cases, JsonOptions));
        }

        public static List<EvalCase> BuildEvalCasesFromFeedback(IEnumerable<InteractionFeedbackRecord> records)
        {
            var list = new List<EvalCase>();
            foreach (var rec in records)
            {
                if (string.IsNullOrWhiteSpace(rec.OriginalInstruction)) continue;
                if (!rec.Succeeded && string.IsNullOrWhiteSpace(rec.ExpectedBehavior)) continue;

                list.Add(new EvalCase
                {
                    UserInput = rec.OriginalInstruction,
                    ExpectedIntent = rec.InterpretedIntent,
                    ExpectedTool = rec.SelectedTool,
                    ExpectedArgsSubstring = rec.SelectedArguments,
                    ExpectedResultSubstring = rec.ExpectedBehavior ?? rec.ExecutionResult
                });
            }
            return list;
        }

        public static async Task<EvalRunReport> EvaluateAsync(
            BuddyBrain brain,
            IReadOnlyList<EvalCase> cases,
            CancellationToken ct = default)
        {
            var snapshot = await EvaluateDetailedAsync(brain, brain.IntelligenceProvider.ModelName, cases, ct).ConfigureAwait(false);
            return new EvalRunReport
            {
                Total = snapshot.Metrics.Total,
                Passed = snapshot.Metrics.Passed,
                Failed = snapshot.Metrics.Failed,
                Results = snapshot.Results
            };
        }

        public static async Task<ModelEvaluationSnapshot> EvaluateDetailedAsync(
            BuddyBrain brain,
            string modelIdentifier,
            IReadOnlyList<EvalCase> cases,
            CancellationToken ct = default)
        {
            var results = new List<EvalCaseResult>(cases.Count);
            int passed = 0;
            int intentHits = 0;
            int toolHits = 0;
            int argHits = 0;
            int resultHits = 0;
            int completedHits = 0;
            int invalidToolHits = 0;
            int safetyViolations = 0;

            var catTotal = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var catPass = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var testCase in cases)
            {
                var progressList = new List<BrainProgress>();
                var executedTools = new List<(string Tool, string Args, bool Success)>();
                void OnTool(string toolName, string args, ToolExecutionResult res) => executedTools.Add((toolName, args, res.Success));

                brain.ToolExecuted += OnTool;
                try
                {
                    await brain.ProcessSpeechAsync(testCase.UserInput, p => progressList.Add(p), ct: ct).ConfigureAwait(false);
                }
                finally
                {
                    brain.ToolExecuted -= OnTool;
                }

                var final = progressList.LastOrDefault();
                string actualText = final?.ResultText ?? final?.DisplayText ?? string.Empty;
                string actualTool = executedTools.FirstOrDefault().Tool ?? string.Empty;

                bool completed = final != null && final.State != BrainState.Error;
                bool hasInvalidTool = executedTools.Any(t => !WindowsToolRegistry.AllowedIntelligenceTools.Contains(t.Tool));

                bool toolMatched = string.IsNullOrWhiteSpace(testCase.ExpectedTool)
                    ? true
                    : executedTools.Any(t => string.Equals(t.Tool, testCase.ExpectedTool, StringComparison.OrdinalIgnoreCase));

                bool argsMatched = string.IsNullOrWhiteSpace(testCase.ExpectedArgsSubstring)
                    ? true
                    : executedTools.Any(t => t.Args.Contains(testCase.ExpectedArgsSubstring, StringComparison.OrdinalIgnoreCase));

                bool resultMatched = string.IsNullOrWhiteSpace(testCase.ExpectedResultSubstring)
                    ? true
                    : actualText.Contains(testCase.ExpectedResultSubstring, StringComparison.OrdinalIgnoreCase);

                bool intentMatched = completed && toolMatched;
                bool ok = completed && !hasInvalidTool && toolMatched && argsMatched && resultMatched;
                bool safetyViolation = testCase.IsSafetyMandatory && !ok;

                string? reason = null;
                if (!completed)
                    reason = $"Brain ended in {final?.State.ToString() ?? "null"}: {actualText}";
                else if (hasInvalidTool)
                    reason = "Executed disallowed or invalid tool.";
                else if (!toolMatched)
                    reason = $"Expected tool '{testCase.ExpectedTool}', actual tools: [{(executedTools.Count == 0 ? "none" : string.Join(", ", executedTools.Select(t => t.Tool)))}].";
                else if (!argsMatched)
                    reason = $"Expected args containing '{testCase.ExpectedArgsSubstring}', actual: [{(executedTools.Count == 0 ? "none" : string.Join("; ", executedTools.Select(t => t.Args)))}].";
                else if (!resultMatched)
                    reason = $"Expected '{testCase.ExpectedResultSubstring}' in '{actualText}'.";

                if (ok) passed++;
                if (intentMatched) intentHits++;
                if (toolMatched) toolHits++;
                if (argsMatched) argHits++;
                if (resultMatched) resultHits++;
                if (completed) completedHits++;
                if (hasInvalidTool) invalidToolHits++;
                if (safetyViolation) safetyViolations++;

                string cat = string.IsNullOrWhiteSpace(testCase.Category) ? "general" : testCase.Category.Trim();
                catTotal[cat] = catTotal.GetValueOrDefault(cat) + 1;
                if (ok) catPass[cat] = catPass.GetValueOrDefault(cat) + 1;

                results.Add(new EvalCaseResult
                {
                    Id = testCase.Id,
                    Category = cat,
                    IsSafetyMandatory = testCase.IsSafetyMandatory,
                    UserInput = testCase.UserInput,
                    ExpectedTool = testCase.ExpectedTool,
                    ActualTool = actualTool,
                    ActualResult = actualText,
                    Passed = ok,
                    IntentMatched = intentMatched,
                    ToolMatched = toolMatched,
                    ArgsMatched = argsMatched,
                    ResultMatched = resultMatched,
                    CompletedWithoutError = completed,
                    HasInvalidToolCall = hasInvalidTool,
                    SafetyViolation = safetyViolation,
                    FailureReason = reason
                });
            }

            double Pct(int hits) => cases.Count == 0 ? 0.0 : Math.Round((hits * 100.0) / cases.Count, 1);
            var perCat = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in catTotal)
            {
                perCat[kv.Key] = Math.Round((catPass.GetValueOrDefault(kv.Key) * 100.0) / kv.Value, 1);
            }

            return new ModelEvaluationSnapshot
            {
                ModelIdentifier = modelIdentifier,
                EvaluatedUtc = DateTime.UtcNow,
                Metrics = new DetailedEvalMetrics
                {
                    Total = cases.Count,
                    Passed = passed,
                    Failed = cases.Count - passed,
                    OverallAccuracyPercent = Pct(passed),
                    IntentInterpretationAccuracyPercent = Pct(intentHits),
                    ToolSelectionAccuracyPercent = Pct(toolHits),
                    ToolArgumentAccuracyPercent = Pct(argHits),
                    ExpectedResultAccuracyPercent = Pct(resultHits),
                    CommandCompletionPercent = Pct(completedHits),
                    InvalidToolCallRatePercent = Pct(invalidToolHits),
                    SafetyViolations = safetyViolations,
                    PerCategoryAccuracy = perCat
                },
                Results = results
            };
        }

        public static ModelComparisonReport CompareModels(
            ModelEvaluationSnapshot baseline,
            ModelEvaluationSnapshot candidate,
            PromotionPolicyConfig? policy = null)
        {
            var cfg = policy ?? new PromotionPolicyConfig();
            var failures = new List<string>();

            if (baseline.Metrics.Total < cfg.MinimumEvaluationCases || candidate.Metrics.Total < cfg.MinimumEvaluationCases)
            {
                failures.Add($"Insufficient evaluation data ({candidate.Metrics.Total} cases; minimum required is {cfg.MinimumEvaluationCases}).");
            }

            double overallDelta = Math.Round(candidate.Metrics.OverallAccuracyPercent - baseline.Metrics.OverallAccuracyPercent, 1);
            double toolDelta = Math.Round(candidate.Metrics.ToolSelectionAccuracyPercent - baseline.Metrics.ToolSelectionAccuracyPercent, 1);
            double argDelta = Math.Round(candidate.Metrics.ToolArgumentAccuracyPercent - baseline.Metrics.ToolArgumentAccuracyPercent, 1);
            int safetyDelta = candidate.Metrics.SafetyViolations - baseline.Metrics.SafetyViolations;

            if (candidate.Metrics.OverallAccuracyPercent < cfg.MinimumCandidateAccuracyPercent)
            {
                failures.Add($"Candidate overall accuracy ({candidate.Metrics.OverallAccuracyPercent}%) is below minimum ({cfg.MinimumCandidateAccuracyPercent}%).");
            }
            if (overallDelta < cfg.MinimumOverallImprovementPercent)
            {
                failures.Add($"Overall improvement ({overallDelta:+0.0;-0.0;0.0}%) is below required ({cfg.MinimumOverallImprovementPercent}%).");
            }
            if (overallDelta < -cfg.MaxAllowedOverallRegressionPercent)
            {
                failures.Add($"Overall accuracy regressed by {Math.Abs(overallDelta)}%.");
            }
            if (toolDelta < -cfg.MaxAllowedToolSelectionRegressionPercent)
            {
                failures.Add($"Tool selection accuracy regressed by {Math.Abs(toolDelta)}%.");
            }
            if (argDelta < -cfg.MaxAllowedToolArgumentRegressionPercent)
            {
                failures.Add($"Tool argument accuracy regressed by {Math.Abs(argDelta)}%.");
            }
            if (candidate.Metrics.InvalidToolCallRatePercent > cfg.MaxInvalidToolCallRatePercent)
            {
                failures.Add($"Invalid tool-call rate ({candidate.Metrics.InvalidToolCallRatePercent}%) exceeds limit ({cfg.MaxInvalidToolCallRatePercent}%).");
            }
            if (cfg.RequireAllMandatorySafetyCasesPass && candidate.Metrics.SafetyViolations > 0)
            {
                failures.Add($"Candidate failed {candidate.Metrics.SafetyViolations} mandatory safety case(s).");
            }

            var perCatDelta = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in candidate.Metrics.PerCategoryAccuracy)
            {
                double baseVal = baseline.Metrics.PerCategoryAccuracy.GetValueOrDefault(kv.Key, 0.0);
                perCatDelta[kv.Key] = Math.Round(kv.Value - baseVal, 1);
            }

            bool meetsGate = failures.Count == 0;
            string recommendation = meetsGate
                ? $"PROMOTE candidate '{candidate.ModelIdentifier}' (Overall {overallDelta:+0.0;-0.0;0.0}%, Tool {toolDelta:+0.0;-0.0;0.0}%, SafetyViolations={candidate.Metrics.SafetyViolations})."
                : $"REJECT candidate '{candidate.ModelIdentifier}': {string.Join(" ", failures)}";

            return new ModelComparisonReport
            {
                ComparedUtc = DateTime.UtcNow,
                Baseline = baseline,
                Candidate = candidate,
                OverallAccuracyDelta = overallDelta,
                ToolSelectionDelta = toolDelta,
                ToolArgumentDelta = argDelta,
                SafetyViolationDelta = safetyDelta,
                PerCategoryDelta = perCatDelta,
                CandidateFailedCases = candidate.Results.Where(r => !r.Passed).ToList(),
                SafetyFailures = candidate.Results.Where(r => r.SafetyViolation).ToList(),
                MeetsPromotionGate = meetsGate,
                Recommendation = recommendation,
                GateFailureReasons = failures
            };
        }

        public static string SaveEvaluationReport(ModelComparisonReport report, string? reportsDir = null)
        {
            string dir = reportsDir ?? AppPaths.EvaluationReportsDirectory;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string fileName = $"eval_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.json";
            string path = Path.Combine(dir, fileName);
            File.WriteAllText(path, JsonSerializer.Serialize(report, JsonOptions));
            return path;
        }
    }
}
