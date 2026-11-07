using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace DynamicIsland.App.Services
{
    public class WhisperTranscribeResponse
    {
        [JsonPropertyName("text")]
        public string Text { get; set; } = "";

        [JsonPropertyName("confidence")]
        public double Confidence { get; set; }

        [JsonPropertyName("avg_logprob")]
        public double AvgLogprob { get; set; }

        [JsonPropertyName("no_speech_prob")]
        public double NoSpeechProb { get; set; }

        [JsonPropertyName("is_uncertain")]
        public bool IsUncertain { get; set; }

        [JsonPropertyName("duration_ms")]
        public long DurationMs { get; set; }
    }

    public class WhisperStatusResponse
    {
        [JsonPropertyName("status")]
        public string Status { get; set; } = "";

        [JsonPropertyName("engine")]
        public string Engine { get; set; } = "";

        [JsonPropertyName("model")]
        public string Model { get; set; } = "";

        [JsonPropertyName("device")]
        public string Device { get; set; } = "";

        [JsonPropertyName("compute_type")]
        public string ComputeType { get; set; } = "";

        [JsonPropertyName("port")]
        public int Port { get; set; }
    }

    /// <summary>
    /// Dedicated service managing the local faster-whisper sidecar process and HTTP communication.
    /// Supports automatic CUDA GPU acceleration (RTX 3050) with seamless CPU int8 fallback,
    /// domain prompt conditioning for apps/games/accents, and uncertainty detection.
    /// </summary>
    public sealed class FasterWhisperClient : IDisposable
    {
        private static readonly HttpClient HttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly SettingsService _settingsService;
        private Process? _serverProcess;
        private bool _disposed;
        private bool _isStarting;
        private readonly object _processLock = new();

        public FasterWhisperClient(SettingsService? settingsService = null)
        {
            _settingsService = settingsService ?? SettingsService.Instance;
        }

        public string BaseEndpoint => _settingsService.Settings.WhisperEndpoint.TrimEnd('/');
        public string ModelName => _settingsService.Settings.WhisperModel;
        public string Device => _settingsService.Settings.WhisperDevice;

        /// <summary>
        /// Checks whether the faster-whisper local service is responding.
        /// </summary>
        public async Task<bool> CheckAvailabilityAsync(CancellationToken ct = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(2));

                string url = $"{BaseEndpoint}/health";
                var response = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Fetches detailed status (active device, compute type, model) from the faster-whisper service.
        /// </summary>
        public async Task<WhisperStatusResponse?> GetStatusAsync(CancellationToken ct = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(2));

                string url = $"{BaseEndpoint}/status";
                var response = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    return JsonSerializer.Deserialize<WhisperStatusResponse>(json, JsonOptions);
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"GetStatusAsync failed: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Ensures the background faster-whisper service is running, launching it if necessary.
        /// </summary>
        public async Task<bool> EnsureServiceRunningAsync(CancellationToken ct = default)
        {
            if (await CheckAvailabilityAsync(ct).ConfigureAwait(false))
            {
                return true;
            }

            lock (_processLock)
            {
                if (_isStarting) return false;
                _isStarting = true;
            }

            try
            {
                string scriptPath = ResolveScriptPath();
                if (string.IsNullOrEmpty(scriptPath) || !File.Exists(scriptPath))
                {
                    BuddyDiagnostics.Log("FasterWhisper", $"Script not found at: {scriptPath}");
                    return false;
                }

                string pythonPath = ResolvePythonPath();
                if (string.IsNullOrEmpty(pythonPath))
                {
                    BuddyDiagnostics.Log("FasterWhisper", "Python executable could not be located.");
                    return false;
                }

                int port = 11435;
                if (Uri.TryCreate(BaseEndpoint, UriKind.Absolute, out var uri))
                {
                    port = uri.Port;
                }

                string arguments = $"\"{scriptPath}\" --port {port} --model {ModelName} --device {Device}";
                BuddyDiagnostics.Log("FasterWhisper", $"Launching sidecar: {pythonPath} {arguments}");

                var psi = new ProcessStartInfo
                {
                    FileName = pythonPath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? ""
                };

                _serverProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _serverProcess.OutputDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        BuddyDiagnostics.Log("FasterWhisperService", e.Data);
                    }
                };
                _serverProcess.ErrorDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        BuddyDiagnostics.Log("FasterWhisperService", $"[stderr] {e.Data}");
                    }
                };

                _serverProcess.Start();
                _serverProcess.BeginOutputReadLine();
                _serverProcess.BeginErrorReadLine();

                // Poll for server readiness up to 12 seconds
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(12))
                {
                    if (await CheckAvailabilityAsync(ct).ConfigureAwait(false))
                    {
                        var status = await GetStatusAsync(ct).ConfigureAwait(false);
                        BuddyDiagnostics.Log("FasterWhisper",
                            $"Faster-Whisper sidecar ready in {sw.ElapsedMilliseconds}ms. Device: {status?.Device}/{status?.ComputeType}, Model: {status?.Model}");
                        return true;
                    }
                    await Task.Delay(300, ct).ConfigureAwait(false);
                }

                BuddyDiagnostics.Log("FasterWhisper", "Timeout waiting for Faster-Whisper sidecar to become ready.");
                return false;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"Failed to launch sidecar process: {ex.Message}");
                return false;
            }
            finally
            {
                lock (_processLock)
                {
                    _isStarting = false;
                }
            }
        }

        /// <summary>
        /// Transcribes raw 16kHz 16-bit Mono PCM audio bytes using the faster-whisper engine.
        /// </summary>
        public async Task<WhisperTranscribeResponse?> TranscribeAsync(byte[] pcmAudioBytes, CancellationToken ct = default)
        {
            if (pcmAudioBytes == null || pcmAudioBytes.Length == 0)
                return null;

            try
            {
                string url = $"{BaseEndpoint}/transcribe";
                using var content = new ByteArrayContent(pcmAudioBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                var sw = Stopwatch.StartNew();
                using var response = await HttpClient.PostAsync(url, content, ct).ConfigureAwait(false);
                sw.Stop();

                if (!response.IsSuccessStatusCode)
                {
                    string err = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    BuddyDiagnostics.Log("FasterWhisper", $"Transcribe error ({response.StatusCode}): {err}");
                    return null;
                }

                string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<WhisperTranscribeResponse>(json, JsonOptions);

                BuddyDiagnostics.Log("FasterWhisper",
                    $"Transcribed ({sw.ElapsedMilliseconds}ms, {pcmAudioBytes.Length} bytes): \"{result?.Text}\" (Conf: {result?.Confidence:F2}, Logprob: {result?.AvgLogprob:F2}, Uncertain: {result?.IsUncertain})");

                return result;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"Transcribe exception: {ex.Message}");
                return null;
            }
        }

        private static string ResolveScriptPath()
        {
            string appBase = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(appBase, "Assets", "Scripts", "whisper_service.py"),
                Path.Combine(appBase, "Scripts", "whisper_service.py"),
                Path.Combine(appBase, "whisper_service.py"),
                Path.Combine(Directory.GetCurrentDirectory(), "Assets", "Scripts", "whisper_service.py"),
                Path.Combine(Directory.GetCurrentDirectory(), "src", "DynamicIsland.App", "Assets", "Scripts", "whisper_service.py")
            };

            foreach (var path in candidates)
            {
                if (File.Exists(path))
                    return Path.GetFullPath(path);
            }
            return "";
        }

        private static string ResolvePythonPath()
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates =
            {
                Path.Combine(localApp, @"Programs\Python\Python314\python.exe"),
                Path.Combine(localApp, @"Programs\Python\Python313\python.exe"),
                Path.Combine(localApp, @"Programs\Python\Python312\python.exe"),
                Path.Combine(localApp, @"Programs\Python\Python311\python.exe"),
                Path.Combine(localApp, @"Programs\Python\Python310\python.exe"),
                @"C:\Python314\python.exe",
                @"C:\Python312\python.exe",
                @"C:\Python311\python.exe",
                "python.exe"
            };

            foreach (var p in candidates)
            {
                if (File.Exists(p))
                    return p;
            }

            return "python.exe";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                // Send graceful shutdown command
                Task.Run(async () =>
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                        await HttpClient.PostAsync($"{BaseEndpoint}/shutdown", null, cts.Token).ConfigureAwait(false);
                    }
                    catch { }
                }).Wait(600);

                if (_serverProcess != null && !_serverProcess.HasExited)
                {
                    _serverProcess.Kill(entireProcessTree: true);
                    _serverProcess.Dispose();
                    _serverProcess = null;
                }
            }
            catch { }
        }
    }
}
