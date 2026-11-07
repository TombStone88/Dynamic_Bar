using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Services;
using Vosk;

namespace BuddyBenchmark
{
    public sealed class WhisperRunner : IDisposable
    {
        private readonly FasterWhisperClient _client;

        public WhisperRunner()
        {
            _client = new FasterWhisperClient();
        }

        public async Task<bool> InitializeAsync()
        {
            return await _client.EnsureServiceRunningAsync().ConfigureAwait(false);
        }

        public async Task<WhisperStatusResponse?> GetStatusAsync()
        {
            return await _client.GetStatusAsync().ConfigureAwait(false);
        }

        public async Task<EngineResult> TranscribeSampleAsync(BenchmarkItem item)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var response = await _client.TranscribeAsync(item.PcmBytes).ConfigureAwait(false);
                sw.Stop();

                string raw = response?.Text ?? "";
                string normalized = VoiceEngine.NormalizeTranscript(raw);
                double conf = response?.Confidence ?? 0.0;

                double wer = MetricsCalculator.CalculateWer(item.GroundTruth, normalized);
                double cer = MetricsCalculator.CalculateCer(item.GroundTruth, normalized);
                bool exact = string.Equals(normalized, item.GroundTruth, StringComparison.OrdinalIgnoreCase);
                bool cmdRec = MetricsCalculator.CheckCommandRecognition(normalized, item.ExpectedTool, item.ExpectedTarget);

                return new EngineResult
                {
                    EngineName = "Faster-Whisper",
                    ItemId = item.Id,
                    GroundTruth = item.GroundTruth,
                    RawTranscript = raw,
                    NormalizedTranscript = normalized,
                    Confidence = conf,
                    LatencyMs = sw.Elapsed.TotalMilliseconds,
                    Wer = wer,
                    Cer = cer,
                    ExactMatch = exact,
                    CommandRecognized = cmdRec
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new EngineResult
                {
                    EngineName = "Faster-Whisper",
                    ItemId = item.Id,
                    GroundTruth = item.GroundTruth,
                    RawTranscript = "",
                    NormalizedTranscript = "",
                    LatencyMs = sw.Elapsed.TotalMilliseconds,
                    Wer = 1.0,
                    Cer = 1.0,
                    ExactMatch = false,
                    CommandRecognized = false,
                    ErrorMessage = ex.Message
                };
            }
        }

        public void Dispose()
        {
            _client.Dispose();
        }
    }

    public sealed class VoskRunner : IDisposable
    {
        private Model? _model;
        private readonly string _modelPath;

        public VoskRunner(string? modelPath = null)
        {
            _modelPath = modelPath ?? ResolveDefaultModelPath();
        }

        public bool Initialize()
        {
            if (!Directory.Exists(_modelPath)) return false;
            try
            {
                Vosk.Vosk.SetLogLevel(-1);
                _model = new Model(_modelPath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public EngineResult TranscribeSample(BenchmarkItem item)
        {
            var sw = Stopwatch.StartNew();
            if (_model == null)
            {
                return new EngineResult
                {
                    EngineName = "Vosk",
                    ItemId = item.Id,
                    GroundTruth = item.GroundTruth,
                    ErrorMessage = "Vosk model not loaded",
                    Wer = 1.0,
                    Cer = 1.0
                };
            }

            try
            {
                using var recognizer = new VoskRecognizer(_model, 16000.0f);
                recognizer.SetMaxAlternatives(0);
                recognizer.SetWords(true);

                recognizer.AcceptWaveform(item.PcmBytes, item.PcmBytes.Length);
                string json = recognizer.FinalResult();
                sw.Stop();

                (string raw, double conf) = ParseVoskJson(json);
                string normalized = VoiceEngine.NormalizeTranscript(raw);

                double wer = MetricsCalculator.CalculateWer(item.GroundTruth, normalized);
                double cer = MetricsCalculator.CalculateCer(item.GroundTruth, normalized);
                bool exact = string.Equals(normalized, item.GroundTruth, StringComparison.OrdinalIgnoreCase);
                bool cmdRec = MetricsCalculator.CheckCommandRecognition(normalized, item.ExpectedTool, item.ExpectedTarget);

                return new EngineResult
                {
                    EngineName = "Vosk",
                    ItemId = item.Id,
                    GroundTruth = item.GroundTruth,
                    RawTranscript = raw,
                    NormalizedTranscript = normalized,
                    Confidence = conf,
                    LatencyMs = sw.Elapsed.TotalMilliseconds,
                    Wer = wer,
                    Cer = cer,
                    ExactMatch = exact,
                    CommandRecognized = cmdRec
                };
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new EngineResult
                {
                    EngineName = "Vosk",
                    ItemId = item.Id,
                    GroundTruth = item.GroundTruth,
                    LatencyMs = sw.Elapsed.TotalMilliseconds,
                    Wer = 1.0,
                    Cer = 1.0,
                    ExactMatch = false,
                    CommandRecognized = false,
                    ErrorMessage = ex.Message
                };
            }
        }

        private static (string text, double confidence) ParseVoskJson(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                string text = "";
                if (doc.RootElement.TryGetProperty("text", out var textProp))
                {
                    text = textProp.GetString() ?? "";
                }

                double totalConf = 0.0;
                int count = 0;
                if (doc.RootElement.TryGetProperty("result", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var w in resArr.EnumerateArray())
                    {
                        if (w.TryGetProperty("conf", out var confProp))
                        {
                            totalConf += confProp.GetDouble();
                            count++;
                        }
                    }
                }
                double avg = count > 0 ? (totalConf / count) : 1.0;
                return (text.Trim(), avg);
            }
            catch
            {
                return ("", 0.0);
            }
        }

        private static string ResolveDefaultModelPath()
        {
            string appBase = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(appBase, "Assets", "Models", "vosk-model-small-en-us"),
                Path.Combine(Directory.GetCurrentDirectory(), "src", "DynamicIsland.App", "Assets", "Models", "vosk-model-small-en-us"),
                @"C:\Users\gokum\Desktop\Tomb_bar\src\DynamicIsland.App\Assets\Models\vosk-model-small-en-us"
            };

            foreach (var c in candidates)
            {
                if (Directory.Exists(c)) return Path.GetFullPath(c);
            }
            return candidates[^1];
        }

        public void Dispose()
        {
            _model?.Dispose();
            _model = null;
        }
    }
}
