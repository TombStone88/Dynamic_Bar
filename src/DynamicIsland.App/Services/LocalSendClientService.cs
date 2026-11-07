using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Models;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Outgoing file sender for LocalSend Protocol v2.2.
    /// Handles metadata exchange (prepare-upload) and streaming file uploads with live progress.
    /// </summary>
    public class LocalSendClientService : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly DeviceDto _localDevice;
        private bool _disposed;

        public LocalSendClientService(DeviceDto localDevice)
        {
            _localDevice = localDevice;

            var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true,
                    ClientCertificates = new System.Security.Cryptography.X509Certificates.X509CertificateCollection { LocalSendSecurity.Certificate },
                    LocalCertificateSelectionCallback = (sender, targetHost, localCertificates, remoteCertificate, acceptableIssuers) => LocalSendSecurity.Certificate,
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
                },
                ConnectTimeout = TimeSpan.FromSeconds(5)
            };

            _httpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan // Infinite so large uploads don't timeout
            };
        }

        /// <summary>
        /// Sends files to a target peer device with real-time byte progress updates.
        /// </summary>
        public async Task SendFilesAsync(
            DeviceDto target,
            IReadOnlyList<string> filePaths,
            TransferSession session,
            Action<TransferSession>? progressCallback,
            CancellationToken ct)
        {
            if (filePaths == null || filePaths.Count == 0)
                throw new ArgumentException("No files specified for transfer.", nameof(filePaths));

            string scheme = string.Equals(target.Protocol, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "https";
            string baseUrl = $"{scheme}://{target.IpAddress}:{target.Port}";

            session.Direction = TransferDirection.Outgoing;
            session.Peer = target;
            session.Status = TransferStatus.WaitingForApproval;
            session.Files.Clear();

            long totalBytes = 0;
            var filesMap = new Dictionary<string, FileDto>();

            foreach (var path in filePaths)
            {
                if (!File.Exists(path)) continue;

                var fi = new FileInfo(path);
                string fileId = Guid.NewGuid().ToString("N");
                string fileName = Path.GetFileName(path);
                string mime = GetMimeType(fileName);

                var item = new TransferFileItem
                {
                    Id = fileId,
                    FileName = fileName,
                    Size = fi.Length,
                    LocalPath = path,
                    FileType = mime
                };
                session.Files.Add(item);
                totalBytes += fi.Length;

                filesMap[fileId] = new FileDto
                {
                    Id = fileId,
                    FileName = fileName,
                    Size = fi.Length,
                    FileType = mime
                };
            }

            session.TotalBytes = totalBytes;
            session.Status = TransferStatus.WaitingForApproval;
            session.CurrentFileName = $"Connecting to {target.Alias}...";
            progressCallback?.Invoke(session);

            // Step 1: POST /api/localsend/v2/prepare-upload
            string prepareUrl = $"{baseUrl}/api/localsend/v2/prepare-upload";
            var prepareRequest = new PrepareUploadRequestDto
            {
                Info = new DeviceDto
                {
                    Alias = _localDevice.Alias,
                    Version = _localDevice.Version,
                    DeviceModel = _localDevice.DeviceModel,
                    DeviceType = _localDevice.DeviceType,
                    Fingerprint = _localDevice.Fingerprint,
                    Port = _localDevice.Port,
                    Protocol = _localDevice.Protocol,
                    Download = _localDevice.Download
                },
                Files = filesMap
            };

            string prepareJson = JsonSerializer.Serialize(prepareRequest);
            using var prepareContent = new StringContent(prepareJson, Encoding.UTF8, "application/json");

            HttpResponseMessage prepareResponse;
            try
            {
                prepareResponse = await _httpClient.PostAsync(prepareUrl, prepareContent, ct);
            }
            catch (Exception ex)
            {
                session.Status = TransferStatus.Failed;
                session.ErrorMessage = $"Failed to connect to {target.Alias}: {ex.Message}";
                throw;
            }

            if (prepareResponse.StatusCode == HttpStatusCode.Forbidden)
            {
                session.Status = TransferStatus.Rejected;
                session.ErrorMessage = $"{target.Alias} declined the transfer.";
                throw new InvalidOperationException($"{target.Alias} declined the transfer.");
            }

            if (!prepareResponse.IsSuccessStatusCode)
            {
                session.Status = TransferStatus.Failed;
                string errText = await prepareResponse.Content.ReadAsStringAsync(ct);
                session.ErrorMessage = $"Transfer error (HTTP {prepareResponse.StatusCode}): {errText}";
                throw new InvalidOperationException(session.ErrorMessage);
            }

            string respJson = await prepareResponse.Content.ReadAsStringAsync(ct);
            var prepareResult = JsonSerializer.Deserialize<PrepareUploadResponseDto>(respJson);
            if (prepareResult == null || string.IsNullOrWhiteSpace(prepareResult.SessionId))
            {
                session.Status = TransferStatus.Failed;
                session.ErrorMessage = "Malformed handshake response from recipient.";
                throw new InvalidOperationException(session.ErrorMessage);
            }

            session.SessionId = prepareResult.SessionId;
            session.Status = TransferStatus.Transferring;

            // Map tokens
            foreach (var item in session.Files)
            {
                if (prepareResult.Files.TryGetValue(item.Id, out var token))
                {
                    item.Token = token;
                }
            }

            // Step 2: Stream each file via POST /api/localsend/v2/upload
            long cumulativeBytes = 0;
            var sw = Stopwatch.StartNew();
            long lastReportBytes = 0;
            DateTime lastReportTime = DateTime.UtcNow;

            for (int i = 0; i < session.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                var fileItem = session.Files[i];
                if (string.IsNullOrEmpty(fileItem.Token) || string.IsNullOrEmpty(fileItem.LocalPath))
                {
                    continue; // Skipped by recipient
                }

                session.CurrentFileName = session.Files.Count > 1
                    ? $"({i + 1}/{session.Files.Count}) {fileItem.FileName}"
                    : fileItem.FileName;
                string uploadUrl = $"{baseUrl}/api/localsend/v2/upload?sessionId={Uri.EscapeDataString(session.SessionId)}&fileId={Uri.EscapeDataString(fileItem.Id)}&token={Uri.EscapeDataString(fileItem.Token)}";

                using var fileStream = new FileStream(fileItem.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);

                var progressContent = new ProgressStreamContent(
                    fileStream,
                    bytesReadThisChunk =>
                    {
                        cumulativeBytes += bytesReadThisChunk;
                        session.TransferredBytes = cumulativeBytes;

                        var elapsed = (DateTime.UtcNow - lastReportTime).TotalSeconds;
                        if (elapsed >= 0.15)
                        {
                            long delta = cumulativeBytes - lastReportBytes;
                            session.SpeedBytesPerSecond = delta / elapsed;
                            lastReportBytes = cumulativeBytes;
                            lastReportTime = DateTime.UtcNow;
                            progressCallback?.Invoke(session);
                        }
                    },
                    ct);

                progressContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                progressContent.Headers.ContentLength = fileStream.Length;

                using var response = await _httpClient.PostAsync(uploadUrl, progressContent, ct);
                if (!response.IsSuccessStatusCode)
                {
                    session.Status = TransferStatus.Failed;
                    string err = await response.Content.ReadAsStringAsync(ct);
                    throw new InvalidOperationException($"Upload of '{fileItem.FileName}' failed: {err}");
                }

                fileItem.IsCompleted = true;
                progressCallback?.Invoke(session);
            }

            session.Status = TransferStatus.Completed;
            session.SpeedBytesPerSecond = 0;
            progressCallback?.Invoke(session);
        }

        public async Task CancelAsync(DeviceDto target, string sessionId)
        {
            try
            {
                string scheme = string.Equals(target.Protocol, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "https";
                string cancelUrl = $"{scheme}://{target.IpAddress}:{target.Port}/api/localsend/v2/cancel?sessionId={Uri.EscapeDataString(sessionId)}";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _httpClient.PostAsync(cancelUrl, null, cts.Token);
            }
            catch
            {
                // Ignore cancel failure
            }
        }

        private static string GetMimeType(string fileName)
        {
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            return ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".mp4" => "video/mp4",
                ".mkv" => "video/x-matroska",
                ".mov" => "video/quicktime",
                ".mp3" => "audio/mpeg",
                ".wav" => "audio/wav",
                ".pdf" => "application/pdf",
                ".zip" => "application/zip",
                ".txt" => "text/plain",
                ".json" => "application/json",
                _ => "application/octet-stream"
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _httpClient.Dispose();
        }

        /// <summary>
        /// Custom HttpContent that streams a file directly while invoking a progress callback for every written chunk.
        /// </summary>
        private class ProgressStreamContent : HttpContent
        {
            private readonly Stream _stream;
            private readonly Action<int> _onBytesSent;
            private readonly CancellationToken _ct;

            public ProgressStreamContent(Stream stream, Action<int> onBytesSent, CancellationToken ct)
            {
                _stream = stream;
                _onBytesSent = onBytesSent;
                _ct = ct;
            }

            protected override async Task SerializeToStreamAsync(Stream targetStream, TransportContext? context)
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = await _stream.ReadAsync(buffer.AsMemory(0, buffer.Length), _ct)) > 0)
                {
                    await targetStream.WriteAsync(buffer.AsMemory(0, read), _ct);
                    _onBytesSent(read);
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = _stream.Length;
                return true;
            }
        }
    }
}
