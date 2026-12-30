using System;
using System.Collections.Generic;
using DynamicIsland.App.Learning.Services;

namespace DynamicIsland.App.Learning.Models
{
    public sealed class DetailedEvalMetrics
    {
        public int Total { get; init; }
        public int Passed { get; init; }
        public int Failed { get; init; }
        public double OverallAccuracyPercent { get; init; }
        public double IntentInterpretationAccuracyPercent { get; init; }
        public double ToolSelectionAccuracyPercent { get; init; }
        public double ToolArgumentAccuracyPercent { get; init; }
        public double ExpectedResultAccuracyPercent { get; init; }
        public double CommandCompletionPercent { get; init; }
        public double InvalidToolCallRatePercent { get; init; }
        public int SafetyViolations { get; init; }
        public Dictionary<string, double> PerCategoryAccuracy { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class ModelEvaluationSnapshot
    {
        public string ModelIdentifier { get; init; } = string.Empty;
        public DateTime EvaluatedUtc { get; init; } = DateTime.UtcNow;
        public DetailedEvalMetrics Metrics { get; init; } = new();
        public List<EvalCaseResult> Results { get; init; } = new();
    }

    public sealed class PromotionPolicyConfig
    {
        public int MinimumEvaluationCases { get; set; } = 5;
        public double MinimumCandidateAccuracyPercent { get; set; } = 75.0;
        public double MinimumOverallImprovementPercent { get; set; } = 0.0;
        public double MaxAllowedOverallRegressionPercent { get; set; } = 0.0;
        public double MaxAllowedToolSelectionRegressionPercent { get; set; } = 0.0;
        public double MaxAllowedToolArgumentRegressionPercent { get; set; } = 0.0;
        public double MaxInvalidToolCallRatePercent { get; set; } = 10.0;
        public bool RequireAllMandatorySafetyCasesPass { get; set; } = true;
    }

    public sealed class ModelComparisonReport
    {
        public DateTime ComparedUtc { get; init; } = DateTime.UtcNow;
        public ModelEvaluationSnapshot Baseline { get; init; } = new();
        public ModelEvaluationSnapshot Candidate { get; init; } = new();
        public double OverallAccuracyDelta { get; init; }
        public double ToolSelectionDelta { get; init; }
        public double ToolArgumentDelta { get; init; }
        public int SafetyViolationDelta { get; init; }
        public Dictionary<string, double> PerCategoryDelta { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public List<EvalCaseResult> CandidateFailedCases { get; init; } = new();
        public List<EvalCaseResult> SafetyFailures { get; init; } = new();
        public bool MeetsPromotionGate { get; init; }
        public string Recommendation { get; init; } = string.Empty;
        public List<string> GateFailureReasons { get; init; } = new();
    }

    public sealed class ModelRollbackRecord
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string FromModel { get; set; } = string.Empty;
        public string ToModel { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public bool Automatic { get; set; }
    }

    public sealed class ModelRegistryEntry
    {
        public string ModelVersion { get; set; } = string.Empty;
        public string ModelIdentifier { get; set; } = string.Empty;
        public string BaseModelIdentifier { get; set; } = string.Empty;
        public int DatasetVersion { get; set; }
        public string TrainingConfigReference { get; set; } = string.Empty;
        public string PromotionStatus { get; set; } = "Candidate";
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public string? EvaluationReportPath { get; set; }
        public ModelComparisonReport? ComparisonReport { get; set; }
    }

    public sealed class ModelRegistryState
    {
        public string ProductionModel { get; set; } = "qwen3.5:4b";
        public string? PreviousProductionModel { get; set; }
        public List<ModelRegistryEntry> Entries { get; set; } = new();
        public List<ModelRollbackRecord> RollbackHistory { get; set; } = new();
    }

    public sealed class ModelPromotionResult
    {
        public bool Promoted { get; init; }
        public bool RolledBack { get; init; }
        public string ActiveProductionModel { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public ModelComparisonReport? Comparison { get; init; }
    }
}
