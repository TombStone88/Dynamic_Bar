using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using NAudio.Wave;

namespace BuddyBenchmark
{
    public static class MicrophoneRecorder
    {
        public static readonly (string id, string text, string tool, string target)[] PromptList = new[]
        {
            ("RV01", "Open Chrome", "open_application", "chrome"),
            ("RV02", "Open Calculator", "open_application", "calc"),
            ("RV03", "Open Notepad", "open_application", "notepad"),
            ("RV04", "Open Settings", "open_application", "settings"),
            ("RV05", "Open Spotify", "open_application", "spotify"),
            ("RV06", "Open Google Chrome", "open_application", "chrome"),
            ("RV07", "Please open Chrome", "open_application", "chrome"),
            ("RV08", "How has the plant grown?", "", "")
        };

        public static void RunInteractiveRecordingSession(string outputDir)
        {
            Directory.CreateDirectory(outputDir);
            Console.WriteLine("\n=======================================================");
            Console.WriteLine("   BUDDY BENCHMARK — REAL VOICE RECORDING UTILITY      ");
            Console.WriteLine("=======================================================");
            Console.WriteLine($"Recordings will be saved to: {outputDir}\n");

            var manifestItems = new List<BenchmarkItem>();

            foreach (var (id, text, tool, target) in PromptList)
            {
                Console.WriteLine($"\nPrompt [{id}]: \"{text}\"");
                Console.WriteLine("Press [ENTER] to START recording, speak clearly, then press [ENTER] to STOP.");
                Console.ReadLine();

                string fileName = $"{id}_{text.Replace(" ", "_").Replace("?", "").ToLowerInvariant()}.wav";
                string fullPath = Path.Combine(outputDir, fileName);

                RecordSingleWav(fullPath);
                Console.WriteLine($"Saved: {fileName}");

                manifestItems.Add(new BenchmarkItem
                {
                    Id = id,
                    Category = "Real Voice",
                    GroundTruth = text.ToLowerInvariant().TrimEnd('.', '?'),
                    ExpectedTool = tool,
                    ExpectedTarget = target,
                    ExpectedIntent = $"Real user utterance of '{text}'",
                    WavFileName = fileName
                });
            }

            string manifestPath = Path.Combine(outputDir, "manifest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestItems, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"\nManifest written to: {manifestPath}");
            Console.WriteLine("Real voice dataset recording session complete!");
        }

        private static void RecordSingleWav(string destinationPath)
        {
            var waveFormat = new WaveFormat(16000, 16, 1);
            using var waveIn = new WaveInEvent
            {
                DeviceNumber = -1, // default recording device
                WaveFormat = waveFormat,
                BufferMilliseconds = 50
            };

            using var memStream = new MemoryStream();
            using var writer = new WaveFileWriter(memStream, waveFormat);

            waveIn.DataAvailable += (s, a) =>
            {
                writer.Write(a.Buffer, 0, a.BytesRecorded);
            };

            waveIn.StartRecording();
            Console.Write("🔴 Recording... Speak now! (Press [ENTER] to stop): ");
            Console.ReadLine();

            waveIn.StopRecording();
            writer.Flush();

            File.WriteAllBytes(destinationPath, memStream.ToArray());
        }
    }
}
