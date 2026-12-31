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

        /// <summary>Raised when voice activity (speech) is first detected in the incoming audio.</summary>
        public event Action? SpeechDetected;

        /// <summary>Raised on every audio chunk where voice energy exceeds the speech threshold.</summary>
        public event Action? VoiceActivityDetected;

        /// <summary>Raised when the Faster-Whisper request times out.</summary>
        public event Action? WhisperTimeoutOccurred;

        /// <summary>
        /// Raised when listening ends without speech (false = no-speech timeout, true = max recording duration).
        /// </summary>
        public event Action<bool>? NoSpeechTimedOut;

        /// <summary>Raised when CPU speaker verification rejects a non-owner voice.</summary>
        public event Action<double>? SpeakerRejected;

        /// <summary>Raised during voice enrolment (currentCount, requiredCount, completed).</summary>
        public event Action<int, int, bool>? EnrollmentProgress;

        // ── State ───────────────────────────────────────────────────────────
        private readonly object _modelLock = new();
        private readonly object _audioLock = new();
        private readonly MemoryStream _audioAccumulator = new();
        private readonly FasterWhisperClient _whisperClient;
        private readonly DispatcherTimer _inactivityTimer;
        private static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(90);
        private readonly SemaphoreSlim _transcriptionSemaphore = new(1, 1);

        private Model? _voskModel;
        private VoskRecognizer? _voskRecognizer;
        private VoskRecognizer? _livePartialRecognizer;
        private string _lastLivePartial = string.Empty;
        private bool _isListening;
        private bool _isTranscribing;
        private bool _hasDetectedSpeech;
        private bool _voskModelAvailable;
        private bool _isLoadingVosk;
        private bool _disposed;

        private CancellationTokenSource? _transcriptionCts;
        private long _activeSessionId;

        private DateTime _listeningStartTime = DateTime.MinValue;
        private DateTime _lastSpeechTime = DateTime.MinValue;
        private double _noiseFloorRms = 30.0;
        private TimeSpan _sessionNoSpeechTimeout = VoiceEndpointingPolicy.DefaultNoSpeechTimeout;
        private TimeSpan _sessionMaxDuration = VoiceEndpointingPolicy.DefaultMaxRecordingDuration;
        private bool _endpointTimersPaused;
        private Timer? _endpointTimer;

        private int _utteranceChunkCount;
        private double _utteranceRmsSum;
        private double _utteranceMaxRms;
        private double _utteranceMinRms = double.MaxValue;

        public bool IsListening => _isListening;
        public WhisperTranscribeResponse? LastWhisperResponse { get; set; }
        public string LastRecognitionEngine { get; private set; } = "Whisper";
        public double CurrentNoiseFloorRms => _noiseFloorRms;

        public static double ComputeAdaptiveThreshold(double noiseFloorRms)
        {
            double floor = Math.Max(4.0, noiseFloorRms);
            return Math.Clamp(Math.Max(15.0, floor * 2.5), 15.0, 450.0);
        }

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
        private const string ModelFolderName = "vosk-model-small-en-in-0.4";

        public VoiceEngine(FasterWhisperClient? whisperClient = null)
        {
            _whisperClient = whisperClient ?? new FasterWhisperClient();
            _inactivityTimer = new DispatcherTimer { Interval = InactivityTimeout };
            _inactivityTimer.Tick += OnInactivityTimeout;

            // Trigger background pre-warming of Faster-Whisper
            _ = InitializeAsync();
        }

        /// <summary>
        /// Asynchronously pre-warms the Faster-Whisper sidecar and model weights.
        /// </summary>
        public async Task<bool> InitializeAsync(CancellationToken ct = default)
        {
            try
            {
                BuddyDiagnostics.Log("VoiceEngine", "Pre-warming Faster-Whisper sidecar in background...");
                return await _whisperClient.EnsureServiceRunningAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("VoiceEngine", $"Pre-warm warning: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Explicitly cancels any active transcription, clears audio buffers, and resets listening state.
        /// </summary>
        public void CancelActiveSession()
        {
            lock (_audioLock)
            {
                _activeSessionId++;
                _transcriptionCts?.Cancel();
                _transcriptionCts?.Dispose();
                _transcriptionCts = null;

                _audioAccumulator.SetLength(0);
                _hasDetectedSpeech = false;
                _lastSpeechTime = DateTime.MinValue;
                _listeningStartTime = DateTime.MinValue;
                _isTranscribing = false;
                _endpointTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                _livePartialRecognizer?.Dispose();
                _livePartialRecognizer = null;
                _lastLivePartial = string.Empty;
            }

            SetListeningState(false);
            BuddyDiagnostics.Log("VoiceEngine", "Active voice session cancelled.");
        }

        /// <summary>
        /// Starts speech recognition session. Arms audio accumulator and single endpointing timer.
        /// </summary>
        public void StartListening(TimeSpan? maxDuration = null, TimeSpan? noSpeechTimeout = null)
        {
            if (_disposed || _isListening) return;

            CancelUnloadTimer();

            lock (_audioLock)
            {
                _activeSessionId++;
                _transcriptionCts?.Cancel();
                _transcriptionCts?.Dispose();
                _transcriptionCts = new CancellationTokenSource();

                _audioAccumulator.SetLength(0);
                _hasDetectedSpeech = false;
                _lastSpeechTime = DateTime.MinValue;
                _listeningStartTime = DateTime.UtcNow;
                _isTranscribing = false;
                _endpointTimersPaused = false;

                _sessionMaxDuration = maxDuration ?? VoiceEndpointingPolicy.DefaultMaxRecordingDuration;
                _sessionNoSpeechTimeout = noSpeechTimeout ?? VoiceEndpointingPolicy.DefaultNoSpeechTimeout;

                _utteranceChunkCount = 0;
                _utteranceRmsSum = 0;
                _utteranceMaxRms = 0;
                _utteranceMinRms = double.MaxValue;
                _lastLivePartial = string.Empty;
                _livePartialRecognizer?.Dispose();
                _livePartialRecognizer = null;
                if (_voskModel != null && _voskModelAvailable)
                {
                    try { _livePartialRecognizer = new VoskRecognizer(_voskModel, SampleRate); }
                    catch { _livePartialRecognizer = null; }
                }
                else if (!_isLoadingVosk)
                {
                    // Warm CPU Vosk model in background so future sessions get live partial words with 0 GPU overhead
                    _ = Task.Run(() => EnsureVoskModelLoaded());
                }

                _endpointTimer ??= new Timer(OnEndpointTimerTick, null, Timeout.Infinite, Timeout.Infinite);
                _endpointTimer.Change(150, 150);
            }

            SetListeningState(true);
            BuddyDiagnostics.Log("VoiceEngine", $"Listening started (Session {_activeSessionId}, NoiseFloor={_noiseFloorRms:F1}, Threshold={ComputeAdaptiveThreshold(_noiseFloorRms):F1}).");
        }

        public void ConfigureSessionTimeouts(TimeSpan? maxDuration = null, TimeSpan? noSpeechTimeout = null)
        {
            lock (_audioLock)
            {
                if (maxDuration.HasValue) _sessionMaxDuration = maxDuration.Value;
                if (noSpeechTimeout.HasValue) _sessionNoSpeechTimeout = noSpeechTimeout.Value;
                _endpointTimersPaused = false;
            }
        }

        public void PauseEndpointingTimers()
        {
            lock (_audioLock)
            {
                _endpointTimersPaused = true;
            }
        }

        /// <summary>
        /// Stops speech recognition session, finalizes any pending speech buffer, and arms unload timer.
        /// </summary>
        public void StopListening()
        {
            if (!_isListening && !_isTranscribing) return;

            byte[]? pcmBytesToFinalize = null;
            long sessionId = 0;
            CancellationToken ct = CancellationToken.None;

            int chunkCount;
            double avgRms, maxRms;
            bool speechDetected;

            lock (_audioLock)
            {
                _endpointTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                chunkCount = _utteranceChunkCount;
                avgRms = chunkCount > 0 ? (_utteranceRmsSum / chunkCount) : 0.0;
                maxRms = _utteranceMaxRms;
                speechDetected = _hasDetectedSpeech;

                if (speechDetected && _audioAccumulator.Length >= 3200 && !_isTranscribing)
                {
                    _isTranscribing = true;
                    pcmBytesToFinalize = _audioAccumulator.ToArray();
                    _audioAccumulator.SetLength(0);
                    sessionId = _activeSessionId;
                    ct = _transcriptionCts?.Token ?? CancellationToken.None;
                }
                else
                {
                    // Avoid sending pure silence/noise to Whisper when no speech was detected.
                    _audioAccumulator.SetLength(0);
                }
                _livePartialRecognizer?.Dispose();
                _livePartialRecognizer = null;
            }

            SetListeningState(false);
            if (chunkCount == 0)
            {
                BuddyDiagnostics.Log("VoiceEngine", $"[UtteranceAudio] Session {_activeSessionId}: 0 audio chunks reached VoiceEngine!");
            }
            else
            {
                BuddyDiagnostics.Log("VoiceEngine", $"[UtteranceAudio] Session {_activeSessionId} stopped: {chunkCount} chunks, Avg RMS={avgRms:F1}, Max RMS={maxRms:F1}, SpeechDetected={speechDetected}");
            }
            BuddyDiagnostics.Log("VoiceEngine", "Listening stopped.");

            if (pcmBytesToFinalize != null)
            {
                _ = TranscribeAndEmitAsync(pcmBytesToFinalize, sessionId, ct);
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
            if (_disposed || !_isListening || bytesRecorded == 0) return;

            double rms = CalculateRms(buffer, bytesRecorded);
            byte[]? pcmToTranscribe = null;
            long sessionId = 0;
            CancellationToken ct = CancellationToken.None;

            lock (_audioLock)
            {
                if (!_isListening || _isTranscribing) return;

                _utteranceChunkCount++;
                _utteranceRmsSum += rms;
                if (rms > _utteranceMaxRms) _utteranceMaxRms = rms;
                if (rms < _utteranceMinRms) _utteranceMinRms = rms;

                if (_utteranceChunkCount == 1)
                {
                    BuddyDiagnostics.Log("VoiceEngine", $"[AudioChunk] First audio chunk received: {bytesRecorded} bytes, RMS={rms:F1}");
                }

                _audioAccumulator.Write(buffer, 0, bytesRecorded);

                // Continuous adaptive noise-floor tracking:
                // Update noise floor on quiet/non-speech frames (and never let loud speech inflate it).
                double threshold = ComputeAdaptiveThreshold(_noiseFloorRms);
                if (rms < threshold && rms <= 250.0)
                {
                    _noiseFloorRms = (_noiseFloorRms * 0.85) + (rms * 0.15);
                    threshold = ComputeAdaptiveThreshold(_noiseFloorRms);
                }
                else if (_utteranceMinRms < _noiseFloorRms * 0.9 && _utteranceMinRms <= 250.0)
                {
                    _noiseFloorRms = (_noiseFloorRms * 0.7) + (_utteranceMinRms * 0.3);
                    threshold = ComputeAdaptiveThreshold(_noiseFloorRms);
                }

                // Voice activity detection using adaptive threshold
                if (rms >= threshold)
                {
                    if (!_hasDetectedSpeech)
                    {
                        PartialResult?.Invoke("Hearing speech...");
                        SpeechDetected?.Invoke();
                        BuddyDiagnostics.Log("VoiceEngine", $"[VoiceActivity] Speech detected at chunk #{_utteranceChunkCount} (RMS={rms:F1} >= adaptive {threshold:F1}, NoiseFloor={_noiseFloorRms:F1})");
                    }
                    _hasDetectedSpeech = true;
                    _lastSpeechTime = DateTime.UtcNow;
                    VoiceActivityDetected?.Invoke();
                }

                // Live CPU-only partial transcript while speaking (0 GPU VRAM, does not delay Whisper finalization)
                if (_hasDetectedSpeech && _livePartialRecognizer != null)
                {
                    try
                    {
                        _livePartialRecognizer.AcceptWaveform(buffer, bytesRecorded);
                        string partialJson = _livePartialRecognizer.PartialResult();
                        using var doc = JsonDocument.Parse(partialJson);
                        if (doc.RootElement.TryGetProperty("partial", out var pProp))
                        {
                            string pText = (pProp.GetString() ?? string.Empty).Trim();
                            if (!string.IsNullOrEmpty(pText) && !string.Equals(pText, _lastLivePartial, StringComparison.Ordinal))
                            {
                                _lastLivePartial = pText;
                                PartialResult?.Invoke(pText);
                            }
                        }
                    }
                    catch { }
                }

                // Single endpointing: silence after speech
                if (_hasDetectedSpeech &&
                    _lastSpeechTime != DateTime.MinValue &&
                    (DateTime.UtcNow - _lastSpeechTime) >= VoiceEndpointingPolicy.DefaultSilenceAfterSpeech &&
                    _audioAccumulator.Length >= 4800) // At least 150ms of audio
                {
                    _endpointTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    _isTranscribing = true;
                    _isListening = false;
                    pcmToTranscribe = _audioAccumulator.ToArray();
                    _audioAccumulator.SetLength(0);
                    sessionId = _activeSessionId;
                    ct = _transcriptionCts?.Token ?? CancellationToken.None;
                }
            }

            if (pcmToTranscribe != null)
            {
                SetListeningState(false);
                _ = TranscribeAndEmitAsync(pcmToTranscribe, sessionId, ct);
            }
        }

        private void OnEndpointTimerTick(object? state)
        {
            if (_disposed) return;

            byte[]? pcmToTranscribe = null;
            long sessionId = 0;
            CancellationToken ct = CancellationToken.None;
            bool fireNoSpeechTimeout = false;
            bool timedOutMaxDuration = false;

            lock (_audioLock)
            {
                if (!_isListening || _isTranscribing || _endpointTimersPaused) return;

                var now = DateTime.UtcNow;
                var elapsed = now - _listeningStartTime;

                if (_hasDetectedSpeech &&
                    _lastSpeechTime != DateTime.MinValue &&
                    (now - _lastSpeechTime) >= VoiceEndpointingPolicy.DefaultSilenceAfterSpeech &&
                    _audioAccumulator.Length >= 4800)
                {
                    _endpointTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    _isTranscribing = true;
                    _isListening = false;
                    pcmToTranscribe = _audioAccumulator.ToArray();
                    _audioAccumulator.SetLength(0);
                    sessionId = _activeSessionId;
                    ct = _transcriptionCts?.Token ?? CancellationToken.None;
                }
                else if (_sessionMaxDuration > TimeSpan.Zero && elapsed >= _sessionMaxDuration)
                {
                    _endpointTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    _isListening = false;
                    if (_hasDetectedSpeech && _audioAccumulator.Length >= 3200)
                    {
                        _isTranscribing = true;
                        pcmToTranscribe = _audioAccumulator.ToArray();
                        _audioAccumulator.SetLength(0);
                        sessionId = _activeSessionId;
                        ct = _transcriptionCts?.Token ?? CancellationToken.None;
                    }
                    else
                    {
                        _audioAccumulator.SetLength(0);
                        fireNoSpeechTimeout = true;
                        timedOutMaxDuration = true;
                    }
                }
                else if (!_hasDetectedSpeech &&
                         _sessionNoSpeechTimeout > TimeSpan.Zero &&
                         elapsed >= _sessionNoSpeechTimeout)
                {
                    _endpointTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    _isListening = false;
                    _audioAccumulator.SetLength(0);
                    fireNoSpeechTimeout = true;
                    timedOutMaxDuration = false;
                }
            }

            if (pcmToTranscribe != null)
            {
                SetListeningState(false);
                _ = TranscribeAndEmitAsync(pcmToTranscribe, sessionId, ct);
            }
            else if (fireNoSpeechTimeout)
            {
                SetListeningState(false);
                NoSpeechTimedOut?.Invoke(timedOutMaxDuration);
                ScheduleModelUnload();
            }
        }

        private async Task TranscribeAndEmitAsync(byte[] pcmAudioBytes, long sessionId, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || sessionId != _activeSessionId)
            {
                BuddyDiagnostics.Log("VoiceEngine", $"Dropping stale transcription request (Session {sessionId} superseded).");
                return;
            }

            try
            {
                await _transcriptionSemaphore.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (ct.IsCancellationRequested || sessionId != _activeSessionId) return;

                int chunks = _utteranceChunkCount;
                double avgRms = chunks > 0 ? (_utteranceRmsSum / chunks) : 0.0;
                BuddyDiagnostics.Log("VoiceEngine", $"[UtteranceAudio] Transcribing session {sessionId}: {chunks} chunks, Avg RMS={avgRms:F1}, Max RMS={_utteranceMaxRms:F1}, SpeechDetected={_hasDetectedSpeech}");

                // 0. CPU-only Speaker Enrolment / Verification
                var sv = SpeakerVerificationService.Instance;
                if (sv.IsEnrolling)
                {
                    var (added, completed, currentCount, requiredCount) = sv.AddEnrollmentSample(pcmAudioBytes);
                    if (added)
                    {
                        BuddyDiagnostics.Log("VoiceEngine", $"[SpeakerVerify] Enrolled sample {currentCount}/{requiredCount} (completed={completed}).");
                        EnrollmentProgress?.Invoke(currentCount, requiredCount, completed);
                    }
                    else
                    {
                        EnrollmentProgress?.Invoke(currentCount, requiredCount, false);
                    }
                    return;
                }

                if (SettingsService.Instance.Settings.IsSpeakerVerificationEnabled && sv.IsEnrolled)
                {
                    var verify = sv.Verify(pcmAudioBytes, verificationEnabled: true);
                    if (!verify.IsAccepted)
                    {
                        BuddyDiagnostics.Log("VoiceEngine", $"[SpeakerVerify] Rejected non-owner speaker (Similarity={verify.Similarity:F3}, Reason={verify.Reason}).");
                        SpeakerRejected?.Invoke(verify.Similarity);
                        return;
                    }
                }

                var sw = Stopwatch.StartNew();

                // 1. Primary Engine: Faster-Whisper (CUDA / CPU)
                // Align wait with FasterWhisperClient's 25s startup window — never silently fall back while starting!
                bool whisperReady = false;
                if (_whisperClient.State == WhisperServiceState.Ready)
                {
                    whisperReady = true;
                }
                else if (_whisperClient.State == WhisperServiceState.Starting || _whisperClient.State == WhisperServiceState.Uninitialized)
                {
                    PartialResult?.Invoke("Whisper starting...");
                    BuddyDiagnostics.Log("VoiceEngine", "Faster-Whisper is warming up. Awaiting service readiness (up to 25s) before transcribing...");
                    whisperReady = await _whisperClient.WaitForReadyAsync(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
                }
                else
                {
                    PartialResult?.Invoke("Starting Whisper...");
                    whisperReady = await _whisperClient.EnsureServiceRunningAsync(ct).ConfigureAwait(false);
                }

                if (whisperReady && !ct.IsCancellationRequested && sessionId == _activeSessionId)
                {
                    var result = await _whisperClient.TranscribeAsync(pcmAudioBytes, ct).ConfigureAwait(false);
                    sw.Stop();

                    if (ct.IsCancellationRequested || sessionId != _activeSessionId) return;

                    if (result != null)
                    {
                        LastWhisperResponse = result;
                        LastRecognitionEngine = "Whisper";
                        var normResult = BuddySpeechNormalizer.Normalize(result.Text, result.Confidence);
                        string text = normResult.NormalizedTranscript;
                        double confidence = normResult.Confidence;

                        BuddyDiagnostics.Log("VoiceEngine", $"Faster-Whisper finalized in {sw.ElapsedMilliseconds}ms: \"{text}\" (Raw: \"{result.Text}\", ASR Conf: {result.Confidence:F2}, Logprob: {result.AvgLogprob:F2}, Uncertain: {result.IsUncertain}, Clarification: {normResult.RequiresClarification})");
                        BuddyDiagnostics.LogBrainTrace("VoiceEngine", $"[ASR][Whisper] Raw='{result.Text}' Normalized='{text}' Confidence={result.Confidence:F2}");

                        SpeechRecognized?.Invoke(text, confidence);
                        return;
                    }
                    else
                    {
                        BuddyDiagnostics.Log("VoiceEngine", "Faster-Whisper service returned null/error.");
                    }
                }
                else
                {
                    BuddyDiagnostics.Log("VoiceEngine", $"Faster-Whisper unavailable (State: {_whisperClient.State}).");
                }

                if (ct.IsCancellationRequested || sessionId != _activeSessionId) return;

                // 2. Explicit Fallback Engine: Vosk (only when Whisper genuinely failed, and surfaced to UI)
                PartialResult?.Invoke("Whisper unavailable — trying Vosk...");
                (string voskText, double voskConf) = TranscribeWithVoskFallback(pcmAudioBytes);
                voskText = NormalizeTranscript(voskText);
                LastRecognitionEngine = "Vosk";
                BuddyDiagnostics.Log("VoiceEngine", $"Vosk fallback result: \"{voskText}\" (Conf: {voskConf:F2})");
                BuddyDiagnostics.LogBrainTrace("VoiceEngine", $"[ASR][Vosk] Text='{voskText}' Confidence={voskConf:F2}");

                if (!ct.IsCancellationRequested && sessionId == _activeSessionId)
                {
                    SpeechRecognized?.Invoke(voskText, voskConf);
                }
            }
            catch (TimeoutException tex)
            {
                BuddyDiagnostics.Log("VoiceEngine", $"Whisper request timeout: {tex.Message}");
                if (!ct.IsCancellationRequested && sessionId == _activeSessionId)
                {
                    WhisperTimeoutOccurred?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                BuddyDiagnostics.Log("VoiceEngine", $"Transcription cancelled for session {sessionId}.");
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("VoiceEngine", $"Transcription exception: {ex.Message}");
                if (!ct.IsCancellationRequested && sessionId == _activeSessionId)
                {
                    SpeechRecognized?.Invoke(string.Empty, 0.0);
                }
            }
            finally
            {
                _transcriptionSemaphore.Release();
                lock (_audioLock)
                {
                    if (sessionId == _activeSessionId)
                    {
                        _isTranscribing = false;
                    }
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
        /// Normalizes acoustic variations, compound words, Hinglish commands, and repetitive speech stutters
        /// while preserving unrestricted search queries for arbitrary user topics and protecting conversational speech.
        /// Delegates to dedicated BuddySpeechNormalizer component.
        /// </summary>
        public static string NormalizeTranscript(string? raw)
        {
            return BuddySpeechNormalizer.Normalize(raw).NormalizedTranscript;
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
                if (Directory.Exists(candidate) && Directory.Exists(Path.Combine(candidate, "am")))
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

            CancelActiveSession();
            _inactivityTimer.Stop();
            _endpointTimer?.Dispose();
            _endpointTimer = null;

            _whisperClient.Dispose();
            _transcriptionSemaphore.Dispose();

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
