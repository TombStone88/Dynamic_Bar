using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Intelligence;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Learning.Services;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class LearningPhase8StageATests : IDisposable
    {
        private readonly string _tempDir;

        public LearningPhase8StageATests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_learning_p8a_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void StructuredCorrection_WithExplicitExpectedToolAndArgs_PersistsAsVerified()
        {
            string fbPath = Path.Combine(_tempDir, "feedback.jsonl");
            var memSvc = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fbSvc = new FeedbackLearningService(fbPath, memSvc);

            var rec = fbSvc.RecordExplicitCorrection(
                originalInstruction: "Open Chrome",
                selectedTool: "open_application",
                selectedArguments: "{\"app_name\":\"edge\"}",
                executionResult: "Edge opened.",
                userCorrection: "I asked you to open Chrome, not Edge.",
                expectedBehavior: "Open Chrome via open_application",
                failureKind: FailureCategory.ToolSelectionError,
                expectedTool: "open_application",
                expectedArguments: "{\"app_name\":\"chrome\"}");

            Assert.True(rec.IsVerifiedCorrection);
            Assert.Equal("open_application", rec.ExpectedTool);
            Assert.Equal("{\"app_name\":\"chrome\"}", rec.ExpectedArguments);

            var loaded = Assert.Single(fbSvc.GetRecentRecords(10));
            Assert.True(loaded.IsVerifiedCorrection);
            Assert.Equal("open_application", loaded.ExpectedTool);
            Assert.Equal("{\"app_name\":\"chrome\"}", loaded.ExpectedArguments);
        }

        [Fact]
        public void AmbiguousNaturalLanguageCorrection_DoesNotGuessToolArgs_AndStaysUnverified()
        {
            string fbPath = Path.Combine(_tempDir, "feedback.jsonl");
            var memSvc = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fbSvc = new FeedbackLearningService(fbPath, memSvc);

            fbSvc.RecordInteraction("do the thing", "do the thing", "click_screen_coordinates", "{\"x\":10,\"y\":20}", "Clicked", true);
            bool detected = fbSvc.TryDetectAndRecordCorrection("No, that's not what I meant.", out var updated);

            Assert.True(detected);
            Assert.NotNull(updated);
            Assert.False(updated!.IsVerifiedCorrection);
            Assert.Null(updated.ExpectedTool);
            Assert.Null(updated.ExpectedArguments);
        }

        [Fact]
        public void UnambiguousOpenAppCorrection_PopulatesExpectedToolAndArgs_AndVerifies()
        {
            string fbPath = Path.Combine(_tempDir, "feedback.jsonl");
            var memSvc = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fbSvc = new FeedbackLearningService(fbPath, memSvc);

            fbSvc.RecordInteraction("open chrome", "open chrome", "open_application", "{\"app_name\":\"edge\"}", "Edge opened.", true);
            bool detected = fbSvc.TryDetectAndRecordCorrection("I asked you to open Chrome, not Edge.", out var updated);

            Assert.True(detected);
            Assert.NotNull(updated);
            Assert.True(updated!.IsVerifiedCorrection);
            Assert.Equal("open_application", updated.ExpectedTool);
            Assert.Contains("Chrome", updated.ExpectedArguments, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void BackwardCompatibility_OldJsonlRecordWithoutStageAFields_LoadsCleanly()
        {
            string fbPath = Path.Combine(_tempDir, "feedback.jsonl");
            string legacyJson = "{\"Id\":\"abc12345\",\"TimestampUtc\":\"2026-12-28T10:00:00Z\",\"OriginalInstruction\":\"open notepad\",\"InterpretedIntent\":\"open notepad\",\"SelectedTool\":\"open_application\",\"SelectedArguments\":\"{\\\"app_name\\\":\\\"notepad\\\"}\",\"ExecutionResult\":\"Notepad opened.\",\"Succeeded\":true,\"FailureKind\":0,\"UserCorrection\":null,\"ExpectedBehavior\":null}";
            File.WriteAllText(fbPath, legacyJson + Environment.NewLine);

            var memSvc = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fbSvc = new FeedbackLearningService(fbPath, memSvc);

            var loaded = Assert.Single(fbSvc.GetRecentRecords(10));
            Assert.Equal("abc12345", loaded.Id);
            Assert.Null(loaded.ExpectedTool);
            Assert.Null(loaded.ExpectedArguments);
            Assert.False(loaded.IsVerifiedCorrection);
            Assert.Null(loaded.ObservationContext);
        }

        [Fact]
        public void SanitizeObservationContext_BoundsLength_StripsClipboard_ExcludesScreenshots_AndRedactsSecrets()
        {
            // Excludes capture_screen & data URIs
            Assert.Null(FeedbackLearningService.SanitizeObservationContext("some screenshot text", "capture_screen"));
            Assert.Null(FeedbackLearningService.SanitizeObservationContext("data:image/jpeg;base64,/9j/4AAQ", "inspect_ui_tree"));

            // Strips clipboardPreview from get_active_context and redacts secrets
            string activeCtxJson = "{\"windowTitle\":\"Edge\",\"processName\":\"msedge\",\"selectedItems\":[\"Link 1\"],\"clipboardPreview\":\"api_key=sk-secret1234567890abcdef\"}";
            string? sanitizedCtx = FeedbackLearningService.SanitizeObservationContext(activeCtxJson, "get_active_context");
            Assert.NotNull(sanitizedCtx);
            Assert.DoesNotContain("clipboardPreview", sanitizedCtx);
            Assert.DoesNotContain("sk-secret1234567890abcdef", sanitizedCtx);
            Assert.Contains("Edge", sanitizedCtx);

            // Caps long inspect_ui_tree output to 600 chars + "..."
            string hugeTree = new string('A', 1200) + " token=my_secret_token_999";
            string? bounded = FeedbackLearningService.SanitizeObservationContext(hugeTree, "inspect_ui_tree", maxChars: 600);
            Assert.NotNull(bounded);
            Assert.True(bounded!.Length <= 603);
            Assert.DoesNotContain("my_secret_token_999", bounded);
        }

        [Fact]
        public async Task BuddyBrain_PrecedingInspectUiTreeObservation_IsCapturedOnNextToolCall()
        {
            var profile = new UserProfileService(Path.Combine(_tempDir, "profile.json"));
            var memory = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fbSvc = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), memory);

            var prevUiHandler = WindowsToolRegistry.UiInspectionHandler;
            var prevClickHandler = WindowsToolRegistry.MouseClickHandler;
            var prevAuto = BuddyBrain.AutoAttachScreenOnIntelligenceTurn;

            WindowsToolRegistry.UiInspectionHandler = () => new ToolExecutionResult(true, "[{\"name\":\"Spider-Man\",\"controlType\":\"Hyperlink\",\"centerX\":285,\"centerY\":365}]");
            WindowsToolRegistry.MouseClickHandler = (x, y, btn, _) => new ToolExecutionResult(true, $"Mock clicked {btn} at ({x},{y})");
            BuddyBrain.AutoAttachScreenOnIntelligenceTurn = false;

            try
            {
                var mock = new StubTwoTurnProvider();
                var brain = new BuddyBrain(mock, profileService: profile, memoryService: memory, feedbackService: fbSvc);

                await brain.ProcessSpeechAsync("inspect the page and click the Spider-Man link", _ => { });

                var records = fbSvc.GetRecentRecords(10);
                Assert.Equal(2, records.Count);
                Assert.Equal("inspect_ui_tree", records[0].SelectedTool);
                Assert.Null(records[0].ObservationContext);
                Assert.Equal("click_screen_coordinates", records[1].SelectedTool);
                Assert.NotNull(records[1].ObservationContext);
                Assert.Contains("Spider-Man", records[1].ObservationContext);
            }
            finally
            {
                WindowsToolRegistry.UiInspectionHandler = prevUiHandler;
                WindowsToolRegistry.MouseClickHandler = prevClickHandler;
                BuddyBrain.AutoAttachScreenOnIntelligenceTurn = prevAuto;
            }
        }

        private sealed class StubTwoTurnProvider : IIntelligenceProvider
        {
            private int _turn;
            public string ProviderName => "Stub";
            public string ModelName => "stub";

            public Task<AssistantResponse> ChatAsync(AssistantRequest request, System.Threading.CancellationToken ct = default)
            {
                _turn++;
                if (_turn == 1)
                {
                    return Task.FromResult(new AssistantResponse
                    {
                        Success = true,
                        ToolCalls = new[]
                        {
                            new AssistantToolCall { Id = "t1", Name = "inspect_ui_tree", Arguments = JsonDocument.Parse("{}").RootElement }
                        }
                    });
                }
                if (_turn == 2)
                {
                    return Task.FromResult(new AssistantResponse
                    {
                        Success = true,
                        ToolCalls = new[]
                        {
                            new AssistantToolCall { Id = "t2", Name = "click_screen_coordinates", Arguments = JsonDocument.Parse("{\"x\":285,\"y\":365}").RootElement }
                        }
                    });
                }
                return Task.FromResult(new AssistantResponse { Success = true, Content = "Opened the Spider-Man link." });
            }

            public Task<IntelligenceHealthResult> CheckHealthAsync(System.Threading.CancellationToken ct = default)
                => Task.FromResult(new IntelligenceHealthResult { IsReachable = true, IsModelAvailable = true, ModelName = "stub" });
        }
    }
}
