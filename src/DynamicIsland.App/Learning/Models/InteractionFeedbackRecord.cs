using System;

namespace DynamicIsland.App.Learning.Models
{
    public enum FailureCategory
    {
        None,
        IntentInterpretationError,
        ToolSelectionError,
        IncorrectArguments,
        ExecutionFailure,
        EnvironmentOrAppFailure
    }

    public sealed class InteractionFeedbackRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string OriginalInstruction { get; set; } = string.Empty;
        public string InterpretedIntent { get; set; } = string.Empty;
        public string SelectedTool { get; set; } = string.Empty;
        public string SelectedArguments { get; set; } = "{}";
        public string ExecutionResult { get; set; } = string.Empty;
        public bool Succeeded { get; set; }
        public FailureCategory FailureKind { get; set; } = FailureCategory.None;
        public string? UserCorrection { get; set; }
        public string? ExpectedBehavior { get; set; }
        public string? ExpectedTool { get; set; }
        public string? ExpectedArguments { get; set; }
        public bool IsVerifiedCorrection { get; set; }
        public string? ObservationContext { get; set; }
    }
}
