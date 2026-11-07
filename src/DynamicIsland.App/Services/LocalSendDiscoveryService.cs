using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Models;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Handles LocalSend v2.2 peer discovery via UDP Multicast (224.0.0.167:53317)
    /// and mobile hotspot gateway fallback.
    /// </summary>
    public class LocalSendDiscoveryService : IDisposable
    {
        public const string MulticastGroupAddress = "224.0.0.167";
        public const int DefaultPort = 53317;

        private readonly ConcurrentDictionary<string, DeviceDto> _devices = new(StringComparer.OrdinalIgnoreCase);
        private readonly HttpClient _httpClient;
        private CancellationTokenSource? _cts;
        private UdpClient? _listenerClient;
        private UdpClient? _broadcastClient;
        private Task? _listeningTask;
        private Task? _periodicBroadcastTask;
        private bool _disposed;

        public event Action<DeviceDto>? DeviceDiscovered;
        public event Action<DeviceDto>? DeviceLost;
        public event Action? DevicesChanged;

        public IReadOnlyList<DeviceDto> DiscoveredDevices => _devices.Values.ToList();

        public DeviceDto LocalDevice { get; }

        public LocalSendDiscoveryService(int localPort = DefaultPort)
        {
            LocalDevice = new DeviceDto
            {
                Alias = $"{Environment.MachineName} (Dynamic Island)",
                Version = "2.0",
                DeviceModel = "Windows PC",
                DeviceType = "desktop",
                Fingerprint = LocalSendSecurity.Fingerprint,
                Port = localPort,
                Protocol = "https",
                Download = true,
                Announcement = true,
                Announce = true
            };

            var handler = new SocketsHttpHandler
            {
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (sender, cert, chain, errors) => true,
                    ClientCertificates = new System.Security.Cryptography.X509Certificates.X509CertificateCollection { LocalSendSecurity.Certificate },
                    LocalCertificateSelectionCallback = (sender, targetHost, localCertificates, remoteCertificate, acceptableIssuers) => LocalSendSecurity.Certificate,
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
                },
                ConnectTimeout = TimeSpan.FromSeconds(3)
            };

            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(3)
            };
        }

        public void Start()
        {
            if (_cts != null && !_cts.IsCancellationRequested) return;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            try
            {
                _listenerClient = new UdpClient();
                _listenerClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listenerClient.Client.Bind(new IPEndPoint(IPAddress.Any, DefaultPort));

                var multicastGroup = IPAddress.Parse(MulticastGroupAddress);
                var activeIps = GetActiveMulticastAddresses();
                foreach (var localIp in activeIps)
                {
                    try
                    {
                        _listenerClient.JoinMulticastGroup(multicastGroup, localIp);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Failed to join multicast on {localIp}: {ex.Message}");
                    }
                }

                // Also join default if active list was empty
                if (activeIps.Count == 0)
                {
                    _listenerClient.JoinMulticastGroup(multicastGroup);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"LocalSend UDP listener setup failed: {ex.Message}");
            }

            try
            {
                _broadcastClient = new UdpClient { EnableBroadcast = true };
                _broadcastClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"LocalSend UDP broadcaster setup failed: {ex.Message}");
            }

            _listeningTask = Task.Run(() => ListenLoopAsync(token), token);
            _periodicBroadcastTask = Task.Run(() => BroadcastAndProbeLoopAsync(token), token);
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _listenerClient?.Close();
                _broadcastClient?.Close();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }

        /// <summary>
        /// Explicitly triggers an immediate broadcast and hotspot gateway probe.
        /// </summary>
        public async Task RefreshAsync()
        {
            await BroadcastAnnouncementAsync();
            await ProbeHotspotGatewaysAsync();
        }

        /// <summary>
        /// Manually registers or updates a device (e.g. from an incoming HTTP registration).
        /// </summary>
        public void RegisterDevice(DeviceDto device, string remoteIp)
        {
            if (string.IsNullOrWhiteSpace(device.Fingerprint) ||
                string.Equals(device.Fingerprint, LocalDevice.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return; // Ignore self
            }

            device.IpAddress = remoteIp;
            device.LastSeen = DateTime.UtcNow;

            string key = !string.IsNullOrWhiteSpace(device.Fingerprint) ? device.Fingerprint : remoteIp;
            bool isNew = !_devices.ContainsKey(key);

            _devices[key] = device;

            if (isNew)
            {
                DeviceDiscovered?.Invoke(device);
            }
            DevicesChanged?.Invoke();
        }

        private async Task ListenLoopAsync(CancellationToken token)
        {
            if (_listenerClient == null) return;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    var receiveResult = await _listenerClient.ReceiveAsync(token);
                    string json = Encoding.UTF8.GetString(receiveResult.Buffer);
                    var device = JsonSerializer.Deserialize<DeviceDto>(json);

                    if (device != null &&
                        !string.Equals(device.Fingerprint, LocalDevice.Fingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        string remoteIp = receiveResult.RemoteEndPoint.Address.ToString();
                        RegisterDevice(device, remoteIp);

                        // If the peer packet is an announcement, reply with HTTP register
                        if (device.Announcement == true || device.Announce == true)
                        {
                            _ = Task.Run(() => SendRegisterHttpAsync(remoteIp, device.Port, device.Protocol), token);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"LocalSend UDP receive error: {ex.Message}");
                    await Task.Delay(500, token);
                }
            }
        }

        private async Task BroadcastAndProbeLoopAsync(CancellationToken token)
        {
            // Immediate initial broadcast & probe
            await BroadcastAnnouncementAsync();
            await ProbeHotspotGatewaysAsync();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(8), token);
                    await BroadcastAnnouncementAsync();
                    await ProbeHotspotGatewaysAsync();
                    PruneStaleDevices();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"LocalSend periodic loop error: {ex.Message}");
                }
            }
        }

        public async Task BroadcastAnnouncementAsync()
        {
            var payload = new DeviceDto
            {
                Alias = LocalDevice.Alias,
                Version = LocalDevice.Version,
                DeviceModel = LocalDevice.DeviceModel,
                DeviceType = LocalDevice.DeviceType,
                Fingerprint = LocalDevice.Fingerprint,
                Port = LocalDevice.Port,
                Protocol = LocalDevice.Protocol,
                Download = LocalDevice.Download,
                Announcement = true
            };

            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            var endpoint = new IPEndPoint(IPAddress.Parse(MulticastGroupAddress), DefaultPort);

            var activeIps = GetActiveMulticastAddresses();
            foreach (var localIp in activeIps)
            {
                try
                {
                    using var sender = new UdpClient(new IPEndPoint(localIp, 0));
                    sender.EnableBroadcast = true;
                    sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, localIp.GetAddressBytes());
                    await sender.SendAsync(bytes, bytes.Length, endpoint);

                    // Also broadcast to subnet broadcast (255.255.255.255:53317) for APs that drop multicast
                    await sender.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, DefaultPort));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"LocalSend broadcast error on {localIp}: {ex.Message}");
                }
            }

            if (_broadcastClient != null)
            {
                try
                {
                    await _broadcastClient.SendAsync(bytes, bytes.Length, endpoint);
                }
                catch { }
            }
        }

        /// <summary>
        /// Probes the default gateway on all active network adapters.
        /// Essential for Android mobile hotspots where UDP multicast is often suppressed.
        /// </summary>
        public async Task ProbeHotspotGatewaysAsync()
        {
            var gateways = GetActiveGatewayAddresses();
            var tasks = new List<Task>();
            foreach (var gw in gateways)
            {
                string ip = gw.ToString();
                tasks.Add(Task.Run(async () =>
                {
                    // Primary: Direct mutual /register over HTTPS with mTLS
                    bool registered = await SendRegisterHttpAsync(ip, DefaultPort, "https");
                    if (!registered)
                    {
                        // Fallback: /register over HTTP
                        registered = await SendRegisterHttpAsync(ip, DefaultPort, "http");
                    }

                    // Secondary fallback: Probe /info
                    if (!registered)
                    {
                        await ProbePeerAsync(ip, DefaultPort, "https");
                        await ProbePeerAsync(ip, DefaultPort, "http");
                    }
                }));
            }
            if (tasks.Count > 0)
            {
                await Task.WhenAll(tasks);
            }
        }

        private async Task ProbePeerAsync(string ip, int port, string scheme)
        {
            try
            {
                string infoUrl = $"{scheme}://{ip}:{port}/api/localsend/v2/info?fingerprint={Uri.EscapeDataString(LocalDevice.Fingerprint)}";
                using var response = await _httpClient.GetAsync(infoUrl);
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync();
                    var peer = JsonSerializer.Deserialize<DeviceDto>(json);
                    if (peer != null && !string.Equals(peer.Fingerprint, LocalDevice.Fingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        peer.Protocol = scheme;
                        peer.Port = port;
                        RegisterDevice(peer, ip);

                        // Also send our registration to peer
                        await SendRegisterHttpAsync(ip, port, scheme);
                    }
                }
            }
            catch
            {
                // Gateway probe ignored if unreachable
            }
        }

        public async Task<bool> SendRegisterHttpAsync(string remoteIp, int port, string protocol)
        {
            try
            {
                string scheme = string.Equals(protocol, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "https";
                string registerUrl = $"{scheme}://{remoteIp}:{port}/api/localsend/v2/register";

                var payload = new DeviceDto
                {
                    Alias = LocalDevice.Alias,
                    Version = LocalDevice.Version,
                    DeviceModel = LocalDevice.DeviceModel,
                    DeviceType = LocalDevice.DeviceType,
                    Fingerprint = LocalDevice.Fingerprint,
                    Port = LocalDevice.Port,
                    Protocol = LocalDevice.Protocol,
                    Download = LocalDevice.Download,
                    Announcement = false
                };

                string json = JsonSerializer.Serialize(payload);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await _httpClient.PostAsync(registerUrl, content);

                if (response.IsSuccessStatusCode)
                {
                    string respJson = await response.Content.ReadAsStringAsync();
                    if (!string.IsNullOrWhiteSpace(respJson) && respJson.Length > 2)
                    {
                        var peer = JsonSerializer.Deserialize<DeviceDto>(respJson);
                        if (peer != null && !string.IsNullOrWhiteSpace(peer.Alias) &&
                            !string.Equals(peer.Fingerprint, LocalDevice.Fingerprint, StringComparison.OrdinalIgnoreCase))
                        {
                            peer.Protocol = scheme;
                            peer.Port = port;
                            RegisterDevice(peer, remoteIp);
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"LocalSend register HTTP to {remoteIp} failed: {ex.Message}");
            }
            return false;
        }

        private static List<IPAddress> GetActiveMulticastAddresses()
        {
            var list = new List<IPAddress>();
            try
            {
                var interfaces = NetworkInterface.GetAllNetworkInterfaces();
                var preferred = interfaces
                    .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                                 ni.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                 !ni.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                                 !ni.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                                 !ni.Description.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
                                 !ni.Description.Contains("vEthernet", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(ni => ni.GetIPProperties().GatewayAddresses.Count(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                    .ToList();

                foreach (var ni in preferred)
                {
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        {
                            list.Add(ua.Address);
                        }
                    }
                }

                if (list.Count == 0)
                {
                    foreach (var ni in interfaces.Where(ni => ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                    {
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                            {
                                list.Add(ua.Address);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to get active multicast addresses: {ex.Message}");
            }
            return list;
        }

        private static List<IPAddress> GetActiveGatewayAddresses()
        {
            var list = new List<IPAddress>();
            try
            {
                var interfaces = NetworkInterface.GetAllNetworkInterfaces();
                foreach (var ni in interfaces)
                {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    var props = ni.GetIPProperties();
                    foreach (var gw in props.GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(gw.Address) &&
                            !gw.Address.Equals(IPAddress.Any))
                        {
                            list.Add(gw.Address);
                        }
                    }
                }
            }
            catch
            {
                // Ignore network query failures
            }
            return list;
        }

        private void PruneStaleDevices()
        {
            var threshold = DateTime.UtcNow.AddSeconds(-45);
            var staleKeys = _devices
                .Where(kvp => kvp.Value.LastSeen < threshold)
                .Select(kvp => kvp.Key)
                .ToList();

            bool removedAny = false;
            foreach (var key in staleKeys)
            {
                if (_devices.TryRemove(key, out var removedDevice))
                {
                    DeviceLost?.Invoke(removedDevice);
                    removedAny = true;
                }
            }

            if (removedAny)
            {
                DevicesChanged?.Invoke();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Stop();
            _httpClient.Dispose();
        }
    }
}
