using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Services;

namespace DynamicIsland.App.Intelligence.Providers
{
    /// <summary>
    /// Native Ollama /api/chat provider targeting local Qwen3.5:4B.
    /// </summary>
    public sealed class OllamaProvider : IIntelligenceProvider, IDisposable
    {
        public const string DefaultEndpoint = "http://localhost:11434";
        public const string DefaultModel = "qwen3.5:4b";

        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly string _endpoint;
        private readonly string _modelName;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public string ProviderName => "Ollama";
        public string ModelName => _modelName;
        public string Endpoint => _endpoint;

        public OllamaProvider(
            string? endpoint = null,
            string? modelName = null,
            TimeSpan? timeout = null,
            HttpClient? httpClient = null)
        {
            _endpoint = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.TrimEnd('/');
            _modelName = string.IsNullOrWhiteSpace(modelName) ? DefaultModel : modelName.Trim();

            if (httpClient != null)
            {
                _httpClient = httpClient;
                _ownsHttpClient = false;
            }
            else
            {
                _httpClient = new HttpClient
                {
                    Timeout = timeout ?? TimeSpan.FromSeconds(30)
                };
                _ownsHttpClient = true;
            }
        }

        public async Task<IntelligenceHealthResult> CheckHealthAsync(CancellationToken ct = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));

                using var response = await _httpClient.GetAsync($"{_endpoint}/api/tags", cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return new IntelligenceHealthResult
                    {
                        IsReachable = true,
                        IsModelAvailable = false,
                        ModelName = _modelName,
                        Message = $"Ollama returned HTTP {(int)response.StatusCode}."
                    };
                }

                string json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);

                bool modelFound = false;
                if (doc.RootElement.TryGetProperty("models", out var modelsArr) &&
                    modelsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in modelsArr.EnumerateArray())
                    {
                        string? name = m.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                        string? model = m.TryGetProperty("model", out var mProp) ? mProp.GetString() : null;

                        if (string.Equals(name, _modelName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(model, _modelName, StringComparison.OrdinalIgnoreCase))
                        {
                            modelFound = true;
                            break;
                        }
                    }
                }

                return new IntelligenceHealthResult
                {
                    IsReachable = true,
                    IsModelAvailable = modelFound,
                    ModelName = _modelName,
                    Message = modelFound
                        ? $"Ollama reachable and model '{_modelName}' is installed."
                        : $"Ollama is reachable, but model '{_modelName}' is not installed."
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new IntelligenceHealthResult
                {
                    IsReachable = false,
                    IsModelAvailable = false,
                    ModelName = _modelName,
                    Message = $"Timed out connecting to Ollama at {_endpoint}."
                };
            }
            catch (Exception ex)
            {
                return new IntelligenceHealthResult
                {
                    IsReachable = false,
                    IsModelAvailable = false,
                    ModelName = _modelName,
                    Message = $"Ollama is not reachable at {_endpoint}: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// Pre-warms the Ollama model in VRAM so the first voice command has no cold-start delay.
        /// </summary>
        public async Task<bool> WarmUpAsync(CancellationToken ct = default)
        {
            try
            {
                var payload = new Dictionary<string, object>
                {
                    ["model"] = _modelName,
                    ["prompt"] = "",
                    ["stream"] = false,
                    ["keep_alive"] = "5m"
                };
                string json = JsonSerializer.Serialize(payload, JsonOptions);
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{_endpoint}/api/generate")
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                return resp.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public Task<AssistantResponse> ChatAsync(AssistantRequest request, CancellationToken ct = default)
            => ChatStreamingAsync(request, onPartialContent: null, stream: false, ct);

        public Task<AssistantResponse> ChatStreamingAsync(
            AssistantRequest request,
            Action<string>? onPartialContent,
            CancellationToken ct = default)
            => ChatStreamingAsync(request, onPartialContent, stream: onPartialContent != null, ct);

        private async Task<AssistantResponse> ChatStreamingAsync(
            AssistantRequest request,
            Action<string>? onPartialContent,
            bool stream,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();

            try
            {
                var payload = BuildOllamaPayload(request, stream);
                string jsonBody = JsonSerializer.Serialize(payload, JsonOptions);

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{_endpoint}/api/chat")
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                };

                using var httpResponse = await _httpClient.SendAsync(
                    httpRequest,
                    stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                    ct).ConfigureAwait(false);

                if (!httpResponse.IsSuccessStatusCode)
                {
                    string responseBody = await httpResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    sw.Stop();

                    if (httpResponse.StatusCode == HttpStatusCode.NotFound ||
                        responseBody.Contains("not found", StringComparison.OrdinalIgnoreCase))
                    {
                        string availableHint = await GetAvailableModelsHintAsync(ct).ConfigureAwait(false);
                        return new AssistantResponse
                        {
                            Success = false,
                            ErrorType = IntelligenceErrorType.ModelNotFound,
                            ErrorMessage = $"Model '{_modelName}' was not found in Ollama. Run 'ollama pull {_modelName}'.{availableHint}",
                            LatencyMs = sw.ElapsedMilliseconds
                        };
                    }

                    return new AssistantResponse
                    {
                        Success = false,
                        ErrorType = IntelligenceErrorType.InvalidResponse,
                        ErrorMessage = $"Ollama returned HTTP {(int)httpResponse.StatusCode}: {ExtractErrorText(responseBody)}",
                        LatencyMs = sw.ElapsedMilliseconds
                    };
                }

                if (!stream)
                {
                    string responseBody = await httpResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    sw.Stop();
                    return ParseOllamaResponse(responseBody, sw.ElapsedMilliseconds);
                }

                var contentBuilder = new StringBuilder();
                var toolCalls = new List<AssistantToolCall>();

                using var respStream = await httpResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new System.IO.StreamReader(respStream, Encoding.UTF8);

                string? line;
                while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("error", out var errProp))
                    {
                        sw.Stop();
                        string errText = errProp.GetString() ?? "Unknown Ollama error";
                        return new AssistantResponse
                        {
                            Success = false,
                            ErrorType = errText.Contains("not found", StringComparison.OrdinalIgnoreCase)
                                ? IntelligenceErrorType.ModelNotFound
                                : IntelligenceErrorType.InvalidResponse,
                            ErrorMessage = errText,
                            LatencyMs = sw.ElapsedMilliseconds
                        };
                    }

                    if (root.TryGetProperty("message", out var msgElem) && msgElem.ValueKind == JsonValueKind.Object)
                    {
                        if (msgElem.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
                        {
                            string delta = contentProp.GetString() ?? string.Empty;
                            if (delta.Length > 0)
                            {
                                contentBuilder.Append(delta);
                                onPartialContent?.Invoke(contentBuilder.ToString());
                            }
                        }

                        if (msgElem.TryGetProperty("tool_calls", out var tcArray) && tcArray.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var tcElem in tcArray.EnumerateArray())
                            {
                                if (tcElem.TryGetProperty("function", out var fnElem) && fnElem.ValueKind == JsonValueKind.Object)
                                {
                                    string fnName = fnElem.TryGetProperty("name", out var nameProp)
                                        ? (nameProp.GetString() ?? string.Empty)
                                        : string.Empty;
                                    if (!string.IsNullOrWhiteSpace(fnName))
                                    {
                                        JsonElement args = fnElem.TryGetProperty("arguments", out var argsProp)
                                            ? argsProp.Clone()
                                            : JsonSerializer.SerializeToElement(new { });

                                        toolCalls.Add(new AssistantToolCall
                                        {
                                            Id = Guid.NewGuid().ToString("N")[..8],
                                            Name = fnName,
                                            Arguments = args
                                        });
                                    }
                                }
                            }
                        }
                    }

                    if (root.TryGetProperty("done", out var doneProp) && doneProp.ValueKind == JsonValueKind.True)
                    {
                        break;
                    }
                }

                sw.Stop();
                return new AssistantResponse
                {
                    Success = true,
                    Content = contentBuilder.ToString().Trim(),
                    ToolCalls = toolCalls,
                    LatencyMs = sw.ElapsedMilliseconds
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                return new AssistantResponse
                {
                    Success = false,
                    ErrorType = IntelligenceErrorType.Timeout,
                    ErrorMessage = "Ollama request timed out. Please try again.",
                    LatencyMs = sw.ElapsedMilliseconds
                };
            }
            catch (HttpRequestException ex)
            {
                sw.Stop();
                bool isConnRefused = ex.InnerException is SocketException;
                return new AssistantResponse
                {
                    Success = false,
                    ErrorType = IntelligenceErrorType.ConnectionFailed,
                    ErrorMessage = isConnRefused
                        ? $"Cannot connect to Ollama at {_endpoint}. Make sure Ollama is running."
                        : $"Ollama connection error: {ex.Message}",
                    LatencyMs = sw.ElapsedMilliseconds
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                BuddyDiagnostics.Log("OllamaProvider", $"Unexpected error: {ex.Message}");
                return new AssistantResponse
                {
                    Success = false,
                    ErrorType = IntelligenceErrorType.Unknown,
                    ErrorMessage = $"Unexpected error communicating with Ollama: {ex.Message}",
                    LatencyMs = sw.ElapsedMilliseconds
                };
            }
        }

        private object BuildOllamaPayload(AssistantRequest request, bool stream = false)
        {
            var messages = new List<Dictionary<string, object?>>();
            foreach (var msg in request.Messages)
            {
                var entry = new Dictionary<string, object?>
                {
                    ["role"] = msg.Role,
                    ["content"] = msg.Content ?? string.Empty
                };

                if (!string.IsNullOrEmpty(msg.ToolName))
                {
                    entry["tool_name"] = msg.ToolName;
                }

                if (msg.Images != null && msg.Images.Count > 0)
                {
                    var sanitizedImages = msg.Images
                        .Where(img => !string.IsNullOrWhiteSpace(img))
                        .Select(StripDataUriPrefix)
                        .ToList();

                    if (sanitizedImages.Count > 0)
                    {
                        entry["images"] = sanitizedImages;
                    }
                }

                if (msg.ToolCalls != null && msg.ToolCalls.Count > 0)
                {
                    entry["tool_calls"] = msg.ToolCalls.Select(tc => new Dictionary<string, object?>
                    {
                        ["function"] = new Dictionary<string, object?>
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = tc.Arguments.ValueKind == JsonValueKind.Undefined
                                ? JsonSerializer.SerializeToElement(new { })
                                : tc.Arguments
                        }
                    }).ToList();
                }

                messages.Add(entry);
            }

            var payload = new Dictionary<string, object?>
            {
                ["model"] = _modelName,
                ["messages"] = messages,
                ["stream"] = stream,
                ["think"] = false,
                ["keep_alive"] = "5m",
                ["options"] = new Dictionary<string, object>
                {
                    ["temperature"] = request.Temperature,
                    ["num_predict"] = request.MaxTokens,
                    ["num_ctx"] = 16384
                }
            };

            if (request.Tools != null && request.Tools.Count > 0)
            {
                payload["tools"] = request.Tools.Select(t => new Dictionary<string, object>
                {
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object>
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["parameters"] = t.Parameters
                    }
                }).ToList();
            }

            return payload;
        }

        private static AssistantResponse ParseOllamaResponse(string responseBody, long latencyMs)
        {
            try
            {
                using var doc = JsonDocument.Parse(responseBody);
                var root = doc.RootElement;

                if (root.TryGetProperty("error", out var errProp))
                {
                    string errText = errProp.GetString() ?? "Unknown Ollama error";
                    var errType = errText.Contains("not found", StringComparison.OrdinalIgnoreCase)
                        ? IntelligenceErrorType.ModelNotFound
                        : IntelligenceErrorType.InvalidResponse;

                    return new AssistantResponse
                    {
                        Success = false,
                        ErrorType = errType,
                        ErrorMessage = errText,
                        LatencyMs = latencyMs
                    };
                }

                if (!root.TryGetProperty("message", out var msgElem) || msgElem.ValueKind != JsonValueKind.Object)
                {
                    return new AssistantResponse
                    {
                        Success = false,
                        ErrorType = IntelligenceErrorType.InvalidResponse,
                        ErrorMessage = "Ollama response did not contain a 'message' object.",
                        LatencyMs = latencyMs
                    };
                }

                string rawContent = msgElem.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String
                    ? contentProp.GetString() ?? string.Empty
                    : string.Empty;

                var toolCalls = new List<AssistantToolCall>();
                if (msgElem.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcArr.EnumerateArray())
                    {
                        if (!tc.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object)
                            continue;

                        string name = fn.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String
                            ? nProp.GetString()?.Trim() ?? string.Empty
                            : string.Empty;

                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        JsonElement argsElem;
                        if (fn.TryGetProperty("arguments", out var rawArgs))
                        {
                            if (rawArgs.ValueKind == JsonValueKind.String)
                            {
                                string argStr = rawArgs.GetString() ?? "{}";
                                try
                                {
                                    using var parsedArgs = JsonDocument.Parse(argStr);
                                    argsElem = parsedArgs.RootElement.Clone();
                                }
                                catch
                                {
                                    using var emptyDoc = JsonDocument.Parse("{}");
                                    argsElem = emptyDoc.RootElement.Clone();
                                }
                            }
                            else
                            {
                                argsElem = rawArgs.Clone();
                            }
                        }
                        else
                        {
                            using var emptyDoc = JsonDocument.Parse("{}");
                            argsElem = emptyDoc.RootElement.Clone();
                        }

                        string id = tc.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                            ? idProp.GetString() ?? $"call_{Guid.NewGuid():N}"
                            : $"call_{Guid.NewGuid():N}";

                        toolCalls.Add(new AssistantToolCall
                        {
                            Id = id,
                            Name = name,
                            Arguments = argsElem
                        });
                    }
                }

                // Fallback: if model emitted <tool_call>{...}</tool_call> in text content
                if (toolCalls.Count == 0 && !string.IsNullOrWhiteSpace(rawContent))
                {
                    var matches = Regex.Matches(rawContent, @"<tool_call>\s*({[\s\S]*?})\s*</tool_call>", RegexOptions.IgnoreCase);
                    foreach (Match m in matches)
                    {
                        try
                        {
                            using var parsed = JsonDocument.Parse(m.Groups[1].Value);
                            if (parsed.RootElement.TryGetProperty("name", out var nProp) &&
                                parsed.RootElement.TryGetProperty("arguments", out var aProp))
                            {
                                string name = nProp.GetString()?.Trim() ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(name))
                                {
                                    toolCalls.Add(new AssistantToolCall
                                    {
                                        Id = $"call_{Guid.NewGuid():N}",
                                        Name = name,
                                        Arguments = aProp.Clone()
                                    });
                                }
                            }
                        }
                        catch
                        {
                            // Ignore malformed fallback JSON
                        }
                    }
                }

                string cleanContent = BuddyBrain.CleanModelResponse(rawContent);

                return new AssistantResponse
                {
                    Success = true,
                    Content = cleanContent,
                    ToolCalls = toolCalls,
                    LatencyMs = latencyMs
                };
            }
            catch (Exception ex)
            {
                return new AssistantResponse
                {
                    Success = false,
                    ErrorType = IntelligenceErrorType.InvalidResponse,
                    ErrorMessage = $"Failed to parse Ollama response: {ex.Message}",
                    LatencyMs = latencyMs
                };
            }
        }

        private static string StripDataUriPrefix(string base64OrDataUri)
        {
            const string marker = ";base64,";
            int idx = base64OrDataUri.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && base64OrDataUri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return base64OrDataUri[(idx + marker.Length)..].Trim();
            }
            return base64OrDataUri.Trim();
        }

        private async Task<string> GetAvailableModelsHintAsync(CancellationToken ct)
        {
            try
            {
                using var resp = await _httpClient.GetAsync($"{_endpoint}/api/tags", ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return string.Empty;

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("models", out var modelsArr) &&
                    modelsArr.ValueKind == JsonValueKind.Array)
                {
                    var names = new List<string>();
                    foreach (var m in modelsArr.EnumerateArray())
                    {
                        string? name = m.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name) &&
                            !name.Contains("embed", StringComparison.OrdinalIgnoreCase))
                        {
                            names.Add(name);
                        }
                    }

                    if (names.Count > 0)
                    {
                        return $" Installed chat models: {string.Join(", ", names.Take(5))}.";
                    }
                }
            }
            catch { }
            return string.Empty;
        }

        private static string ExtractErrorText(string responseBody)
        {
            try
            {
                using var doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    return err.GetString() ?? responseBody;
                }
            }
            catch { }

            return responseBody.Length > 200 ? responseBody[..200] : responseBody;
        }

        public void Dispose()
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }
    }
}
