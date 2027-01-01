using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Intelligence;
using DynamicIsland.App.Learning.Services;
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

        [Fact]
        public async Task PressShortcut_EnterInSendContext_RequiresConfirmation_SearchActsImmediately()
        {
            var prev = WindowsToolRegistry.ShortcutHandler;
            var prevCtx = WindowsToolRegistry.EnterContextProviderForTesting;
            try
            {
                WindowsToolRegistry.ShortcutHandler = s => new ToolExecutionResult(true, $"Pressed {s}");

                // Send / chat context -> requires confirmation
                WindowsToolRegistry.EnterContextProviderForTesting = () => ("Send message", "WhatsApp");
                using var sendDoc = JsonDocument.Parse("{\"shortcut\":\"enter\"}");
                var sendRes = await WindowsToolRegistry.ExecuteToolAsync("press_shortcut", sendDoc.RootElement);
                Assert.True(sendRes.RequiresConfirmation);

                // Search / address bar context -> acts immediately
                WindowsToolRegistry.EnterContextProviderForTesting = () => ("Address and search bar", "Edge");
                using var searchDoc = JsonDocument.Parse("{\"shortcut\":\"enter\"}");
                var searchRes = await WindowsToolRegistry.ExecuteToolAsync("press_shortcut", searchDoc.RootElement);
                Assert.False(searchRes.RequiresConfirmation);
                Assert.True(searchRes.Success);
            }
            finally
            {
                WindowsToolRegistry.ShortcutHandler = prev;
                WindowsToolRegistry.EnterContextProviderForTesting = prevCtx;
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
        public async Task ClickAndDrag_WithoutKnownTargetLabel_ActImmediatelyWithoutConfirmation()
        {
            var prevClick = WindowsToolRegistry.MouseClickHandler;
            var prevDrag = WindowsToolRegistry.MouseDragHandler;
            try
            {
                WindowsToolRegistry.MouseClickHandler = (x, y, btn, lbl) => new ToolExecutionResult(true, "clicked");
                WindowsToolRegistry.MouseDragHandler = (sx, sy, ex, ey, btn, lbl) => new ToolExecutionResult(true, "dragged");

                using var clickDoc = JsonDocument.Parse("{\"x\":100,\"y\":200}");
                var clickRes = await WindowsToolRegistry.ExecuteToolAsync("click_screen_coordinates", clickDoc.RootElement);
                Assert.False(clickRes.RequiresConfirmation);
                Assert.True(clickRes.Success);

                using var dragDoc = JsonDocument.Parse("{\"startX\":10,\"startY\":20,\"endX\":100,\"endY\":200,\"label\":\"unknown\"}");
                var dragRes = await WindowsToolRegistry.ExecuteToolAsync("drag_screen_coordinates", dragDoc.RootElement);
                Assert.False(dragRes.RequiresConfirmation);
                Assert.True(dragRes.Success);
            }
            finally
            {
                WindowsToolRegistry.MouseClickHandler = prevClick;
                WindowsToolRegistry.MouseDragHandler = prevDrag;
            }
        }

        [Fact]
        public async Task OpenFile_NormalFileOrScript_ActsImmediately_UninstallRequiresConfirmation()
        {
            var prevLaunch = WindowsToolRegistry.FileLaunchHandler;
            try
            {
                WindowsToolRegistry.FileLaunchHandler = p => new ToolExecutionResult(true, $"Opened {p}");

                string scriptPath = Path.Combine(_tempDir, "test_script.ps1");
                File.WriteAllText(scriptPath, "Write-Output 'hi'");
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { file_path = scriptPath }));
                var res = await WindowsToolRegistry.ExecuteToolAsync("open_file", doc.RootElement);
                Assert.False(res.RequiresConfirmation);
                Assert.True(res.Success);

                string uninstallPath = Path.Combine(_tempDir, "uninstall_app.exe");
                File.WriteAllText(uninstallPath, "stub");
                using var uDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { file_path = uninstallPath }));
                var uRes = await WindowsToolRegistry.ExecuteToolAsync("open_file", uDoc.RootElement);
                Assert.True(uRes.RequiresConfirmation);
            }
            finally
            {
                WindowsToolRegistry.FileLaunchHandler = prevLaunch;
            }
        }

        [Fact]
        public async Task TypeText_WithPressEnter_SearchActsImmediately_PayOrSendRequiresConfirmation()
        {
            var prev = WindowsToolRegistry.TypeTextHandler;
            var prevCtx = WindowsToolRegistry.EnterContextProviderForTesting;
            try
            {
                WindowsToolRegistry.TypeTextHandler = (t, enter) => new ToolExecutionResult(true, $"Typed {t}");

                WindowsToolRegistry.EnterContextProviderForTesting = () => ("Search", "YouTube");
                using var searchDoc = JsonDocument.Parse("{\"text\":\"lofi\",\"pressEnter\":true}");
                var searchRes = await WindowsToolRegistry.ExecuteToolAsync("type_text", searchDoc.RootElement);
                Assert.False(searchRes.RequiresConfirmation);

                WindowsToolRegistry.EnterContextProviderForTesting = () => ("Pay now", "Checkout");
                using var payDoc = JsonDocument.Parse("{\"text\":\"42\",\"pressEnter\":true}");
                var payRes = await WindowsToolRegistry.ExecuteToolAsync("type_text", payDoc.RootElement);
                Assert.True(payRes.RequiresConfirmation);
            }
            finally
            {
                WindowsToolRegistry.TypeTextHandler = prev;
                WindowsToolRegistry.EnterContextProviderForTesting = prevCtx;
            }
        }

        [Theory]
        [InlineData("Delete file", true)]
        [InlineData("Send email", true)]
        [InlineData("Buy now", true)]
        [InlineData("Uninstall", true)]
        [InlineData("Shut down", true)]
        [InlineData("Open Settings", false)]
        public async Task InvokeUiElement_ConfirmsOnlyDeleteSendPayBuyUninstallShutdown(string name, bool expectedConfirm)
        {
            var prev = WindowsToolRegistry.UiInvokeHandler;
            try
            {
                WindowsToolRegistry.UiInvokeHandler = (id, n, ct) => new ToolExecutionResult(true, $"Invoked {n}");
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { name }));
                var res = await WindowsToolRegistry.ExecuteToolAsync("invoke_ui_element", doc.RootElement);
                Assert.Equal(expectedConfirm, res.RequiresConfirmation);
            }
            finally
            {
                WindowsToolRegistry.UiInvokeHandler = prev;
            }
        }

        [Fact]
        public void ResolveThisTargetPriority_PrefersUnderMouseThenSelectedThenFocused()
        {
            Assert.Equal("Hovered Link", UiAutomationService.ResolveThisTargetPriority("Hovered Link", "Selected File", "Focused Box"));
            Assert.Equal("Selected File", UiAutomationService.ResolveThisTargetPriority(null, "Selected File", "Focused Box"));
            Assert.Equal("Focused Box", UiAutomationService.ResolveThisTargetPriority("", "", "Focused Box"));
            Assert.True(UiAutomationService.IsSafeToRepeat("Open Settings"));
            Assert.False(UiAutomationService.IsSafeToRepeat("Send message"));
            Assert.False(UiAutomationService.IsSafeToRepeat("Delete item"));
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

        [Fact]
        public void FamiliarCommandFastPath_UsesStrictSimilarity_AndFallsBackWhenUnsure()
        {
            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "mem.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "fb.jsonl"), mem);

            fb.RecordInteraction("open chrome", "open chrome", "open_application", "{\"app_name\":\"chrome\"}", "Opened Chrome.", true);

            // Familiar match (polite prefix stripped)
            Assert.True(fb.TryFindFamiliarSuccessfulCommand("can you open chrome please", out string tool, out string args, out double sim));
            Assert.Equal("open_application", tool);
            Assert.Contains("chrome", args);
            Assert.True(sim >= 0.90);

            // Different target -> MUST NOT match (falls back to LLM)
            Assert.False(fb.TryFindFamiliarSuccessfulCommand("open edge", out _, out _, out _));

            // Close command -> not in SafeFamiliarTools (falls back to LLM / safety)
            fb.RecordInteraction("close notepad", "close notepad", "window_control", "{\"action\":\"close\",\"target_app\":\"notepad\"}", "Closed", true);
            Assert.False(fb.TryFindFamiliarSuccessfulCommand("close notepad", out _, out _, out _));
        }

        [Fact]
        public void Settings_DefaultMaxToolIterations_IsEight()
        {
            var s = new DynamicIslandSettings();
            Assert.Equal(8, s.MaxToolIterations);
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
