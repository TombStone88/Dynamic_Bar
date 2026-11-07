using System;
using System.Diagnostics;
using System.Linq;
using System.Windows.Threading;
using LibreHardwareMonitor.Hardware;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Reads hardware telemetry (GPU temperature, CPU usage, and FPS) using
    /// LibreHardwareMonitorLib and system performance counters.
    /// Polls every 1 second when active.
    /// Only returns genuine measurements. When a metric is unavailable, returns 0 / -1
    /// so the UI displays an appropriate unavailable state rather than fabricated data.
    /// </summary>
    public sealed class PerformanceMonitor : IDisposable
    {
        // ── Events ──────────────────────────────────────────────────────
        /// <summary>
        /// Raised every poll interval with the latest telemetry snapshot.
        /// Parameters: gpuTemp, cpuUsage, fps.
        /// </summary>
        public event Action<float, float, int>? TelemetryUpdated;

        // ── Public read-only properties ─────────────────────────────────
        public float GpuTemperature { get; private set; }
        public float CpuUsage { get; private set; }
        public int Fps { get; private set; }

        // ── Private state ───────────────────────────────────────────────
        private readonly DispatcherTimer _timer;
        private Computer? _computer;
        private PerformanceCounter? _cpuCounter;
        private bool _hardwareInitialized;
        private bool _disposed;

        // Cached hardware references
        private IHardware? _gpu;
        private ISensor? _gpuTempSensor;
        private ISensor? _gpuFpsSensor;

        /// <summary>
        /// Creates a new <see cref="PerformanceMonitor"/> with a 1-second polling interval.
        /// </summary>
        public PerformanceMonitor()
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _timer.Tick += OnTimerTick;
        }

        // ── Public API ──────────────────────────────────────────────────

        /// <summary>Initializes hardware access and starts polling.</summary>
        public void Start()
        {
            InitializeHardware();
            InitializeCpuCounter();
            _timer.Start();
        }

        /// <summary>Stops polling (does not release hardware handles).</summary>
        public void Stop()
        {
            _timer.Stop();
        }

        // ── Initialization ──────────────────────────────────────────────

        private void InitializeHardware()
        {
            if (_hardwareInitialized) return;

            try
            {
                _computer = new Computer
                {
                    IsGpuEnabled = true,
                    IsCpuEnabled = true,
                };

                _computer.Open();
                _hardwareInitialized = true;

                // Locate GPU and its sensors
                FindGpuSensors();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PerformanceMonitor] Hardware init failed: {ex.Message}");
                _hardwareInitialized = false;
            }
        }

        private void FindGpuSensors()
        {
            if (_computer == null) return;

            try
            {
                _gpu = _computer.Hardware.FirstOrDefault(h =>
                    h.HardwareType == HardwareType.GpuNvidia ||
                    h.HardwareType == HardwareType.GpuAmd ||
                    h.HardwareType == HardwareType.GpuIntel);

                if (_gpu == null)
                {
                    Debug.WriteLine("[PerformanceMonitor] No GPU hardware found.");
                    return;
                }

                _gpu.Update();

                // Find temperature sensor
                _gpuTempSensor = _gpu.Sensors.FirstOrDefault(s =>
                    s.SensorType == SensorType.Temperature);

                // Look for actual FPS / Frame Rate sensor if exposed by hardware driver
                _gpuFpsSensor = _gpu.Sensors.FirstOrDefault(s =>
                    s.Name.Contains("FPS", StringComparison.OrdinalIgnoreCase) ||
                    s.Name.Contains("Frame Rate", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PerformanceMonitor] GPU sensor discovery failed: {ex.Message}");
            }
        }

        private void InitializeCpuCounter()
        {
            try
            {
                if (_cpuCounter == null)
                {
                    _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                    _cpuCounter.NextValue();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PerformanceMonitor] CPU counter init failed: {ex.Message}");
                _cpuCounter = null;
            }
        }

        // ── Polling ─────────────────────────────────────────────────────

        private void OnTimerTick(object? sender, EventArgs e)
        {
            float gpuTemp = ReadGpuTemperature();
            float cpuUsage = ReadCpuUsage();
            int fps = ReadFps();

            GpuTemperature = gpuTemp;
            CpuUsage = cpuUsage;
            Fps = fps;

            TelemetryUpdated?.Invoke(gpuTemp, cpuUsage, fps);
        }

        // ── Sensor readers ──────────────────────────────────────────────

        private float ReadGpuTemperature()
        {
            try
            {
                if (_gpu == null || _gpuTempSensor == null)
                    return 0f;

                _gpu.Update();
                return _gpuTempSensor.Value ?? 0f;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PerformanceMonitor] GPU temp read error: {ex.Message}");
                return 0f;
            }
        }

        private float ReadCpuUsage()
        {
            try
            {
                if (_cpuCounter == null) return 0f;
                float raw = _cpuCounter.NextValue();
                return Math.Clamp(raw, 0f, 100f);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PerformanceMonitor] CPU usage read error: {ex.Message}");
                return 0f;
            }
        }

        private int ReadFps()
        {
            try
            {
                if (_gpuFpsSensor != null)
                {
                    _gpu?.Update();
                    float? val = _gpuFpsSensor.Value;
                    if (val.HasValue && val.Value > 0)
                        return (int)Math.Round(val.Value);
                }
            }
            catch
            {
                // Degrade gracefully
            }

            // Return 0 when genuine FPS cannot be measured;
            // UI renders this as "FPS --" instead of fabricated data.
            return 0;
        }

        // ── IDisposable ────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _timer.Stop();
            _timer.Tick -= OnTimerTick;

            try { _cpuCounter?.Dispose(); } catch { /* best-effort */ }
            try { _computer?.Close(); } catch { /* best-effort */ }
        }
    }
}
