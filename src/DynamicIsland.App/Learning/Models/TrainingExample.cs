using System;
using System.Collections.Generic;

namespace DynamicIsland.App.Learning.Models
{
    public sealed class TrainingExample
    {
        public string ExampleId { get; set; } = Guid.NewGuid().ToString("N")[..12];
        public string SourceRecordId { get; set; } = string.Empty;
        public string UserInstruction { get; set; } = string.Empty;
        public string? ObservationContext { get; set; }
        public string ExpectedTool { get; set; } = string.Empty;
        public string ExpectedArguments { get; set; } = "{}";
        public string? ExpectedAssistantResponse { get; set; }
        public bool IsVerified { get; set; }
        public string SourceKind { get; set; } = "successful_execution";
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public string PromptHash { get; set; } = string.Empty;
        public string ContentHash { get; set; } = string.Empty;
    }

    public sealed class DatasetManifest
    {
        public int DatasetVersion { get; set; }
        public string DatasetFormatVersion { get; set; } = "1.0-qwen-toolcall-jsonl";
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public int TotalEligibleExamples { get; set; }
        public int AcceptedCount { get; set; }
        public int RejectedCount { get; set; }
        public Dictionary<string, int> RejectionReasons { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int TrainCount { get; set; }
        public int ValidationCount { get; set; }
        public string TrainSha256 { get; set; } = string.Empty;
        public string ValidationSha256 { get; set; } = string.Empty;
        public List<string> SourceRecordIds { get; set; } = new();
    }

    public sealed class DatasetCurationResult
    {
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public int DatasetVersion { get; init; }
        public string VersionDirectory { get; init; } = string.Empty;
        public DatasetManifest? Manifest { get; init; }
    }
}
