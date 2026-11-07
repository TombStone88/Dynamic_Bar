using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicIsland.App.Models;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class LocalSendProtocolTests
    {
        [Fact]
        public void DeviceDto_SerializesToProtocolV2Schema()
        {
            var device = new DeviceDto
            {
                Alias = "Phone 1",
                Version = "2.0",
                DeviceModel = "Samsung Galaxy",
                DeviceType = "mobile",
                Fingerprint = "abcd1234efgh5678",
                Port = 53317,
                Protocol = "https",
                Download = true,
                Announcement = true,
                Announce = true
            };

            string json = JsonSerializer.Serialize(device);
            Assert.Contains("\"alias\":\"Phone 1\"", json);
            Assert.Contains("\"version\":\"2.0\"", json);
            Assert.Contains("\"deviceModel\":\"Samsung Galaxy\"", json);
            Assert.Contains("\"deviceType\":\"mobile\"", json);
            Assert.Contains("\"fingerprint\":\"abcd1234efgh5678\"", json);
            Assert.Contains("\"port\":53317", json);
            Assert.Contains("\"protocol\":\"https\"", json);
            Assert.Contains("\"download\":true", json);
            Assert.Contains("\"announcement\":true", json);
            Assert.Contains("\"announce\":true", json);

            // Deserialization check
            var deserialized = JsonSerializer.Deserialize<DeviceDto>(json);
            Assert.NotNull(deserialized);
            Assert.Equal("Phone 1", deserialized.Alias);
            Assert.Equal("Samsung Galaxy", deserialized.DeviceModel);
            Assert.True(deserialized.IsMobile);
        }

        [Fact]
        public void PrepareUpload_RequestAndResponseSchema_MatchesLocalSendSpecification()
        {
            var req = new PrepareUploadRequestDto
            {
                Info = new DeviceDto
                {
                    Alias = "Windows PC",
                    Fingerprint = "fingerprint_1",
                    Port = 53317
                },
                Files = new Dictionary<string, FileDto>
                {
                    ["file-1"] = new FileDto
                    {
                        Id = "file-1",
                        FileName = "notes.txt",
                        Size = 1024,
                        FileType = "text/plain"
                    }
                }
            };

            string reqJson = JsonSerializer.Serialize(req);
            Assert.Contains("\"sessionId\"", JsonSerializer.Serialize(new PrepareUploadResponseDto { SessionId = "s1" }));
            Assert.Contains("\"info\"", reqJson);
            Assert.Contains("\"files\"", reqJson);
            Assert.Contains("\"notes.txt\"", reqJson);

            // Response schema validation
            string respJson = "{\"sessionId\":\"session_xyz\",\"files\":{\"file-1\":\"token_abc\"}}";
            var resp = JsonSerializer.Deserialize<PrepareUploadResponseDto>(respJson);
            Assert.NotNull(resp);
            Assert.Equal("session_xyz", resp.SessionId);
            Assert.True(resp.Files.ContainsKey("file-1"));
            Assert.Equal("token_abc", resp.Files["file-1"]);
        }

        [Theory]
        [InlineData(0, 100, 0.0)]
        [InlineData(50, 100, 50.0)]
        [InlineData(100, 100, 100.0)]
        [InlineData(150, 100, 100.0)] // Clamped to 100
        [InlineData(0, 0, 0.0)]       // Zero total bytes guard
        public void TransferProgress_CalculatesPercentageCorrectly(long transferred, long total, double expected)
        {
            var progress = new TransferProgress
            {
                TransferredBytes = transferred,
                TotalBytes = total
            };

            Assert.Equal(expected, progress.Percentage);
        }

        [Fact]
        public void TransferProgress_FormatsSpeedAndSize()
        {
            Assert.Equal("500 B", TransferProgress.FormatSize(500));
            Assert.Equal("10 KB", TransferProgress.FormatSize(10240));
            Assert.Equal("15.5 MB", TransferProgress.FormatSize((long)(15.5 * 1024 * 1024)));
            Assert.Equal("2.50 GB", TransferProgress.FormatSize((long)(2.5 * 1024 * 1024 * 1024)));

            var progress = new TransferProgress
            {
                SpeedBytesPerSecond = 14.5 * 1024 * 1024
            };
            Assert.Equal("14.5 MB/s", progress.FormattedSpeed);

            progress.SpeedBytesPerSecond = 512 * 1024;
            Assert.Equal("512 KB/s", progress.FormattedSpeed);
        }

        [Fact]
        public async Task LocalSendReceiver_ServesInfoEndpoint()
        {
            // Pick a non-default test port to avoid conflict
            int testPort = 53400;
            using var discovery = new LocalSendDiscoveryService(testPort);
            using var receiver = new LocalSendReceiverService(discovery, testPort);

            receiver.Start();

            try
            {
                using var handler = new SocketsHttpHandler
                {
                    SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = (sender, cert, chain, errs) => true
                    }
                };
                using var client = new HttpClient(handler);

                // Test plaintext HTTP request
                string httpUrl = $"http://127.0.0.1:{testPort}/api/localsend/v2/info";
                using var httpResp = await client.GetAsync(httpUrl);
                Assert.True(httpResp.IsSuccessStatusCode);
                string httpJson = await httpResp.Content.ReadAsStringAsync();
                var devHttp = JsonSerializer.Deserialize<DeviceDto>(httpJson);
                Assert.NotNull(devHttp);
                Assert.Equal("2.0", devHttp.Version);

                // Test TLS/HTTPS request
                string httpsUrl = $"https://127.0.0.1:{testPort}/api/localsend/v2/info";
                using var httpsResp = await client.GetAsync(httpsUrl);
                Assert.True(httpsResp.IsSuccessStatusCode);
                string httpsJson = await httpsResp.Content.ReadAsStringAsync();
                var devHttps = JsonSerializer.Deserialize<DeviceDto>(httpsJson);
                Assert.NotNull(devHttps);
                Assert.Equal(LocalSendSecurity.Fingerprint, devHttps.Fingerprint);
            }
            finally
            {
                receiver.Stop();
            }
        }

        [Fact]
        public async Task LocalSend_FullTransferLoop_StreamsFileAccurately()
        {
            int testPort = 53401;
            string tempDir = Path.Combine(Path.GetTempPath(), "DI_E2E_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            string sampleFile = Path.Combine(tempDir, "test_file.bin");
            byte[] filePayload = new byte[128 * 1024]; // 128 KB
            new Random(42).NextBytes(filePayload);
            await File.WriteAllBytesAsync(sampleFile, filePayload);

            using var discovery = new LocalSendDiscoveryService(testPort);
            using var receiver = new LocalSendReceiverService(discovery, testPort);
            using var client = new LocalSendClientService(discovery.LocalDevice);

            // Auto-accept incoming transfers
            receiver.IncomingTransferRequested += s =>
            {
                s.ApprovalTcs?.TrySetResult(true);
            };

            receiver.Start();

            try
            {
                var target = new DeviceDto
                {
                    Alias = "Target Dynamic Island",
                    IpAddress = "127.0.0.1",
                    Port = testPort,
                    Protocol = "https",
                    Fingerprint = LocalSendSecurity.Fingerprint
                };

                var session = new TransferSession();
                long maxReportedBytes = 0;

                await client.SendFilesAsync(
                    target,
                    new[] { sampleFile },
                    session,
                    prog =>
                    {
                        if (prog.TransferredBytes > maxReportedBytes)
                            maxReportedBytes = prog.TransferredBytes;
                    },
                    default);

                Assert.Equal(TransferStatus.Completed, session.Status);
                Assert.Equal(filePayload.Length, session.TotalBytes);
                Assert.Equal(filePayload.Length, maxReportedBytes);
                Assert.Equal(100.0, session.Percentage);

                // Verify file was written to Downloads/DynamicIsland
                string savedPath = Path.Combine(LocalSendSecurity.DownloadDirectory, "test_file.bin");
                Assert.True(File.Exists(savedPath));
                byte[] savedBytes = await File.ReadAllBytesAsync(savedPath);
                Assert.Equal(filePayload, savedBytes);

                // Clean up saved test file
                try { File.Delete(savedPath); } catch { }
            }
            finally
            {
                receiver.Stop();
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }

        [Fact]
        public async Task LocalSendReceiver_RegisterEndpoint_ReturnsLocalDeviceDto()
        {
            int testPort = 53402;
            using var discovery = new LocalSendDiscoveryService(testPort);
            using var receiver = new LocalSendReceiverService(discovery, testPort);
            receiver.Start();

            try
            {
                using var handler = new SocketsHttpHandler
                {
                    SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = (sender, cert, chain, errs) => true
                    }
                };
                using var client = new HttpClient(handler);

                var peerPayload = new DeviceDto
                {
                    Alias = "Peer Device",
                    Version = "2.0",
                    DeviceModel = "Test Phone",
                    DeviceType = "mobile",
                    Fingerprint = "peer_test_fingerprint_123",
                    Port = 53317,
                    Protocol = "https",
                    Download = true
                };

                string reqJson = JsonSerializer.Serialize(peerPayload);
                using var content = new StringContent(reqJson, Encoding.UTF8, "application/json");

                // Test HTTPS /register
                string url = $"https://127.0.0.1:{testPort}/api/localsend/v2/register";
                using var response = await client.PostAsync(url, content);
                Assert.True(response.IsSuccessStatusCode);

                string respJson = await response.Content.ReadAsStringAsync();
                var localResp = JsonSerializer.Deserialize<DeviceDto>(respJson);
                Assert.NotNull(localResp);
                Assert.Equal(discovery.LocalDevice.Fingerprint, localResp.Fingerprint);
                Assert.Equal(discovery.LocalDevice.Alias, localResp.Alias);

                // Verify peer was registered
                Assert.Contains(discovery.DiscoveredDevices, d => d.Fingerprint == "peer_test_fingerprint_123");
            }
            finally
            {
                receiver.Stop();
            }
        }

        [Fact]
        public async Task LocalSendReceiver_KeepAlive_HandlesMultipleRequestsOnSingleConnection()
        {
            int testPort = 53403;
            using var discovery = new LocalSendDiscoveryService(testPort);
            using var receiver = new LocalSendReceiverService(discovery, testPort);
            receiver.Start();

            try
            {
                using var handler = new SocketsHttpHandler
                {
                    SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = (sender, cert, chain, errs) => true
                    }
                };
                using var client = new HttpClient(handler);

                // Request 1: GET /info
                using var resp1 = await client.GetAsync($"https://127.0.0.1:{testPort}/api/localsend/v2/info");
                Assert.True(resp1.IsSuccessStatusCode);

                // Request 2: GET /info on same client (Keep-Alive)
                using var resp2 = await client.GetAsync($"https://127.0.0.1:{testPort}/api/localsend/v2/info");
                Assert.True(resp2.IsSuccessStatusCode);

                // Request 3: POST /register on same client
                var payload = new DeviceDto { Alias = "Peer 2", Fingerprint = "fp_keepalive" };
                using var postContent = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using var resp3 = await client.PostAsync($"https://127.0.0.1:{testPort}/api/localsend/v2/register", postContent);
                Assert.True(resp3.IsSuccessStatusCode);
            }
            finally
            {
                receiver.Stop();
            }
        }

        [Fact]
        public async Task LocalSendReceiver_PrepareDownloadAndDownload_StreamsFileCorrectly()
        {
            int testPort = 53404;
            string tempDir = Path.Combine(Path.GetTempPath(), "DI_Download_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            string sampleFile = Path.Combine(tempDir, "shared.txt");
            byte[] filePayload = Encoding.UTF8.GetBytes("Hello LocalSend Protocol v2.2 from DynamicIsland!");
            await File.WriteAllBytesAsync(sampleFile, filePayload);

            using var discovery = new LocalSendDiscoveryService(testPort);
            using var receiver = new LocalSendReceiverService(discovery, testPort);
            receiver.Start();

            try
            {
                string sessId = "session_download_test";
                string fileId = "file_download_1";
                var session = new TransferSession
                {
                    SessionId = sessId,
                    Direction = TransferDirection.Outgoing,
                    Files = new List<TransferFileItem>
                    {
                        new TransferFileItem
                        {
                            Id = fileId,
                            FileName = "shared.txt",
                            Size = filePayload.Length,
                            LocalPath = sampleFile
                        }
                    }
                };

                receiver.RegisterOutgoingSession(session);

                using var handler = new SocketsHttpHandler
                {
                    SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = (sender, cert, chain, errs) => true
                    }
                };
                using var client = new HttpClient(handler);

                // 1. POST /api/localsend/v2/prepare-download
                string prepUrl = $"https://127.0.0.1:{testPort}/api/localsend/v2/prepare-download?sessionId={sessId}";
                using var prepResp = await client.PostAsync(prepUrl, null);
                Assert.True(prepResp.IsSuccessStatusCode);
                string prepJson = await prepResp.Content.ReadAsStringAsync();
                var prepDto = JsonSerializer.Deserialize<PrepareDownloadResponseDto>(prepJson);
                Assert.NotNull(prepDto);
                Assert.Equal(sessId, prepDto.SessionId);
                Assert.True(prepDto.Files.ContainsKey(fileId));

                // 2. GET /api/localsend/v2/download
                string dlUrl = $"https://127.0.0.1:{testPort}/api/localsend/v2/download?sessionId={sessId}&fileId={fileId}";
                using var dlResp = await client.GetAsync(dlUrl);
                Assert.True(dlResp.IsSuccessStatusCode);
                byte[] downloadedBytes = await dlResp.Content.ReadAsByteArrayAsync();
                Assert.Equal(filePayload, downloadedBytes);
            }
            finally
            {
                receiver.Stop();
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }

        [Fact]
        public void LocalSendSecurity_CertificateHasSubjectAlternativeNames()
        {
            var cert = LocalSendSecurity.Certificate;
            Assert.NotNull(cert);

            // Verify SAN extension (OID 2.5.29.17)
            bool hasSan = false;
            foreach (var ext in cert.Extensions)
            {
                if (ext.Oid?.Value == "2.5.29.17")
                {
                    hasSan = true;
                    string rawData = ext.Format(true);
                    Assert.Contains("localhost", rawData, StringComparison.OrdinalIgnoreCase);
                    break;
                }
            }

            Assert.True(hasSan, "Certificate must have Subject Alternative Names extension (2.5.29.17).");
        }
    }
}
