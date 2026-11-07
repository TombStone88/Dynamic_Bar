using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace DynamicIsland.App.Services
{
    // ── Ollama API Data Contracts ──────────────────────────────────────────

    public class OllamaChatRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = "qwen3:4b";

        [JsonPropertyName("messages")]
        public List<OllamaChatMessage> Messages { get; set; } = new();

        [JsonPropertyName("tools")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<OllamaTool>? Tools { get; set; }

        [JsonPropertyName("stream")]
        public bool Stream { get; set; } = false;

        [JsonPropertyName("think")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Think { get; set; } = false;

        [JsonPropertyName("keep_alive")]
        public string KeepAlive { get; set; } = "30m";

        [JsonPropertyName("options")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, object>? Options { get; set; }
    }

    public class OllamaChatMessage
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = "user";

        [JsonPropertyName("content")]
        public string Content { get; set; } = "";

        [JsonPropertyName("tool_calls")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<OllamaToolCall>? ToolCalls { get; set; }

        [JsonPropertyName("tool_call_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ToolCallId { get; set; }
    }

    public class OllamaTool
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "function";

        [JsonPropertyName("function")]
        public OllamaFunction Function { get; set; } = new();
    }

    public class OllamaFunction
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("parameters")]
        public object Parameters { get; set; } = new();
    }

    public class OllamaToolCall
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("function")]
        public OllamaFunctionCall Function { get; set; } = new();
    }

    public class OllamaFunctionCall
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("arguments")]
        public JsonElement Arguments { get; set; }
    }

    public class OllamaChatResponse
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = "";

        [JsonPropertyName("message")]
        public OllamaResponseMessage Message { get; set; } = new();

        [JsonPropertyName("done")]
        public bool Done { get; set; }

        [JsonPropertyName("done_reason")]
        public string? DoneReason { get; set; }

        [JsonPropertyName("total_duration")]
        public long TotalDuration { get; set; }
    }

    public class OllamaResponseMessage
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = "assistant";

        [JsonPropertyName("content")]
        public string Content { get; set; } = "";

        [JsonPropertyName("thinking")]
        public string? Thinking { get; set; }

        [JsonPropertyName("tool_calls")]
        public List<OllamaToolCall>? ToolCalls { get; set; }
    }

    /// <summary>
    /// Dedicated asynchronous service connecting to the local Ollama runtime.
    /// Provides connection health checks, non-streaming chat completions with native tool calling,
    /// and ensures non-blocking UI operations with strict timeouts.
    /// </summary>
    public sealed class OllamaService
    {
        private static readonly HttpClient HttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        };

        private readonly SettingsService _settingsService;

        public OllamaService(SettingsService? settingsService = null)
        {
            _settingsService = settingsService ?? SettingsService.Instance;
        }

        public string BaseEndpoint => _settingsService.Settings.AIEngineEndpoint.TrimEnd('/');
        public string ModelName => _settingsService.Settings.AIEngineModel;

        /// <summary>
        /// Checks whether the local Ollama instance is online and responding.
        /// </summary>
        public async Task<bool> CheckAvailabilityAsync(CancellationToken ct = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));

                string url = $"{BaseEndpoint}/api/tags";
                var response = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
                BuddyDiagnostics.Log("OllamaService", $"CheckAvailability: Status={response.StatusCode} at {url}");
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("OllamaService", $"CheckAvailability failed: {ex.Message}");
                Debug.WriteLine($"[OllamaService] Availability check failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Sends a chat completion request to Ollama and receives structured responses and tool calls.
        /// </summary>
        public async Task<OllamaChatResponse?> SendChatAsync(OllamaChatRequest request, CancellationToken ct = default)
        {
            try
            {
                if (string.IsNullOrEmpty(request.Model))
                {
                    request.Model = ModelName;
                }

                string url = $"{BaseEndpoint}/api/chat";
                string jsonBody = JsonSerializer.Serialize(request, JsonOptions);

                BuddyDiagnostics.Log("OllamaService", $"SendChatAsync: POST {url} (model={request.Model}, messages={request.Messages.Count})");

                using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                using var response = await HttpClient.PostAsync(url, content, ct).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    string err = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    BuddyDiagnostics.Log("OllamaService", $"SendChatAsync API error ({response.StatusCode}): {err}");
                    Debug.WriteLine($"[OllamaService] API error ({response.StatusCode}): {err}");
                    return null;
                }

                string responseJson = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<OllamaChatResponse>(responseJson, JsonOptions);
                BuddyDiagnostics.Log("OllamaService", $"SendChatAsync success ({responseJson.Length} bytes, total_duration={result?.TotalDuration})");
                return result;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("OllamaService", $"SendChatAsync exception: {ex.Message}");
                Debug.WriteLine($"[OllamaService] SendChatAsync exception: {ex.Message}");
                return null;
            }
        }
    }
}
