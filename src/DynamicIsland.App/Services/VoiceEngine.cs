using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Vosk;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Dual-engine Speech-to-Text recognizer with Faster-Whisper (CUDA GPU / CPU int8)
    /// as the primary high-accuracy acoustic transformer engine, and Vosk as offline fallback.
    /// Captures microphone audio at 16 kHz / Mono / 16-bit PCM directly from AudioCaptureService.
    /// Supports natural English and Indian English accents, domain prompt conditioning for Windows apps/games,
    /// fast sub-100ms GPU inference, and uncertainty detection for safe command execution.
    /// </summary>
    public sealed class VoiceEngine : IDisposable
    {
        // ── Events ──────────────────────────────────────────────────────────
        /// <summary>Raised when speech recognition produces a final transcript with confidence.</summary>
        public event Action<string, double>? SpeechRecognized;

        /// <summary>Raised when an in-progress partial hypothesis is available.</summary>
        public event Action<string>? PartialResult;

        /// <summary>Raised when the listening state changes.</summary>
        public event Action<bool>? ListeningStateChanged;

        // ── State ───────────────────────────────────────────────────────────
        private readonly object _modelLock = new();
        private readonly object _audioLock = new();
        private readonly MemoryStream _audioAccumulator = new();
        private readonly FasterWhisperClient _whisperClient;
        private readonly DispatcherTimer _inactivityTimer;
        private static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(90);

        private Model? _voskModel;
        private VoskRecognizer? _voskRecognizer;
        private bool _isListening;
        private bool _isTranscribing;
        private bool _hasDetectedSpeech;
        private bool _voskModelAvailable;
        private bool _isLoadingVosk;
        private bool _disposed;

        private DateTime _lastSpeechTime = DateTime.MinValue;
        private const double VoiceActivityRmsThreshold = 180.0;
        private static readonly TimeSpan TrailingSilenceToFinalize = TimeSpan.FromMilliseconds(500);

        public bool IsListening => _isListening;

        public bool IsModelLoaded
        {
            get
            {
                lock (_modelLock)
                {
                    return _voskModel != null && _voskModelAvailable;
                }
            }
        }

        private const float SampleRate = 16_000.0f;
        private const string ModelFolderName = "vosk-model-small-en-us";

        public VoiceEngine(FasterWhisperClient? whisperClient = null)
        {
            _whisperClient = whisperClient ?? new FasterWhisperClient();
            _inactivityTimer = new DispatcherTimer { Interval = InactivityTimeout };
            _inactivityTimer.Tick += OnInactivityTimeout;

            // Pre-warm the faster-whisper sidecar in background
            Task.Run(async () =>
            {
                try
                {
                    await _whisperClient.EnsureServiceRunningAsync().ConfigureAwait(false);
                }
                catch { }
            });
        }

        /// <summary>
        /// Starts speech recognition session. Arms audio accumulator and ensures engine readiness.
        /// </summary>
        public void StartListening()
        {
            if (_disposed || _isListening) return;

            CancelUnloadTimer();

            lock (_audioLock)
            {
                _audioAccumulator.SetLength(0);
                _hasDetectedSpeech = false;
                _lastSpeechTime = DateTime.MinValue;
                _isTranscribing = false;
            }

            SetListeningState(true);
            BuddyDiagnostics.Log("VoiceEngine", "Listening started (Faster-Whisper / 16kHz PCM).");

            // Background check for Whisper service readiness
            Task.Run(async () =>
            {
                try
                {
                    await _whisperClient.EnsureServiceRunningAsync().ConfigureAwait(false);
                }
                catch { }
            });
        }

        /// <summary>
        /// Stops speech recognition session, finalizes any pending speech buffer, and arms unload timer.
        /// </summary>
        public void StopListening()
        {
            if (!_isListening && !_isTranscribing) return;

            byte[]? pcmBytesToFinalize = null;
            lock (_audioLock)
            {
                if (_hasDetectedSpeech && _audioAccumulator.Length >= 3200 && !_isTranscribing)
                {
                    _isTranscribing = true;
                    pcmBytesToFinalize = _audioAccumulator.ToArray();
                    _audioAccumulator.SetLength(0);
                }
            }

            SetListeningState(false);
            BuddyDiagnostics.Log("VoiceEngine", "Listening stopped.");

            if (pcmBytesToFinalize != null)
            {
                _ = TranscribeAndEmitAsync(pcmBytesToFinalize);
            }
            else
            {
                ScheduleModelUnload();
            }
        }

        /// <summary>
        /// Feeds incoming 16kHz Mono 16-bit PCM audio chunks from AudioCaptureService.
        /// Performs RMS voice activity detection and responsive silence endpointing.
        /// </summary>
        public void FeedAudio(byte[] buffer, int bytesRecorded)
        {
            if (_disposed || !_isListening || bytesRecorded == 0 || _isTranscribing) return;

            double rms = CalculateRms(buffer, bytesRecorded);
            byte[]? pcmToTranscribe = null;

            lock (_audioLock)
            {
                if (!_isListening || _isTranscribing) return;

                _audioAccumulator.Write(buffer, 0, bytesRecorded);

                // Voice activity detection
                if (rms >= VoiceActivityRmsThreshold)
                {
                    if (!_hasDetectedSpeech)
                    {
                        PartialResult?.Invoke("Hearing speech...");
                    }
                    _hasDetectedSpeech = true;
                    _lastSpeechTime = DateTime.UtcNow;
                }

                // Silence endpointing: speech occurred and user paused for >= 500ms
                if (_hasDetectedSpeech &&
                    _lastSpeechTime != DateTime.MinValue &&
                    (DateTime.UtcNow - _lastSpeechTime) >= TrailingSilenceToFinalize &&
                    _audioAccumulator.Length >= 4800) // At least 150ms of audio
                {
                    _isTranscribing = true;
                    _isListening = false;
                    pcmToTranscribe = _audioAccumulator.ToArray();
                    _audioAccumulator.SetLength(0);
                }
            }

            if (pcmToTranscribe != null)
            {
                SetListeningState(false);
                _ = TranscribeAndEmitAsync(pcmToTranscribe);
            }
        }

        private async Task TranscribeAndEmitAsync(byte[] pcmAudioBytes)
        {
            try
            {
                var sw = Stopwatch.StartNew();

                // 1. Primary Engine: Faster-Whisper (CUDA / CPU)
                bool whisperAvailable = await _whisperClient.CheckAvailabilityAsync().ConfigureAwait(false);
                if (whisperAvailable)
                {
                    var result = await _whisperClient.TranscribeAsync(pcmAudioBytes).ConfigureAwait(false);
                    sw.Stop();

                    if (result != null)
                    {
                        string text = NormalizeTranscript(result.Text);
                        double confidence = result.Confidence;

                        // Requirement 10: If recognition is uncertain, scale down confidence to trigger clarification
                        if (result.IsUncertain)
                        {
                            confidence = Math.Min(confidence, 0.50);
                            BuddyDiagnostics.Log("VoiceEngine", $"Uncertain Faster-Whisper result: \"{text}\" (Logprob: {result.AvgLogprob:F2}). Flagging for clarification.");
                        }
                        else
                        {
                            BuddyDiagnostics.Log("VoiceEngine", $"Faster-Whisper finalized in {sw.ElapsedMilliseconds}ms: \"{text}\" (Confidence: {confidence:F2})");
                        }

                        SpeechRecognized?.Invoke(text, confidence);
                        return;
                    }
                }

                // 2. Fallback Engine: Vosk (offline Kaldi)
                BuddyDiagnostics.Log("VoiceEngine", "Faster-Whisper not available, using Vosk fallback.");
                (string voskText, double voskConf) = TranscribeWithVoskFallback(pcmAudioBytes);
                voskText = NormalizeTranscript(voskText);

                SpeechRecognized?.Invoke(voskText, voskConf);
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("VoiceEngine", $"Transcription exception: {ex.Message}");
                SpeechRecognized?.Invoke(string.Empty, 0.0);
            }
            finally
            {
                lock (_audioLock)
                {
                    _isTranscribing = false;
                }
                ScheduleModelUnload();
            }
        }

        private (string text, double confidence) TranscribeWithVoskFallback(byte[] pcmBytes)
        {
            lock (_modelLock)
            {
                if (!EnsureVoskModelLoaded() || _voskModel == null)
                {
                    return (string.Empty, 0.0);
                }

                try
                {
                    using var recognizer = new VoskRecognizer(_voskModel, SampleRate);
                    recognizer.SetMaxAlternatives(0);
                    recognizer.SetWords(true);

                    recognizer.AcceptWaveform(pcmBytes, pcmBytes.Length);
                    string finalJson = recognizer.FinalResult();
                    return ParseVoskResult(finalJson);
                }
                catch (Exception ex)
                {
                    BuddyDiagnostics.Log("VoiceEngine", $"Vosk fallback error: {ex.Message}");
                    return (string.Empty, 0.0);
                }
            }
        }

        private static double CalculateRms(byte[] buffer, int bytesRecorded)
        {
            long sum = 0;
            int samples = bytesRecorded / 2;
            if (samples == 0) return 0;

            for (int i = 0; i < bytesRecorded - 1; i += 2)
            {
                short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
                sum += (long)sample * sample;
            }

            return Math.Sqrt((double)sum / samples);
        }

        /// <summary>
        /// Normalizes acoustic variations, compound words, and repetitive speech stutters
        /// while preserving unrestricted search queries for arbitrary user topics.
        /// </summary>
        public static string NormalizeTranscript(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";

            // Strip trailing punctuation added by Whisper (. , ! ? ; :)
            string text = raw.Trim().ToLowerInvariant().TrimEnd('.', '?', '!', ',', ';', ':').Trim();

            // 1. Remove Vosk unknown tokens if any
            text = text.Replace("[unk]", " ").Trim();

            // 2. Normalize compound website / app names
            text = Regex.Replace(text, @"\byou\s+tube\b", "youtube", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bu\s+tube\b", "youtube", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bnote\s+pad\b", "notepad", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bvs\s+code\b", "vscode", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bv\s+s\s+code\b", "vscode", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bvisual\s+studio\s+code\b", "vscode", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bfile\s+explorer\b", "explorer", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bgoogle\s+chrome\b", "chrome", RegexOptions.IgnoreCase);

            // 3. Clean acoustic repetition / stutter:
            var commandVerbs = new[] { "search", "open", "launch", "find", "play", "close", "minimize", "maximize" };
            foreach (var verb in commandVerbs)
            {
                var matches = Regex.Matches(text, $@"\b{verb}\b", RegexOptions.IgnoreCase);
                if (matches.Count >= 2)
                {
                    int lastIdx = matches[matches.Count - 1].Index;
                    string candidate = text.Substring(lastIdx).Trim();
                    if (candidate.Split(' ').Length >= 2)
                    {
                        text = candidate;
                        break;
                    }
                }
            }

            // Collapse multiple spaces
            text = Regex.Replace(text, @"\s+", " ").Trim();
            return text;
        }

        private static (string text, double confidence) ParseVoskResult(string json)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                string text = "";
                if (doc.RootElement.TryGetProperty("text", out JsonElement textElem))
                {
                    text = textElem.GetString() ?? "";
                }

                double totalConf = 0.0;
                int wordCount = 0;
                if (doc.RootElement.TryGetProperty("result", out JsonElement resultArr) && resultArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var wordObj in resultArr.EnumerateArray())
                    {
                        if (wordObj.TryGetProperty("conf", out JsonElement confElem))
                        {
                            totalConf += confElem.GetDouble();
                            wordCount++;
                        }
                    }
                }

                double avgConf = wordCount > 0 ? (totalConf / wordCount) : 1.0;
                return (text.Trim(), avgConf);
            }
            catch
            {
                return (string.Empty, 0.0);
            }
        }

        private bool EnsureVoskModelLoaded()
        {
            lock (_modelLock)
            {
                if (_voskModel is not null && _voskModelAvailable) return true;
                if (_isLoadingVosk) return false;

                _isLoadingVosk = true;

                try
                {
                    string? modelPath = ResolveModelPath();
                    if (string.IsNullOrEmpty(modelPath) || !Directory.Exists(modelPath))
                    {
                        _voskModelAvailable = false;
                        return false;
                    }

                    Vosk.Vosk.SetLogLevel(-1);
                    _voskModel = new Model(modelPath);
                    _voskModelAvailable = true;
                    return true;
                }
                catch
                {
                    _voskModelAvailable = false;
                    _voskModel?.Dispose();
                    _voskModel = null;
                    return false;
                }
                finally
                {
                    _isLoadingVosk = false;
                }
            }
        }

        private void ScheduleModelUnload()
        {
            if (_isListening) return;
            _inactivityTimer.Stop();
            _inactivityTimer.Start();
        }

        private void CancelUnloadTimer()
        {
            _inactivityTimer.Stop();
        }

        private void OnInactivityTimeout(object? sender, EventArgs e)
        {
            _inactivityTimer.Stop();

            lock (_modelLock)
            {
                if (_isListening || _isTranscribing) return;

                if (_voskModel is not null)
                {
                    try
                    {
                        _voskRecognizer?.Dispose();
                        _voskRecognizer = null;
                        _voskModel.Dispose();
                        _voskModel = null;
                        _voskModelAvailable = false;
                    }
                    catch { }
                }
            }

            GC.Collect(1, GCCollectionMode.Optimized, false);
        }

        private static string? ResolveModelPath()
        {
            string appBase = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(appBase, "Assets", "Models", ModelFolderName),
                Path.Combine(appBase, "Models", ModelFolderName),
                Path.Combine(appBase, ModelFolderName),
                Path.Combine(Directory.GetCurrentDirectory(), "Assets", "Models", ModelFolderName),
                Path.Combine(Directory.GetCurrentDirectory(), ModelFolderName)
            };

            foreach (string candidate in candidates)
            {
                if (Directory.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            return null;
        }

        private void SetListeningState(bool listening)
        {
            _isListening = listening;
            ListeningStateChanged?.Invoke(listening);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _inactivityTimer.Stop();
            StopListening();

            _whisperClient.Dispose();

            lock (_modelLock)
            {
                _voskRecognizer?.Dispose();
                _voskRecognizer = null;
                _voskModel?.Dispose();
                _voskModel = null;
                _voskModelAvailable = false;
            }
        }
    }
}
