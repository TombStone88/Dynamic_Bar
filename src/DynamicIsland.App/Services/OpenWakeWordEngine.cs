using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Offline wake-word detection engine powered by openWakeWord architecture and ONNX Runtime.
    /// Runs a lightweight streaming audio pipeline (melspectrogram -> speech embedding -> classifier)
    /// to detect "Hey Buddy" while consuming minimal CPU and under 15 MB RAM.
    /// Receives audio chunks directly from AudioCaptureService to prevent device locking.
    /// </summary>
    public sealed class OpenWakeWordEngine : IDisposable
    {
        // ── Events ──────────────────────────────────────────────────────────
        public event Action? WakeWordDetected;
        public event Action<bool>? StateChanged;

        // ── Constants ───────────────────────────────────────────────────────
        private const int StepSamples = 1_280;          // 80ms chunk (8 mel frames)
        private const int MelWindowSamples = 1_760;      // 1280 + 3*160 for initial context
        private const int MelBufferFrames = 76;          // 76 frames required for embedding model
        private const int MelBins = 32;
        private const int EmbeddingDim = 96;
        private const int FeatureBufferFrames = 16;      // 16 embedding vectors for classifier
        private const float DefaultThreshold = 0.50f;
        private static readonly TimeSpan CooldownDuration = TimeSpan.FromSeconds(2.0);

        private readonly object _lock = new();

        // ── ONNX Inference Sessions ─────────────────────────────────────────
        private InferenceSession? _melSession;
        private InferenceSession? _embSession;
        private InferenceSession? _clsSession;
        private bool _isInitialized;

        // ── Preallocated Tensors & Buffers ──────────────────────────────────
        private readonly float[] _audioWindow = new float[MelWindowSamples];
        private DenseTensor<float>? _audioTensor;
        private List<NamedOnnxValue>? _melInputs;

        private readonly float[] _melRingBuffer = new float[MelBufferFrames * MelBins];
        private readonly float[] _embInputBuffer = new float[1 * MelBufferFrames * MelBins * 1];
        private DenseTensor<float>? _embTensor;
        private List<NamedOnnxValue>? _embInputs;

        private readonly float[] _featureRingBuffer = new float[FeatureBufferFrames * EmbeddingDim];
        private DenseTensor<float>? _clsTensor;
        private List<NamedOnnxValue>? _clsInputs;

        // ── Streaming State ─────────────────────────────────────────────────
        private readonly Queue<float> _audioQueue = new();
        private DateTime _lastDetectionTime = DateTime.MinValue;
        private bool _isEnabled = true;
        private bool _isProcessing;
        private bool _disposed;

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled == value) return;
                _isEnabled = value;
                if (!_isEnabled)
                {
                    Stop();
                }
                else
                {
                    Start();
                }
                StateChanged?.Invoke(_isProcessing);
            }
        }

        public bool IsProcessing => _isProcessing && _isEnabled;
        public float DetectionThreshold { get; set; } = DefaultThreshold;

        public OpenWakeWordEngine()
        {
            InitializeSessions();
        }

        private void InitializeSessions()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string modelsDir = Path.Combine(baseDir, "Assets", "Models");

                string melPath = Path.Combine(modelsDir, "melspectrogram.onnx");
                string embPath = Path.Combine(modelsDir, "embedding_model.onnx");
                string clsPath = Path.Combine(modelsDir, "hey-buddy.onnx");

                if (!File.Exists(melPath) || !File.Exists(embPath) || !File.Exists(clsPath))
                {
                    Debug.WriteLine("[OpenWakeWordEngine] Model files missing. Wake word detection unavailable.");
                    return;
                }

                var options = new SessionOptions
                {
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    InterOpNumThreads = 1,
                    IntraOpNumThreads = 1,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                };

                _melSession = new InferenceSession(melPath, options);
                _embSession = new InferenceSession(embPath, options);
                _clsSession = new InferenceSession(clsPath, options);

                // Initialize reusable tensors
                _audioTensor = new DenseTensor<float>(_audioWindow, new[] { 1, MelWindowSamples });
                _melInputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("input", _audioTensor) };

                _embTensor = new DenseTensor<float>(_embInputBuffer, new[] { 1, MelBufferFrames, MelBins, 1 });
                _embInputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("input_1", _embTensor) };

                _clsTensor = new DenseTensor<float>(_featureRingBuffer, new[] { 1, FeatureBufferFrames, EmbeddingDim });
                _clsInputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("input", _clsTensor) };

                _isInitialized = true;
                Debug.WriteLine("[OpenWakeWordEngine] Initialized ONNX models successfully.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OpenWakeWordEngine] Failed to initialize ONNX sessions: {ex.Message}");
                _isInitialized = false;
            }
        }

        public void Start()
        {
            lock (_lock)
            {
                if (_disposed || !_isInitialized || !_isEnabled) return;
                _audioQueue.Clear();
                _isProcessing = true;
                StateChanged?.Invoke(true);
                Debug.WriteLine("[OpenWakeWordEngine] Wake-word listening activated.");
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (!_isProcessing) return;
                _isProcessing = false;
                _audioQueue.Clear();
                StateChanged?.Invoke(false);
                Debug.WriteLine("[OpenWakeWordEngine] Wake-word listening paused.");
            }
        }

        /// <summary>
        /// Receives audio chunks from AudioCaptureService (16 kHz, 16-bit PCM, mono).
        /// </summary>
        public void FeedAudio(byte[] buffer, int bytesRecorded)
        {
            if (_disposed || !_isProcessing || bytesRecorded == 0) return;

            int sampleCount = bytesRecorded / 2;
            lock (_lock)
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    short sample = (short)(buffer[i * 2] | (buffer[i * 2 + 1] << 8));
                    _audioQueue.Enqueue((float)sample);
                }

                while (_audioQueue.Count >= StepSamples)
                {
                    ProcessAudioStep();
                }
            }
        }

        private void ProcessAudioStep()
        {
            if (_melSession == null || _embSession == null || _clsSession == null) return;

            // Pull 1280 samples from queue
            float[] recentChunk = new float[StepSamples];
            for (int i = 0; i < StepSamples; i++)
            {
                recentChunk[i] = _audioQueue.Dequeue();
            }

            // Shift _audioWindow left by StepSamples and append new chunk
            int shiftCount = MelWindowSamples - StepSamples;
            Array.Copy(_audioWindow, StepSamples, _audioWindow, 0, shiftCount);
            Array.Copy(recentChunk, 0, _audioWindow, shiftCount, StepSamples);

            try
            {
                // 1. Run Melspectrogram (outputs [1, 1, 8, 32])
                using var melResults = _melSession.Run(_melInputs);
                var melOutput = melResults[0].AsTensor<float>();

                int frames = melOutput.Dimensions[2]; // 8 frames
                if (frames != 8) return;

                // 2. Shift melRingBuffer left by 8 frames (8 * 32 = 256 floats)
                int melShift = 8 * MelBins;
                Array.Copy(_melRingBuffer, melShift, _melRingBuffer, 0, _melRingBuffer.Length - melShift);

                // Append new frames transformed (val / 10 + 2)
                int startFrame = MelBufferFrames - 8;
                for (int f = 0; f < 8; f++)
                {
                    int destOffset = (startFrame + f) * MelBins;
                    for (int b = 0; b < MelBins; b++)
                    {
                        _melRingBuffer[destOffset + b] = melOutput[0, 0, f, b] / 10.0f + 2.0f;
                    }
                }

                // Copy to embedding input buffer
                Array.Copy(_melRingBuffer, _embInputBuffer, _melRingBuffer.Length);

                // 3. Run Embedding Model (outputs [1, 1, 1, 96])
                using var embResults = _embSession.Run(_embInputs);
                var embOutput = embResults[0].AsTensor<float>();

                // 4. Shift featureRingBuffer left by 1 vector (96 floats)
                Array.Copy(_featureRingBuffer, EmbeddingDim, _featureRingBuffer, 0, _featureRingBuffer.Length - EmbeddingDim);

                int featureDestOffset = (FeatureBufferFrames - 1) * EmbeddingDim;
                for (int d = 0; d < EmbeddingDim; d++)
                {
                    _featureRingBuffer[featureDestOffset + d] = embOutput[0, 0, 0, d];
                }

                // 5. Run Classifier (outputs [1, 1] probability)
                using var clsResults = _clsSession.Run(_clsInputs);
                var clsOutput = clsResults[0].AsTensor<float>();
                float score = clsOutput[0, 0];

                if (score >= DetectionThreshold)
                {
                    DateTime now = DateTime.UtcNow;
                    if (now - _lastDetectionTime >= CooldownDuration)
                    {
                        _lastDetectionTime = now;
                        Debug.WriteLine($"[OpenWakeWordEngine] WAKE WORD 'Hey Buddy' DETECTED! (Score: {score:F4})");
                        ThreadPool.QueueUserWorkItem(_ => WakeWordDetected?.Invoke());
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OpenWakeWordEngine] Inference error: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Stop();

            _melSession?.Dispose();
            _embSession?.Dispose();
            _clsSession?.Dispose();
        }
    }
}
