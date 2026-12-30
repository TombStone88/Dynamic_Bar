using System;
using System.IO;
using DynamicIsland.App.Learning.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class LearningPhase1Tests : IDisposable
    {
        private readonly string _tempDir;

        public LearningPhase1Tests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_learning_p1_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void UserProfileService_PersistsAcrossInstances_AndDeduplicatesExplicitRules()
        {
            string path = Path.Combine(_tempDir, "user_profile.json");
            var svc1 = new UserProfileService(path);

            Assert.True(svc1.AddExplicitInstruction("Always open links in the current tab."));
            Assert.False(svc1.AddExplicitInstruction("always open links in the current tab."));
            svc1.SetPreferredBrowser("Brave", isExplicit: true);

            var svc2 = new UserProfileService(path);
            var snap = svc2.GetSnapshot();

            Assert.Single(snap.ExplicitInstructions);
            Assert.True(snap.ExplicitInstructions[0].IsExplicit);
            Assert.Equal("Brave", snap.Execution.PreferredBrowser);
            Assert.True(snap.Execution.PreferredBrowserIsExplicit);
        }

        [Fact]
        public void UserProfileService_InferredStats_NeverOverwriteExplicitBrowser()
        {
            string path = Path.Combine(_tempDir, "user_profile.json");
            var svc = new UserProfileService(path);

            svc.SetPreferredBrowser("Brave", isExplicit: true);
            svc.SetPreferredBrowser("Edge", isExplicit: false);
            svc.RecordInferredAppUsage("Notepad");
            svc.RecordInferredAppUsage("Notepad");

            var snap = svc.GetSnapshot();
            Assert.Equal("Brave", snap.Execution.PreferredBrowser);
            Assert.True(snap.Execution.PreferredBrowserIsExplicit);

            Assert.Single(snap.FrequentlyUsedApps);
            Assert.False(snap.FrequentlyUsedApps[0].IsExplicit);
            Assert.Equal(2, snap.FrequentlyUsedApps[0].LaunchCount);
            Assert.True(snap.FrequentlyUsedApps[0].Confidence > 0.3);

            string summary = svc.BuildPromptSummary(maxChars: 450);
            Assert.Contains("PreferredBrowser(explicit): Brave", summary);
            Assert.Contains("Inferred frequent apps: Notepad(2)", summary);
        }

        [Fact]
        public void UserProfileService_RemoveExplicitInstruction_RemovesByRuleOrId()
        {
            string path = Path.Combine(_tempDir, "user_profile.json");
            var svc = new UserProfileService(path);

            svc.AddExplicitInstruction("Keep answers under 2 sentences.");
            Assert.True(svc.RemoveExplicitInstruction("Keep answers under 2 sentences."));
            Assert.Empty(svc.GetSnapshot().ExplicitInstructions);
        }
    }
}
