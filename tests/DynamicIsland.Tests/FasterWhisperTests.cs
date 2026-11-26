using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class FasterWhisperTests
    {
        [Fact]
        public void CleanModelResponse_StripsOrphanClosingThinkTags()
        {
            string raw = "The user is asking to open notepad. Let me check the tools.\nI will call open_application.\n</think>I've opened Notepad for you.";
            string cleaned = BuddyBrain.CleanModelResponse(raw);
            Assert.Equal("I've opened Notepad for you.", cleaned);
        }

        [Fact]
        public void CleanModelResponse_PreservesCleanResponseWithoutThinkTags()
        {
            string raw = "I have opened Google Chrome for you.";
            string cleaned = BuddyBrain.CleanModelResponse(raw);
            Assert.Equal("I have opened Google Chrome for you.", cleaned);
        }

        [Fact]
        public void CleanModelResponse_StripsBothOpenAndCloseThinkTagsWithPreamble()
        {
            string raw = "Preamble <think>internal reasoning steps here</think>Final visible response.";
            string cleaned = BuddyBrain.CleanModelResponse(raw);
            Assert.Equal("Preamble Final visible response.", cleaned);
        }


        [Fact]
        public async Task FasterWhisperClient_ConcurrentEnsureCalls_ExecuteSafely()
        {
            using var client = new FasterWhisperClient();

            // Two concurrent calls with a cancelled token to test task sharing without actual sidecar wait
            using var cts = new CancellationTokenSource();
            cts.Cancel(); // Cancel immediately

            var task1 = client.EnsureServiceRunningAsync(cts.Token);
            var task2 = client.EnsureServiceRunningAsync(cts.Token);

            // Neither should throw an unhandled crash
            bool res1 = await task1;
            bool res2 = await task2;

            Assert.False(res1);
            Assert.False(res2);
        }

        [Fact]
        public void WhisperStatusResponse_DeserializesActiveComputeTypeAndDevice()
        {
            string json = "{\"status\": \"ready\", \"engine\": \"faster-whisper\", \"model\": \"base.en\", \"device\": \"cuda\", \"compute_type\": \"int8_float16\", \"port\": 11435}";
            var resp = JsonSerializer.Deserialize<WhisperStatusResponse>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            Assert.NotNull(resp);
            Assert.Equal("ready", resp.Status);
            Assert.Equal("cuda", resp.Device);
            Assert.Equal("int8_float16", resp.ComputeType);
            Assert.Equal("base.en", resp.Model);
            Assert.Equal(11435, resp.Port);
        }

        [Fact]
        public void WhisperTranscribeResponse_StrictBooleanUncertaintyHandling()
        {
            string jsonTrue = "{\"text\": \"hello\", \"confidence\": 0.35, \"avg_logprob\": -1.45, \"no_speech_prob\": 0.05, \"is_uncertain\": true, \"duration_ms\": 72}";
            var respTrue = JsonSerializer.Deserialize<WhisperTranscribeResponse>(jsonTrue, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(respTrue);
            Assert.True(respTrue.IsUncertain);

            string jsonFalse = "{\"text\": \"open chrome\", \"confidence\": 0.95, \"avg_logprob\": -0.15, \"no_speech_prob\": 0.01, \"is_uncertain\": false, \"duration_ms\": 65}";
            var respFalse = JsonSerializer.Deserialize<WhisperTranscribeResponse>(jsonFalse, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(respFalse);
            Assert.False(respFalse.IsUncertain);
        }

        [Theory]
        [InlineData("open chrome", true)]
        [InlineData("please open notepad", true)]
        [InlineData("search youtube for funny cats", true)]
        [InlineData("open calculator", true)]
        [InlineData("launch spotify", true)]
        [InlineData("how has the plant grown", false)]
        [InlineData("what is the weather in Tokyo", false)]
        [InlineData("tell me a story", false)]
        public void BuddyBrain_IsDeterministicCommand_SeparatesCommandsFromConversations(string utterance, bool expectedDeterministic)
        {
            bool isDet = BuddyBrain.IsDeterministicCommand(utterance);
            Assert.Equal(expectedDeterministic, isDet);
        }

        [Fact]
        public void FasterWhisperClient_InitialState_IsUninitialized()
        {
            using var client = new FasterWhisperClient();
            Assert.Equal(WhisperServiceState.Uninitialized, client.State);
        }

        [Fact]
        public void VoiceEngine_CancelActiveSession_ClearsListeningState()
        {
            using var engine = new VoiceEngine();
            engine.StartListening();
            Assert.True(engine.IsListening);

            engine.CancelActiveSession();
            Assert.False(engine.IsListening);
        }

        [Fact]
        public void BuddyDiagnostics_LogDebugCsv_WhenFileLocked_DoesNotThrow()
        {
            string csvPath = System.IO.Path.GetFullPath("debug_log.csv");
            // Simulate another process locking debug_log.csv exclusively
            try
            {
                using var fs = new System.IO.FileStream(csvPath, System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None);
                // Logging must be non-fatal and ignore write failures
                var ex = Record.Exception(() =>
                {
                    BuddyDiagnostics.LogDebugCsv("test", "test", "action", "app", "app", 1.0);
                });
                Assert.Null(ex);
            }
            catch (System.IO.IOException)
            {
                // If file was already locked externally, still ensure LogDebugCsv doesn't throw
                BuddyDiagnostics.LogDebugCsv("test", "test", "action", "app", "app", 1.0);
            }
        }

        [Fact]
        public void VoiceEngine_FeedAudio_TracksChunksAndFiresSpeechDetected()
        {
            using var engine = new VoiceEngine();
            bool speechDetectedFired = false;
            engine.SpeechDetected += () => speechDetectedFired = true;

            engine.StartListening();

            // 1280 samples of high amplitude (RMS ~1000 >= 60)
            byte[] highAmpBuffer = new byte[2560];
            for (int i = 0; i < highAmpBuffer.Length - 1; i += 2)
            {
                short val = 1000;
                highAmpBuffer[i] = (byte)(val & 0xFF);
                highAmpBuffer[i + 1] = (byte)((val >> 8) & 0xFF);
            }

            engine.FeedAudio(highAmpBuffer, highAmpBuffer.Length);

            Assert.True(speechDetectedFired);
            engine.StopListening();
        }
    }
}
