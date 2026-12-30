using System;
using System.IO;
using DynamicIsland.App.Controls;
using DynamicIsland.App.Learning.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class AsrCorrectionServiceTests : IDisposable
    {
        private readonly string _tempDir;

        public AsrCorrectionServiceTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_asr_corr_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void ApplyCorrections_MatchesContextGuardedRule_AndPreventsFalsePositives()
        {
            var svc = new AsrCorrectionService(Path.Combine(_tempDir, "asr.json"));
            svc.AddOrUpdateRule("nero", "nirav", new[] { "name", "type" }, requireContext: true, isVerified: true);

            // Matching context -> corrects whole word while keeping raw separate
            var hit = svc.ApplyCorrections("type my name is nero");
            Assert.True(hit.WasCorrected);
            Assert.Equal("type my name is nero", hit.RawTranscript);
            Assert.Equal("type my name is nirav", hit.CorrectedTranscript);

            // Unrelated context -> does NOT blindly replace
            var miss = svc.ApplyCorrections("open nero burning rom");
            Assert.False(miss.WasCorrected);
            Assert.Equal("open nero burning rom", miss.CorrectedTranscript);

            // Partial word boundary -> does NOT corrupt "neuro"
            var partial = svc.ApplyCorrections("type my name is neuro");
            Assert.False(partial.WasCorrected);
            Assert.Equal("type my name is neuro", partial.CorrectedTranscript);
        }

        [Fact]
        public void ApplyCorrections_IgnoresUnverifiedRules()
        {
            var svc = new AsrCorrectionService(Path.Combine(_tempDir, "asr.json"));
            svc.AddOrUpdateRule("niro", "nirav", new[] { "name" }, requireContext: true, isVerified: false);

            var res = svc.ApplyCorrections("type my name is niro");
            Assert.False(res.WasCorrected);
            Assert.Equal("type my name is niro", res.CorrectedTranscript);
        }

        [Fact]
        public void FeedbackUi_RegistersAsrCorrectionLocally_AndExcludesFromQwenTraining()
        {
            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), mem);
            var asr = new AsrCorrectionService(Path.Combine(_tempDir, "asr.json"));

            var submitRes = AssistantFeedbackControl.SubmitCorrection(
                new FeedbackSubmissionRequest(
                    OriginalInstruction: "type my name is niro",
                    InterpretedSummary: "Typed \"my name is niro\"",
                    SelectedTool: "type_text",
                    SelectedArguments: "{\"text\":\"my name is niro\"}",
                    ExecutionResult: "Typed.",
                    Succeeded: true,
                    UserCorrection: "nirav"),
                fb,
                asr);

            Assert.True(submitRes.Submitted);
            Assert.False(submitRes.EligibleForTrainingDataset); // Personal ASR correction stays out of Qwen training

            // Next time Faster-Whisper hears "niro" in that context, ASR layer fixes it before BuddyBrain!
            var corrected = asr.ApplyCorrections("type my name is niro");
            Assert.True(corrected.WasCorrected);
            Assert.Equal("type my name is nirav", corrected.CorrectedTranscript);

            // Also works for full phrase corrections like "i said my name is nirav" on "type, my name is nero"
            var submitPhrase = AssistantFeedbackControl.SubmitCorrection(
                new FeedbackSubmissionRequest("type, my name is nero", "Typed", "type_text", "{}", "ok", true, "i said my name is nirav"),
                fb,
                asr);
            Assert.True(submitPhrase.Submitted);
            var correctedNero = asr.ApplyCorrections("type, my name is nero");
            Assert.True(correctedNero.WasCorrected);
            Assert.Equal("type, my name is nirav", correctedNero.CorrectedTranscript);
        }
    }
}
