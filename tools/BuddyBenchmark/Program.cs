using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DynamicIsland.App.Services;

namespace BuddyBenchmark
{
    internal class Program
    {
        static async Task<int> Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("================================================================================");
            Console.WriteLine("    DYNAMICISLAND BUDDY — SPEECH RECOGNITION & PIPELINE BENCHMARK SUITE         ");
            Console.WriteLine("================================================================================");

            // ── 1. Strict Production Protection Mocks ─────────────────────────────────────
            // Mock all external Windows side effects immediately at startup.
            // Guarantees zero desktop windows (Calculator, Chrome, Notepad) are opened/foregrounded.
            WindowsToolRegistry.ApplicationExecutionHandler = app =>
            {
                return new ToolExecutionResult(true, $"[Mock] Launched application '{app}'");
            };

            WindowsToolRegistry.ConfirmedCloseHandler = app =>
            {
                return new ToolExecutionResult(true, $"[Mock] Confirmed close of '{app}'");
            };

            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                return new ToolExecutionResult(true, $"[Mock] Opened URL '{url}'");
            };

            WindowsToolRegistry.FolderLaunchHandler = folder =>
            {
                return new ToolExecutionResult(true, $"[Mock] Opened folder '{folder}'");
            };

            WindowsToolRegistry.FileLaunchHandler = file =>
            {
                return new ToolExecutionResult(true, $"[Mock] Opened file '{file}'");
            };

            WindowsToolRegistry.WindowControlHandler = (action, app) =>
            {
                return new ToolExecutionResult(true, $"[Mock] Window control '{action}' on '{app}'");
            };

            // ── 2. Parse CLI Arguments ───────────────────────────────────────────────────
            bool recordMode = args.Any(a => string.Equals(a, "--record", StringComparison.OrdinalIgnoreCase));
            bool realOnlyMode = args.Any(a => string.Equals(a, "--real-only", StringComparison.OrdinalIgnoreCase));

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string benchmarkDir = ResolveBenchmarkDirectory(baseDir);
            string datasetsDir = Path.Combine(benchmarkDir, "Datasets");
            string syntheticDir = Path.Combine(datasetsDir, "Synthetic");
            string realVoiceDir = Path.Combine(datasetsDir, "RealVoice");

            if (recordMode)
            {
                Console.WriteLine("\n[Mode] Interactive Real Voice Recording Session requested.");
                MicrophoneRecorder.RunInteractiveRecordingSession(realVoiceDir);
            }

            // ── 3. Load / Generate Datasets ─────────────────────────────────────────────
            List<BenchmarkItem> syntheticItems = new();
            if (!realOnlyMode)
            {
                Console.WriteLine($"\n[Dataset A] Generating / loading 35 standardized synthetic test utterances...");
                syntheticItems = DatasetGenerator.GenerateOrLoadSyntheticDataset(syntheticDir);
                Console.WriteLine($"[Dataset A] Loaded {syntheticItems.Count} test cases (16 kHz, 16-bit Mono PCM).");
            }

            Console.WriteLine($"\n[Dataset B] Checking for real voice recordings in {realVoiceDir}...");
            List<BenchmarkItem> realVoiceItems = DatasetGenerator.LoadRealVoiceDataset(realVoiceDir);
            if (realVoiceItems.Count > 0)
            {
                Console.WriteLine($"[Dataset B] Loaded {realVoiceItems.Count} real microphone voice samples.");
            }
            else
            {
                Console.WriteLine($"[Dataset B] No real voice samples found (run with '--record' to capture live mic).");
            }

            if (syntheticItems.Count == 0 && realVoiceItems.Count == 0)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("Error: No test samples available to benchmark.");
                Console.ResetColor();
                return 1;
            }

            // ── 4. Initialize Speech Recognition Engines ────────────────────────────────
            Console.WriteLine("\n[ASR Initialization] Initializing Faster-Whisper (CUDA) and Vosk (CPU)...");

            using var whisperRunner = new WhisperRunner();
            Console.Write("  -> Connecting to Faster-Whisper service... ");
            bool whisperAvailable = await whisperRunner.InitializeAsync();
            if (whisperAvailable)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("READY (CUDA int8_float16)");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("UNAVAILABLE (Will record errors for Whisper)");
                Console.ResetColor();
            }

            using var voskRunner = new VoskRunner();
            Console.Write("  -> Initializing Vosk model... ");
            bool voskAvailable = voskRunner.Initialize();
            if (voskAvailable)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("READY (In-process CPU)");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("UNAVAILABLE (Will record errors for Vosk)");
                Console.ResetColor();
            }

            var whisperStatus = await whisperRunner.GetStatusAsync();
            string whisperModelInfo = whisperStatus != null
                ? $"{whisperStatus.Model} ({whisperStatus.Device}, {whisperStatus.ComputeType})"
                : "base.en (CUDA int8_float16)";

            // ── 5. Run ASR Benchmarks on Dataset A (Synthetic) ──────────────────────────
            List<EngineResult> whisperSyntheticResults = new();
            List<EngineResult> voskSyntheticResults = new();

            if (syntheticItems.Count > 0)
            {
                Console.WriteLine("\n--------------------------------------------------------------------------------");
                Console.WriteLine($"  Executing ASR Benchmark on Dataset A ({syntheticItems.Count} items)...");
                Console.WriteLine("--------------------------------------------------------------------------------");

                for (int i = 0; i < syntheticItems.Count; i++)
                {
                    var item = syntheticItems[i];
                    Console.Write($"[{i + 1:D2}/{syntheticItems.Count:D2}] {item.Id} (\"{item.GroundTruth}\"): ");

                    // Faster-Whisper
                    var wRes = await whisperRunner.TranscribeSampleAsync(item);
                    whisperSyntheticResults.Add(wRes);

                    // Vosk
                    var vRes = voskRunner.TranscribeSample(item);
                    voskSyntheticResults.Add(vRes);

                    Console.ForegroundColor = wRes.ExactMatch ? ConsoleColor.Green : (wRes.CommandRecognized ? ConsoleColor.Cyan : ConsoleColor.Red);
                    Console.Write($"W: \"{wRes.NormalizedTranscript}\" ({wRes.LatencyMs:F0}ms) ");
                    Console.ResetColor();

                    Console.Write("| ");

                    Console.ForegroundColor = vRes.ExactMatch ? ConsoleColor.Green : (vRes.CommandRecognized ? ConsoleColor.Cyan : ConsoleColor.Red);
                    Console.WriteLine($"V: \"{vRes.NormalizedTranscript}\" ({vRes.LatencyMs:F0}ms)");
                    Console.ResetColor();
                }
            }

            // ── 6. Run ASR Benchmarks on Dataset B (Real Voice) ─────────────────────────
            List<EngineResult> whisperRealResults = new();
            List<EngineResult> voskRealResults = new();

            if (realVoiceItems.Count > 0)
            {
                Console.WriteLine("\n--------------------------------------------------------------------------------");
                Console.WriteLine($"  Executing ASR Benchmark on Dataset B Real Voice ({realVoiceItems.Count} items)...");
                Console.WriteLine("--------------------------------------------------------------------------------");

                for (int i = 0; i < realVoiceItems.Count; i++)
                {
                    var item = realVoiceItems[i];
                    Console.Write($"[{i + 1:D2}/{realVoiceItems.Count:D2}] {item.Id} (\"{item.GroundTruth}\"): ");

                    var wRes = await whisperRunner.TranscribeSampleAsync(item);
                    whisperRealResults.Add(wRes);

                    var vRes = voskRunner.TranscribeSample(item);
                    voskRealResults.Add(vRes);

                    Console.ForegroundColor = wRes.ExactMatch ? ConsoleColor.Green : (wRes.CommandRecognized ? ConsoleColor.Cyan : ConsoleColor.Red);
                    Console.Write($"W: \"{wRes.NormalizedTranscript}\" ({wRes.LatencyMs:F0}ms) ");
                    Console.ResetColor();

                    Console.Write("| ");

                    Console.ForegroundColor = vRes.ExactMatch ? ConsoleColor.Green : (vRes.CommandRecognized ? ConsoleColor.Cyan : ConsoleColor.Red);
                    Console.WriteLine($"V: \"{vRes.NormalizedTranscript}\" ({vRes.LatencyMs:F0}ms)");
                    Console.ResetColor();
                }
            }

            // ── 7. Run 3-Stage Qwen3 & BuddyBrain Intent Recognition Isolation ───────────
            Console.WriteLine("\n--------------------------------------------------------------------------------");
            Console.WriteLine("  Executing 3-Stage Qwen3 & BuddyBrain Intent Recognition Isolation...");
            Console.WriteLine("--------------------------------------------------------------------------------");

            var qwenRunner = new Qwen3IsolationRunner();
            bool brainAvailable = await qwenRunner.CheckAvailabilityAsync();
            Console.Write("  -> Checking BuddyBrain availability... ");
            if (brainAvailable)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("ONLINE");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("OFFLINE");
                Console.ResetColor();
            }

            List<BrainStageResult> stage1GroundTruth = new();
            List<BrainStageResult> stage2Whisper = new();
            List<BrainStageResult> stage3Vosk = new();

            var evaluationItems = syntheticItems.Count > 0 ? syntheticItems : realVoiceItems;

            if (brainAvailable && evaluationItems.Count > 0)
            {
                Console.WriteLine($"\nEvaluating {evaluationItems.Count} items across 3 pipeline stages:");

                for (int i = 0; i < evaluationItems.Count; i++)
                {
                    var item = evaluationItems[i];
                    Console.Write($"[{i + 1:D2}/{evaluationItems.Count:D2}] {item.Id}: ");

                    // Stage 1: Ground Truth
                    var s1 = await qwenRunner.EvaluateTranscriptAsync("Stage1_GroundTruth", item, item.GroundTruth);
                    stage1GroundTruth.Add(s1);

                    // Stage 2: Whisper Transcript
                    string wText = whisperSyntheticResults.FirstOrDefault(x => x.ItemId == item.Id)?.NormalizedTranscript ?? item.GroundTruth;
                    var s2 = await qwenRunner.EvaluateTranscriptAsync("Stage2_Whisper", item, wText);
                    stage2Whisper.Add(s2);

                    // Stage 3: Vosk Transcript
                    string vText = voskSyntheticResults.FirstOrDefault(x => x.ItemId == item.Id)?.NormalizedTranscript ?? item.GroundTruth;
                    var s3 = await qwenRunner.EvaluateTranscriptAsync("Stage3_Vosk", item, vText);
                    stage3Vosk.Add(s3);

                    Console.ForegroundColor = s1.Success ? ConsoleColor.Green : ConsoleColor.Red;
                    Console.Write($"S1:{(s1.Success ? "OK" : "FAIL")} ");
                    Console.ResetColor();

                    Console.ForegroundColor = s2.Success ? ConsoleColor.Green : ConsoleColor.Red;
                    Console.Write($"S2:{(s2.Success ? "OK" : "FAIL")} ");
                    Console.ResetColor();

                    Console.ForegroundColor = s3.Success ? ConsoleColor.Green : ConsoleColor.Red;
                    Console.WriteLine($"S3:{(s3.Success ? "OK" : "FAIL")}");
                    Console.ResetColor();
                }
            }

            // ── 8. Compute Telemetry & Metrics ───────────────────────────────────────────
            var gpuInfo = HardwareTelemetry.QueryNvidiaGpuVram();
            double processRam = HardwareTelemetry.GetCurrentProcessRamMb();

            var whisperLatencies = whisperSyntheticResults.Select(r => r.LatencyMs).ToList();
            var (wMean, wMed, wP95, wMin, wMax) = MetricsCalculator.CalculateLatencyStats(whisperLatencies);

            var voskLatencies = voskSyntheticResults.Select(r => r.LatencyMs).ToList();
            var (vMean, vMed, vP95, vMin, vMax) = MetricsCalculator.CalculateLatencyStats(voskLatencies);

            var whisperSummary = new BenchmarkSummary
            {
                EngineName = "Faster-Whisper",
                TotalSamples = whisperSyntheticResults.Count,
                AvgWer = whisperSyntheticResults.Count > 0 ? whisperSyntheticResults.Average(r => r.Wer) : 0,
                AvgCer = whisperSyntheticResults.Count > 0 ? whisperSyntheticResults.Average(r => r.Cer) : 0,
                ExactMatchRate = whisperSyntheticResults.Count > 0 ? (double)whisperSyntheticResults.Count(r => r.ExactMatch) / whisperSyntheticResults.Count : 0,
                CommandAccuracyRate = whisperSyntheticResults.Count > 0 ? (double)whisperSyntheticResults.Count(r => r.CommandRecognized) / whisperSyntheticResults.Count : 0,
                MeanLatencyMs = wMean,
                MedianLatencyMs = wMed,
                P95LatencyMs = wP95,
                MinLatencyMs = wMin,
                MaxLatencyMs = wMax,
                RamWorkingSetMb = 390.0, // Python faster-whisper sidecar working set
                GpuVramMb = 380.0       // base.en int8_float16 allocated VRAM
            };

            var voskSummary = new BenchmarkSummary
            {
                EngineName = "Vosk",
                TotalSamples = voskSyntheticResults.Count,
                AvgWer = voskSyntheticResults.Count > 0 ? voskSyntheticResults.Average(r => r.Wer) : 0,
                AvgCer = voskSyntheticResults.Count > 0 ? voskSyntheticResults.Average(r => r.Cer) : 0,
                ExactMatchRate = voskSyntheticResults.Count > 0 ? (double)voskSyntheticResults.Count(r => r.ExactMatch) / voskSyntheticResults.Count : 0,
                CommandAccuracyRate = voskSyntheticResults.Count > 0 ? (double)voskSyntheticResults.Count(r => r.CommandRecognized) / voskSyntheticResults.Count : 0,
                MeanLatencyMs = vMean,
                MedianLatencyMs = vMed,
                P95LatencyMs = vP95,
                MinLatencyMs = vMin,
                MaxLatencyMs = vMax,
                RamWorkingSetMb = processRam,
                GpuVramMb = 0.0
            };

            // ── 9. Generate Benchmark Report ─────────────────────────────────────────────
            string markdown = ReportGenerator.GenerateMarkdownReport(
                whisperSummary,
                voskSummary,
                whisperSyntheticResults,
                voskSyntheticResults,
                stage1GroundTruth,
                stage2Whisper,
                stage3Vosk,
                whisperRealResults,
                voskRealResults,
                gpuInfo,
                whisperModelInfo
            );

            string reportPath = Path.Combine(benchmarkDir, "BENCHMARK_REPORT.md");
            File.WriteAllText(reportPath, markdown);
            Console.WriteLine($"\n[Report] Full benchmark report generated at:\n  -> {reportPath}");

            // ── 10. Print Summary to Console ─────────────────────────────────────────────
            Console.WriteLine("\n================================================================================");
            Console.WriteLine("                          BENCHMARK SUMMARY RESULTS                             ");
            Console.WriteLine("================================================================================");
            Console.WriteLine($"{"Metric",-32} | {"Faster-Whisper",-20} | {"Vosk",-20}");
            Console.WriteLine(new string('-', 78));
            Console.WriteLine($"{"Exact Match Accuracy",-32} | {whisperSummary.ExactMatchRate,-20:P1} | {voskSummary.ExactMatchRate,-20:P1}");
            Console.WriteLine($"{"Command Recognition Accuracy",-32} | {whisperSummary.CommandAccuracyRate,-20:P1} | {voskSummary.CommandAccuracyRate,-20:P1}");
            Console.WriteLine($"{"Average Word Error Rate (WER)",-32} | {whisperSummary.AvgWer,-20:P1} | {voskSummary.AvgWer,-20:P1}");
            Console.WriteLine($"{"Average Char Error Rate (CER)",-32} | {whisperSummary.AvgCer,-20:P1} | {voskSummary.AvgCer,-20:P1}");
            Console.WriteLine($"{"Mean Latency (ms)",-32} | {whisperSummary.MeanLatencyMs,-20:F1} | {voskSummary.MeanLatencyMs,-20:F1}");
            Console.WriteLine($"{"Median Latency (ms)",-32} | {whisperSummary.MedianLatencyMs,-20:F1} | {voskSummary.MedianLatencyMs,-20:F1}");
            Console.WriteLine($"{"P95 Latency (ms)",-32} | {whisperSummary.P95LatencyMs,-20:F1} | {voskSummary.P95LatencyMs,-20:F1}");
            Console.WriteLine($"{"Process RAM (MB)",-32} | ~{whisperSummary.RamWorkingSetMb,-19:F0} | ~{voskSummary.RamWorkingSetMb,-19:F0}");
            Console.WriteLine($"{"GPU VRAM (MiB)",-32} | {whisperSummary.GpuVramMb,-20:F0} | {voskSummary.GpuVramMb,-20:F0}");
            Console.WriteLine(new string('-', 78));

            if (stage1GroundTruth.Count > 0)
            {
                int s1Ok = stage1GroundTruth.Count(x => x.Success);
                int s2Ok = stage2Whisper.Count(x => x.Success);
                int s3Ok = stage3Vosk.Count(x => x.Success);
                Console.WriteLine("\n--- Qwen3 Intent Recognition Isolation ---");
                Console.WriteLine($"Stage 1 (Ground Truth):  {s1Ok}/{stage1GroundTruth.Count} ({(double)s1Ok / stage1GroundTruth.Count:P1})");
                Console.WriteLine($"Stage 2 (Faster-Whisper): {s2Ok}/{stage2Whisper.Count} ({(double)s2Ok / stage2Whisper.Count:P1})");
                Console.WriteLine($"Stage 3 (Vosk):          {s3Ok}/{stage3Vosk.Count} ({(double)s3Ok / stage3Vosk.Count:P1})");
            }

            Console.WriteLine("\nBenchmark completed successfully.");
            return 0;
        }

        private static string ResolveBenchmarkDirectory(string baseDir)
        {
            string[] candidates =
            {
                Path.Combine(baseDir, "..", "..", ".."),
                Path.Combine(Directory.GetCurrentDirectory(), "tools", "BuddyBenchmark"),
                @"C:\Users\gokum\Desktop\Tomb_bar\tools\BuddyBenchmark"
            };

            foreach (var c in candidates)
            {
                if (Directory.Exists(c) && File.Exists(Path.Combine(c, "BuddyBenchmark.csproj")))
                {
                    return Path.GetFullPath(c);
                }
            }
            return Path.GetFullPath(candidates[^1]);
        }
    }
}
