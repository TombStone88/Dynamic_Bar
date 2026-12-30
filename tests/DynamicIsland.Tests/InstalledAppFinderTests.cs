using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Models;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class InstalledAppFinderTests : IDisposable
    {
        private readonly Xunit.Abstractions.ITestOutputHelper _output;

        public InstalledAppFinderTests(Xunit.Abstractions.ITestOutputHelper output)
        {
            _output = output;
            // Reset finder before each test
            InstalledAppFinderService.Instance.ResetForTesting();
            InstalledAppFinderService.LaunchAppHandler = null;
            WindowsToolRegistry.ApplicationExecutionHandler = null;
            WindowsToolRegistry.UrlLaunchHandler = null;
        }

        [Fact]
        public void DumpInstalledApps_MatchingChatGpt()
        {
            var apps = InstalledAppFinderService.ScanInstalledApps();
            var matches = apps.Where(a => 
                a.DisplayName.Contains("chat", StringComparison.OrdinalIgnoreCase) ||
                a.DisplayName.Contains("gpt", StringComparison.OrdinalIgnoreCase) ||
                a.DisplayName.Contains("openai", StringComparison.OrdinalIgnoreCase) ||
                a.NormalizedName.Contains("chat", StringComparison.OrdinalIgnoreCase) ||
                a.NormalizedName.Contains("gpt", StringComparison.OrdinalIgnoreCase) ||
                a.NormalizedName.Contains("openai", StringComparison.OrdinalIgnoreCase) ||
                a.LaunchTarget.Contains("chat", StringComparison.OrdinalIgnoreCase) ||
                a.LaunchTarget.Contains("gpt", StringComparison.OrdinalIgnoreCase) ||
                a.LaunchTarget.Contains("openai", StringComparison.OrdinalIgnoreCase)
            ).ToList();

            foreach (var m in matches)
            {
                _output.WriteLine($"DisplayName: {m.DisplayName}");
                _output.WriteLine($"NormalizedName: {m.NormalizedName}");
                _output.WriteLine($"LaunchTarget: {m.LaunchTarget}");
            }
        }

        public void Dispose()
        {
            InstalledAppFinderService.Instance.ResetForTesting();
            InstalledAppFinderService.LaunchAppHandler = null;
            WindowsToolRegistry.ApplicationExecutionHandler = null;
            WindowsToolRegistry.UrlLaunchHandler = null;
        }

        // 1. Exact Match Test
        [Fact]
        public async Task InstalledApp_ExactMatch_LaunchesAppDirectly()
        {
            var apps = new List<InstalledAppEntry>
            {
                new()
                {
                    DisplayName = "Slack",
                    NormalizedName = "slack",
                    LaunchTarget = @"C:\Users\User\AppData\Local\slack\slack.exe"
                },
                new()
                {
                    DisplayName = "Discord",
                    NormalizedName = "discord",
                    LaunchTarget = @"C:\Users\User\AppData\Local\Discord\Update.exe"
                }
            };
            InstalledAppFinderService.Instance.SetAppsForTesting(apps);

            InstalledAppEntry? launchedApp = null;
            InstalledAppFinderService.LaunchAppHandler = app =>
            {
                launchedApp = app;
                return true;
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("open slack", p => states.Add(p));

            Assert.NotNull(launchedApp);
            Assert.Equal("Slack", launchedApp.DisplayName);
            Assert.Contains(states, s => s.State == BrainState.Completed && s.ResultText != null && s.ResultText.Contains("Slack opened successfully"));
        }

        // 2. Single Best Fuzzy Match Test (Score >= 0.90 and >= 0.10 higher than 2nd best)
        [Fact]
        public async Task InstalledApp_SingleBestFuzzyMatch_LaunchesBestCandidate()
        {
            var apps = new List<InstalledAppEntry>
            {
                new()
                {
                    DisplayName = "Visual Studio Code",
                    NormalizedName = "visual studio code",
                    LaunchTarget = @"C:\Program Files\VSCode\Code.exe"
                },
                new()
                {
                    DisplayName = "Notepad",
                    NormalizedName = "notepad",
                    LaunchTarget = @"notepad.exe"
                }
            };
            InstalledAppFinderService.Instance.SetAppsForTesting(apps);

            InstalledAppEntry? launchedApp = null;
            InstalledAppFinderService.LaunchAppHandler = app =>
            {
                launchedApp = app;
                return true;
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            // "visual studio cod" is a close typo of "visual studio code"
            await brain.ProcessSpeechAsync("launch visual studio cod", p => states.Add(p));

            Assert.NotNull(launchedApp);
            Assert.Equal("Visual Studio Code", launchedApp.DisplayName);
            Assert.Contains(states, s => s.State == BrainState.Completed);
        }

        // 3. Ambiguous Match Test (Must ask "Did you mean X or Y?" and NOT open anything)
        [Fact]
        public async Task InstalledApp_AmbiguousMatch_AsksClarificationAndDoesNotOpen()
        {
            var apps = new List<InstalledAppEntry>
            {
                new()
                {
                    DisplayName = "Visual Studio 2022",
                    NormalizedName = "visual studio 2022",
                    LaunchTarget = @"C:\VS2022\devenv.exe"
                },
                new()
                {
                    DisplayName = "Visual Studio Code",
                    NormalizedName = "visual studio code",
                    LaunchTarget = @"C:\VSCode\Code.exe"
                }
            };
            InstalledAppFinderService.Instance.SetAppsForTesting(apps);

            bool wasLaunched = false;
            InstalledAppFinderService.LaunchAppHandler = _ =>
            {
                wasLaunched = true;
                return true;
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("start visual studio", p => states.Add(p));

            // Must NOT have launched either application
            Assert.False(wasLaunched, "Ambiguous match must not launch any application.");

            // Must be awaiting clarification with "Did you mean X or Y?"
            var clarification = states.FirstOrDefault(s => s.State == BrainState.AwaitingConfirmation);
            Assert.NotNull(clarification);
            Assert.Contains("Did you mean", clarification.DisplayText);
            Assert.Contains("Visual Studio", clarification.DisplayText);
        }

        // 4. No Match Test (Must say "I couldn't find <name> on this PC")
        [Fact]
        public async Task InstalledApp_NoMatch_ReportsNotFound()
        {
            InstalledAppFinderService.Instance.SetAppsForTesting(new List<InstalledAppEntry>());

            bool wasLaunched = false;
            InstalledAppFinderService.LaunchAppHandler = _ =>
            {
                wasLaunched = true;
                return true;
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("open nonexistentsuperappxyz", p => states.Add(p));

            Assert.False(wasLaunched);
            var lastState = states.LastOrDefault();
            Assert.NotNull(lastState);
            Assert.Equal(BrainState.AwaitingConfirmation, lastState.State);
            Assert.Equal("I couldn't find nonexistentsuperappxyz on this PC.", lastState.ResultText);
        }

        // 5a. ChatGPT Installed vs Not Installed Test: Installed (Exact "ChatGPT")
        [Fact]
        public async Task ChatGPT_WhenInstalled_LaunchesInstalledApp()
        {
            var apps = new List<InstalledAppEntry>
            {
                new()
                {
                    DisplayName = "ChatGPT",
                    NormalizedName = "chatgpt",
                    LaunchTarget = @"shell:AppsFolder\OpenAI.ChatGPT-Desktop_2p2nqsknpt1j8!App",
                    AppUserModelId = "OpenAI.ChatGPT-Desktop_2p2nqsknpt1j8!App"
                }
            };
            InstalledAppFinderService.Instance.SetAppsForTesting(apps);

            InstalledAppEntry? launchedApp = null;
            InstalledAppFinderService.LaunchAppHandler = app =>
            {
                launchedApp = app;
                return true;
            };

            string? launchedUrl = null;
            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                launchedUrl = url;
                return new ToolExecutionResult(true, $"Mock launched {url}");
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("open chatgpt", p => states.Add(p));

            // Must launch the installed app and NOT open browser URL
            Assert.NotNull(launchedApp);
            Assert.Equal("ChatGPT", launchedApp.DisplayName);
            Assert.Null(launchedUrl);
        }

        // 5b. ChatGPT Installed as "ChatGPT Classic" (Real Windows Store app name)
        [Fact]
        public async Task ChatGPT_WhenInstalledAsChatGPTClassic_LaunchesInstalledApp()
        {
            var apps = new List<InstalledAppEntry>
            {
                new()
                {
                    DisplayName = "ChatGPT Classic",
                    NormalizedName = "chatgpt classic",
                    LaunchTarget = @"shell:AppsFolder\OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0!ChatGPT",
                    AppUserModelId = "OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0!ChatGPT"
                }
            };
            InstalledAppFinderService.Instance.SetAppsForTesting(apps);

            InstalledAppEntry? launchedApp = null;
            InstalledAppFinderService.LaunchAppHandler = app =>
            {
                launchedApp = app;
                return true;
            };

            string? launchedUrl = null;
            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                launchedUrl = url;
                return new ToolExecutionResult(true, $"Mock launched {url}");
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            // Spoken input "open chatgpt" must match "ChatGPT Classic"
            await brain.ProcessSpeechAsync("open chatgpt", p => states.Add(p));

            // Must launch the installed app and NOT open browser URL
            Assert.NotNull(launchedApp);
            Assert.Equal("ChatGPT Classic", launchedApp.DisplayName);
            Assert.Equal(@"shell:AppsFolder\OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0!ChatGPT", launchedApp.LaunchTarget);
            Assert.Null(launchedUrl);
        }

        // 5c. ChatGPT Installed vs Not Installed Test: Not Installed (Fallback to Browser)
        [Fact]
        public async Task ChatGPT_WhenNotInstalled_FallsBackToBrowserUrl()
        {
            InstalledAppFinderService.Instance.SetAppsForTesting(new List<InstalledAppEntry>());

            bool appWasLaunched = false;
            InstalledAppFinderService.LaunchAppHandler = _ =>
            {
                appWasLaunched = true;
                return true;
            };

            string? launchedUrl = null;
            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                launchedUrl = url;
                return new ToolExecutionResult(true, $"Mock launched {url}");
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("open chatgpt", p => states.Add(p));

            Assert.False(appWasLaunched, "Should not launch an app when ChatGPT is not installed.");
            Assert.Equal("https://chatgpt.com", launchedUrl);
            Assert.Contains(states, s => s.State == BrainState.Completed);
        }

        // 6. Unsafe Name Containing & or ; (Must NOT execute anything)
        [Theory]
        [InlineData("open app & calc")]
        [InlineData("open test; notepad")]
        [InlineData("launch app | echo")]
        [InlineData("start app`calc")]
        [InlineData("open app$calc")]
        public async Task InstalledApp_UnsafeCharacters_RejectsExecutionImmediately(string utterance)
        {
            var apps = new List<InstalledAppEntry>
            {
                new()
                {
                    DisplayName = "calc",
                    NormalizedName = "calc",
                    LaunchTarget = @"calc.exe"
                }
            };
            InstalledAppFinderService.Instance.SetAppsForTesting(apps);

            bool wasLaunched = false;
            InstalledAppFinderService.LaunchAppHandler = _ =>
            {
                wasLaunched = true;
                return true;
            };

            var brain = new BuddyBrain();
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync(utterance, p => states.Add(p));

            Assert.False(wasLaunched, $"Unsafe command '{utterance}' must never launch any application.");
            var lastState = states.LastOrDefault();
            Assert.NotNull(lastState);
            Assert.Equal(BrainState.Completed, lastState.State);
            Assert.Contains("I couldn't find", lastState.ResultText);
        }
    }
}
