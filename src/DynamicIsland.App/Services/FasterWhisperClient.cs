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
    public class WhisperWordInfo
    {
        [JsonPropertyName("word")]
        public string Word { get; set; } = "";

        [JsonPropertyName("prob")]
        public double Probability { get; set; }
    }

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

        [JsonPropertyName("words")]
        public System.Collections.Generic.List<WhisperWordInfo>? Words { get; set; }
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

    public enum WhisperServiceState
    {
        Uninitialized,
        Starting,
        Ready,
        Faulted,
        Stopped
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
            Timeout = TimeSpan.FromSeconds(30)
        };

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly SettingsService _settingsService;
        private Process? _serverProcess;
        private bool _disposed;
        private readonly SemaphoreSlim _startupLock = new(1, 1);
        private Task<bool>? _activeStartupTask;

        private volatile WhisperServiceState _state = WhisperServiceState.Uninitialized;
        public WhisperServiceState State => _state;
        public event Action<WhisperServiceState>? StateChanged;

        private void SetState(WhisperServiceState newState)
        {
            if (_state != newState)
            {
                _state = newState;
                BuddyDiagnostics.Log("FasterWhisper", $"Service state changed: {newState}");
                StateChanged?.Invoke(newState);
            }
        }

        public FasterWhisperClient(SettingsService? settingsService = null)
        {
            _settingsService = settingsService ?? SettingsService.Instance;
        }

        public string BaseEndpoint => _settingsService.Settings.WhisperEndpoint.TrimEnd('/');
        public string ModelName => _settingsService.Settings.WhisperModel;
        public string Device => _settingsService.Settings.WhisperDevice;

        /// <summary>
        /// Awaits service readiness up to the specified timeout.
        /// </summary>
        public async Task<bool> WaitForReadyAsync(TimeSpan timeout, CancellationToken ct = default)
        {
            if (_state == WhisperServiceState.Ready) return true;
            if (_state == WhisperServiceState.Faulted || _state == WhisperServiceState.Stopped) return false;

            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (_disposed || ct.IsCancellationRequested) return false;
                if (_state == WhisperServiceState.Ready) return true;
                if (_state == WhisperServiceState.Faulted) return false;

                if (await CheckAvailabilityAsync(ct).ConfigureAwait(false))
                {
                    SetState(WhisperServiceState.Ready);
                    return true;
                }

                await Task.Delay(200, ct).ConfigureAwait(false);
            }

            return _state == WhisperServiceState.Ready;
        }

        /// <summary>
        /// Checks whether the faster-whisper local service is responding.
        /// </summary>
        public async Task<bool> CheckAvailabilityAsync(CancellationToken ct = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));

                string url = $"{BaseEndpoint}/health";
                var response = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    SetState(WhisperServiceState.Ready);
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"CheckAvailability failed ({ex.GetType().Name}): {ex.Message}");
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
                cts.CancelAfter(TimeSpan.FromSeconds(5));

                string url = $"{BaseEndpoint}/status";
                var response = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    return JsonSerializer.Deserialize<WhisperStatusResponse>(json, JsonOptions);
                }
                else
                {
                    BuddyDiagnostics.Log("FasterWhisper", $"GetStatusAsync non-success status ({response.StatusCode})");
                }
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"GetStatusAsync failed ({ex.GetType().Name}): {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Ensures the background faster-whisper service is running, launching it if necessary.
        /// Uses shared task synchronization so multiple concurrent callers await the same startup operation.
        /// </summary>
        public async Task<bool> EnsureServiceRunningAsync(CancellationToken ct = default)
        {
            if (_disposed) return false;

            try
            {
                // Fast path: if service is already healthy and responding, return immediately
                if (await CheckAvailabilityAsync(ct).ConfigureAwait(false))
                {
                    SetState(WhisperServiceState.Ready);
                    return true;
                }

                if (_disposed) return false;

                Task<bool> startupTask;
                await _startupLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_disposed) return false;

                    // Double-check under lock in case another task completed startup
                    if (await CheckAvailabilityAsync(ct).ConfigureAwait(false))
                    {
                        SetState(WhisperServiceState.Ready);
                        return true;
                    }

                    if (_activeStartupTask != null && !_activeStartupTask.IsCompleted)
                    {
                        startupTask = _activeStartupTask;
                    }
                    else
                    {
                        startupTask = StartServiceCoreAsync(ct);
                        _activeStartupTask = startupTask;
                    }
                }
                finally
                {
                    if (!_disposed)
                    {
                        try { _startupLock.Release(); } catch (ObjectDisposedException) { }
                    }
                }

                return await startupTask.ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"EnsureServiceRunningAsync failed: {ex.Message}");
                SetState(WhisperServiceState.Faulted);
                return false;
            }
        }

        private async Task<bool> StartServiceCoreAsync(CancellationToken ct)
        {
            SetState(WhisperServiceState.Starting);
            try
            {
                int port = 11435;
                if (Uri.TryCreate(BaseEndpoint, UriKind.Absolute, out var uri))
                {
                    port = uri.Port;
                }

                // If already responding on the port, reuse it
                if (await CheckAvailabilityAsync(ct).ConfigureAwait(false))
                {
                    SetState(WhisperServiceState.Ready);
                    return true;
                }

                // Prevent multiple instances: if a managed server process is already running and hasn't exited, wait for it
                if (_serverProcess != null && !_serverProcess.HasExited)
                {
                    BuddyDiagnostics.Log("FasterWhisper", "Server process is already initializing. Waiting for readiness...");
                }
                else
                {
                    // Kill any stale or orphaned processes occupying the port or sidecar scripts
                    KillStaleWhisperProcesses(port);

                    string scriptPath = ResolveScriptPath();
                    if (string.IsNullOrEmpty(scriptPath) || !File.Exists(scriptPath))
                    {
                        BuddyDiagnostics.Log("FasterWhisper", $"Script not found at: {scriptPath}");
                        SetState(WhisperServiceState.Faulted);
                        return false;
                    }

                    string pythonPath = ResolvePythonPath();
                    if (string.IsNullOrEmpty(pythonPath))
                    {
                        BuddyDiagnostics.Log("FasterWhisper", "Python executable could not be located.");
                        SetState(WhisperServiceState.Faulted);
                        return false;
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

                    var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    process.OutputDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                        {
                            BuddyDiagnostics.Log("FasterWhisperService", e.Data);
                        }
                    };
                    process.ErrorDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data))
                        {
                            BuddyDiagnostics.Log("FasterWhisperService", $"[stderr] {e.Data}");
                        }
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    _serverProcess = process;
                }

                // Poll for server readiness up to 25 seconds
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(25))
                {
                    if (_serverProcess != null && _serverProcess.HasExited)
                    {
                        BuddyDiagnostics.Log("FasterWhisper", $"Sidecar process exited unexpectedly with code {_serverProcess.ExitCode}");
                        SetState(WhisperServiceState.Faulted);
                        return false;
                    }

                    if (await CheckAvailabilityAsync(ct).ConfigureAwait(false))
                    {
                        var status = await GetStatusAsync(ct).ConfigureAwait(false);
                        BuddyDiagnostics.Log("FasterWhisper",
                            $"Faster-Whisper sidecar ready in {sw.ElapsedMilliseconds}ms. Device: {status?.Device}/{status?.ComputeType}, Model: {status?.Model}");
                        SetState(WhisperServiceState.Ready);
                        return true;
                    }
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }

                BuddyDiagnostics.Log("FasterWhisper", "Timeout waiting for Faster-Whisper sidecar to become ready.");
                SetState(WhisperServiceState.Faulted);
                return false;
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"Failed to launch sidecar process: {ex.Message}");
                SetState(WhisperServiceState.Faulted);
                return false;
            }
        }

        private static void KillStaleWhisperProcesses(int port)
        {
            try
            {
                int? listeningPid = FindProcessIdListeningOnPort(port);
                if (listeningPid.HasValue && listeningPid.Value > 0)
                {
                    try
                    {
                        var p = Process.GetProcessById(listeningPid.Value);
                        BuddyDiagnostics.Log("FasterWhisper", $"Killing stale process {listeningPid.Value} ({p.ProcessName}) on port {port}");
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(1500);
                    }
                    catch (Exception ex)
                    {
                        BuddyDiagnostics.Log("FasterWhisper", $"Failed to kill port owner {listeningPid.Value}: {ex.Message}");
                    }
                }

                CleanupLingeringWhisperSidecars();
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"KillStaleWhisperProcesses failed: {ex.Message}");
            }
        }

        private static int? FindProcessIdListeningOnPort(int port)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "netstat.exe",
                    Arguments = "-ano -p tcp",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using var proc = Process.Start(psi);
                if (proc == null) return null;
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(1500);

                string portStr = $":{port}";
                using var reader = new StringReader(output);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Contains(portStr) && line.Contains("LISTENING", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 5 && int.TryParse(parts[^1], out int pid))
                        {
                            return pid;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static void CleanupLingeringWhisperSidecars()
        {
            try
            {
                string script = "Get-CimInstance Win32_Process | Where-Object { $_.Name -like '*python*' -and $_.CommandLine -like '*whisper_service.py*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }";
                string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -EncodedCommand {encoded}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var proc = Process.Start(psi);
                proc?.WaitForExit(3000);
            }
            catch { }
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

                string hotwords = InstalledAppFinderService.Instance.BuildWhisperHotwordsHint();
                if (!string.IsNullOrWhiteSpace(hotwords))
                {
                    string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(hotwords));
                    content.Headers.TryAddWithoutValidation("X-Hotwords-B64", b64);

                    string asciiHotwords = new string(hotwords.Where(c => c >= 32 && c <= 126).ToArray()).Trim();
                    if (!string.IsNullOrWhiteSpace(asciiHotwords))
                    {
                        content.Headers.TryAddWithoutValidation("X-Hotwords", asciiHotwords);
                    }
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));

                var sw = Stopwatch.StartNew();
                using var response = await HttpClient.PostAsync(url, content, cts.Token).ConfigureAwait(false);
                sw.Stop();

                if (!response.IsSuccessStatusCode)
                {
                    string err = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    BuddyDiagnostics.Log("FasterWhisper", $"Transcribe error ({response.StatusCode}): {err}");
                    return null;
                }

                string json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<WhisperTranscribeResponse>(json, JsonOptions);

                BuddyDiagnostics.Log("FasterWhisper",
                    $"Transcribed ({sw.ElapsedMilliseconds}ms, {pcmAudioBytes.Length} bytes): \"{result?.Text}\" (Conf: {result?.Confidence:F2}, Logprob: {result?.AvgLogprob:F2}, Uncertain: {result?.IsUncertain})");

                return result;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                BuddyDiagnostics.Log("FasterWhisper", "Transcribe timed out (Whisper request timeout).");
                throw new TimeoutException("Whisper request timed out.");
            }
            catch (Exception ex)
            {
                BuddyDiagnostics.Log("FasterWhisper", $"Transcribe exception ({ex.GetType().Name}): {ex.Message}");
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
            string baseDir = AppContext.BaseDirectory;
            string bundledPython = Path.Combine(baseDir, "PythonRuntime", "python.exe");
            if (File.Exists(bundledPython))
                return bundledPython;

            // Check local .venv / venv walking up from BaseDirectory (dev runs)
            string? dir = baseDir;
            for (int i = 0; i < 5 && !string.IsNullOrEmpty(dir); i++)
            {
                string venvPy = Path.Combine(dir, ".venv", "Scripts", "python.exe");
                if (File.Exists(venvPy))
                    return venvPy;
                dir = Path.GetDirectoryName(dir);
            }

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates =
            {
                Path.Combine(localApp, @"Programs\Python\Python312\python.exe"),
                Path.Combine(localApp, @"Programs\Python\Python311\python.exe"),
                Path.Combine(localApp, @"Programs\Python\Python313\python.exe"),
                Path.Combine(localApp, @"Programs\Python\Python314\python.exe"),
                Path.Combine(localApp, @"Programs\Python\Python310\python.exe"),
                @"C:\Python312\python.exe",
                @"C:\Python311\python.exe",
                @"C:\Python314\python.exe",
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
            SetState(WhisperServiceState.Stopped);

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

                int port = 11435;
                if (Uri.TryCreate(BaseEndpoint, UriKind.Absolute, out var uri))
                {
                    port = uri.Port;
                }
                KillStaleWhisperProcesses(port);
            }
            catch { }
            finally
            {
                _startupLock.Dispose();
            }
        }
    }
}
