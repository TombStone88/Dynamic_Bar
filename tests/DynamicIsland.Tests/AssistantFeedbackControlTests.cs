using System;
using System.IO;
using DynamicIsland.App.Controls;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Learning.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class AssistantFeedbackControlTests : IDisposable
    {
        private readonly string _tempDir;

        public AssistantFeedbackControlTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_feedback_ui_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void SubmitCorrection_PreservesContext_RecordsCorrection_AndPromotesMemory()
        {
            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), mem);

            var res = AssistantFeedbackControl.SubmitCorrection(
                new FeedbackSubmissionRequest(
                    OriginalInstruction: "Open Chrome",
                    InterpretedSummary: "Edge opened.",
                    SelectedTool: "open_application",
                    SelectedArguments: "{\"app_name\":\"edge\"}",
                    ExecutionResult: "Edge opened.",
                    Succeeded: true,
                    UserCorrection: "I asked you to open Chrome, not Edge."),
                fb);

            Assert.True(res.Submitted);
            Assert.NotNull(res.Record);
            Assert.Equal("Open Chrome", res.Record!.OriginalInstruction);
            Assert.Equal("open_application", res.Record.SelectedTool);
            Assert.Equal("{\"app_name\":\"edge\"}", res.Record.SelectedArguments);
            Assert.Equal("I asked you to open Chrome, not Edge.", res.Record.UserCorrection);
            Assert.False(res.EligibleForTrainingDataset); // Unverified prose correction is safely excluded from auto-training

            var memories = mem.RetrieveRelevant("open chrome", maxResults: 3);
            Assert.Single(memories);
            Assert.Equal(MemoryCategory.PreviousCorrection, memories[0].Category);
            Assert.DoesNotContain("unknown({})", memories[0].Content);
        }

        [Fact]
        public void SubmitCorrection_CorrectedText_StoresMeaningfulMemory_AndStaysUnverifiedForTraining()
        {
            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), mem);

            var res = AssistantFeedbackControl.SubmitCorrection(
                new FeedbackSubmissionRequest(
                    OriginalInstruction: "type my name is niro",
                    InterpretedSummary: "I've typed \"my name is niro\".",
                    SelectedTool: "type_text",
                    SelectedArguments: "{\"text\":\"my name is niro\"}",
                    ExecutionResult: "Typed.",
                    Succeeded: true,
                    UserCorrection: "nirav"),
                fb);

            Assert.True(res.Submitted);
            Assert.False(res.Record!.IsVerifiedCorrection);
            Assert.Null(res.Record.ExpectedTool);
            Assert.False(res.EligibleForTrainingDataset);

            var memories = mem.RetrieveRelevant("type my name is niro", maxResults: 3);
            Assert.Single(memories);
            Assert.Contains("ASR/text correction", memories[0].Content);
            Assert.Contains("nirav", memories[0].Content);
            Assert.DoesNotContain("unknown({})", memories[0].Content);
        }

        [Fact]
        public void SubmitCorrection_UnambiguousOpenAppIntent_VerifiesAndBecomesTrainingEligible()
        {
            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), mem);

            var res = AssistantFeedbackControl.SubmitCorrection(
                new FeedbackSubmissionRequest(
                    OriginalInstruction: "open not bad",
                    InterpretedSummary: "Opened wrong app.",
                    SelectedTool: "open_application",
                    SelectedArguments: "{\"app_name\":\"edge\"}",
                    ExecutionResult: "Edge opened.",
                    Succeeded: true,
                    UserCorrection: "open notepad"),
                fb);

            Assert.True(res.Submitted);
            Assert.True(res.Record!.IsVerifiedCorrection);
            Assert.Equal("open_application", res.Record.ExpectedTool);
            Assert.Contains("notepad", res.Record.ExpectedArguments, StringComparison.OrdinalIgnoreCase);
            Assert.True(res.EligibleForTrainingDataset);
        }

        [Fact]
        public void SubmitCorrection_MultiStepOrAmbiguousClarification_StaysUnverifiedAndExcludedFromTraining()
        {
            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), mem);

            var multiStep = AssistantFeedbackControl.SubmitCorrection(
                new FeedbackSubmissionRequest("open not burden type hello", "Typed wrong", "unknown", "{}", "ok", true, "open notepad and type hello"),
                fb);
            Assert.False(multiStep.Record!.IsVerifiedCorrection);
            Assert.Null(multiStep.Record.ExpectedTool);
            Assert.False(multiStep.EligibleForTrainingDataset);

            var clarif = AssistantFeedbackControl.SubmitCorrection(
                new FeedbackSubmissionRequest("do the thing", "Clicked", "click_screen_coordinates", "{}", "ok", true, "No, that's not what I meant."),
                fb);
            Assert.False(clarif.Record!.IsVerifiedCorrection);
            Assert.Null(clarif.Record.ExpectedTool);
            Assert.False(clarif.EligibleForTrainingDataset);
        }

        [Fact]
        public void SubmitCorrection_RejectsEmptyCorrection()
        {
            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), mem);

            var res = AssistantFeedbackControl.SubmitCorrection(
                new FeedbackSubmissionRequest("open edge", "opened edge", "open_application", "{}", "ok", true, "   "),
                fb);

            Assert.False(res.Submitted);
            Assert.Null(res.Record);
            Assert.Empty(fb.GetRecentRecords(10));
        }
    }
}
