using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class BuddySpeechNormalizerTests
    {
        // ── Real Voice Recording Evaluation ──────────────────────────────────
        [Theory]
        [InlineData("open calculator", "open calculator", "open_application", "calc", true)]
        [InlineData("open nodepad", "open notepad", "open_application", "notepad", true)]
        [InlineData("open settings", "open settings", "open_application", "settings", true)]
        [InlineData("open spotify", "open spotify", "open_application", "spotify", true)]
        [InlineData("open google chrome", "open chrome", "open_application", "chrome", true)]
        [InlineData("please open chrome", "open chrome", "open_application", "chrome", true)]
        [InlineData("how has the plant grown", "how has the plant grown", "", "", false)]
        public void RealVoiceDataset_NormalizesAndRoutesAccurately(
            string input,
            string expectedNormalized,
            string expectedTool,
            string expectedTarget,
            bool shouldMatchDeterministic)
        {
            var result = BuddySpeechNormalizer.Normalize(input);

            Assert.Equal(expectedNormalized, result.NormalizedTranscript);
            Assert.Equal(input, result.RawTranscript); // Original raw transcript must always be preserved

            bool matched = BuddyBrain.TryMatchDeterministicCommand(result.NormalizedTranscript, out string tool, out JsonElement args, out _);
            Assert.Equal(shouldMatchDeterministic, matched);

            if (shouldMatchDeterministic)
            {
                Assert.Equal(expectedTool, tool);
                Assert.Contains(expectedTarget, args.GetRawText(), StringComparison.OrdinalIgnoreCase);
            }
        }

        // ── Indian English Phonetic Variations ────────────────────────────────
        [Theory]
        [InlineData("open nodepad", "open notepad", "notepad")]
        [InlineData("open not pad", "open notepad", "notepad")]
        [InlineData("open not paid", "open notepad", "notepad")]
        [InlineData("open notepadd", "open notepad", "notepad")]
        [InlineData("open calculater", "open calculator", "calc")]
        [InlineData("open calculated", "open calculator", "calc")]
        [InlineData("open setting", "open settings", "settings")]
        [InlineData("open spoty", "open spotify", "spotify")]
        [InlineData("open spotifi", "open spotify", "spotify")]
        [InlineData("open crown", "open chrome", "chrome")]
        [InlineData("open grown", "open chrome", "chrome")]
        [InlineData("open chorme", "open chrome", "chrome")]
        [InlineData("oh been grown", "open chrome", "chrome")]
        [InlineData("oh been crown", "open chrome", "chrome")]
        [InlineData("o been chrome", "open chrome", "chrome")]
        [InlineData("hope on spotify", "open spotify", "spotify")]
        [InlineData("oh been calculated", "open calculator", "calc")]
        [InlineData("oh been not paid", "open notepad", "notepad")]
        public void IndianEnglish_PhoneticVariations_NormalizeWithHighConfidence(string input, string expectedNormalized, string expectedApp)
        {
            var result = BuddySpeechNormalizer.Normalize(input);

            Assert.Equal(expectedNormalized, result.NormalizedTranscript);
            Assert.True(result.WasModified);
            Assert.Equal(CorrectionConfidenceLevel.High, result.CorrectionConfidence);
            Assert.False(result.RequiresClarification);
            Assert.Equal(expectedApp, result.DetectedAppKey);

            bool matched = BuddyBrain.TryMatchDeterministicCommand(result.NormalizedTranscript, out string tool, out JsonElement args, out _);
            Assert.True(matched, $"Expected '{result.NormalizedTranscript}' to match deterministic fast-path.");
            Assert.Equal("open_application", tool);
            Assert.Contains(expectedApp, args.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        // ── Hinglish Command Support ─────────────────────────────────────────
        [Theory]
        [InlineData("chrome kholo", "open chrome", "open_application", "chrome")]
        [InlineData("calculator open karo", "open calculator", "open_application", "calc")]
        [InlineData("spotify chalao", "open spotify", "open_application", "spotify")]
        [InlineData("notepad khol do", "open notepad", "open_application", "notepad")]
        [InlineData("browser kholo", "open chrome", "open_application", "chrome")]
        [InlineData("gaana chalao", "play music", "control_media", "play")]
        [InlineData("music bajao", "play music", "control_media", "play")]
        [InlineData("chrome band karo", "close chrome", "window_control", "close")]
        public void HinglishCommands_MapToCanonicalDesktopActions(string hinglishInput, string expectedNormalized, string expectedTool, string expectedArg)
        {
            var result = BuddySpeechNormalizer.Normalize(hinglishInput);

            Assert.Equal(expectedNormalized, result.NormalizedTranscript);
            Assert.True(result.WasModified);
            Assert.False(result.RequiresClarification);

            bool matched = BuddyBrain.TryMatchDeterministicCommand(result.NormalizedTranscript, out string tool, out JsonElement args, out _);
            Assert.True(matched, $"Expected '{result.NormalizedTranscript}' to match deterministic fast-path.");
            Assert.Equal(expectedTool, tool);
            Assert.Contains(expectedArg, args.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        // ── Conversational Protection (Zero False Positives) ─────────────────
        [Theory]
        [InlineData("how has the plant grown")]
        [InlineData("the revenue has grown by twenty percent")]
        [InlineData("please clean the living room")]
        [InlineData("i need to pay my bill today")]
        [InlineData("what is the weather like outside")]
        [InlineData("tell me a joke about computers")]
        [InlineData("who was the crown prince")]
        [InlineData("how do you do")]
        public void ConversationalSpeech_IsNeverModifiedByPhoneticRules(string conversationalSentence)
        {
            var result = BuddySpeechNormalizer.Normalize(conversationalSentence);

            Assert.Equal(conversationalSentence, result.NormalizedTranscript);
            Assert.False(result.WasModified);
            Assert.Equal(CorrectionConfidenceLevel.None, result.CorrectionConfidence);
            Assert.False(result.RequiresClarification);
            Assert.Equal("Conversation", result.DetectedIntent);
        }

        // ── Safe Autocorrection (Ambiguity Triggers Clarification) ────────────
        [Fact]
        public void AmbiguousCommand_OpenRoom_RequiresClarificationInsteadOfSilentOverwrite()
        {
            // "Open room" has medium phonetic similarity to Chrome, but "room" is an everyday word
            var result = BuddySpeechNormalizer.Normalize("open room");

            Assert.Equal("chrome", result.DetectedAppKey);
            Assert.Equal(CorrectionConfidenceLevel.Medium, result.CorrectionConfidence);
            Assert.True(result.RequiresClarification);
            Assert.Equal("open chrome", result.ClarificationTarget);
            Assert.Equal("Did you mean \"open chrome\"?", result.ClarificationPrompt);
        }

        [Fact]
        public async Task BuddyBrain_ProcessSpeechAsync_AmbiguousInput_HaltsForClarification()
        {
            var brain = new BuddyBrain();
            BrainProgress? lastProgress = null;

            await brain.ProcessSpeechAsync("open room", p => lastProgress = p);

            Assert.NotNull(lastProgress);
            Assert.Equal(BrainState.AwaitingConfirmation, lastProgress.State);
            Assert.True(lastProgress.RequiresConfirmation);
            Assert.Equal("clarification", lastProgress.PendingAction);
            Assert.Equal("open chrome", lastProgress.PendingTarget);
            Assert.Equal("Did you mean \"open chrome\"?", lastProgress.DisplayText);
        }

        // ── Natural Phrasing & Aliases ───────────────────────────────────────
        [Theory]
        [InlineData("open my browser", "open chrome", "open_application", "chrome")]
        [InlineData("launch browser", "launch chrome", "open_application", "chrome")]
        [InlineData("open text editor", "open notepad", "open_application", "notepad")]
        [InlineData("listen to music", "play music", "control_media", "play")]
        [InlineData("play some music", "play music", "control_media", "play")]
        [InlineData("search you do", "search youtube", "search_web", "youtube")]
        [InlineData("search you do for lofi hip hop", "search youtube for lofi hip hop", "search_web", "youtube")]
        public void NaturalPhrasing_MapsSeamlesslyToCanonicalActions(string input, string expectedNorm, string expectedTool, string expectedArg)
        {
            var result = BuddySpeechNormalizer.Normalize(input);

            Assert.Equal(expectedNorm, result.NormalizedTranscript);

            bool matched = BuddyBrain.TryMatchDeterministicCommand(result.NormalizedTranscript, out string tool, out JsonElement args, out _);
            Assert.True(matched);
            Assert.Equal(expectedTool, tool);
            Assert.Contains(expectedArg, args.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        // ── Performance & Sub-Millisecond Speed ──────────────────────────────
        [Fact]
        public void SpeechNormalizer_ExecutesInSubMillisecondLatency()
        {
            string[] testUtterances =
            {
                "open nodepad",
                "chrome kholo please",
                "calculator open karo",
                "how has the plant grown",
                "open my browser",
                "spotify chalao",
                "search google for dynamic island",
                "open room",
                "the economy has grown rapidly"
            };

            // Warm-up
            for (int i = 0; i < 100; i++)
            {
                BuddySpeechNormalizer.Normalize(testUtterances[i % testUtterances.Length]);
            }

            // Benchmark 10,000 normalizations
            var sw = Stopwatch.StartNew();
            const int iterations = 10_000;
            for (int i = 0; i < iterations; i++)
            {
                BuddySpeechNormalizer.Normalize(testUtterances[i % testUtterances.Length]);
            }
            sw.Stop();

            double msPerCall = sw.Elapsed.TotalMilliseconds / iterations;
            Assert.True(msPerCall < 0.05, $"Normalizer took {msPerCall:F4}ms per call, expected < 0.05ms.");
        }

        // ── ChatGPT Deterministic Command & Spoken Variants ───────────────────
        [Theory]
        [InlineData("open chatgpt")]
        [InlineData("chat gpt")]
        [InlineData("chat g p t")]
        [InlineData("open chat g p t")]
        [InlineData("open chat gpt")]
        public async Task OpenChatGPT_DeterministicCommand_OpensChatGPTInDefaultBrowser(string spokenInput)
        {
            InstalledAppFinderService.Instance.SetAppsForTesting(new List<InstalledAppEntry>());
            try
            {
                string? launchedUrl = null;
                WindowsToolRegistry.UrlLaunchHandler = url =>
                {
                    launchedUrl = url;
                    return new ToolExecutionResult(true, $"Mock launched {url}");
                };

                bool matched = BuddyBrain.TryMatchDeterministicCommand(spokenInput, out string tool, out JsonElement args, out string execMsg);
                Assert.True(matched, $"Failed to match deterministic command for '{spokenInput}'");
                Assert.Equal("open_url", tool);
                Assert.Equal("https://chatgpt.com", args.GetProperty("url").GetString());
                Assert.Equal("Opening ChatGPT...", execMsg);

                var execResult = await WindowsToolRegistry.ExecuteToolAsync(tool, args);
                Assert.True(execResult.Success);
                Assert.Equal("https://chatgpt.com", launchedUrl);
            }
            finally
            {
                InstalledAppFinderService.Instance.ResetForTesting();
            }
        }

        // ── YouTube Search Flexible Wording & URL Encoding ───────────────────
        [Theory]
        [InlineData("search youtube lo fi beats")]
        [InlineData("search youtube for lo fi beats")]
        [InlineData("search lo fi beats on youtube")]
        [InlineData("youtube search lo fi beats")]
        [InlineData("play lo fi beats on youtube")]
        [InlineData("search lo fi beats in youtube")]
        public async Task YouTubeSearch_FlexibleWording_ExecutesSearchWithUrlEncodedQuery(string utterance)
        {
            string? launchedUrl = null;
            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                launchedUrl = url;
                return new ToolExecutionResult(true, $"Mock launched {url}");
            };

            bool matched = BuddyBrain.TryMatchDeterministicCommand(utterance, out string tool, out JsonElement args, out _);
            Assert.True(matched, $"Failed to match deterministic command for '{utterance}'");
            Assert.Equal("search_web", tool);
            Assert.Equal("youtube", args.GetProperty("engine").GetString());
            Assert.Equal("lo fi beats", args.GetProperty("query").GetString());

            var execResult = await WindowsToolRegistry.ExecuteToolAsync(tool, args);
            Assert.True(execResult.Success);
            Assert.Equal("https://www.youtube.com/results?search_query=lo%20fi%20beats", launchedUrl);
        }

        // ── YouTube Normalizer treats 'you tube', 'u tube', 'utube' as 'youtube' ONLY inside commands ──
        [Theory]
        [InlineData("search you tube lo fi beats", "search youtube lo fi beats")]
        [InlineData("search u tube for lo fi beats", "search youtube for lo fi beats")]
        [InlineData("search utube for lo fi beats", "search youtube for lo fi beats")]
        [InlineData("search lo fi beats on you tube", "search lo fi beats on youtube")]
        [InlineData("search lo fi beats on u tube", "search lo fi beats on youtube")]
        [InlineData("search lo fi beats on utube", "search lo fi beats on youtube")]
        [InlineData("search lo fi beats in you tube", "search lo fi beats in youtube")]
        [InlineData("you tube search lo fi beats", "youtube search lo fi beats")]
        [InlineData("u tube search lo fi beats", "youtube search lo fi beats")]
        [InlineData("utube search lo fi beats", "youtube search lo fi beats")]
        [InlineData("play lo fi beats on you tube", "play lo fi beats on youtube")]
        [InlineData("play lo fi beats on u tube", "play lo fi beats on youtube")]
        public void Normalizer_TreatsYouTubeVariantsAsYouTube_InsideCommands(string input, string expected)
        {
            var norm = BuddySpeechNormalizer.Normalize(input);
            Assert.Equal(expected, norm.NormalizedTranscript);
        }

        [Theory]
        [InlineData("I watched a video on you tube")]
        [InlineData("what is u tube")]
        [InlineData("she hates utube")]
        [InlineData("my favorite site is you tube")]
        public void Normalizer_PreservesYouTubeVariants_OutsideCommands(string nonCommandInput)
        {
            var norm = BuddySpeechNormalizer.Normalize(nonCommandInput);
            // Non-commands must NOT have you tube / u tube / utube altered
            Assert.Equal(nonCommandInput.ToLowerInvariant(), norm.NormalizedTranscript);
        }

        // ── Search YouTube with no query -> Just Open YouTube ─────────────────
        [Theory]
        [InlineData("search youtube")]
        [InlineData("search you tube")]
        [InlineData("search u tube")]
        [InlineData("search utube")]
        public async Task SearchYouTube_WithNoQuery_OpensYouTubeHomepage(string input)
        {
            string? launchedUrl = null;
            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                launchedUrl = url;
                return new ToolExecutionResult(true, $"Mock launched {url}");
            };

            var norm = BuddySpeechNormalizer.Normalize(input);
            Assert.Equal("search youtube", norm.NormalizedTranscript);

            bool matched = BuddyBrain.TryMatchDeterministicCommand(input, out string tool, out JsonElement args, out _);
            Assert.True(matched);
            Assert.Equal("search_web", tool);
            Assert.Equal("youtube", args.GetProperty("engine").GetString());
            Assert.Equal("", args.GetProperty("query").GetString());

            var execResult = await WindowsToolRegistry.ExecuteToolAsync(tool, args);
            Assert.True(execResult.Success);
            Assert.Equal("https://www.youtube.com", launchedUrl);
        }

        // ── Google Search Flexible Wording ───────────────────────────────────
        [Theory]
        [InlineData("search quantum computing on google")]
        [InlineData("google quantum computing")]
        [InlineData("search google for quantum computing")]
        [InlineData("search quantum computing in google")]
        [InlineData("google search quantum computing")]
        public async Task GoogleSearch_FlexibleWording_RunsGoogleSearchCommand(string utterance)
        {
            string? launchedUrl = null;
            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                launchedUrl = url;
                return new ToolExecutionResult(true, $"Mock launched {url}");
            };

            bool matched = BuddyBrain.TryMatchDeterministicCommand(utterance, out string tool, out JsonElement args, out _);
            Assert.True(matched, $"Failed to match deterministic command for '{utterance}'");
            Assert.Equal("search_web", tool);
            Assert.Equal("google", args.GetProperty("engine").GetString());
            Assert.Equal("quantum computing", args.GetProperty("query").GetString());

            var execResult = await WindowsToolRegistry.ExecuteToolAsync(tool, args);
            Assert.True(execResult.Success);
            Assert.Equal("https://www.google.com/search?q=quantum%20computing", launchedUrl);
        }
    }
}
