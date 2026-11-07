using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Models;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Embedded high-performance HTTP/HTTPS server for LocalSend Protocol v2.2.
    /// Operates on user-mode TcpListener with automatic TLS/plaintext detection.
    /// </summary>
    public class LocalSendReceiverService : IDisposable
    {
        private readonly int _port;
        private readonly LocalSendDiscoveryService _discoveryService;
        private readonly ConcurrentDictionary<string, TransferSession> _activeSessions = new(StringComparer.OrdinalIgnoreCase);

        private TcpListener? _tcpListener;
        private CancellationTokenSource? _cts;
        private Task? _acceptLoopTask;
        private bool _disposed;

        public event Action<TransferSession>? IncomingTransferRequested;
        public event Action<TransferSession>? TransferProgressUpdated;
        public event Action<TransferSession>? TransferCompleted;
        public event Action<TransferSession>? TransferFailed;
        public event Action<TransferSession>? TransferCanceled;

        public LocalSendReceiverService(LocalSendDiscoveryService discoveryService, int port = LocalSendDiscoveryService.DefaultPort)
        {
            _discoveryService = discoveryService;
            _port = port;
        }

        public void Start()
        {
            if (_cts != null && !_cts.IsCancellationRequested) return;

            _cts = new CancellationTokenSource();
            _tcpListener = new TcpListener(IPAddress.Any, _port);
            _tcpListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _tcpListener.Start();

            _acceptLoopTask = Task.Run(() => AcceptConnectionsLoopAsync(_cts.Token), _cts.Token);
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _tcpListener?.Stop();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }

        public void CancelSession(string sessionId)
        {
            if (_activeSessions.TryGetValue(sessionId, out var session))
            {
                session.Status = TransferStatus.Canceled;
                session.CancellationTokenSource?.Cancel();
                TransferCanceled?.Invoke(session);
            }
        }

        public void RegisterOutgoingSession(TransferSession session)
        {
            if (session != null && !string.IsNullOrEmpty(session.SessionId))
            {
                _activeSessions[session.SessionId] = session;
            }
        }

        private async Task AcceptConnectionsLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var client = await _tcpListener!.AcceptTcpClientAsync(token);
                    _ = Task.Run(() => HandleClientAsync(client, token), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    System.Diagnostics.Debug.WriteLine($"LocalSend accept connection error: {ex.Message}");
                    await Task.Delay(100, token);
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken token)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 60000;
                    client.SendTimeout = 60000;

                    string remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString();

                    using var netStream = client.GetStream();

                    // Read first byte to determine TLS (0x16 = 22) or plaintext HTTP
                    byte[] firstByte = new byte[1];
                    int read = await netStream.ReadAsync(firstByte, 0, 1, token);
                    if (read <= 0) return;

                    Stream stream;
                    if (firstByte[0] == 0x16) // TLS Handshake
                    {
                        var prefixStream = new PrefixedStream(firstByte, netStream);
                        var sslStream = new SslStream(prefixStream, false);
                        try
                        {
                            await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                            {
                                ServerCertificate = LocalSendSecurity.Certificate,
                                ClientCertificateRequired = false,
                                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                            }, token);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"TLS handshake failed: {ex.Message}");
                            return;
                        }
                        stream = sslStream;
                    }
                    else
                    {
                        stream = new PrefixedStream(firstByte, netStream);
                    }

                    using (stream)
                    {
                        while (!token.IsCancellationRequested && client.Connected)
                        {
                            bool keepAlive = await ProcessHttpRequestAsync(stream, remoteIp, token);
                            if (!keepAlive)
                            {
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    // Normal connection termination or client disconnect
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"LocalSend client connection error: {ex.Message}");
                }
            }
        }

        private async Task<bool> ProcessHttpRequestAsync(Stream stream, string remoteIp, CancellationToken token)
        {
            // Read HTTP Request line and headers
            var headerBytes = new List<byte>(1024);
            byte[] buf = new byte[1];
            bool headerEnded = false;

            while (!headerEnded && headerBytes.Count < 32768)
            {
                int r = await stream.ReadAsync(buf, 0, 1, token);
                if (r <= 0) return false;
                headerBytes.Add(buf[0]);

                int count = headerBytes.Count;
                if (count >= 4 &&
                    headerBytes[count - 4] == '\r' && headerBytes[count - 3] == '\n' &&
                    headerBytes[count - 2] == '\r' && headerBytes[count - 1] == '\n')
                {
                    headerEnded = true;
                }
            }

            if (!headerEnded) return false;

            string headerText = Encoding.UTF8.GetString(headerBytes.ToArray());
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return false;

            var requestTokens = lines[0].Split(' ');
            if (requestTokens.Length < 2) return false;

            string method = requestTokens[0].ToUpperInvariant();
            string fullUrl = requestTokens[1];

            string path = fullUrl;
            var queryParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int queryIdx = fullUrl.IndexOf('?');
            if (queryIdx >= 0)
            {
                path = fullUrl[..queryIdx];
                string queryStr = fullUrl[(queryIdx + 1)..];
                foreach (var part in queryStr.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split('=', 2);
                    string k = Uri.UnescapeDataString(kv[0]);
                    string v = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
                    queryParams[k] = v;
                }
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colonIdx = lines[i].IndexOf(':');
                if (colonIdx > 0)
                {
                    string hKey = lines[i][..colonIdx].Trim();
                    string hVal = lines[i][(colonIdx + 1)..].Trim();
                    headers[hKey] = hVal;
                }
            }

            long contentLength = 0;
            if (headers.TryGetValue("Content-Length", out var clStr))
            {
                long.TryParse(clStr, out contentLength);
            }

            bool isHttp11 = requestTokens.Length >= 3 && requestTokens[2].Contains("1.1");
            bool keepAlive = isHttp11;
            if (headers.TryGetValue("Connection", out var connVal))
            {
                if (string.Equals(connVal, "close", StringComparison.OrdinalIgnoreCase))
                    keepAlive = false;
                else if (string.Equals(connVal, "keep-alive", StringComparison.OrdinalIgnoreCase))
                    keepAlive = true;
            }

            // Route dispatching
            switch (path)
            {
                case "/api/localsend/v2/info":
                case "/api/localsend/v1/info":
                    return await HandleInfoAsync(stream, keepAlive);

                case "/api/localsend/v2/register":
                case "/api/localsend/v1/register":
                    return await HandleRegisterAsync(stream, contentLength, remoteIp, keepAlive, token);

                case "/api/localsend/v2/prepare-upload":
                case "/api/localsend/v1/send-request":
                    return await HandlePrepareUploadAsync(stream, contentLength, remoteIp, keepAlive, token);

                case "/api/localsend/v2/upload":
                case "/api/localsend/v1/send":
                    return await HandleUploadAsync(stream, contentLength, queryParams, keepAlive, token);

                case "/api/localsend/v2/prepare-download":
                case "/api/localsend/v1/prepare-download":
                    return await HandlePrepareDownloadAsync(stream, queryParams, keepAlive);

                case "/api/localsend/v2/download":
                case "/api/localsend/v1/download":
                    return await HandleDownloadAsync(stream, queryParams, keepAlive, token);

                case "/api/localsend/v2/cancel":
                case "/api/localsend/v1/cancel":
                    return await HandleCancelAsync(stream, queryParams, keepAlive);

                default:
                    await SendResponseAsync(stream, 404, "Not Found", "text/plain", "Endpoint not found", keepAlive);
                    return keepAlive;
            }
        }

        private async Task<bool> HandleInfoAsync(Stream stream, bool keepAlive)
        {
            var info = _discoveryService.LocalDevice;
            string json = JsonSerializer.Serialize(info);
            await SendResponseAsync(stream, 200, "OK", "application/json", json, keepAlive);
            return keepAlive;
        }

        private async Task<bool> HandleRegisterAsync(Stream stream, long contentLength, string remoteIp, bool keepAlive, CancellationToken token)
        {
            byte[] body = await ReadBodyAsync(stream, contentLength, token);
            string json = Encoding.UTF8.GetString(body);

            try
            {
                var peer = JsonSerializer.Deserialize<DeviceDto>(json);
                if (peer != null)
                {
                    _discoveryService.RegisterDevice(peer, remoteIp);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Register deserialization error: {ex.Message}");
            }

            var localInfo = _discoveryService.LocalDevice;
            string responseJson = JsonSerializer.Serialize(localInfo);
            await SendResponseAsync(stream, 200, "OK", "application/json", responseJson, keepAlive);
            return keepAlive;
        }

        private async Task<bool> HandlePrepareUploadAsync(Stream stream, long contentLength, string remoteIp, bool keepAlive, CancellationToken token)
        {
            byte[] body = await ReadBodyAsync(stream, contentLength, token);
            string json = Encoding.UTF8.GetString(body);

            PrepareUploadRequestDto? request;
            try
            {
                request = JsonSerializer.Deserialize<PrepareUploadRequestDto>(json);
            }
            catch
            {
                await SendResponseAsync(stream, 400, "Bad Request", "application/json", "{\"message\":\"Invalid JSON\"}", keepAlive: false);
                return false;
            }

            if (request == null || request.Files.Count == 0)
            {
                await SendResponseAsync(stream, 400, "Bad Request", "application/json", "{\"message\":\"No files in manifest\"}", keepAlive: false);
                return false;
            }

            var session = new TransferSession
            {
                SessionId = Guid.NewGuid().ToString("N"),
                Direction = TransferDirection.Incoming,
                Peer = request.Info,
                Status = TransferStatus.WaitingForApproval,
                ApprovalTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                CancellationTokenSource = new CancellationTokenSource()
            };
            session.Peer.IpAddress = remoteIp;

            long totalSize = 0;
            foreach (var kvp in request.Files)
            {
                var f = kvp.Value;
                session.Files.Add(new TransferFileItem
                {
                    Id = f.Id,
                    FileName = f.FileName,
                    Size = f.Size,
                    FileType = f.FileType,
                    Token = Guid.NewGuid().ToString("N")
                });
                totalSize += f.Size;
            }
            session.TotalBytes = totalSize;

            _activeSessions[session.SessionId] = session;

            // Notify UI that an incoming transfer has arrived
            IncomingTransferRequested?.Invoke(session);

            // Wait for user to Accept or Reject
            bool accepted;
            try
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);
                accepted = await session.ApprovalTcs.Task.WaitAsync(linkedCts.Token);
            }
            catch
            {
                accepted = false;
            }

            if (!accepted)
            {
                session.Status = TransferStatus.Rejected;
                _activeSessions.TryRemove(session.SessionId, out _);
                await SendResponseAsync(stream, 403, "Forbidden", "application/json", "{\"message\":\"Declined by recipient\"}", keepAlive: false);
                return false;
            }

            session.Status = TransferStatus.Transferring;

            var responseDto = new PrepareUploadResponseDto
            {
                SessionId = session.SessionId,
                Files = session.Files.ToDictionary(f => f.Id, f => f.Token!)
            };

            string responseJson = JsonSerializer.Serialize(responseDto);
            await SendResponseAsync(stream, 200, "OK", "application/json", responseJson, keepAlive);
            return keepAlive;
        }

        private async Task<bool> HandleUploadAsync(Stream stream, long contentLength, Dictionary<string, string> queryParams, bool keepAlive, CancellationToken token)
        {
            if (!queryParams.TryGetValue("sessionId", out var sessionId) ||
                !queryParams.TryGetValue("fileId", out var fileId) ||
                !queryParams.TryGetValue("token", out var tokenParam))
            {
                await SendResponseAsync(stream, 400, "Bad Request", "application/json", "{\"message\":\"Missing query parameters\"}", keepAlive: false);
                return false;
            }

            if (!_activeSessions.TryGetValue(sessionId, out var session) ||
                session.Status == TransferStatus.Canceled)
            {
                await SendResponseAsync(stream, 403, "Forbidden", "application/json", "{\"message\":\"Invalid or expired session\"}", keepAlive: false);
                return false;
            }

            var fileItem = session.Files.FirstOrDefault(f => f.Id == fileId);
            if (fileItem == null || !string.Equals(fileItem.Token, tokenParam, StringComparison.Ordinal))
            {
                await SendResponseAsync(stream, 403, "Forbidden", "application/json", "{\"message\":\"Unauthorized file token\"}", keepAlive: false);
                return false;
            }

            string savePath = LocalSendSecurity.GetSafeDestinationPath(LocalSendSecurity.DownloadDirectory, fileItem.FileName);
            session.CurrentFileName = fileItem.FileName;

            byte[] buffer = new byte[65536];
            long bytesRemaining = contentLength > 0 ? contentLength : fileItem.Size;
            long fileTransferred = 0;

            var sw = Stopwatch.StartNew();
            long lastBytes = session.TransferredBytes;
            DateTime lastSpeedUpdate = DateTime.UtcNow;

            try
            {
                using (var fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    while (bytesRemaining > 0 && !token.IsCancellationRequested && !session.CancellationTokenSource!.IsCancellationRequested)
                    {
                        int toRead = (int)Math.Min(buffer.Length, bytesRemaining);
                        int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token);
                        if (read <= 0) break;

                        await fileStream.WriteAsync(buffer.AsMemory(0, read), token);
                        bytesRemaining -= read;
                        fileTransferred += read;
                        session.TransferredBytes += read;

                        // Calculate real-time speed every 150ms
                        var elapsed = (DateTime.UtcNow - lastSpeedUpdate).TotalSeconds;
                        if (elapsed >= 0.15)
                        {
                            long deltaBytes = session.TransferredBytes - lastBytes;
                            session.SpeedBytesPerSecond = deltaBytes / elapsed;
                            lastBytes = session.TransferredBytes;
                            lastSpeedUpdate = DateTime.UtcNow;
                            TransferProgressUpdated?.Invoke(session);
                        }
                    }
                }

                fileItem.IsCompleted = true;
                fileItem.LocalPath = savePath;
                fileItem.TransferredBytes = fileTransferred;
                TransferProgressUpdated?.Invoke(session);

                bool allDone = session.Files.All(f => f.IsCompleted);
                if (allDone)
                {
                    session.Status = TransferStatus.Completed;
                    _activeSessions.TryRemove(session.SessionId, out _);
                    TransferCompleted?.Invoke(session);
                }

                await SendResponseAsync(stream, 200, "OK", "application/json", "{}", keepAlive);
                return keepAlive;
            }
            catch (Exception ex)
            {
                if (File.Exists(savePath))
                {
                    try { File.Delete(savePath); } catch { }
                }

                session.Status = TransferStatus.Failed;
                session.ErrorMessage = ex.Message;
                TransferFailed?.Invoke(session);
                try
                {
                    await SendResponseAsync(stream, 500, "Internal Server Error", "application/json", $"{{\"message\":\"{ex.Message}\"}}", keepAlive: false);
                }
                catch { }
                return false;
            }
        }

        private async Task<bool> HandlePrepareDownloadAsync(Stream stream, Dictionary<string, string> queryParams, bool keepAlive)
        {
            TransferSession? session = null;
            if (queryParams.TryGetValue("sessionId", out var sessId) && _activeSessions.TryGetValue(sessId, out var s))
            {
                session = s;
            }
            else
            {
                var current = LocalSendTransferManager.Instance.CurrentSession;
                if (current != null && current.Direction == TransferDirection.Outgoing)
                {
                    session = current;
                }
            }

            if (session == null || session.Files.Count == 0)
            {
                await SendResponseAsync(stream, 404, "Not Found", "application/json", "{\"message\":\"No active download session found\"}", keepAlive: false);
                return false;
            }

            var responseDto = new PrepareDownloadResponseDto
            {
                Info = _discoveryService.LocalDevice,
                SessionId = session.SessionId,
                Files = session.Files.ToDictionary(f => f.Id, f => new FileDto
                {
                    Id = f.Id,
                    FileName = f.FileName,
                    Size = f.Size,
                    FileType = f.FileType
                })
            };

            string respJson = JsonSerializer.Serialize(responseDto);
            await SendResponseAsync(stream, 200, "OK", "application/json", respJson, keepAlive);
            return keepAlive;
        }

        private async Task<bool> HandleDownloadAsync(Stream stream, Dictionary<string, string> queryParams, bool keepAlive, CancellationToken token)
        {
            if (!queryParams.TryGetValue("sessionId", out var sessionId) ||
                !queryParams.TryGetValue("fileId", out var fileId))
            {
                await SendResponseAsync(stream, 400, "Bad Request", "application/json", "{\"message\":\"Missing sessionId or fileId\"}", keepAlive: false);
                return false;
            }

            TransferSession? session = null;
            if (!_activeSessions.TryGetValue(sessionId, out session))
            {
                var current = LocalSendTransferManager.Instance.CurrentSession;
                if (current != null && current.SessionId.Equals(sessionId, StringComparison.OrdinalIgnoreCase))
                {
                    session = current;
                }
            }

            if (session == null)
            {
                await SendResponseAsync(stream, 404, "Not Found", "application/json", "{\"message\":\"Session not found\"}", keepAlive: false);
                return false;
            }

            var fileItem = session.Files.FirstOrDefault(f => f.Id.Equals(fileId, StringComparison.OrdinalIgnoreCase));
            if (fileItem == null || string.IsNullOrEmpty(fileItem.LocalPath) || !File.Exists(fileItem.LocalPath))
            {
                await SendResponseAsync(stream, 404, "Not Found", "application/json", "{\"message\":\"File not found\"}", keepAlive: false);
                return false;
            }

            try
            {
                using var fileStream = new FileStream(fileItem.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                long fileLength = fileStream.Length;
                string connHeader = keepAlive ? "keep-alive" : "close";

                string header = $"HTTP/1.1 200 OK\r\n" +
                                $"Content-Type: application/octet-stream\r\n" +
                                $"Content-Length: {fileLength}\r\n" +
                                $"Content-Disposition: attachment; filename=\"{Uri.EscapeDataString(fileItem.FileName)}\"\r\n" +
                                $"Connection: {connHeader}\r\n\r\n";

                byte[] headerBytes = Encoding.UTF8.GetBytes(header);
                await stream.WriteAsync(headerBytes, token);

                byte[] buffer = new byte[65536];
                long transferred = 0;
                long lastBytes = session.TransferredBytes;
                DateTime lastSpeedUpdate = DateTime.UtcNow;

                int read;
                while ((read = await fileStream.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), token);
                    transferred += read;
                    session.TransferredBytes += read;

                    var elapsed = (DateTime.UtcNow - lastSpeedUpdate).TotalSeconds;
                    if (elapsed >= 0.15)
                    {
                        long deltaBytes = session.TransferredBytes - lastBytes;
                        session.SpeedBytesPerSecond = deltaBytes / elapsed;
                        lastBytes = session.TransferredBytes;
                        lastSpeedUpdate = DateTime.UtcNow;
                        TransferProgressUpdated?.Invoke(session);
                    }
                }
                await stream.FlushAsync(token);

                fileItem.IsCompleted = true;
                fileItem.TransferredBytes = transferred;
                TransferProgressUpdated?.Invoke(session);

                bool allDone = session.Files.All(f => f.IsCompleted);
                if (allDone)
                {
                    session.Status = TransferStatus.Completed;
                    _activeSessions.TryRemove(session.SessionId, out _);
                    TransferCompleted?.Invoke(session);
                }

                return keepAlive;
            }
            catch (Exception ex)
            {
                session.Status = TransferStatus.Failed;
                session.ErrorMessage = ex.Message;
                TransferFailed?.Invoke(session);
                return false;
            }
        }

        private async Task<bool> HandleCancelAsync(Stream stream, Dictionary<string, string> queryParams, bool keepAlive)
        {
            if (queryParams.TryGetValue("sessionId", out var sessionId))
            {
                CancelSession(sessionId);
            }
            await SendResponseAsync(stream, 200, "OK", "application/json", "{}", keepAlive);
            return keepAlive;
        }

        private static async Task<byte[]> ReadBodyAsync(Stream stream, long contentLength, CancellationToken token)
        {
            if (contentLength <= 0) return Array.Empty<byte>();

            byte[] body = new byte[contentLength];
            int totalRead = 0;
            while (totalRead < contentLength)
            {
                int r = await stream.ReadAsync(body.AsMemory(totalRead, (int)(contentLength - totalRead)), token);
                if (r <= 0) break;
                totalRead += r;
            }
            return body;
        }

        private static async Task SendResponseAsync(Stream stream, int statusCode, string statusReason, string contentType, string body, bool keepAlive = true)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string connHeader = keepAlive ? "keep-alive" : "close";
            string header = $"HTTP/1.1 {statusCode} {statusReason}\r\n" +
                            $"Content-Type: {contentType}\r\n" +
                            $"Content-Length: {bodyBytes.Length}\r\n" +
                            $"Connection: {connHeader}\r\n\r\n";

            byte[] headerBytes = Encoding.UTF8.GetBytes(header);
            await stream.WriteAsync(headerBytes);
            if (bodyBytes.Length > 0)
            {
                await stream.WriteAsync(bodyBytes);
            }
            await stream.FlushAsync();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Stop();
        }

        /// <summary>
        /// A Stream wrapper that prefixes a byte array before delegating to an underlying stream.
        /// Used for non-destructive TLS / plaintext peek detection.
        /// </summary>
        private class PrefixedStream : Stream
        {
            private readonly byte[] _prefix;
            private readonly Stream _inner;
            private int _prefixOffset;

            public PrefixedStream(byte[] prefix, Stream inner)
            {
                _prefix = prefix;
                _inner = inner;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => _inner.Length + _prefix.Length;
            public override long Position
            {
                get => _inner.Position;
                set => throw new NotSupportedException();
            }

            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_prefixOffset < _prefix.Length)
                {
                    int take = Math.Min(count, _prefix.Length - _prefixOffset);
                    Array.Copy(_prefix, _prefixOffset, buffer, offset, take);
                    _prefixOffset += take;
                    return take;
                }
                return _inner.Read(buffer, offset, count);
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_prefixOffset < _prefix.Length)
                {
                    int take = Math.Min(buffer.Length, _prefix.Length - _prefixOffset);
                    _prefix.AsMemory(_prefixOffset, take).CopyTo(buffer);
                    _prefixOffset += take;
                    return take;
                }
                return await _inner.ReadAsync(buffer, cancellationToken);
            }

            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.WriteAsync(buffer, offset, count, cancellationToken);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                _inner.WriteAsync(buffer, cancellationToken);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
