using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Learning.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class LearningPhase8StageBTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _fbPath;
        private readonly string _memPath;
        private readonly string _trainRoot;
        private readonly string _heldOutPath;

        public LearningPhase8StageBTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_learning_p8b_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _fbPath = Path.Combine(_tempDir, "feedback.jsonl");
            _memPath = Path.Combine(_tempDir, "memories.json");
            _trainRoot = Path.Combine(_tempDir, "Training");
            _heldOutPath = Path.Combine(_tempDir, "held_out_eval.json");
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void Curator_AcceptsEligibleVerifiedAndSuccessful_RejectsAmbiguousEnvAndSensitive()
        {
            var mem = new LongTermMemoryService(_memPath);
            var fb = new FeedbackLearningService(_fbPath, mem);

            // 1. Eligible successful executions (5 total so deterministic 80/20 split populates val.jsonl too)
            fb.RecordInteraction("scroll down", "scroll down", "scroll_screen", "{\"direction\":\"down\"}", "Scrolled down", true);
            fb.RecordInteraction("scroll up", "scroll up", "scroll_screen", "{\"direction\":\"up\"}", "Scrolled up", true);
            fb.RecordInteraction("open notepad", "open notepad", "open_application", "{\"app_name\":\"notepad\"}", "Opened", true);
            fb.RecordInteraction("check battery", "check battery", "get_system_info", "{\"query_type\":\"battery\"}", "80%", true);

            // 2. Eligible verified correction
            fb.RecordExplicitCorrection("open chrome", "open_application", "{\"app_name\":\"edge\"}", "Edge opened",
                "I asked for Chrome", "Open Chrome", FailureCategory.ToolSelectionError,
                expectedTool: "open_application", expectedArguments: "{\"app_name\":\"chrome\"}", isVerified: true);

            // 3. Rejected: ambiguous unverified correction
            fb.RecordExplicitCorrection("do that", "click_screen_coordinates", "{\"x\":10,\"y\":20}", "Clicked",
                "No, wrong", "Do it right", FailureCategory.ToolSelectionError,
                expectedTool: null, expectedArguments: null, isVerified: false);

            // 4. Rejected: environment failure
            fb.RecordInteraction("open brio", "open brio", "open_application", "{\"app_name\":\"brio\"}",
                "Could not locate application 'brio' on this system.", false, FailureCategory.EnvironmentOrAppFailure);

            // 5. Rejected: sensitive info (email, Windows user path, API key)
            fb.RecordInteraction("email alice@example.com", "email", "type_text", "{\"text\":\"alice@example.com\"}", "Typed", true);
            fb.RecordInteraction("open C:\\Users\\gokum\\secret.txt", "open", "open_application", "{\"app_name\":\"notepad\"}", "Opened", true);
            fb.RecordInteraction("use sk-1234567890abcdefghijklmnop", "key", "type_text", "{\"text\":\"hi\"}", "Typed", true);

            // 6. Rejected: duplicate of "scroll down"
            fb.RecordInteraction("scroll down", "scroll down", "scroll_screen", "{\"direction\":\"down\"}", "Scrolled down", true);

            var curator = new TrainingDatasetCuratorService(fb, _trainRoot, _heldOutPath);
            var res = curator.GenerateNextDatasetVersion();

            Assert.True(res.Success, res.Message);
            Assert.Equal(1, res.DatasetVersion);
            Assert.NotNull(res.Manifest);
            Assert.Equal(5, res.Manifest!.TotalEligibleExamples);
            Assert.Equal(5, res.Manifest.AcceptedCount);
            Assert.Equal(6, res.Manifest.RejectedCount);
            Assert.Equal(4, res.Manifest.TrainCount);
            Assert.Equal(1, res.Manifest.ValidationCount);

            string trainPath = Path.Combine(res.VersionDirectory, "train.jsonl");
            string valPath = Path.Combine(res.VersionDirectory, "val.jsonl");
            Assert.True(File.Exists(trainPath));
            Assert.True(File.Exists(valPath));
            Assert.Equal(4, File.ReadAllLines(trainPath).Length);
            Assert.Single(File.ReadAllLines(valPath));

            using var fs = File.OpenRead(trainPath);
            string actualSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            Assert.Equal(res.Manifest.TrainSha256, actualSha);
        }

        [Fact]
        public void Curator_FailsSafely_WhenHeldOutLeakageDetected()
        {
            var mem = new LongTermMemoryService(_memPath);
            var fb = new FeedbackLearningService(_fbPath, mem);
            fb.RecordInteraction("scroll down", "scroll down", "scroll_screen", "{\"direction\":\"down\"}", "Scrolled down", true);

            EvaluationService.SaveHeldOutDataset(new[]
            {
                new EvalCase { UserInput = "  SCROLL   DOWN ", ExpectedTool = "scroll_screen" }
            }, _heldOutPath);

            var curator = new TrainingDatasetCuratorService(fb, _trainRoot, _heldOutPath);
            var res = curator.GenerateNextDatasetVersion();

            Assert.False(res.Success);
            Assert.Contains("leakage", res.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(_trainRoot, "v1")));
        }

        [Fact]
        public void Curator_IncrementalAndRotationSafe_AndBackwardCompatibleWithLegacyRecords()
        {
            // Seed legacy Stage-0 JSONL record without Stage A fields
            string legacyJson = "{\"Id\":\"leg001\",\"TimestampUtc\":\"2026-12-28T10:00:00Z\",\"OriginalInstruction\":\"open calculator\",\"InterpretedIntent\":\"open calculator\",\"SelectedTool\":\"open_application\",\"SelectedArguments\":\"{\\\"app_name\\\":\\\"calculator\\\"}\",\"ExecutionResult\":\"Calculator opened.\",\"Succeeded\":true,\"FailureKind\":0}";
            File.WriteAllText(_fbPath, legacyJson + Environment.NewLine);

            var mem = new LongTermMemoryService(_memPath);
            var fb = new FeedbackLearningService(_fbPath, mem);
            var curator = new TrainingDatasetCuratorService(fb, _trainRoot, _heldOutPath);

            var v1 = curator.GenerateNextDatasetVersion();
            Assert.True(v1.Success);
            Assert.Equal(1, v1.Manifest!.TotalEligibleExamples);

            // Simulate 500-record feedback rotation removing old record and adding 1 new record
            File.Delete(_fbPath);
            fb.RecordInteraction("scroll down", "scroll down", "scroll_screen", "{\"direction\":\"down\"}", "Scrolled down", true);

            var v2 = curator.GenerateNextDatasetVersion();
            Assert.True(v2.Success);
            Assert.Equal(2, v2.DatasetVersion);
            // Both legacy rotated-out example AND new example exist in v2 without duplication!
            Assert.Equal(2, v2.Manifest!.TotalEligibleExamples);
            Assert.Equal(1, v2.Manifest.AcceptedCount);
        }
    }
}
