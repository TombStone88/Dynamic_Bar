using System;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Security, certificate management, and path-traversal prevention for LocalSend transfers.
    /// </summary>
    public static class LocalSendSecurity
    {
        private static readonly Lazy<X509Certificate2> _cachedCertificate = new(CreateSelfSignedCertificate);
        private static readonly Lazy<string> _cachedFingerprint = new(() =>
            Convert.ToHexString(SHA256.HashData(_cachedCertificate.Value.RawData)).ToLowerInvariant());

        /// <summary>
        /// Gets the self-signed X.509 certificate used for HTTPS communication.
        /// </summary>
        public static X509Certificate2 Certificate => _cachedCertificate.Value;

        /// <summary>
        /// Gets the SHA-256 fingerprint of the self-signed certificate in lowercase hex.
        /// </summary>
        public static string Fingerprint => _cachedFingerprint.Value;

        /// <summary>
        /// The safe download folder for incoming files: %USERPROFILE%\Downloads\DynamicIsland
        /// </summary>
        public static string DownloadDirectory
        {
            get
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string downloads = Path.Combine(userProfile, "Downloads", "DynamicIsland");
                if (!Directory.Exists(downloads))
                {
                    try
                    {
                        Directory.CreateDirectory(downloads);
                    }
                    catch
                    {
                        // Fallback to local app data if Downloads is restricted
                        downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "Downloads");
                        Directory.CreateDirectory(downloads);
                    }
                }
                return downloads;
            }
        }

        /// <summary>
        /// Sanitizes an untrusted filename, stripping path components, illegal characters, and directory traversal.
        /// </summary>
        public static string SanitizeFileName(string rawFileName)
        {
            if (string.IsNullOrWhiteSpace(rawFileName))
                return $"file_{DateTime.UtcNow:yyyyMMdd_HHmmss}";

            // 1. Strip path segments (handles both Windows and Unix slashes)
            string cleaned = rawFileName.Replace('\\', '/');
            cleaned = Path.GetFileName(cleaned);

            // 2. Strip illegal filename characters
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                cleaned = cleaned.Replace(c.ToString(), string.Empty);
            }

            // 3. Remove leading dots or spaces
            cleaned = cleaned.TrimStart('.', ' ', '\t');

            if (string.IsNullOrWhiteSpace(cleaned))
                return $"file_{DateTime.UtcNow:yyyyMMdd_HHmmss}";

            return cleaned;
        }

        /// <summary>
        /// Returns a safe absolute destination path guaranteed to reside inside <paramref name="baseDirectory"/>.
        /// Automatically handles collision renaming (e.g. "photo (1).png").
        /// Throws UnauthorizedAccessException if path traversal is attempted.
        /// </summary>
        public static string GetSafeDestinationPath(string baseDirectory, string rawFileName)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                baseDirectory = DownloadDirectory;

            string safeName = SanitizeFileName(rawFileName);
            string fullBase = Path.GetFullPath(baseDirectory);

            if (!Directory.Exists(fullBase))
            {
                Directory.CreateDirectory(fullBase);
            }

            string targetPath = Path.Combine(fullBase, safeName);
            string fullTarget = Path.GetFullPath(targetPath);

            // Path traversal assertion: target must be inside base directory
            if (!fullTarget.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Path traversal detected in incoming filename.");
            }

            // Collision handling: if file exists, append (1), (2), etc.
            if (File.Exists(fullTarget))
            {
                string nameWithoutExt = Path.GetFileNameWithoutExtension(safeName);
                string extension = Path.GetExtension(safeName);

                int counter = 1;
                while (File.Exists(fullTarget))
                {
                    string candidate = $"{nameWithoutExt} ({counter}){extension}";
                    targetPath = Path.Combine(fullBase, candidate);
                    fullTarget = Path.GetFullPath(targetPath);

                    if (!fullTarget.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException("Path traversal detected during collision resolution.");

                    counter++;
                    if (counter > 10000) break; // Defensive guard
                }
            }

            return fullTarget;
        }

        private static X509Certificate2 CreateSelfSignedCertificate()
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=DynamicIsland", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection
                {
                    new Oid("1.3.6.1.5.5.7.3.1"), // Server auth
                    new Oid("1.3.6.1.5.5.7.3.2")  // Client auth
                }, false));

            // Add Subject Alternative Names (SAN) required by Rustls / modern Android TLS verifiers
            var sanBuilder = new SubjectAlternativeNameBuilder();
            sanBuilder.AddDnsName("localhost");
            try
            {
                string hostName = Environment.MachineName;
                if (!string.IsNullOrWhiteSpace(hostName))
                {
                    sanBuilder.AddDnsName(hostName);
                }
            }
            catch { }

            sanBuilder.AddIpAddress(IPAddress.Loopback);
            sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);

            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus == OperationalStatus.Up &&
                        ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    {
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                            {
                                sanBuilder.AddIpAddress(ua.Address);
                            }
                        }
                    }
                }
            }
            catch { }

            req.CertificateExtensions.Add(sanBuilder.Build());

            var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

            // Export to PFX with UserKeySet so Windows SChannel can access the private key
            byte[] pfx = cert.Export(X509ContentType.Pfx, string.Empty);
            return new X509Certificate2(pfx, string.Empty, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
        }
    }
}
