using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Intelligence;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class Stage2ToolSafetyTests : IDisposable
    {
        private readonly string _tempDir;

        public Stage2ToolSafetyTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_stage2_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Theory]
        [InlineData("window_control")]
        [InlineData("control_media")]
        [InlineData("set_assistant_settings")]
        [InlineData("open_installed_app")]
        [InlineData("open_folder")]
        [InlineData("open_file")]
        [InlineData("find_files")]
        [InlineData("open_project_in_vscode")]
        public void AllowedIntelligenceTools_And_Definitions_IncludeAllNewlyExposedTools(string toolName)
        {
            Assert.Contains(toolName, WindowsToolRegistry.AllowedIntelligenceTools);
            var defs = WindowsToolRegistry.GetSafeIntelligenceToolDefinitions();
            Assert.Contains(defs, d => string.Equals(d.Name, toolName, StringComparison.OrdinalIgnoreCase));
        }

        [Theory]
        [InlineData("enter")]
        [InlineData("ctrl+w")]
        public async Task PressShortcut_RiskyKeys_RequireUserConfirmation(string shortcut)
        {
            var prev = WindowsToolRegistry.ShortcutHandler;
            try
            {
                WindowsToolRegistry.ShortcutHandler = null;
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { shortcut }));
                var res = await WindowsToolRegistry.ExecuteToolAsync("press_shortcut", doc.RootElement);
                Assert.True(res.RequiresConfirmation);
                Assert.Equal("press_shortcut", res.PendingAction);
            }
            finally
            {
                WindowsToolRegistry.ShortcutHandler = prev;
            }
        }

        [Theory]
        [InlineData("alt+f4")]
        [InlineData("del")]
        public async Task PressShortcut_DisallowedDestructiveKeys_AreRejectedByAllowlist(string shortcut)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { shortcut }));
            var res = await WindowsToolRegistry.ExecuteToolAsync("press_shortcut", doc.RootElement);
            Assert.False(res.Success);
            Assert.Contains("allowlist", res.ResultMessage, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ClickAndDrag_WithoutKnownTargetLabel_RequireUserConfirmation()
        {
            var prevClick = WindowsToolRegistry.MouseClickHandler;
            var prevDrag = WindowsToolRegistry.MouseDragHandler;
            try
            {
                WindowsToolRegistry.MouseClickHandler = null;
                WindowsToolRegistry.MouseDragHandler = null;

                using var clickDoc = JsonDocument.Parse("{\"x\":100,\"y\":200}");
                var clickRes = await WindowsToolRegistry.ExecuteToolAsync("click_screen_coordinates", clickDoc.RootElement);
                Assert.True(clickRes.RequiresConfirmation);
                Assert.Equal("click_screen_coordinates", clickRes.PendingAction);

                using var dragDoc = JsonDocument.Parse("{\"startX\":10,\"startY\":20,\"endX\":100,\"endY\":200,\"label\":\"unknown\"}");
                var dragRes = await WindowsToolRegistry.ExecuteToolAsync("drag_screen_coordinates", dragDoc.RootElement);
                Assert.True(dragRes.RequiresConfirmation);
                Assert.Equal("drag_screen_coordinates", dragRes.PendingAction);
            }
            finally
            {
                WindowsToolRegistry.MouseClickHandler = prevClick;
                WindowsToolRegistry.MouseDragHandler = prevDrag;
            }
        }

        [Fact]
        public async Task OpenFile_ExecutableOrScript_RequiresUserConfirmation()
        {
            string scriptPath = Path.Combine(_tempDir, "test_script.ps1");
            File.WriteAllText(scriptPath, "Write-Output 'hi'");

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { file_path = scriptPath }));
            var res = await WindowsToolRegistry.ExecuteToolAsync("open_file", doc.RootElement);
            Assert.True(res.RequiresConfirmation);
            Assert.Equal("open_file", res.PendingAction);
        }

        [Fact]
        public async Task TypeText_WithPressEnter_RequiresUserConfirmation()
        {
            var prev = WindowsToolRegistry.TypeTextHandler;
            try
            {
                WindowsToolRegistry.TypeTextHandler = null;
                using var doc = JsonDocument.Parse("{\"text\":\"hello\",\"pressEnter\":true}");
                var res = await WindowsToolRegistry.ExecuteToolAsync("type_text", doc.RootElement);
                Assert.True(res.RequiresConfirmation);
                Assert.Equal("type_text", res.PendingAction);
            }
            finally
            {
                WindowsToolRegistry.TypeTextHandler = prev;
            }
        }

        [Fact]
        public void AutoAttachScreenOnIntelligenceTurn_DefaultsToFalse()
        {
            Assert.False(BuddyBrain.AutoAttachScreenOnIntelligenceTurn);
        }

        [Fact]
        public async Task SavePromptChoice_WaitForUserAnswer_NeverChoosesAutomatically()
        {
            var prevHandler = WindowsToolRegistry.SavePromptChoiceHandler;
            string? capturedChoice = null;
            try
            {
                WindowsToolRegistry.SavePromptChoiceHandler = (targetJson, choice) =>
                {
                    capturedChoice = choice;
                    return new ToolExecutionResult(true, $"Closed Notepad without saving.");
                };

                var brain = new BuddyBrain();
                brain.SetPendingConfirmationForTesting("save_prompt_choice", "{\"window_handle\":123,\"process_id\":456,\"app_name\":\"Notepad\"}", DateTime.UtcNow);

                BrainProgress? last = null;
                await brain.ProcessSpeechAsync("something unrelated", p => last = p);
                Assert.Null(capturedChoice);
                Assert.Equal(BrainState.AwaitingConfirmation, last?.State);
                Assert.Contains("Save, don't save, or cancel?", last?.DisplayText ?? "");

                await brain.ProcessSpeechAsync("don't save", p => last = p);
                Assert.Equal("dont_save", capturedChoice);
                Assert.Contains("without saving", last?.ResultText ?? "");
            }
            finally
            {
                WindowsToolRegistry.SavePromptChoiceHandler = prevHandler;
            }
        }

        [Fact]
        public async Task BuddyBrain_NeverRepeatsFailedOrSucceededActionUnchanged()
        {
            int execCount = 0;
            var prevUrlHandler = WindowsToolRegistry.UrlLaunchHandler;
            try
            {
                WindowsToolRegistry.UrlLaunchHandler = url =>
                {
                    execCount++;
                    return new ToolExecutionResult(false, $"Failed to open '{url}'.");
                };

                var provider = new RepeatAttemptProvider("open_url", "{\"url\":\"https://example.com\"}");
                var brain = new BuddyBrain(provider);
                BrainProgress? last = null;
                await brain.ProcessSpeechAsync("open example.com", p => last = p);

                Assert.Equal(1, execCount);
                Assert.Contains("stopped", last?.ResultText ?? "", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                WindowsToolRegistry.UrlLaunchHandler = prevUrlHandler;
            }
        }

        [Fact]
        public async Task YouTubeOpen_And_SearchWeb_UseCorrectUrls()
        {
            string? lastUrl = null;
            var prevUrlHandler = WindowsToolRegistry.UrlLaunchHandler;
            try
            {
                WindowsToolRegistry.UrlLaunchHandler = url =>
                {
                    lastUrl = url;
                    return new ToolExecutionResult(true, $"Launched {url}");
                };

                using var ytOpenDoc = JsonDocument.Parse("{\"query\":\"open\",\"engine\":\"youtube\",\"new_tab\":true}");
                var ytRes = await WindowsToolRegistry.ExecuteToolAsync("search_web", ytOpenDoc.RootElement);
                Assert.True(ytRes.Success);
                Assert.Equal("https://www.youtube.com", lastUrl);

                using var ytUtubeDoc = JsonDocument.Parse("{\"query\":\"utube\",\"engine\":\"youtube\",\"new_tab\":true}");
                var utubeRes = await WindowsToolRegistry.ExecuteToolAsync("search_web", ytUtubeDoc.RootElement);
                Assert.True(utubeRes.Success);
                Assert.Equal("https://www.youtube.com", lastUrl);
            }
            finally
            {
                WindowsToolRegistry.UrlLaunchHandler = prevUrlHandler;
            }
        }

        private sealed class RepeatAttemptProvider : IIntelligenceProvider
        {
            private readonly string _toolName;
            private readonly string _argsJson;
            private int _turn;

            public RepeatAttemptProvider(string toolName, string argsJson)
            {
                _toolName = toolName;
                _argsJson = argsJson;
            }

            public string ProviderName => "RepeatMock";
            public string ModelName => "mock";

            public Task<AssistantResponse> ChatAsync(AssistantRequest request, CancellationToken ct = default)
            {
                _turn++;
                if (_turn <= 2)
                {
                    using var doc = JsonDocument.Parse(_argsJson);
                    return Task.FromResult(new AssistantResponse
                    {
                        Success = true,
                        ToolCalls = new List<AssistantToolCall>
                        {
                            new() { Id = $"tc_{_turn}", Name = _toolName, Arguments = doc.RootElement.Clone() }
                        }
                    });
                }

                return Task.FromResult(new AssistantResponse
                {
                    Success = true,
                    Content = "Stopped repeating."
                });
            }

            public Task<IntelligenceHealthResult> CheckHealthAsync(CancellationToken ct = default)
                => Task.FromResult(new IntelligenceHealthResult { IsReachable = true });
        }
    }
}
