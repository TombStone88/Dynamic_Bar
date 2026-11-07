using System;
using System.Collections.Generic;

namespace BuddyBenchmark
{
    public class BenchmarkItem
    {
        public string Id { get; set; } = "";
        public string Category { get; set; } = "";
        public string GroundTruth { get; set; } = "";
        public string ExpectedTool { get; set; } = "";
        public string ExpectedTarget { get; set; } = "";
        public string ExpectedIntent { get; set; } = "";
        public string WavFileName { get; set; } = "";
        public string WavFilePath { get; set; } = "";
        public byte[] PcmBytes { get; set; } = Array.Empty<byte>();
        public double DurationSeconds { get; set; }
    }

    public class EngineResult
    {
        public string EngineName { get; set; } = "";
        public string ItemId { get; set; } = "";
        public string GroundTruth { get; set; } = "";
        public string RawTranscript { get; set; } = "";
        public string NormalizedTranscript { get; set; } = "";
        public double Confidence { get; set; }
        public double LatencyMs { get; set; }
        public double Wer { get; set; }
        public double Cer { get; set; }
        public bool ExactMatch { get; set; }
        public bool CommandRecognized { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public class BrainStageResult
    {
        public string StageName { get; set; } = ""; // "GroundTruth", "Whisper", "Vosk"
        public string ItemId { get; set; } = "";
        public string GroundTruth { get; set; } = "";
        public string InputTranscript { get; set; } = "";
        public bool DeterministicMatched { get; set; }
        public string SelectedTool { get; set; } = "";
        public string ToolArguments { get; set; } = "";
        public string ExecutionResultText { get; set; } = "";
        public double BrainLatencyMs { get; set; }
        public bool Success { get; set; }
        public string FailureCategory { get; set; } = "NONE"; // "NONE", "ASR_ACOUSTIC_FAIL", "NORMALIZATION_FAIL", "LLM_TOOL_FAIL", "TOOL_EXECUTION_FAIL"
        public string Notes { get; set; } = "";
    }

    public class BenchmarkSummary
    {
        public string EngineName { get; set; } = "";
        public int TotalSamples { get; set; }
        public double AvgWer { get; set; }
        public double AvgCer { get; set; }
        public double ExactMatchRate { get; set; }
        public double CommandAccuracyRate { get; set; }
        public double MeanLatencyMs { get; set; }
        public double MedianLatencyMs { get; set; }
        public double P95LatencyMs { get; set; }
        public double MinLatencyMs { get; set; }
        public double MaxLatencyMs { get; set; }
        public double RamWorkingSetMb { get; set; }
        public double GpuVramMb { get; set; }
    }
}
