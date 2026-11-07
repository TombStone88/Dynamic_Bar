using System;
using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Service for querying and adjusting Windows master volume using NAudio WASAPI CoreAudioApi.
    /// </summary>
    public sealed class VolumeService : IDisposable
    {
        private MMDeviceEnumerator? _deviceEnumerator;
        private MMDevice? _defaultPlaybackDevice;
        private AudioEndpointVolume? _endpointVolume;
        private bool _disposed;
        private readonly object _lock = new();

        /// <summary>
        /// Raised when master volume or mute status changes.
        /// Parameters: (int volumePercent, bool isMuted)
        /// </summary>
        public event Action<int, bool>? VolumeChanged;

        public VolumeService()
        {
            Initialize();
        }

        private void Initialize()
        {
            try
            {
                _deviceEnumerator = new MMDeviceEnumerator();
                _defaultPlaybackDevice = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _endpointVolume = _defaultPlaybackDevice.AudioEndpointVolume;

                if (_endpointVolume != null)
                {
                    _endpointVolume.OnVolumeNotification += OnVolumeNotification;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[VolumeService] Failed to initialize CoreAudio endpoint: {ex.Message}");
            }
        }

        private void OnVolumeNotification(AudioVolumeNotificationData data)
        {
            int percent = (int)Math.Round(data.MasterVolume * 100.0f);
            VolumeChanged?.Invoke(percent, data.Muted);
        }

        /// <summary>
        /// Returns current master volume as an integer percentage (0-100).
        /// </summary>
        public int GetVolume()
        {
            lock (_lock)
            {
                try
                {
                    if (_endpointVolume != null)
                    {
                        return (int)Math.Round(_endpointVolume.MasterVolumeLevelScalar * 100.0f);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VolumeService] GetVolume error: {ex.Message}");
                }
                return 50; // Fallback
            }
        }

        /// <summary>
        /// Sets master volume to a percentage between 0 and 100.
        /// </summary>
        public void SetVolume(int percent)
        {
            lock (_lock)
            {
                try
                {
                    percent = Math.Clamp(percent, 0, 100);
                    if (_endpointVolume != null)
                    {
                        _endpointVolume.MasterVolumeLevelScalar = percent / 100.0f;
                        if (percent > 0 && _endpointVolume.Mute)
                        {
                            _endpointVolume.Mute = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VolumeService] SetVolume error: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Adjusts volume by delta percentage (e.g. +2, -2).
        /// </summary>
        /// <returns>The resulting volume percentage.</returns>
        public int StepVolume(int delta)
        {
            int current = GetVolume();
            int next = Math.Clamp(current + delta, 0, 100);
            SetVolume(next);
            return next;
        }

        /// <summary>
        /// Checks if audio is currently muted.
        /// </summary>
        public bool IsMuted()
        {
            lock (_lock)
            {
                try
                {
                    return _endpointVolume?.Mute ?? false;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Toggles master mute state.
        /// </summary>
        public void ToggleMute()
        {
            lock (_lock)
            {
                try
                {
                    if (_endpointVolume != null)
                    {
                        _endpointVolume.Mute = !_endpointVolume.Mute;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VolumeService] ToggleMute error: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            lock (_lock)
            {
                try
                {
                    if (_endpointVolume != null)
                    {
                        _endpointVolume.OnVolumeNotification -= OnVolumeNotification;
                        _endpointVolume.Dispose();
                        _endpointVolume = null;
                    }
                    _defaultPlaybackDevice?.Dispose();
                    _defaultPlaybackDevice = null;
                    _deviceEnumerator?.Dispose();
                    _deviceEnumerator = null;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VolumeService] Dispose error: {ex.Message}");
                }
            }
        }
    }
}
