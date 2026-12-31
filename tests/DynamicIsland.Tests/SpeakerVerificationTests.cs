using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Services;
using Xunit;
using Xunit.Abstractions;

namespace DynamicIsland.Tests
{
    public class SpeakerVerificationTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly ITestOutputHelper _output;

        public SpeakerVerificationTests(ITestOutputHelper output)
        {
            _output = output;
            _tempDir = Path.Combine(Path.GetTempPath(), $"lara_sv_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private static byte[] SynthesizeVoicePcm(double f0Hz, double formant1Hz, double formant2Hz, double formant3Hz, double durationSec, double gain = 0.35)
        {
            int sampleRate = 16000;
            int totalSamples = (int)(sampleRate * durationSec);
            var buf = new byte[totalSamples * 2];

            for (int i = 0; i < totalSamples; i++)
            {
                double t = i / (double)sampleRate;
                // Glottal pulse + formant resonances + slight natural vibrato
                double pitch = f0Hz * (1.0 + 0.015 * Math.Sin(2.0 * Math.PI * 5.0 * t));
                double env = 0.6 + 0.4 * Math.Sin(2.0 * Math.PI * 3.2 * t);
                double sig =
                    0.50 * Math.Sin(2.0 * Math.PI * pitch * t) +
                    0.35 * Math.Sin(2.0 * Math.PI * formant1Hz * t) +
                    0.22 * Math.Sin(2.0 * Math.PI * formant2Hz * t) +
                    0.12 * Math.Sin(2.0 * Math.PI * formant3Hz * t);
                double val = Math.Clamp(sig * env * gain, -0.95, 0.95);
                short pcm = (short)(val * 32767.0);
                buf[i * 2] = (byte)(pcm & 0xFF);
                buf[i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
            }
            return buf;
        }

        [Fact]
        public void SpeakerVerification_MeasuresOwnerRejectionAndImpostorAcceptanceRates()
        {
            string vpPath = Path.Combine(_tempDir, "speaker_voiceprint.json");
            var sv = new SpeakerVerificationService(vpPath);

            // Short enrolment: 2 samples of owner's voice (~125 Hz male Indian English profile)
            var enroll1 = SynthesizeVoicePcm(125, 500, 1500, 2500, 2.0, 0.35);
            var enroll2 = SynthesizeVoicePcm(128, 515, 1520, 2520, 2.0, 0.30);
            Assert.True(sv.EnrollFromSamples(new[] { enroll1, enroll2 }));
            Assert.True(sv.IsEnrolled);
            Assert.True(File.Exists(vpPath));

            // Test 10 owner utterances (varying volume, duration, slight pitch drift, including short "yes")
            int ownerRejects = 0;
            var ownerVariants = new (double f0, double f1, double f2, double f3, double dur, double gain)[]
            {
                (122, 495, 1490, 2480, 1.5, 0.35),
                (126, 505, 1510, 2510, 0.4, 0.32), // short "yes"
                (130, 520, 1530, 2540, 1.2, 0.20), // quieter
                (120, 490, 1480, 2470, 1.8, 0.50), // louder
                (124, 508, 1505, 2505, 0.5, 0.38),
                (129, 512, 1515, 2515, 1.0, 0.28),
                (123, 500, 1495, 2495, 2.2, 0.40),
                (127, 510, 1525, 2525, 0.8, 0.35),
                (121, 498, 1488, 2488, 1.4, 0.33),
                (125, 505, 1508, 2508, 0.6, 0.42),
            };

            foreach (var v in ownerVariants)
            {
                var pcm = SynthesizeVoicePcm(v.f0, v.f1, v.f2, v.f3, v.dur, v.gain);
                var res = sv.Verify(pcm, verificationEnabled: true);
                if (!res.IsAccepted) ownerRejects++;
            }

            // Test 10 non-owner utterances (different speakers, including "yes" confirmations)
            int impostorAccepts = 0;
            var impostors = new (double f0, double f1, double f2, double f3, double dur)[]
            {
                (215, 720, 2050, 3100, 1.2),
                (230, 760, 2150, 3200, 0.5), // impostor saying "yes"
                (195, 650, 1850, 2900, 1.5),
                (250, 800, 2250, 3300, 0.8),
                (88,  340, 1100, 2100, 1.4), // deeper voice
                (92,  360, 1180, 2200, 0.5), // deeper impostor saying "yes"
                (165, 610, 1780, 2800, 1.1),
                (240, 780, 2200, 3250, 1.6),
                (175, 630, 1820, 2850, 0.7),
                (205, 700, 1980, 3050, 1.3),
            };

            foreach (var imp in impostors)
            {
                var pcm = SynthesizeVoicePcm(imp.f0, imp.f1, imp.f2, imp.f3, imp.dur, 0.35);
                var res = sv.Verify(pcm, verificationEnabled: true);
                if (res.IsAccepted) impostorAccepts++;
            }

            _output.WriteLine($"Owner rejected: {ownerRejects}/10 ({ownerRejects * 10}%) | Other speakers accepted: {impostorAccepts}/10 ({impostorAccepts * 10}%)");
            Assert.Equal(0, ownerRejects);
            Assert.Equal(0, impostorAccepts);

            // Setting turned off -> accepts any speaker
            var disabledRes = sv.Verify(SynthesizeVoicePcm(230, 760, 2150, 3200, 0.5), verificationEnabled: false);
            Assert.True(disabledRes.IsAccepted);
            Assert.Equal("disabled", disabledRes.Reason);
        }

        [Fact]
        public async Task SetAssistantSettings_TogglesSpeakerVerification()
        {
            bool? lastVal = null;
            Action<bool> handler = v => lastVal = v;
            WindowsToolRegistry.SpeakerVerificationToggled += handler;
            try
            {
                using var offDoc = JsonDocument.Parse("{\"speaker_verification_enabled\": false}");
                var offRes = await WindowsToolRegistry.ExecuteToolAsync("set_assistant_settings", offDoc.RootElement);
                Assert.True(offRes.Success);
                Assert.False(lastVal);

                using var onDoc = JsonDocument.Parse("{\"speaker_verification_enabled\": true}");
                var onRes = await WindowsToolRegistry.ExecuteToolAsync("set_assistant_settings", onDoc.RootElement);
                Assert.True(onRes.Success);
                Assert.True(lastVal);
            }
            finally
            {
                WindowsToolRegistry.SpeakerVerificationToggled -= handler;
                SettingsService.Instance.Settings.IsSpeakerVerificationEnabled = true;
                SettingsService.Instance.Save();
            }
        }
    }
}
