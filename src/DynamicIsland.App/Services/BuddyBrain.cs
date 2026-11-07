using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DynamicIsland.App.Services
{
    public enum BrainState
    {
        Understanding,
        Planning,
        Executing,
        Completed,
        Error,
        AwaitingConfirmation
    }

    public class BrainProgress
    {
        public BrainState State { get; set; }
        public string StatusHeader { get; set; } = "";
        public string DisplayText { get; set; } = "";
        public string? ResultText { get; set; }
        public bool RequiresConfirmation { get; set; }
        public string? PendingAction { get; set; }
        public string? PendingTarget { get; set; }
    }

    /// <summary>
    /// The intelligent AI coordinator for Buddy.
    /// Combines a deterministic ultra-fast C# execution path (<15ms) for common desktop commands
    /// with local Qwen3 LLM tool-calling via Ollama for natural language understanding and complex intent.
    /// </summary>
    public sealed class BuddyBrain
    {
        private const string SystemPrompt =
            "You are Buddy, a fast, intelligent, and helpful Windows 11 desktop assistant. " +
            "You have direct access to native Windows tools. When the user asks you to perform an action " +
            "(like opening apps, searching web, opening folders, finding files, controlling windows, or checking system info), " +
            "immediately call the appropriate tool. If the user asks a follow-up or refers to previous results, " +
            "use the conversation history. Keep all responses brief and natural (1 to 2 sentences). " +
            "Do not output internal thinking or reasoning inside <think> tags.";

        private readonly OllamaService _ollamaService;
        private readonly List<OllamaChatMessage> _history = new();
        private readonly object _historyLock = new();
        private DateTime _lastInteractionTime = DateTime.MinValue;

        private string? _pendingAction;
        private string? _pendingTarget;

        public BuddyBrain(OllamaService? ollamaService = null)
        {
            _ollamaService = ollamaService ?? new OllamaService();
            _lastInteractionTime = DateTime.Now;
            ResetHistory();
        }

        public void ResetHistory()
        {
            lock (_historyLock)
            {
                _history.Clear();
                _history.Add(new OllamaChatMessage
                {
                    Role = "system",
                    Content = SystemPrompt
                });
            }
        }

        public string? PendingAction => _pendingAction;
        public string? PendingTarget => _pendingTarget;

        public void ClearPendingConfirmation()
        {
            _pendingAction = null;
            _pendingTarget = null;
        }

        public void SetPendingClarification(string speech)
        {
            _pendingAction = "clarification";
            _pendingTarget = speech;
            _lastInteractionTime = DateTime.Now;
        }

        /// <summary>
        /// Processes recognized speech through the AI brain asynchronously.
        /// Reports progressive states (Understanding -> Executing -> Completed / Error)
        /// without freezing the UI. Measures and logs performance diagnostics.
        /// </summary>
        public async Task ProcessSpeechAsync(
            string userSpeech,
            Action<BrainProgress> reportProgress,
            long speechMs = 0,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(userSpeech)) return;

            BuddyDiagnostics.Log("BuddyBrain", $"ProcessSpeechAsync started. userSpeech='{userSpeech}' speechMs={speechMs}ms");

            var overallSw = Stopwatch.StartNew();

            // Check if conversational history expired (> 2 minutes inactivity)
            if (DateTime.Now - _lastInteractionTime > TimeSpan.FromMinutes(2))
            {
                ResetHistory();
            }
            _lastInteractionTime = DateTime.Now;

            // 1. Resolve pending confirmation or clarification
            if (!string.IsNullOrEmpty(_pendingAction))
            {
                string lower = userSpeech.Trim().ToLowerInvariant();
                bool isAffirmative = lower is "yes" or "yeah" or "yep" or "confirm" or "proceed" or "sure" or "do it" or "ok" or "okay";
                bool isNegative = lower is "no" or "nope" or "cancel" or "stop" or "abort" or "never mind" or "negative";

                if (_pendingAction == "clarification")
                {
                    string target = _pendingTarget ?? "";
                    _pendingAction = null;
                    _pendingTarget = null;

                    if (isAffirmative && !string.IsNullOrWhiteSpace(target))
                    {
                        BuddyDiagnostics.Log("BuddyBrain", $"User confirmed clarified transcript: '{target}'. Executing...");
                        await ProcessSpeechAsync(target, reportProgress, speechMs, ct).ConfigureAwait(false);
                        return;
                    }
                    else if (isNegative)
                    {
                        BuddyDiagnostics.Log("BuddyBrain", "User cancelled clarified transcript.");
                        overallSw.Stop();
                        reportProgress(new BrainProgress
                        {
                            State = BrainState.Completed,
                            StatusHeader = "COMPLETED",
                            DisplayText = "Command cancelled.",
                            ResultText = "Cancelled. Press Ctrl+Q to speak again."
                        });
                        return;
                    }
                    // User spoke a new command instead, fall through and execute userSpeech below
                    BuddyDiagnostics.Log("BuddyBrain", $"User provided new command instead of clarification answer: '{userSpeech}'");
                }
                else if (isAffirmative)
                {
                    BuddyDiagnostics.Log("BuddyBrain", $"User confirmed action: {_pendingAction} {_pendingTarget}");
                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Executing,
                        StatusHeader = "EXECUTING",
                        DisplayText = $"Closing {_pendingTarget}...",
                        ResultText = "Executing confirmed action..."
                    });

                    var toolSw = Stopwatch.StartNew();
                    var confirmResult = WindowsToolRegistry.ExecuteConfirmedClose(_pendingTarget ?? "");
                    toolSw.Stop();

                    _pendingAction = null;
                    _pendingTarget = null;

                    overallSw.Stop();
                    BuddyDiagnostics.Log("BuddyBrain", $"Confirmed action completed in {toolSw.ElapsedMilliseconds}ms. Result: '{confirmResult.ResultMessage}'");
                    Debug.WriteLine($"[BuddyPerf] Mode: ConfirmedClose | Speech: {speechMs}ms | Tool: {toolSw.ElapsedMilliseconds}ms | Total: {overallSw.ElapsedMilliseconds}ms");

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Completed,
                        StatusHeader = "COMPLETED",
                        DisplayText = confirmResult.ResultMessage,
                        ResultText = confirmResult.ResultMessage
                    });
                    return;
                }
                else if (isNegative)
                {
                    BuddyDiagnostics.Log("BuddyBrain", $"User cancelled confirmation: {_pendingAction} {_pendingTarget}");
                    _pendingAction = null;
                    _pendingTarget = null;

                    overallSw.Stop();
                    Debug.WriteLine($"[BuddyPerf] Mode: CancelledConfirmation | Speech: {speechMs}ms | Total: {overallSw.ElapsedMilliseconds}ms");

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Completed,
                        StatusHeader = "COMPLETED",
                        DisplayText = "Action cancelled.",
                        ResultText = "Action cancelled."
                    });
                    return;
                }
                else
                {
                    // User said something else, clear confirmation and proceed
                    _pendingAction = null;
                    _pendingTarget = null;
                }
            }

            // 2. Deterministic Fast-Path: Immediate C# handling for standard requests (<15ms execution)
            if (TryMatchDeterministicCommand(userSpeech, out string detTool, out JsonElement detArgs, out string detExecMsg))
            {
                BuddyDiagnostics.Log("BuddyBrain", $"Deterministic fast-path matched tool='{detTool}', args='{detArgs.GetRawText()}'. Executing...");
                reportProgress(new BrainProgress
                {
                    State = BrainState.Understanding,
                    StatusHeader = "UNDERSTANDING",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = "Processing request..."
                });

                reportProgress(new BrainProgress
                {
                    State = BrainState.Executing,
                    StatusHeader = "EXECUTING",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = detExecMsg
                });

                var toolSw = Stopwatch.StartNew();
                var detResult = await WindowsToolRegistry.ExecuteToolAsync(detTool, detArgs, ct).ConfigureAwait(false);
                toolSw.Stop();

                overallSw.Stop();
                long toolMs = toolSw.ElapsedMilliseconds;
                long totalMs = overallSw.ElapsedMilliseconds;
                BuddyDiagnostics.Log("BuddyBrain", $"Deterministic fast-path finished in {toolMs}ms (Total: {totalMs}ms). Result: '{detResult.ResultMessage}'");
                Debug.WriteLine($"[BuddyPerf] Mode: DeterministicFastPath | Speech: {speechMs}ms | Tool: {toolMs}ms | Total: {totalMs}ms");

                if (detResult.RequiresConfirmation)
                {
                    _pendingAction = detResult.PendingAction;
                    _pendingTarget = detResult.PendingTarget;

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.AwaitingConfirmation,
                        StatusHeader = "CONFIRMATION NEEDED",
                        DisplayText = detResult.ResultMessage,
                        ResultText = "Say 'yes' or 'confirm' to proceed, 'no' to cancel.",
                        RequiresConfirmation = true,
                        PendingAction = detResult.PendingAction,
                        PendingTarget = detResult.PendingTarget
                    });
                    return;
                }

                // Add to short-term history so user can refer to it
                lock (_historyLock)
                {
                    _history.Add(new OllamaChatMessage { Role = "user", Content = userSpeech });
                    _history.Add(new OllamaChatMessage { Role = "assistant", Content = detResult.ResultMessage });
                }

                reportProgress(new BrainProgress
                {
                    State = BrainState.Completed,
                    StatusHeader = "COMPLETED",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = detResult.ResultMessage
                });
                return;
            }

            // 3. AI Path: Complex / Natural-Language Intent via Ollama (Qwen3:4b)
            BuddyDiagnostics.Log("BuddyBrain", $"Entering AI path (Ollama Qwen3:4b) for speech: '{userSpeech}'");
            bool isAvailable = await _ollamaService.CheckAvailabilityAsync(ct).ConfigureAwait(false);
            if (!isAvailable)
            {
                BuddyDiagnostics.Log("BuddyBrain", "Ollama availability check FAILED (not running on localhost:11434).");
                reportProgress(new BrainProgress
                {
                    State = BrainState.Error,
                    StatusHeader = "AI OFFLINE",
                    DisplayText = "Ollama is not running on localhost:11434.",
                    ResultText = "Please start Ollama and press Ctrl+Q to retry."
                });
                return;
            }

            // Report UNDERSTANDING state with recognized transcript
            reportProgress(new BrainProgress
            {
                State = BrainState.Understanding,
                StatusHeader = "UNDERSTANDING",
                DisplayText = $"\"{userSpeech}\"",
                ResultText = "Interpreting intent..."
            });

            // Append user message to conversation history
            lock (_historyLock)
            {
                _history.Add(new OllamaChatMessage
                {
                    Role = "user",
                    Content = userSpeech
                });

                // Keep history trimmed to last 12 messages (plus system prompt)
                if (_history.Count > 13)
                {
                    _history.RemoveRange(1, _history.Count - 13);
                }
            }

            // Send request to Ollama with tool definitions and optimized options
            List<OllamaChatMessage> snapshot;
            lock (_historyLock)
            {
                snapshot = new List<OllamaChatMessage>(_history);
            }

            var request = new OllamaChatRequest
            {
                Model = _ollamaService.ModelName,
                Messages = snapshot,
                Tools = WindowsToolRegistry.GetToolDefinitions(),
                Stream = false,
                Think = false,
                KeepAlive = "30m",
                Options = new Dictionary<string, object>
                {
                    ["temperature"] = 0.1,
                    ["num_predict"] = 350
                }
            };

            var ollamaSw = Stopwatch.StartNew();
            var response = await _ollamaService.SendChatAsync(request, ct).ConfigureAwait(false);
            ollamaSw.Stop();
            long ollamaMs = ollamaSw.ElapsedMilliseconds;

            if (response == null || response.Message == null)
            {
                BuddyDiagnostics.Log("BuddyBrain", $"Ollama returned null response after {ollamaMs}ms.");
                reportProgress(new BrainProgress
                {
                    State = BrainState.Error,
                    StatusHeader = "AI ERROR",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = "Ollama failed to generate a response. Please retry."
                });
                return;
            }

            var message = response.Message;
            BuddyDiagnostics.Log("BuddyBrain", $"Ollama responded in {ollamaMs}ms. tool_calls={message.ToolCalls?.Count ?? 0}, content='{message.Content?.Trim()}'");

            // Fallback: If Ollama did not parse tool_calls into message.ToolCalls, but Qwen3 emitted <tool_call> or JSON in content
            if ((message.ToolCalls == null || message.ToolCalls.Count == 0) && !string.IsNullOrWhiteSpace(message.Content))
            {
                var matches = Regex.Matches(message.Content, @"<tool_call>\s*({[\s\S]*?})\s*</tool_call>", RegexOptions.IgnoreCase);
                if (matches.Count == 0)
                {
                    // Fallback to match {"name": "...", "arguments": {...}}
                    matches = Regex.Matches(message.Content, @"\{\s*""name""\s*:\s*""(?<name>[^""]+)""\s*,\s*""arguments""\s*:\s*(?<args>\{[\s\S]*?\})\s*\}");
                }

                if (matches.Count > 0)
                {
                    message.ToolCalls ??= new List<OllamaToolCall>();
                    foreach (Match m in matches)
                    {
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<JsonElement>(m.Value.StartsWith("<") ? m.Groups[1].Value : m.Value);
                            if (parsed.TryGetProperty("name", out var nameProp) && parsed.TryGetProperty("arguments", out var argsProp))
                            {
                                message.ToolCalls.Add(new OllamaToolCall
                                {
                                    Id = $"call_{Guid.NewGuid():N}",
                                    Function = new OllamaFunctionCall
                                    {
                                        Name = nameProp.GetString() ?? "",
                                        Arguments = argsProp
                                    }
                                });
                            }
                        }
                        catch
                        {
                            // Ignore malformed fallback JSON
                        }
                    }
                }
            }

            // 4. Handle Tool Calling if model selected one or more tools
            if (message.ToolCalls != null && message.ToolCalls.Count > 0)
            {
                // Append assistant message containing tool calls
                lock (_historyLock)
                {
                    _history.Add(new OllamaChatMessage
                    {
                        Role = "assistant",
                        Content = message.Content ?? "",
                        ToolCalls = message.ToolCalls
                    });
                }

                // Execute tool calls sequentially with deduplication
                var executedSignatures = new HashSet<string>();
                var toolResults = new List<ToolExecutionResult>();
                long toolExecutionTotalMs = 0;

                foreach (var toolCall in message.ToolCalls)
                {
                    string toolName = toolCall.Function.Name;
                    string argsRaw = toolCall.Function.Arguments.GetRawText();
                    string signature = $"{toolName}:{argsRaw}";

                    // Skip consecutive duplicate tool calls emitted during model thinking
                    if (!executedSignatures.Add(signature))
                    {
                        continue;
                    }

                    BuddyDiagnostics.Log("BuddyBrain", $"Executing AI tool '{toolName}' with args: {argsRaw}");

                    reportProgress(new BrainProgress
                    {
                        State = BrainState.Executing,
                        StatusHeader = "EXECUTING",
                        DisplayText = $"\"{userSpeech}\"",
                        ResultText = $"Executing {FormatToolName(toolName)}..."
                    });

                    // Execute actual safe C# action
                    var toolSw = Stopwatch.StartNew();
                    var result = await WindowsToolRegistry.ExecuteToolAsync(toolName, toolCall.Function.Arguments, ct).ConfigureAwait(false);
                    toolSw.Stop();
                    toolExecutionTotalMs += toolSw.ElapsedMilliseconds;

                    BuddyDiagnostics.Log("BuddyBrain", $"Tool '{toolName}' completed in {toolSw.ElapsedMilliseconds}ms. Result: '{result.ResultMessage}'");
                    toolResults.Add(result);

                    // Check for actions requiring user confirmation (e.g. closing an application)
                    if (result.RequiresConfirmation)
                    {
                        _pendingAction = result.PendingAction;
                        _pendingTarget = result.PendingTarget;

                        reportProgress(new BrainProgress
                        {
                            State = BrainState.AwaitingConfirmation,
                            StatusHeader = "CONFIRMATION NEEDED",
                            DisplayText = result.ResultMessage,
                            ResultText = "Say 'yes' or 'confirm' to proceed, 'no' to cancel.",
                            RequiresConfirmation = true,
                            PendingAction = result.PendingAction,
                            PendingTarget = result.PendingTarget
                        });
                        return;
                    }

                    // Append tool execution result into conversation history
                    lock (_historyLock)
                    {
                        _history.Add(new OllamaChatMessage
                        {
                            Role = "tool",
                            ToolCallId = toolCall.Id,
                            Content = result.ResultMessage
                        });
                    }
                }

                overallSw.Stop();
                long totalMs = overallSw.ElapsedMilliseconds;
                BuddyDiagnostics.Log("BuddyBrain", $"Qwen3 AI ToolCall completed. Speech: {speechMs}ms | Ollama: {ollamaMs}ms | Tool: {toolExecutionTotalMs}ms | Total: {totalMs}ms");
                Debug.WriteLine($"[BuddyPerf] Mode: Qwen3AI (ToolCall) | Speech: {speechMs}ms | Ollama: {ollamaMs}ms | Tool: {toolExecutionTotalMs}ms | Total: {totalMs}ms");

                // Direct completion: The tool already returned a human-readable execution message
                // Avoid redundant second LLM roundtrip which wastes 15-20 seconds in thinking mode
                string finalMsg = toolResults.LastOrDefault()?.ResultMessage ?? "Action completed successfully.";

                lock (_historyLock)
                {
                    _history.Add(new OllamaChatMessage
                    {
                        Role = "assistant",
                        Content = finalMsg
                    });
                }

                reportProgress(new BrainProgress
                {
                    State = BrainState.Completed,
                    StatusHeader = "COMPLETED",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = finalMsg
                });
            }
            else
            {
                // Direct natural language response (no tools needed, e.g. conversational questions)
                string directAnswer = CleanModelResponse(message.Content);
                if (string.IsNullOrWhiteSpace(directAnswer))
                {
                    directAnswer = "How can I help you with your desktop?";
                }

                overallSw.Stop();
                long totalMs = overallSw.ElapsedMilliseconds;
                BuddyDiagnostics.Log("BuddyBrain", $"Qwen3 AI Chat completed. Speech: {speechMs}ms | Ollama: {ollamaMs}ms | Total: {totalMs}ms. Response: '{directAnswer}'");
                Debug.WriteLine($"[BuddyPerf] Mode: Qwen3AI (Chat) | Speech: {speechMs}ms | Ollama: {ollamaMs}ms | Total: {totalMs}ms");

                lock (_historyLock)
                {
                    _history.Add(new OllamaChatMessage
                    {
                        Role = "assistant",
                        Content = directAnswer
                    });
                }

                reportProgress(new BrainProgress
                {
                    State = BrainState.Completed,
                    StatusHeader = "COMPLETED",
                    DisplayText = $"\"{userSpeech}\"",
                    ResultText = directAnswer
                });
            }
        }

        /// <summary>
        /// Matches common straightforward desktop commands directly in C#.
        /// Runs in &lt;0.01ms and bypasses LLM latency completely.
        /// </summary>
        public static bool TryMatchDeterministicCommand(
            string rawSpeech,
            out string toolName,
            out JsonElement arguments,
            out string executingMessage)
        {
            toolName = "";
            arguments = default;
            executingMessage = "";

            if (string.IsNullOrWhiteSpace(rawSpeech)) return false;

            string norm = rawSpeech.Trim().ToLowerInvariant();
            norm = Regex.Replace(norm, @"^[,\.\?!\s]+|[,\.\?!\s]+$", "");

            // Remove polite prefixes
            string clean = Regex.Replace(norm, @"^(can you please|please can you|could you please|please could you|can you|could you|please|buddy|hey buddy)\s+", "");
            clean = clean.Trim();

            // 1. YouTube Variations (Requirement 4)
            if (clean is "open youtube" or "launch youtube" or "start youtube" or "go to youtube")
            {
                toolName = "open_url";
                arguments = JsonDocument.Parse("{\"url\":\"https://www.youtube.com\"}").RootElement;
                executingMessage = "Opening YouTube...";
                return true;
            }

            if (clean is "search youtube")
            {
                // User said ONLY "Search YouTube" without a query -> open YouTube homepage
                toolName = "search_web";
                arguments = JsonDocument.Parse("{\"engine\":\"youtube\",\"query\":\"\"}").RootElement;
                executingMessage = "Opening YouTube...";
                return true;
            }

            var ytMatch = Regex.Match(clean, @"^search\s+youtube\s+for\s+(.+)$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^search\s+(.+?)\s+on\s+youtube$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^find\s+(.+?)\s+on\s+youtube$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^play\s+(.+?)\s+on\s+youtube$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^youtube\s+search\s+for\s+(.+)$", RegexOptions.IgnoreCase);
            if (!ytMatch.Success) ytMatch = Regex.Match(clean, @"^youtube\s+(.+)$", RegexOptions.IgnoreCase);

            if (ytMatch.Success)
            {
                string query = ytMatch.Groups[1].Value.Trim();
                int idx = rawSpeech.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && idx + query.Length <= rawSpeech.Length)
                {
                    query = rawSpeech.Substring(idx, query.Length);
                }

                if (!string.IsNullOrEmpty(query))
                {
                    toolName = "search_web";
                    var obj = new { engine = "youtube", query = query };
                    arguments = JsonSerializer.SerializeToElement(obj);
                    executingMessage = $"Searching YouTube for \"{query}\"...";
                    return true;
                }
            }

            // 2. Google / Web Search
            var googleMatch = Regex.Match(clean, @"^search\s+google\s+for\s+(.+)$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^search\s+(.+?)\s+on\s+google$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^search\s+(the\s+)?web\s+for\s+(.+)$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^google\s+search\s+for\s+(.+)$", RegexOptions.IgnoreCase);
            if (!googleMatch.Success) googleMatch = Regex.Match(clean, @"^google\s+(.+)$", RegexOptions.IgnoreCase);

            if (googleMatch.Success)
            {
                string query = googleMatch.Groups[googleMatch.Groups.Count - 1].Value.Trim();
                int idx = rawSpeech.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && idx + query.Length <= rawSpeech.Length)
                {
                    query = rawSpeech.Substring(idx, query.Length);
                }

                if (!string.IsNullOrEmpty(query))
                {
                    toolName = "search_web";
                    var obj = new { engine = "google", query = query };
                    arguments = JsonSerializer.SerializeToElement(obj);
                    executingMessage = $"Searching Google for \"{query}\"...";
                    return true;
                }
            }

            // 3. Application Launch
            if (clean is "open chrome" or "launch chrome" or "start chrome" or "run chrome" or "open google chrome")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"chrome\"}").RootElement;
                executingMessage = "Launching Google Chrome...";
                return true;
            }

            if (clean is "open notepad" or "launch notepad" or "start notepad" or "open text editor")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"notepad\"}").RootElement;
                executingMessage = "Launching Notepad...";
                return true;
            }

            if (clean is "open calculator" or "open calc" or "launch calculator" or "launch calc")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"calc\"}").RootElement;
                executingMessage = "Launching Calculator...";
                return true;
            }

            if (clean is "open code" or "open vs code" or "open vscode" or "launch code" or "launch vscode" or "open visual studio code")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"code\"}").RootElement;
                executingMessage = "Launching Visual Studio Code...";
                return true;
            }

            if (clean is "open steam" or "launch steam" or "start steam")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"steam\"}").RootElement;
                executingMessage = "Launching Steam...";
                return true;
            }

            if (clean is "open explorer" or "open file explorer" or "open files" or "launch explorer" or "launch file explorer")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"explorer\"}").RootElement;
                executingMessage = "Opening File Explorer...";
                return true;
            }

            if (clean is "open terminal" or "open powershell" or "open cmd" or "launch terminal")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"terminal\"}").RootElement;
                executingMessage = "Opening Terminal...";
                return true;
            }

            if (clean is "open spotify" or "launch spotify")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"spotify\"}").RootElement;
                executingMessage = "Launching Spotify...";
                return true;
            }

            if (clean is "open settings" or "open windows settings")
            {
                toolName = "open_application";
                arguments = JsonDocument.Parse("{\"app_name\":\"settings\"}").RootElement;
                executingMessage = "Opening Windows Settings...";
                return true;
            }

            // 4. Standard Folders
            if (clean is "open downloads" or "open my downloads" or "downloads" or "open downloads folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"downloads\"}").RootElement;
                executingMessage = "Opening Downloads folder...";
                return true;
            }

            if (clean is "open documents" or "open my documents" or "documents" or "open documents folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"documents\"}").RootElement;
                executingMessage = "Opening Documents folder...";
                return true;
            }

            if (clean is "open desktop" or "open my desktop" or "desktop")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"desktop\"}").RootElement;
                executingMessage = "Opening Desktop folder...";
                return true;
            }

            if (clean is "open pictures" or "open my pictures" or "pictures" or "open pictures folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"pictures\"}").RootElement;
                executingMessage = "Opening Pictures folder...";
                return true;
            }

            if (clean is "open music" or "open my music" or "music folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"music\"}").RootElement;
                executingMessage = "Opening Music folder...";
                return true;
            }

            if (clean is "open videos" or "open my videos" or "videos folder")
            {
                toolName = "open_folder";
                arguments = JsonDocument.Parse("{\"folder_name\":\"videos\"}").RootElement;
                executingMessage = "Opening Videos folder...";
                return true;
            }

            // 5. Media Controls
            if (clean is "play music" or "resume music" or "play" or "resume")
            {
                toolName = "control_media";
                arguments = JsonDocument.Parse("{\"action\":\"play\"}").RootElement;
                executingMessage = "Resuming media playback...";
                return true;
            }

            if (clean is "pause music" or "stop music" or "pause")
            {
                toolName = "control_media";
                arguments = JsonDocument.Parse("{\"action\":\"pause\"}").RootElement;
                executingMessage = "Pausing media playback...";
                return true;
            }

            if (clean is "next song" or "next track" or "skip" or "skip song")
            {
                toolName = "control_media";
                arguments = JsonDocument.Parse("{\"action\":\"next\"}").RootElement;
                executingMessage = "Skipping to next track...";
                return true;
            }

            if (clean is "previous song" or "previous track")
            {
                toolName = "control_media";
                arguments = JsonDocument.Parse("{\"action\":\"previous\"}").RootElement;
                executingMessage = "Playing previous track...";
                return true;
            }

            // 6. Window Controls
            if (clean is "minimize" or "minimize window" or "minimize current window")
            {
                toolName = "window_control";
                arguments = JsonDocument.Parse("{\"action\":\"minimize\"}").RootElement;
                executingMessage = "Minimizing window...";
                return true;
            }

            if (clean is "maximize" or "maximize window")
            {
                toolName = "window_control";
                arguments = JsonDocument.Parse("{\"action\":\"maximize\"}").RootElement;
                executingMessage = "Maximizing window...";
                return true;
            }

            if (clean is "close window" or "close current window")
            {
                toolName = "window_control";
                arguments = JsonDocument.Parse("{\"action\":\"close\",\"target_app\":\"window\"}").RootElement;
                executingMessage = "Closing window...";
                return true;
            }

            var closeAppMatch = Regex.Match(clean, @"^close\s+([a-zA-Z0-9_\s]+)$", RegexOptions.IgnoreCase);
            if (closeAppMatch.Success)
            {
                string app = closeAppMatch.Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(app))
                {
                    toolName = "window_control";
                    var obj = new { action = "close", target_app = app };
                    arguments = JsonSerializer.SerializeToElement(obj);
                    executingMessage = $"Closing {app}...";
                    return true;
                }
            }

            // 7. System Info
            if (clean is "battery" or "battery status" or "check battery" or "what is my battery" or "battery percentage")
            {
                toolName = "get_system_info";
                arguments = JsonDocument.Parse("{\"query_type\":\"battery\"}").RootElement;
                executingMessage = "Checking battery level...";
                return true;
            }

            if (clean is "storage" or "storage status" or "disk space" or "check storage")
            {
                toolName = "get_system_info";
                arguments = JsonDocument.Parse("{\"query_type\":\"storage\"}").RootElement;
                executingMessage = "Checking storage space...";
                return true;
            }

            // 8. Settings
            if (clean is "mute buddy" or "mute microphone" or "mute mic")
            {
                toolName = "set_assistant_settings";
                arguments = JsonDocument.Parse("{\"mute_microphone\":true}").RootElement;
                executingMessage = "Muting microphone...";
                return true;
            }

            if (clean is "unmute buddy" or "unmute microphone" or "unmute mic")
            {
                toolName = "set_assistant_settings";
                arguments = JsonDocument.Parse("{\"mute_microphone\":false}").RootElement;
                executingMessage = "Unmuting microphone...";
                return true;
            }

            if (clean is "enable wake word" or "turn on wake word")
            {
                toolName = "set_assistant_settings";
                arguments = JsonDocument.Parse("{\"wake_word_enabled\":true}").RootElement;
                executingMessage = "Enabling 'Hey Buddy' wake word...";
                return true;
            }

            if (clean is "disable wake word" or "turn off wake word")
            {
                toolName = "set_assistant_settings";
                arguments = JsonDocument.Parse("{\"wake_word_enabled\":false}").RootElement;
                executingMessage = "Disabling 'Hey Buddy' wake word...";
                return true;
            }

            return false;
        }

        private static string FormatToolName(string toolName) => toolName switch
        {
            "open_application" => "application launch",
            "search_web" => "web search",
            "open_url" => "web page",
            "open_folder" => "folder",
            "find_files" => "file search",
            "open_project_in_vscode" => "VS Code project",
            "open_file" => "file",
            "window_control" => "window management",
            "get_system_info" => "system metrics",
            "control_media" => "media control",
            _ => toolName.Replace("_", " ")
        };

        /// <summary>
        /// Strips internal thinking tags (e.g. &lt;think&gt;...&lt;/think&gt;) from model responses,
        /// ensuring model reasoning is NEVER leaked into the UI.
        /// </summary>
        public static string CleanModelResponse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";

            // Strip <think> ... </think> blocks
            string cleaned = Regex.Replace(text, @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase);

            // Strip trailing unclosed <think> if any
            int idx = cleaned.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                cleaned = cleaned.Substring(0, idx);
            }

            // Strip any leftover XML-like tags
            cleaned = Regex.Replace(cleaned, @"</?tool_call.*?>", "", RegexOptions.IgnoreCase);

            return cleaned.Trim();
        }
    }
}
