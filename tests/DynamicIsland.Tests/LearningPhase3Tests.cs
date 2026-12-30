using System;
using System.IO;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Learning.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class LearningPhase3Tests : IDisposable
    {
        private readonly string _tempDir;

        public LearningPhase3Tests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_learning_p3_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void ClassifyFailure_DistinguishesEnvironmentErrorsFromArgumentAndToolErrors()
        {
            Assert.Equal(FailureCategory.EnvironmentOrAppFailure,
                FeedbackLearningService.ClassifyFailure("open_application", "Could not locate application 'brio' on this system."));

            Assert.Equal(FailureCategory.IncorrectArguments,
                FeedbackLearningService.ClassifyFailure("type_text", "Missing or invalid 'text' argument for type_text: expected string."));

            Assert.Equal(FailureCategory.ToolSelectionError,
                FeedbackLearningService.ClassifyFailure("shell_exec", "Unknown tool 'shell_exec'"));
        }

        [Fact]
        public void FeedbackLearning_UserCorrection_UpdatesRecordAndCreatesVerifiedMemory()
        {
            var memSvc = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fbSvc = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), memSvc);

            fbSvc.RecordInteraction(
                originalInstruction: "Open Chrome",
                interpretedIntent: "open browser",
                selectedTool: "open_application",
                selectedArguments: "{\"app_name\":\"edge\"}",
                executionResult: "Edge opened.",
                succeeded: true);

            bool detected = fbSvc.TryDetectAndRecordCorrection("I asked you to open Chrome, not Edge.", out var updated);
            Assert.True(detected);
            Assert.NotNull(updated);
            Assert.Equal(FailureCategory.ToolSelectionError, updated!.FailureKind);

            var memories = memSvc.RetrieveRelevant("open chrome", maxResults: 3);
            Assert.Single(memories);
            Assert.Equal(MemoryCategory.PreviousCorrection, memories[0].Category);
            Assert.True(memories[0].IsVerified);
            Assert.Contains("Chrome", memories[0].Content, StringComparison.OrdinalIgnoreCase);
        }
    }
}
