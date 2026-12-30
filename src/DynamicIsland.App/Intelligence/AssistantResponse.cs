using System;
using System.Collections.Generic;

namespace DynamicIsland.App.Intelligence
{
    public enum IntelligenceErrorType
    {
        None,
        ConnectionFailed,
        ModelNotFound,
        Timeout,
        InvalidResponse,
        Unknown
    }

    public sealed class AssistantResponse
    {
        public bool Success { get; init; }
        public string Content { get; init; } = string.Empty;
        public IReadOnlyList<AssistantToolCall> ToolCalls { get; init; } = Array.Empty<AssistantToolCall>();
        public string? ErrorMessage { get; init; }
        public IntelligenceErrorType ErrorType { get; init; } = IntelligenceErrorType.None;
        public long LatencyMs { get; init; }
        public bool HasToolCalls => ToolCalls.Count > 0;
    }

    public sealed class IntelligenceHealthResult
    {
        public bool IsReachable { get; init; }
        public bool IsModelAvailable { get; init; }
        public string ModelName { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
    }
}
