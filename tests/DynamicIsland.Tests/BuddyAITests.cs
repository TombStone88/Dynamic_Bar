using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class BuddyAITests
    {
        [Fact]
        public void CleanModelResponse_StripsThinkingTagsCleanly()
        {
            string raw = "<think>\nLet me think about how to open Chrome.\nI should use the tool.\n</think>I have opened Google Chrome for you.";
            string cleaned = BuddyBrain.CleanModelResponse(raw);
            Assert.Equal("I have opened Google Chrome for you.", cleaned);
        }

        [Fact]
        public void CleanModelResponse_StripsUnclosedThinkingTags()
        {
            string raw = "<think>\nStill reasoning...";
            string cleaned = BuddyBrain.CleanModelResponse(raw);
            Assert.Equal(string.Empty, cleaned);
        }

        [Fact]
        public void CleanModelResponse_StripsToolCallTags()
        {
            string raw = "<tool_call>{\"name\":\"open_application\",\"arguments\":{\"app_name\":\"notepad\"}}</tool_call>Opened Notepad.";
            string cleaned = BuddyBrain.CleanModelResponse(raw);
            Assert.Contains("Opened Notepad.", cleaned);
            Assert.DoesNotContain("<tool_call>", cleaned);
            Assert.DoesNotContain("</tool_call>", cleaned);
        }

        [Fact]
        public void ToolRegistry_ContainsAllRequiredTools()
        {
            var tools = WindowsToolRegistry.GetToolDefinitions();
            Assert.NotNull(tools);
            Assert.True(tools.Count >= 10);

            var toolNames = tools.Select(t => t.Function.Name).ToHashSet();
            Assert.Contains("open_application", toolNames);
            Assert.Contains("search_web", toolNames);
            Assert.Contains("open_url", toolNames);
            Assert.Contains("open_folder", toolNames);
            Assert.Contains("find_files", toolNames);
            Assert.Contains("open_project_in_vscode", toolNames);
            Assert.Contains("open_file", toolNames);
            Assert.Contains("window_control", toolNames);
            Assert.Contains("get_system_info", toolNames);
            Assert.Contains("control_media", toolNames);
            Assert.Contains("set_assistant_settings", toolNames);
        }

        [Fact]
        public async Task ExecuteTool_GetSystemInfo_BatteryOrSummary_ReturnsSuccess()
        {
            using var doc = JsonDocument.Parse("{\"query_type\": \"system_summary\"}");
            var result = await WindowsToolRegistry.ExecuteToolAsync("get_system_info", doc.RootElement);

            Assert.True(result.Success);
            Assert.False(string.IsNullOrWhiteSpace(result.ResultMessage));
        }

        [Fact]
        public async Task ExecuteTool_WindowControlClose_RequiresConfirmation()
        {
            using var doc = JsonDocument.Parse("{\"action\": \"close\", \"target_app\": \"chrome\"}");
            var result = await WindowsToolRegistry.ExecuteToolAsync("window_control", doc.RootElement);

            Assert.True(result.RequiresConfirmation);
            Assert.Equal("close", result.PendingAction);
            Assert.Equal("chrome", result.PendingTarget);
            Assert.Contains("confirm", result.ResultMessage, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ExecuteTool_SetAssistantSettings_TriggersMuteEvent()
        {
            bool? receivedMute = null;
            Action<bool?> handler = mute => receivedMute = mute;
            WindowsToolRegistry.MicrophoneMuteToggled += handler;

            try
            {
                using var doc = JsonDocument.Parse("{\"mute_microphone\": true}");
                var result = await WindowsToolRegistry.ExecuteToolAsync("set_assistant_settings", doc.RootElement);

                Assert.True(result.Success);
                Assert.True(receivedMute);
            }
            finally
            {
                WindowsToolRegistry.MicrophoneMuteToggled -= handler;
            }
        }

        [Theory]
        [InlineData("search you tube", "search youtube")]
        [InlineData("search she you to search you tube", "search youtube")]
        [InlineData("open note pad", "open notepad")]
        [InlineData("open vs code", "open vscode")]
        [InlineData("search youtube for gta 6", "search youtube for gta 6")]
        [InlineData("find horror games on youtube", "find horror games on youtube")]
        [InlineData("play minecraft gameplay on youtube", "play minecraft gameplay on youtube")]
        public void NormalizeTranscript_NormalizesAccurately(string input, string expected)
        {
            string actual = VoiceEngine.NormalizeTranscript(input);
            Assert.Equal(expected, actual);
        }

        [Theory]
        [InlineData("Open Chrome", "open_application", "chrome")]
        [InlineData("Open Notepad", "open_application", "notepad")]
        [InlineData("Open Downloads", "open_folder", "downloads")]
        [InlineData("Open Calculator", "open_application", "calc")]
        [InlineData("Open YouTube", "open_url", "https://www.youtube.com")]
        public void DeterministicFastPath_MatchesBasicCommands(string speech, string expectedTool, string expectedArg)
        {
            bool matched = BuddyBrain.TryMatchDeterministicCommand(speech, out string tool, out JsonElement args, out _);
            Assert.True(matched, $"Expected '{speech}' to match deterministic fast-path.");
            Assert.Equal(expectedTool, tool);
            Assert.Contains(expectedArg, args.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void DeterministicFastPath_HandlesSearchYouTubeWithoutQuery()
        {
            bool matched = BuddyBrain.TryMatchDeterministicCommand("Search YouTube", out string tool, out JsonElement args, out _);
            Assert.True(matched);
            Assert.Equal("search_web", tool);
            Assert.True(args.TryGetProperty("engine", out var engineProp));
            Assert.Equal("youtube", engineProp.GetString());
            Assert.True(args.TryGetProperty("query", out var queryProp));
            Assert.Equal("", queryProp.GetString());
        }

        [Theory]
        [InlineData("Search YouTube for GTA 6", "GTA 6")]
        [InlineData("Find horror games on YouTube", "horror games")]
        [InlineData("Play Minecraft gameplay on YouTube", "Minecraft gameplay")]
        public void DeterministicFastPath_HandlesYouTubeQueries(string speech, string expectedQuery)
        {
            bool matched = BuddyBrain.TryMatchDeterministicCommand(speech, out string tool, out JsonElement args, out _);
            Assert.True(matched, $"Expected '{speech}' to match deterministic fast-path.");
            Assert.Equal("search_web", tool);
            Assert.True(args.TryGetProperty("engine", out var engineProp));
            Assert.Equal("youtube", engineProp.GetString());
            Assert.True(args.TryGetProperty("query", out var queryProp));
            Assert.Equal(expectedQuery, queryProp.GetString());
        }

        [Theory]
        [InlineData("Find good horror games")]
        [InlineData("Search for programming tutorials")]
        [InlineData("Open my Gamepad project")]
        [InlineData("Search YouTube for something interesting")]
        public void DeterministicFastPath_BypassesComplexIntentToLLM(string speech)
        {
            // If the query is complex or not in fixed deterministic commands,
            // "Search YouTube for something interesting" matches YouTube search with query "something interesting",
            // while "Find good horror games" (not on youtube) and "Open my Gamepad project" correctly route to LLM!
            if (speech.Contains("on YouTube", StringComparison.OrdinalIgnoreCase) || speech.StartsWith("Search YouTube for", StringComparison.OrdinalIgnoreCase))
            {
                // This routes as YouTube search
                bool matched = BuddyBrain.TryMatchDeterministicCommand(speech, out string tool, out _, out _);
                Assert.True(matched);
            }
            else
            {
                // These route to LLM!
                bool matched = BuddyBrain.TryMatchDeterministicCommand(speech, out _, out _, out _);
                Assert.False(matched, $"Expected '{speech}' to route to Qwen3 LLM.");
            }
        }

        [Fact]
        public async Task ProcessSpeechAsync_DeterministicCommand_EmitsExpectedProgressSequence()
        {
            var brain = new BuddyBrain();
            var states = new System.Collections.Generic.List<BrainState>();

            await brain.ProcessSpeechAsync("Open Notepad", progress =>
            {
                states.Add(progress.State);
            });

            Assert.Contains(BrainState.Understanding, states);
            Assert.Contains(BrainState.Executing, states);
            Assert.Contains(BrainState.Completed, states);
            Assert.Equal(BrainState.Completed, states.Last());
        }

        [Fact]
        public async Task ProcessSpeechAsync_ConfirmationFlow_CanBeConfirmedOrCancelled()
        {
            var brain = new BuddyBrain();
            var states = new System.Collections.Generic.List<BrainState>();

            // Trigger window close requiring confirmation
            await brain.ProcessSpeechAsync("Close Chrome", progress =>
            {
                states.Add(progress.State);
            });

            Assert.Equal(BrainState.AwaitingConfirmation, states.Last());

            // Cancel confirmation
            states.Clear();
            await brain.ProcessSpeechAsync("no", progress =>
            {
                states.Add(progress.State);
            });

            Assert.Equal(BrainState.Completed, states.Last());
        }

        [Fact]
        public async Task ClarificationFlow_ConfirmExecutesUnderlyingCommand()
        {
            var brain = new BuddyBrain();
            var states = new System.Collections.Generic.List<BrainState>();

            // Simulate uncertainty: Buddy flagged "Open Notepad" for clarification
            brain.SetPendingClarification("Open Notepad");
            Assert.Equal("clarification", brain.PendingAction);
            Assert.Equal("Open Notepad", brain.PendingTarget);

            // User confirms "yes"
            await brain.ProcessSpeechAsync("yes", progress =>
            {
                states.Add(progress.State);
            });

            // The underlying command ("Open Notepad") must have been executed
            Assert.Contains(BrainState.Understanding, states);
            Assert.Contains(BrainState.Executing, states);
            Assert.Equal(BrainState.Completed, states.Last());
            Assert.Null(brain.PendingAction);
        }

        [Fact]
        public async Task ClarificationFlow_CancelAbortsExecution()
        {
            var brain = new BuddyBrain();
            var states = new System.Collections.Generic.List<BrainState>();

            brain.SetPendingClarification("Close Chrome");

            // User cancels "no"
            await brain.ProcessSpeechAsync("cancel", progress =>
            {
                states.Add(progress.State);
            });

            Assert.Equal(BrainState.Completed, states.Last());
            Assert.Null(brain.PendingAction);
        }

        [Theory]
        [InlineData("Open Chrome.", "open chrome")]
        [InlineData("Search YouTube for GTA 6?", "search youtube for gta 6")]
        [InlineData("Launch VS Code!", "launch vscode")]
        [InlineData("Open Notepad...", "open notepad")]
        public void NormalizeTranscript_StripsWhisperPunctuation(string input, string expected)
        {
            string actual = VoiceEngine.NormalizeTranscript(input);
            Assert.Equal(expected, actual);
        }

        [Fact]
        public void WhisperTranscribeResponse_DeserializesCorrectly()
        {
            string json = "{\"text\": \"Open Chrome\", \"confidence\": 0.94, \"avg_logprob\": -0.15, \"no_speech_prob\": 0.01, \"is_uncertain\": false, \"duration_ms\": 58}";
            var resp = JsonSerializer.Deserialize<WhisperTranscribeResponse>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            Assert.NotNull(resp);
            Assert.Equal("Open Chrome", resp.Text);
            Assert.Equal(0.94, resp.Confidence);
            Assert.False(resp.IsUncertain);
            Assert.Equal(58, resp.DurationMs);
        }
    }
}
