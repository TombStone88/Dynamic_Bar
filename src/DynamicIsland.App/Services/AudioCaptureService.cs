using System;
using System.Collections.Generic;
using System.Diagnostics;
using NAudio.Wave;

namespace DynamicIsland.App.Services
{
    public enum AudioRoute
    {
        None,
        WakeWord,
        SpeechRecognition
    }

    /// <summary>
    /// Unified audio capture coordinator ensuring strictly ONE active microphone session.
    /// Eliminates MMSYSERR_ALLOCATED device collisions, prevents dropped audio buffers,
    /// and provides an instant 0ms handover with pre-roll audio preservation.
    /// </summary>
    public sealed class AudioCaptureService : IDisposable
    {
        private const int SampleRate = 16_000;
        private const int Channels = 1;
        private const int BitsPerSample = 16;
        private const int BufferMs = 80; // 1280 samples @ 16 kHz

        private static readonly WaveFormat CaptureFormat = new(SampleRate, BitsPerSample, Channels);

        private readonly object _lock = new();
        private WaveInEvent? _waveIn;
        private AudioRoute _currentRoute = AudioRoute.None;
        private bool _isCapturing;
        private bool _disposed;

        // Circular pre-roll buffer (stores the last ~640ms = 8 chunks of 80ms audio)
        private readonly Queue<byte[]> _preRollBuffer = new();
        private const int MaxPreRollChunks = 8;

        public event Action<byte[], int>? WakeWordDataAvailable;
        public event Action<byte[], int>? SpeechDataAvailable;
        public event Action<bool>? CaptureStateChanged;

        public bool IsCapturing => _isCapturing;
        public AudioRoute CurrentRoute => _currentRoute;

        public void Start()
        {
            lock (_lock)
            {
                if (_disposed || _isCapturing) return;

                try
                {
                    if (WaveInEvent.DeviceCount == 0)
                    {
                        Debug.WriteLine("[AudioCaptureService] No recording devices detected.");
                        return;
                    }

                    _waveIn = new WaveInEvent
                    {
                        DeviceNumber = -1, // WAVE_MAPPER = default recording device
                        WaveFormat = CaptureFormat,
                        BufferMilliseconds = BufferMs
                    };

                    _waveIn.DataAvailable += OnWaveInDataAvailable;
                    _waveIn.RecordingStopped += OnWaveInRecordingStopped;
                    _waveIn.StartRecording();

                    _isCapturing = true;
                    CaptureStateChanged?.Invoke(true);
                    BuddyDiagnostics.Log("AudioCapture", "Microphone capture session started.");
                }
                catch (Exception ex)
                {
                    BuddyDiagnostics.Log("AudioCapture", $"Failed to start microphone: {ex.Message}");
                    CleanupWaveIn();
                }
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (!_isCapturing) return;
                CleanupWaveIn();
                CaptureStateChanged?.Invoke(false);
                BuddyDiagnostics.Log("AudioCapture", "Microphone capture session stopped.");
            }
        }

        /// <summary>
        /// Clears cached pre-roll chunks, optionally retaining the most recent chunks.
        /// Retaining recent chunks prevents clipping of speech that begins immediately after wake word.
        /// </summary>
        public void ClearPreRoll(int keepRecentChunks = 0)
        {
            lock (_lock)
            {
                if (keepRecentChunks <= 0)
                {
                    _preRollBuffer.Clear();
                }
                else
                {
                    while (_preRollBuffer.Count > keepRecentChunks)
                    {
                        _preRollBuffer.Dequeue();
                    }
                }
            }
        }

        public void SetRoute(AudioRoute newRoute)
        {
            List<byte[]>? preRollChunks = null;

            lock (_lock)
            {
                if (_currentRoute == newRoute) return;

                AudioRoute oldRoute = _currentRoute;
                _currentRoute = newRoute;

                BuddyDiagnostics.Log("AudioCapture", $"Audio route switched: {oldRoute} -> {newRoute}");

                // When switching to SpeechRecognition, capture pre-roll audio so the start of commands isn't lost
                if (newRoute == AudioRoute.SpeechRecognition && _preRollBuffer.Count > 0)
                {
                    preRollChunks = new List<byte[]>(_preRollBuffer);
                    _preRollBuffer.Clear();
                }
                else if (newRoute != AudioRoute.SpeechRecognition)
                {
                    _preRollBuffer.Clear();
                }
            }

            // Flush pre-roll chunks OUTSIDE of _lock
            if (preRollChunks != null)
            {
                foreach (var chunk in preRollChunks)
                {
                    SpeechDataAvailable?.Invoke(chunk, chunk.Length);
                }
            }
        }

        private void OnWaveInDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (_disposed || !_isCapturing || e.BytesRecorded == 0) return;

            byte[] bufferCopy = new byte[e.BytesRecorded];
            Buffer.BlockCopy(e.Buffer, 0, bufferCopy, 0, e.BytesRecorded);

            AudioRoute route;
            lock (_lock)
            {
                route = _currentRoute;

                // Maintain pre-roll buffer during WakeWord or None
                if (route == AudioRoute.WakeWord || route == AudioRoute.None)
                {
                    if (_preRollBuffer.Count >= MaxPreRollChunks)
                    {
                        _preRollBuffer.Dequeue();
                    }
                    _preRollBuffer.Enqueue(bufferCopy);
                }
            }

            switch (route)
            {
                case AudioRoute.WakeWord:
                    WakeWordDataAvailable?.Invoke(bufferCopy, bufferCopy.Length);
                    break;

                case AudioRoute.SpeechRecognition:
                    SpeechDataAvailable?.Invoke(bufferCopy, bufferCopy.Length);
                    break;
            }
        }

        private void OnWaveInRecordingStopped(object? sender, StoppedEventArgs e)
        {
            if (e.Exception != null)
            {
                Debug.WriteLine($"[AudioCaptureService] Recording stopped with error: {e.Exception.Message}");
            }
            _isCapturing = false;
            CaptureStateChanged?.Invoke(false);
        }

        private void CleanupWaveIn()
        {
            _isCapturing = false;
            try
            {
                if (_waveIn != null)
                {
                    _waveIn.DataAvailable -= OnWaveInDataAvailable;
                    _waveIn.RecordingStopped -= OnWaveInRecordingStopped;
                    _waveIn.StopRecording();
                    _waveIn.Dispose();
                    _waveIn = null;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AudioCaptureService] Error during CleanupWaveIn: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
