using System;
using System.IO;
using System.Threading.Tasks;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class Part1BugFixTests : IDisposable
    {
        private readonly string _tempDir;

        public Part1BugFixTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_part1_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            BrowserTabService.ResetForTesting();
            BrowserTabService.TabTitlesOverrideForTesting = null;
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void BrowserTabTool_IsRegisteredInAllowedToolsAndSchema()
        {
            Assert.Contains("browser_tab", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains(WindowsToolRegistry.GetSafeIntelligenceToolDefinitions(), t => t.Name == "browser_tab");
        }

        [Fact]
        public async Task BrowserTab_CloseTabWithSingleTab_RefusesToCloseBrowser()
        {
            BrowserTabService.ForegroundBrowserProcessHandler = () => "msedge";
            BrowserTabService.IsBrowserElevatedHandler = () => false;
            BrowserTabService.TabTitlesOverrideForTesting = _ => new[] { "New Tab" };

            var (success, message) = await BrowserTabService.ExecuteTabActionAsync("close_tab");

            Assert.False(success);
            Assert.Contains("Only one tab is open", message);
        }

        [Fact]
        public async Task BrowserTab_SwitchByNameWithMultipleMatches_AsksWhichOne()
        {
            BrowserTabService.ForegroundBrowserProcessHandler = () => "chrome";
            BrowserTabService.IsBrowserElevatedHandler = () => false;
            BrowserTabService.TabTitlesOverrideForTesting = _ => new[] { "YouTube - Music", "YouTube - Coding" };

            var (success, message) = await BrowserTabService.ExecuteTabActionAsync("switch_by_name", tabQuery: "YouTube");

            Assert.False(success);
            Assert.Contains("Multiple tabs match", message);
        }

        [Theory]
        [InlineData("wake up")]
        [InlineData("hey wake up")]
        [InlineData("Hey Buddy")]
        [InlineData("woke up")]
        [InlineData("wake app")]
        [InlineData("hey body")]
        [InlineData("hey paddy")]
        public void ManualWakePhrase_AcceptsWakeUpHeyBuddyAndMishearings(string phrase)
        {
            Assert.True(VoiceEndpointingPolicy.IsManualWakePhrase(phrase));
        }

        [Fact]
        public void TenSecondReminder_FormatsAs0010()
        {
            string file = Path.Combine(_tempDir, "timer10s.json");
            var svc = new FocusTimerService(file);
            var snap = svc.StartTimer(TimeSpan.FromSeconds(10), "stretch");

            Assert.True(snap.IsActive);
            Assert.Equal("00:10", snap.FormattedRemaining);
        }
    }
}
