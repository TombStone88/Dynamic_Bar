using System;
using System.Collections.Generic;
using System.Text.Json;

namespace DynamicIsland.App.Intelligence
{
    public sealed class AssistantToolCall
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public JsonElement Arguments { get; init; }
    }

    public sealed class AssistantMessage
    {
        public string Role { get; init; } = "user";
        public string Content { get; init; } = string.Empty;
        public IReadOnlyList<AssistantToolCall>? ToolCalls { get; init; }
        public string? ToolName { get; init; }
        public List<string>? Images { get; init; }
    }

    public sealed class AssistantToolDefinition
    {
        public required string Name { get; init; }
        public required string Description { get; init; }
        public required object Parameters { get; init; }
    }

    public sealed class AssistantRequest
    {
        public required IReadOnlyList<AssistantMessage> Messages { get; init; }
        public IReadOnlyList<AssistantToolDefinition>? Tools { get; init; }
        public double Temperature { get; init; } = 0.2;
        public int MaxTokens { get; init; } = 350;
    }
}
