using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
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

        [Theory]
        [InlineData("enter")]
        [InlineData("ctrl+w")]
        public async Task PressShortcut_RiskyKeys_RequireUserConfirmation(string shortcut)
        {
            var prev = WindowsToolRegistry.ShortcutHandler;
            try
            {
                WindowsToolRegistry.ShortcutHandler = null;
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { shortcut }));
                var res = await WindowsToolRegistry.ExecuteToolAsync("press_shortcut", doc.RootElement);
                Assert.True(res.RequiresConfirmation);
                Assert.Equal("press_shortcut", res.PendingAction);
            }
            finally
            {
                WindowsToolRegistry.ShortcutHandler = prev;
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
        public async Task ClickAndDrag_WithoutKnownTargetLabel_RequireUserConfirmation()
        {
            var prevClick = WindowsToolRegistry.MouseClickHandler;
            var prevDrag = WindowsToolRegistry.MouseDragHandler;
            try
            {
                WindowsToolRegistry.MouseClickHandler = null;
                WindowsToolRegistry.MouseDragHandler = null;

                using var clickDoc = JsonDocument.Parse("{\"x\":100,\"y\":200}");
                var clickRes = await WindowsToolRegistry.ExecuteToolAsync("click_screen_coordinates", clickDoc.RootElement);
                Assert.True(clickRes.RequiresConfirmation);
                Assert.Equal("click_screen_coordinates", clickRes.PendingAction);

                using var dragDoc = JsonDocument.Parse("{\"startX\":10,\"startY\":20,\"endX\":100,\"endY\":200,\"label\":\"unknown\"}");
                var dragRes = await WindowsToolRegistry.ExecuteToolAsync("drag_screen_coordinates", dragDoc.RootElement);
                Assert.True(dragRes.RequiresConfirmation);
                Assert.Equal("drag_screen_coordinates", dragRes.PendingAction);
            }
            finally
            {
                WindowsToolRegistry.MouseClickHandler = prevClick;
                WindowsToolRegistry.MouseDragHandler = prevDrag;
            }
        }

        [Fact]
        public async Task OpenFile_ExecutableOrScript_RequiresUserConfirmation()
        {
            string scriptPath = Path.Combine(_tempDir, "test_script.ps1");
            File.WriteAllText(scriptPath, "Write-Output 'hi'");

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { file_path = scriptPath }));
            var res = await WindowsToolRegistry.ExecuteToolAsync("open_file", doc.RootElement);
            Assert.True(res.RequiresConfirmation);
            Assert.Equal("open_file", res.PendingAction);
        }

        [Fact]
        public async Task TypeText_WithPressEnter_RequiresUserConfirmation()
        {
            var prev = WindowsToolRegistry.TypeTextHandler;
            try
            {
                WindowsToolRegistry.TypeTextHandler = null;
                using var doc = JsonDocument.Parse("{\"text\":\"hello\",\"pressEnter\":true}");
                var res = await WindowsToolRegistry.ExecuteToolAsync("type_text", doc.RootElement);
                Assert.True(res.RequiresConfirmation);
                Assert.Equal("type_text", res.PendingAction);
            }
            finally
            {
                WindowsToolRegistry.TypeTextHandler = prev;
            }
        }

        [Fact]
        public void AutoAttachScreenOnIntelligenceTurn_DefaultsToFalse()
        {
            Assert.False(BuddyBrain.AutoAttachScreenOnIntelligenceTurn);
        }
    }
}
