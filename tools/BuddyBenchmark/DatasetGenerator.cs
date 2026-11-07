using System;
using System.Collections.Generic;
using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;

namespace BuddyBenchmark
{
    public static class DatasetGenerator
    {
        public static List<BenchmarkItem> DefineSyntheticItems()
        {
            return new List<BenchmarkItem>
            {
                // Category 1: Application Commands
                new() { Id = "TC01", Category = "App Command", GroundTruth = "open chrome", ExpectedTool = "open_application", ExpectedTarget = "chrome", ExpectedIntent = "Launch Google Chrome browser" },
                new() { Id = "TC02", Category = "App Command", GroundTruth = "open notepad", ExpectedTool = "open_application", ExpectedTarget = "notepad", ExpectedIntent = "Launch Notepad text editor" },
                new() { Id = "TC03", Category = "App Command", GroundTruth = "open calculator", ExpectedTool = "open_application", ExpectedTarget = "calc", ExpectedIntent = "Launch Windows Calculator" },
                new() { Id = "TC04", Category = "App Command", GroundTruth = "launch vs code", ExpectedTool = "open_application", ExpectedTarget = "vscode", ExpectedIntent = "Launch Visual Studio Code" },
                new() { Id = "TC05", Category = "App Command", GroundTruth = "start steam", ExpectedTool = "open_application", ExpectedTarget = "steam", ExpectedIntent = "Launch Steam client" },
                new() { Id = "TC06", Category = "App Command", GroundTruth = "open spotify", ExpectedTool = "open_application", ExpectedTarget = "spotify", ExpectedIntent = "Launch Spotify music app" },
                new() { Id = "TC07", Category = "App Command", GroundTruth = "open terminal", ExpectedTool = "open_application", ExpectedTarget = "terminal", ExpectedIntent = "Launch Windows Terminal" },
                new() { Id = "TC08", Category = "App Command", GroundTruth = "open discord", ExpectedTool = "open_application", ExpectedTarget = "discord", ExpectedIntent = "Launch Discord app" },
                new() { Id = "TC09", Category = "App Command", GroundTruth = "open file explorer", ExpectedTool = "open_application", ExpectedTarget = "explorer", ExpectedIntent = "Launch Windows File Explorer" },

                // Category 2: Browser Commands
                new() { Id = "TC10", Category = "Browser Command", GroundTruth = "open youtube", ExpectedTool = "open_url", ExpectedTarget = "youtube", ExpectedIntent = "Open YouTube in browser" },
                new() { Id = "TC11", Category = "Browser Command", GroundTruth = "search youtube for lofi hip hop", ExpectedTool = "search_web", ExpectedTarget = "lofi hip hop", ExpectedIntent = "Search YouTube for music" },
                new() { Id = "TC12", Category = "Browser Command", GroundTruth = "search google for today weather", ExpectedTool = "search_web", ExpectedTarget = "today weather", ExpectedIntent = "Search Google for weather" },
                new() { Id = "TC13", Category = "Browser Command", GroundTruth = "search for rust programming tutorials", ExpectedTool = "search_web", ExpectedTarget = "rust programming tutorials", ExpectedIntent = "Web search for tutorials" },

                // Category 3: System Commands
                new() { Id = "TC14", Category = "System Command", GroundTruth = "check battery status", ExpectedTool = "get_system_info", ExpectedTarget = "battery", ExpectedIntent = "Query battery percentage" },
                new() { Id = "TC15", Category = "System Command", GroundTruth = "check storage space", ExpectedTool = "get_system_info", ExpectedTarget = "storage", ExpectedIntent = "Query disk space" },
                new() { Id = "TC16", Category = "System Command", GroundTruth = "check gpu temperature", ExpectedTool = "get_system_info", ExpectedTarget = "gpu", ExpectedIntent = "Query GPU metrics" },
                new() { Id = "TC17", Category = "System Command", GroundTruth = "open settings", ExpectedTool = "open_application", ExpectedTarget = "settings", ExpectedIntent = "Open Windows Settings" },

                // Category 4: Media Commands
                new() { Id = "TC18", Category = "Media Command", GroundTruth = "play music", ExpectedTool = "control_media", ExpectedTarget = "play", ExpectedIntent = "Resume media playback" },
                new() { Id = "TC19", Category = "Media Command", GroundTruth = "pause music", ExpectedTool = "control_media", ExpectedTarget = "pause", ExpectedIntent = "Pause media playback" },
                new() { Id = "TC20", Category = "Media Command", GroundTruth = "next track", ExpectedTool = "control_media", ExpectedTarget = "next", ExpectedIntent = "Skip to next track" },
                new() { Id = "TC21", Category = "Media Command", GroundTruth = "previous track", ExpectedTool = "control_media", ExpectedTarget = "previous", ExpectedIntent = "Go to previous track" },
                new() { Id = "TC22", Category = "Media Command", GroundTruth = "mute microphone", ExpectedTool = "set_assistant_settings", ExpectedTarget = "mute", ExpectedIntent = "Mute assistant microphone" },

                // Category 5: Window Control Commands
                new() { Id = "TC23", Category = "Window Control", GroundTruth = "minimize window", ExpectedTool = "window_control", ExpectedTarget = "minimize", ExpectedIntent = "Minimize active window" },
                new() { Id = "TC24", Category = "Window Control", GroundTruth = "maximize window", ExpectedTool = "window_control", ExpectedTarget = "maximize", ExpectedIntent = "Maximize active window" },
                new() { Id = "TC25", Category = "Window Control", GroundTruth = "close current window", ExpectedTool = "window_control", ExpectedTarget = "close", ExpectedIntent = "Close active window" },
                new() { Id = "TC26", Category = "Window Control", GroundTruth = "close chrome", ExpectedTool = "window_control", ExpectedTarget = "chrome", ExpectedIntent = "Close Chrome with confirmation" },

                // Category 6: Natural Conversation & Longer Sentences
                new() { Id = "TC27", Category = "Natural Conversation", GroundTruth = "hello buddy how are you doing today", ExpectedTool = "", ExpectedTarget = "", ExpectedIntent = "Friendly greeting" },
                new() { Id = "TC28", Category = "Natural Conversation", GroundTruth = "what can you do to help me on windows", ExpectedTool = "", ExpectedTarget = "", ExpectedIntent = "Capability inquiry" },
                new() { Id = "TC29", Category = "Natural Conversation", GroundTruth = "tell me a short joke about programming", ExpectedTool = "", ExpectedTarget = "", ExpectedIntent = "Generative request" },
                new() { Id = "TC30", Category = "Long Sentence", GroundTruth = "can you please open chrome and search for modern web design", ExpectedTool = "search_web", ExpectedTarget = "modern web design", ExpectedIntent = "Polite compound request" },
                new() { Id = "TC31", Category = "Long Sentence", GroundTruth = "find my recent python scripts in the documents folder", ExpectedTool = "find_files", ExpectedTarget = "python", ExpectedIntent = "File search intent" },

                // Category 7: Acoustic Variants / Similar-Sounding Stress Tests
                new() { Id = "TC32", Category = "Acoustic Variant", GroundTruth = "open chrome", ExpectedTool = "open_application", ExpectedTarget = "chrome", ExpectedIntent = "Acoustic stress for Open Chrome" },
                new() { Id = "TC33", Category = "Acoustic Variant", GroundTruth = "open calculator", ExpectedTool = "open_application", ExpectedTarget = "calc", ExpectedIntent = "Acoustic stress for Open Calculator" },
                new() { Id = "TC34", Category = "Acoustic Variant", GroundTruth = "open settings", ExpectedTool = "open_application", ExpectedTarget = "settings", ExpectedIntent = "Acoustic stress for Open Settings" },
                new() { Id = "TC35", Category = "Conversational Protection", GroundTruth = "how has the plant grown", ExpectedTool = "", ExpectedTarget = "", ExpectedIntent = "Conversational check: must not become Open Chrome" }
            };
        }

        public static List<BenchmarkItem> GenerateOrLoadSyntheticDataset(string outputDir)
        {
            Directory.CreateDirectory(outputDir);
            var items = DefineSyntheticItems();

            using var synth = new SpeechSynthesizer();
            // 16 kHz, 16-bit Mono format
            var format = new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono);

            foreach (var item in items)
            {
                item.WavFileName = $"{item.Id}_{SanitizeFileName(item.GroundTruth)}.wav";
                item.WavFilePath = Path.Combine(outputDir, item.WavFileName);

                // Speech text: For TC32 (stress test), synthesize "oh been grown" to test acoustic recovery
                string textToSynthesize = item.Id switch
                {
                    "TC32" => "oh been grown",
                    "TC33" => "open cal",
                    "TC34" => "open sitting",
                    _ => item.GroundTruth
                };

                if (!File.Exists(item.WavFilePath))
                {
                    synth.SetOutputToWaveFile(item.WavFilePath, format);
                    synth.Speak(textToSynthesize);
                    synth.SetOutputToNull();
                }

                // Read pure PCM bytes (strip standard 44-byte WAV header)
                byte[] rawWav = File.ReadAllBytes(item.WavFilePath);
                item.PcmBytes = ExtractPcmFromWav(rawWav);
                item.DurationSeconds = item.PcmBytes.Length / 32000.0;
            }

            return items;
        }

        public static List<BenchmarkItem> LoadRealVoiceDataset(string realVoiceDir)
        {
            var results = new List<BenchmarkItem>();
            if (!Directory.Exists(realVoiceDir)) return results;

            string manifestPath = Path.Combine(realVoiceDir, "manifest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    string json = File.ReadAllText(manifestPath);
                    var items = System.Text.Json.JsonSerializer.Deserialize<List<BenchmarkItem>>(json);
                    if (items != null)
                    {
                        foreach (var it in items)
                        {
                            it.WavFilePath = Path.Combine(realVoiceDir, it.WavFileName);
                            if (File.Exists(it.WavFilePath))
                            {
                                byte[] raw = File.ReadAllBytes(it.WavFilePath);
                                it.PcmBytes = ExtractPcmFromWav(raw);
                                it.DurationSeconds = it.PcmBytes.Length / 32000.0;
                                results.Add(it);
                            }
                        }
                    }
                }
                catch { }
            }

            return results;
        }

        private static byte[] ExtractPcmFromWav(byte[] wavBytes)
        {
            if (wavBytes.Length <= 44) return wavBytes;
            // Standard canonical 44-byte RIFF/WAVE header check
            if (wavBytes[0] == 'R' && wavBytes[1] == 'I' && wavBytes[2] == 'F' && wavBytes[3] == 'F' &&
                wavBytes[8] == 'W' && wavBytes[9] == 'A' && wavBytes[10] == 'V' && wavBytes[11] == 'E')
            {
                // Find 'data' chunk
                for (int i = 12; i < wavBytes.Length - 8; i++)
                {
                    if (wavBytes[i] == 'd' && wavBytes[i + 1] == 'a' && wavBytes[i + 2] == 't' && wavBytes[i + 3] == 'a')
                    {
                        int pcmLen = BitConverter.ToInt32(wavBytes, i + 4);
                        int pcmStart = i + 8;
                        int available = Math.Min(pcmLen, wavBytes.Length - pcmStart);
                        byte[] pcm = new byte[available];
                        Buffer.BlockCopy(wavBytes, pcmStart, pcm, 0, available);
                        return pcm;
                    }
                }
                // Fallback to skipping standard 44-byte header
                byte[] defaultPcm = new byte[wavBytes.Length - 44];
                Buffer.BlockCopy(wavBytes, 44, defaultPcm, 0, defaultPcm.Length);
                return defaultPcm;
            }
            return wavBytes;
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            return name.Replace(' ', '_').ToLowerInvariant();
        }
    }
}
