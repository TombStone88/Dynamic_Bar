using System.Diagnostics;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class GameDetectorTests
    {
        [Theory]
        [InlineData("SnippingTool", @"C:\Windows\System32\SnippingTool.exe")]
        [InlineData("ScreenClippingHost", @"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\ScreenClippingHost.exe")]
        [InlineData("explorer", @"C:\Windows\explorer.exe")]
        [InlineData("chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe")]
        [InlineData("msedge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe")]
        [InlineData("Code", @"C:\Users\user\AppData\Local\Programs\Microsoft VS Code\Code.exe")]
        [InlineData("notepad", @"C:\Windows\System32\notepad.exe")]
        [InlineData("Taskmgr", @"C:\Windows\System32\Taskmgr.exe")]
        [InlineData("SystemSettings", @"C:\Windows\ImmersiveControlPanel\SystemSettings.exe")]
        [InlineData("powershell", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")]
        [InlineData("cmd", @"C:\Windows\System32\cmd.exe")]
        [InlineData("steam", @"C:\Program Files (x86)\Steam\steam.exe")]
        [InlineData("EpicGamesLauncher", @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe")]
        public void IsKnownGame_OrdinaryApplications_ReturnsFalse(string exeName, string exePath)
        {
            using var currentProcess = Process.GetCurrentProcess();

            bool isGame = GameDetector.IsKnownGame(exePath, exeName, currentProcess);

            Assert.False(isGame, $"Ordinary application {exeName} should NOT be recognized as a game.");
        }

        [Theory]
        [InlineData("Cyberpunk2077", @"C:\Games\Steam\steamapps\common\Cyberpunk 2077\bin\x64\Cyberpunk2077.exe")]
        [InlineData("cs2", @"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe")]
        [InlineData("dota2", @"D:\SteamLibrary\steamapps\common\dota 2 beta\game\bin\win64\dota2.exe")]
        [InlineData("VALORANT-Win64-Shipping", @"C:\Riot Games\VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe")]
        [InlineData("FortniteClient-Win64-Shipping", @"C:\Epic Games\Fortnite\FortniteGame\Binaries\Win64\FortniteClient-Win64-Shipping.exe")]
        [InlineData("Overwatch", @"C:\Battle.net\Overwatch\_retail_\Overwatch.exe")]
        [InlineData("eldenring", @"C:\Games\Steam\steamapps\common\ELDEN RING\Game\eldenring.exe")]
        [InlineData("Minecraft", @"C:\XboxGames\Minecraft Launcher\Content\Minecraft.exe")]
        [InlineData("SomeCustomSteamGame", @"C:\SteamLibrary\steamapps\common\SomeCustomSteamGame\game.exe")]
        public void IsKnownGame_RecognizedGames_ReturnsTrue(string exeName, string exePath)
        {
            using var currentProcess = Process.GetCurrentProcess();

            bool isGame = GameDetector.IsKnownGame(exePath, exeName, currentProcess);

            Assert.True(isGame, $"Game {exeName} at {exePath} SHOULD be recognized as a game.");
        }

        [Fact]
        public void IsKnownGame_MinecraftJava_DetectedWithTitleOrPath()
        {
            using var currentProcess = Process.GetCurrentProcess();

            // javaw outside of minecraft path or title
            bool notMinecraft = GameDetector.IsKnownGame(@"C:\Program Files\Java\jdk-17\bin\javaw.exe", "javaw", currentProcess);
            Assert.False(notMinecraft);

            // javaw inside .minecraft path
            bool isMinecraft = GameDetector.IsKnownGame(@"C:\Users\user\AppData\Roaming\.minecraft\runtime\java-runtime-gamma\windows\java-runtime-gamma\bin\javaw.exe", "javaw", currentProcess);
            Assert.True(isMinecraft);
        }
    }
}
