using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace DynamicIsland.App.Models
{
    /// <summary>
    /// LocalSend Protocol v2.2 Device DTO.
    /// Represents a peer or local device announcement / registration payload.
    /// </summary>
    public class DeviceDto
    {
        [JsonPropertyName("alias")]
        public string Alias { get; set; } = "Dynamic Island";

        [JsonPropertyName("version")]
        public string Version { get; set; } = "2.0";

        [JsonPropertyName("deviceModel")]
        public string? DeviceModel { get; set; } = "Windows PC";

        [JsonPropertyName("deviceType")]
        public string? DeviceType { get; set; } = "desktop";

        [JsonPropertyName("fingerprint")]
        public string Fingerprint { get; set; } = string.Empty;

        [JsonPropertyName("port")]
        public int Port { get; set; } = 53317;

        [JsonPropertyName("protocol")]
        public string Protocol { get; set; } = "https";

        [JsonPropertyName("download")]
        public bool Download { get; set; } = true;

        [JsonPropertyName("announcement")]
        public bool? Announcement { get; set; }

        [JsonPropertyName("announce")]
        public bool? Announce { get; set; }

        // Local tracking metadata (ignored in protocol JSON)
        [JsonIgnore]
        public string IpAddress { get; set; } = string.Empty;

        [JsonIgnore]
        public DateTime LastSeen { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public string DisplayTitle => string.IsNullOrWhiteSpace(DeviceModel) ? Alias : $"{Alias} ({DeviceModel})";

        [JsonIgnore]
        public bool IsMobile => string.Equals(DeviceType, "mobile", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// File metadata DTO in LocalSend v2.2.
    /// </summary>
    public class FileDto
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("fileName")]
        public string FileName { get; set; } = string.Empty;

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("fileType")]
        public string? FileType { get; set; }

        [JsonPropertyName("sha256")]
        public string? Sha256 { get; set; }

        [JsonPropertyName("preview")]
        public string? Preview { get; set; }

        [JsonPropertyName("token")]
        public string? Token { get; set; }
    }

    /// <summary>
    /// Request payload for POST /api/localsend/v2/prepare-upload.
    /// </summary>
    public class PrepareUploadRequestDto
    {
        [JsonPropertyName("info")]
        public DeviceDto Info { get; set; } = new();

        [JsonPropertyName("files")]
        public Dictionary<string, FileDto> Files { get; set; } = new();
    }

    /// <summary>
    /// Response payload for POST /api/localsend/v2/prepare-upload.
    /// </summary>
    public class PrepareUploadResponseDto
    {
        [JsonPropertyName("sessionId")]
        public string SessionId { get; set; } = string.Empty;

        [JsonPropertyName("files")]
        public Dictionary<string, string> Files { get; set; } = new();
    }

    /// <summary>
    /// Response payload for POST /api/localsend/v2/prepare-download.
    /// </summary>
    public class PrepareDownloadResponseDto
    {
        [JsonPropertyName("info")]
        public DeviceDto Info { get; set; } = new();

        [JsonPropertyName("sessionId")]
        public string SessionId { get; set; } = string.Empty;

        [JsonPropertyName("files")]
        public Dictionary<string, FileDto> Files { get; set; } = new();
    }

    public enum TransferDirection
    {
        Outgoing,
        Incoming
    }

    public enum TransferStatus
    {
        Idle,
        DropTarget,
        SelectingDevice,
        WaitingForApproval,
        Transferring,
        Completed,
        Canceled,
        Failed,
        Rejected
    }

    public class TransferFileItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string FileName { get; set; } = string.Empty;
        public long Size { get; set; }
        public string? FileType { get; set; }
        public string? LocalPath { get; set; }
        public string? Token { get; set; }
        public long TransferredBytes { get; set; }
        public bool IsCompleted { get; set; }
    }

    public class TransferProgress
    {
        public long TotalBytes { get; set; }
        public long TransferredBytes { get; set; }
        public double SpeedBytesPerSecond { get; set; }
        public double Percentage => TotalBytes > 0 ? Math.Clamp((double)TransferredBytes / TotalBytes * 100.0, 0.0, 100.0) : 0.0;
        public string CurrentFileName { get; set; } = string.Empty;
        public int CurrentFileIndex { get; set; }
        public int TotalFiles { get; set; }

        public string FormattedSpeed
        {
            get
            {
                if (SpeedBytesPerSecond >= 1024 * 1024)
                    return $"{SpeedBytesPerSecond / (1024.0 * 1024.0):F1} MB/s";
                if (SpeedBytesPerSecond >= 1024)
                    return $"{SpeedBytesPerSecond / 1024.0:F0} KB/s";
                return $"{SpeedBytesPerSecond:F0} B/s";
            }
        }

        public string FormattedProgress
        {
            get
            {
                string curr = FormatSize(TransferredBytes);
                string total = FormatSize(TotalBytes);
                return $"{curr} / {total}";
            }
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L)
                return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
            if (bytes >= 1024L * 1024L)
                return $"{bytes / (1024.0 * 1024.0):F1} MB";
            if (bytes >= 1024L)
                return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }
    }

    public class TransferSession
    {
        public string SessionId { get; set; } = Guid.NewGuid().ToString("N");
        public TransferDirection Direction { get; set; }
        public DeviceDto Peer { get; set; } = new();
        public List<TransferFileItem> Files { get; set; } = new();
        public long TotalBytes { get; set; }
        public long TransferredBytes { get; set; }
        public double SpeedBytesPerSecond { get; set; }
        public TransferStatus Status { get; set; } = TransferStatus.Idle;
        public string? ErrorMessage { get; set; }
        public string? CurrentFileName { get; set; }

        public TaskCompletionSource<bool>? ApprovalTcs { get; set; }
        public CancellationTokenSource? CancellationTokenSource { get; set; }

        public double Percentage => TotalBytes > 0 ? Math.Clamp((double)TransferredBytes / TotalBytes * 100.0, 0.0, 100.0) : 0.0;
    }
}
