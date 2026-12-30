using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Intelligence;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Learning.Services;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class AutoCorrectionServiceTests : IDisposable
    {
        private readonly string _tempDir;

        public AutoCorrectionServiceTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_autocorr_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void Correct_AppliesPersonalAndCommonRules_WithContext_AndPreservesRaw()
        {
            var asr = new AsrCorrectionService(Path.Combine(_tempDir, "asr.json"));
            asr.AddOrUpdateRule("niro", "nirav", new[] { "name", "type" }, requireContext: true, isVerified: true);
            var auto = new AutoCorrectionService(asr);

            var personalRes = auto.Correct("type my name is niro", confidence: 0.80);
            Assert.True(personalRes.WasCorrected);
            Assert.Equal("type my name is niro", personalRes.RawTranscript);
            Assert.Equal("type my name is nirav", personalRes.CorrectedTranscript);
            Assert.False(personalRes.SkippedDueToLowConfidence);

            var commonRes = auto.Correct("open not bad", confidence: 0.75);
            Assert.True(commonRes.WasCorrected);
            Assert.Equal("open not bad", commonRes.RawTranscript);
            Assert.Equal("open notepad", commonRes.CorrectedTranscript);
        }

        [Fact]
        public void Correct_NeverChangesCommands_WhenConfidenceIsLow()
        {
            var asr = new AsrCorrectionService(Path.Combine(_tempDir, "asr.json"));
            asr.AddOrUpdateRule("niro", "nirav", new[] { "name" }, requireContext: true, isVerified: true);
            var auto = new AutoCorrectionService(asr);

            var lowPersonal = auto.Correct("type my name is niro", confidence: 0.25);
            Assert.False(lowPersonal.WasCorrected);
            Assert.True(lowPersonal.SkippedDueToLowConfidence);
            Assert.Equal("type my name is niro", lowPersonal.CorrectedTranscript);

            var lowCommon = auto.Correct("open not bad", confidence: 0.30);
            Assert.False(lowCommon.WasCorrected);
            Assert.True(lowCommon.SkippedDueToLowConfidence);
            Assert.Equal("open not bad", lowCommon.CorrectedTranscript);
        }

        [Fact]
        public void Correct_PreventsFalsePositives_InUnrelatedContext()
        {
            var asr = new AsrCorrectionService(Path.Combine(_tempDir, "asr.json"));
            asr.AddOrUpdateRule("nero", "nirav", new[] { "name" }, requireContext: true, isVerified: true);
            var auto = new AutoCorrectionService(asr);

            var conv = auto.Correct("that movie was not bad at all", confidence: 0.90);
            Assert.False(conv.WasCorrected);
            Assert.Equal("that movie was not bad at all", conv.CorrectedTranscript);

            var appName = auto.Correct("open nero burning rom", confidence: 0.90);
            Assert.False(appName.WasCorrected);
            Assert.Equal("open nero burning rom", appName.CorrectedTranscript);
        }

        [Fact]
        public async Task FeedbackSync_CorrectsNeroToNirav_AndTypesNiravDirectly()
        {
            var asr = new AsrCorrectionService(Path.Combine(_tempDir, "asr.json"));
            int synced = asr.SyncFromFeedbackRecords(new[]
            {
                new InteractionFeedbackRecord
                {
                    OriginalInstruction = "type, my name is nero",
                    UserCorrection = "i said my name is nirav"
                }
            });
            Assert.Equal(1, synced);

            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "memories.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "feedback.jsonl"), mem);
            var profile = new UserProfileService(Path.Combine(_tempDir, "profile.json"));
            var spyLlm = new FailIfCalledIntelligenceProvider();
            var brain = new BuddyBrain(spyLlm, profileService: profile, memoryService: mem, feedbackService: fb, asrCorrectionService: asr);

            var prevType = WindowsToolRegistry.TypeTextHandler;
            string? typedText = null;
            bool inspectCalled = false;
            var prevInspect = WindowsToolRegistry.UiInspectionHandler;
            try
            {
                WindowsToolRegistry.TypeTextHandler = (text, enter) =>
                {
                    typedText = text;
                    return new ToolExecutionResult(true, $"Typed \"{text}\".");
                };
                WindowsToolRegistry.UiInspectionHandler = () =>
                {
                    inspectCalled = true;
                    return new ToolExecutionResult(true, "[]");
                };

                await brain.ProcessSpeechAsync("Type My Name is Nero", _ => { });
                Assert.Equal("My Name is Nirav", typedText);
                Assert.False(spyLlm.WasCalled);
                Assert.False(inspectCalled);

                typedText = null;
                await brain.ProcessSpeechAsync("type Nero", _ => { });
                Assert.Equal("Nirav", typedText);
                Assert.False(spyLlm.WasCalled);
            }
            finally
            {
                WindowsToolRegistry.TypeTextHandler = prevType;
                WindowsToolRegistry.UiInspectionHandler = prevInspect;
            }
        }

        [Fact]
        public async Task DirectTextTyping_TypeHello_UsesTypeTextDirectlyWithoutUiInspection()
        {
            Assert.True(BuddyBrain.TryMatchDeterministicCommand("type hello", out string tool, out var args, out _));
            Assert.Equal("type_text", tool);
            Assert.Equal("hello", args.GetProperty("text").GetString());

            // Screen-element-targeted typing should still route to AI agent
            Assert.False(BuddyBrain.TryMatchDeterministicCommand("type hello in the search box", out _, out _, out _));

            var mem = new LongTermMemoryService(Path.Combine(_tempDir, "memories2.json"));
            var fb = new FeedbackLearningService(Path.Combine(_tempDir, "feedback2.jsonl"), mem);
            var profile = new UserProfileService(Path.Combine(_tempDir, "profile2.json"));
            var asr = new AsrCorrectionService(Path.Combine(_tempDir, "asr2.json"));
            var spyLlm = new FailIfCalledIntelligenceProvider();
            var brain = new BuddyBrain(spyLlm, profileService: profile, memoryService: mem, feedbackService: fb, asrCorrectionService: asr);

            var prevType = WindowsToolRegistry.TypeTextHandler;
            var prevInspect = WindowsToolRegistry.UiInspectionHandler;
            string? typedText = null;
            bool inspectCalled = false;
            try
            {
                WindowsToolRegistry.TypeTextHandler = (text, enter) =>
                {
                    typedText = text;
                    return new ToolExecutionResult(true, $"Typed \"{text}\".");
                };
                WindowsToolRegistry.UiInspectionHandler = () =>
                {
                    inspectCalled = true;
                    return new ToolExecutionResult(true, "[]");
                };

                await brain.ProcessSpeechAsync("type hello", _ => { });

                Assert.Equal("hello", typedText);
                Assert.False(spyLlm.WasCalled);
                Assert.False(inspectCalled);
            }
            finally
            {
                WindowsToolRegistry.TypeTextHandler = prevType;
                WindowsToolRegistry.UiInspectionHandler = prevInspect;
            }
        }

        private sealed class FailIfCalledIntelligenceProvider : IIntelligenceProvider
        {
            public bool WasCalled { get; private set; }
            public string ProviderName => "FailIfCalled";
            public string ModelName => "none";

            public Task<AssistantResponse> ChatAsync(
                AssistantRequest request,
                CancellationToken ct = default)
            {
                WasCalled = true;
                return Task.FromResult(new AssistantResponse { Success = true, Content = "Should not be called" });
            }

            public Task<IntelligenceHealthResult> CheckHealthAsync(CancellationToken ct = default)
                => Task.FromResult(new IntelligenceHealthResult { IsReachable = true });
        }
    }
}
