using System;
using System.IO;
using DynamicIsland.App.Learning.Models;
using DynamicIsland.App.Learning.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class LearningPhase2Tests : IDisposable
    {
        private readonly string _tempDir;

        public LearningPhase2Tests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_learning_p2_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void LongTermMemory_UpsertByKey_UpdatesOutdatedInfoWithoutDuplicating()
        {
            string path = Path.Combine(_tempDir, "memories.json");
            var svc = new LongTermMemoryService(path);

            svc.UpsertMemory(MemoryCategory.AppPreference, "Use Edge for web links", new[] { "browser", "edge" }, key: "default_browser", confidence: 0.6);
            svc.UpsertMemory(MemoryCategory.AppPreference, "Use Brave for web links", new[] { "browser", "brave" }, key: "default_browser", confidence: 0.9, isVerified: true);

            var all = svc.GetAll();
            Assert.Single(all);
            Assert.Equal("Use Brave for web links", all[0].Content);
            Assert.Equal(2, all[0].UseCount);
            Assert.True(all[0].IsVerified);
        }

        [Fact]
        public void LongTermMemory_RetrieveRelevant_ReturnsOnlyMatchingMemories()
        {
            string path = Path.Combine(_tempDir, "memories.json");
            var svc = new LongTermMemoryService(path);

            svc.UpsertMemory(MemoryCategory.PreviousCorrection, "When user says open Chrome, launch Chrome not Edge.", new[] { "chrome", "browser" }, key: "corr_chrome", confidence: 0.95, isVerified: true);
            svc.UpsertMemory(MemoryCategory.FrequentTask, "User sets 25 minute Pomodoro timers in the morning.", new[] { "timer", "pomodoro" }, key: "task_timer", confidence: 0.7);
            svc.UpsertMemory(MemoryCategory.ContextualInfo, "Unverified low confidence note about chrome.", new[] { "chrome" }, key: "low_conf", confidence: 0.1);

            var results = svc.RetrieveRelevant("open chrome for me", maxResults: 3, minConfidence: 0.35);
            Assert.Single(results);
            Assert.Equal("corr_chrome", results[0].Key);
        }

        [Fact]
        public void LongTermMemory_InspectEditDelete_PersistsAcrossInstances()
        {
            string path = Path.Combine(_tempDir, "memories.json");
            var svc1 = new LongTermMemoryService(path);

            var created = svc1.UpsertMemory(MemoryCategory.UserPreference, "Keep responses short.", new[] { "concise" }, key: "style");
            Assert.True(svc1.UpdateMemory(created.Id, "Keep responses under 2 sentences.", confidence: 0.95, isVerified: true));

            var svc2 = new LongTermMemoryService(path);
            var loaded = Assert.Single(svc2.GetAll());
            Assert.Equal("Keep responses under 2 sentences.", loaded.Content);

            Assert.True(svc2.DeleteMemory(loaded.Id));
            Assert.Empty(svc2.GetAll());
        }
    }
}
