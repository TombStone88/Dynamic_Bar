using System;
using System.IO;
using System.Threading;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class VoiceEngineStage1Tests
    {
        private static byte[] MakePcmChunk(double targetRms, int sampleCount = 1600)
        {
            var buf = new byte[sampleCount * 2];
            short amp = (short)Math.Clamp(targetRms, 0, short.MaxValue);
            for (int i = 0; i < sampleCount; i++)
            {
                short val = (i % 2 == 0) ? amp : (short)-amp;
                buf[i * 2] = (byte)(val & 0xFF);
                buf[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
            }
            return buf;
        }

        [Fact]
        public void ComputeAdaptiveThreshold_ScalesWithNoiseFloorAndClamps()
        {
            Assert.Equal(15.0, VoiceEngine.ComputeAdaptiveThreshold(3.0));
            Assert.Equal(50.0, VoiceEngine.ComputeAdaptiveThreshold(20.0), precision: 1);
            Assert.Equal(250.0, VoiceEngine.ComputeAdaptiveThreshold(100.0), precision: 1);
            Assert.Equal(450.0, VoiceEngine.ComputeAdaptiveThreshold(300.0));
        }

        [Fact]
        public void FeedAudio_AdaptsToRoomNoise_AndDetectsSpeechAboveFloor()
        {
            using var engine = new VoiceEngine(new FasterWhisperClient());
            bool speechDetected = false;
            engine.SpeechDetected += () => speechDetected = true;

            engine.StartListening(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));

            // Simulate steady moderate room noise (RMS ~65, which used to trip fixed RMS 60!)
            var roomNoise = MakePcmChunk(62.0);
            for (int i = 0; i < 8; i++)
            {
                engine.FeedAudio(roomNoise, roomNoise.Length);
            }

            // Noise floor should have adapted upward above initial 30
            Assert.True(engine.CurrentNoiseFloorRms > 35.0);

            // Real speech well above adapted floor must trigger SpeechDetected
            speechDetected = false;
            var speech = MakePcmChunk(800.0);
            engine.FeedAudio(speech, speech.Length);
            Assert.True(speechDetected);

            engine.CancelActiveSession();
        }

        [Fact]
        public void FeedAudio_AlreadySpeakingAtStart_DetectsImmediatelyWithoutInflatingNoiseFloor()
        {
            using var engine = new VoiceEngine(new FasterWhisperClient());
            bool speechDetected = false;
            engine.SpeechDetected += () => speechDetected = true;

            engine.StartListening(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));

            var loudSpeech = MakePcmChunk(1200.0);
            engine.FeedAudio(loudSpeech, loudSpeech.Length);

            Assert.True(speechDetected);
            Assert.True(engine.CurrentNoiseFloorRms <= 40.0);

            engine.CancelActiveSession();
        }

        [Fact]
        public void SingleEndpointing_FiresNoSpeechTimedOut_WhenSilent()
        {
            using var engine = new VoiceEngine(new FasterWhisperClient());
            using var fired = new ManualResetEventSlim(false);
            bool? wasMaxDuration = null;

            engine.NoSpeechTimedOut += isMax =>
            {
                wasMaxDuration = isMax;
                fired.Set();
            };

            engine.StartListening(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250));
            Assert.True(fired.Wait(TimeSpan.FromSeconds(3)));
            Assert.False(wasMaxDuration);
            Assert.False(engine.IsListening);
        }

        [Fact]
        public void ResolveAndLoad_IndianEnglishVoskModel_Succeeds()
        {
            string modelDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Models", "vosk-model-small-en-in-0.4");
            Assert.True(Directory.Exists(modelDir), $"Expected model directory at {modelDir}");
            Assert.True(Directory.Exists(Path.Combine(modelDir, "am")));

            Vosk.Vosk.SetLogLevel(-1);
            using var model = new Vosk.Model(modelDir);
            using var rec = new Vosk.VoskRecognizer(model, 16000.0f);
            Assert.NotNull(rec);
        }
    }
}
