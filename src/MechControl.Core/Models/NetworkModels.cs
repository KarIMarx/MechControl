namespace MechControl.Core.Models;

/// <summary>
/// 网络接口明细信息（供 DataGrid 与适配器选择器绑定）。
/// </summary>
public sealed class NetworkAdapterInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string InterfaceTypeLabel { get; set; } = string.Empty;
    public bool IsUp { get; set; }
    public bool IsVirtualOrTun { get; set; }
    public double SpeedMbps { get; set; }
    public string Ipv4Address { get; set; } = "--";
    public string GatewayAddress { get; set; } = "--";
    public string DnsSummary { get; set; } = "--";
    public string MacAddress { get; set; } = "--";
    public double DownloadBytesPerSec { get; set; }
    public double UploadBytesPerSec { get; set; }
    public long TotalReceivedBytes { get; set; }
    public long TotalSentBytes { get; set; }

    public string StatusText => IsUp ? "已连接" : "未连接";
    public string CategoryText => IsVirtualOrTun ? "虚拟/TUN" : "物理";
    public string SpeedDisplay => IsUp && SpeedMbps > 0
        ? (SpeedMbps >= 1000 ? $"{SpeedMbps / 1000.0:0.##} Gbps" : $"{SpeedMbps:F0} Mbps")
        : "--";
    public string DownloadDisplay => IsUp ? NetworkFormatHelper.FormatSpeed(DownloadBytesPerSec) : "--";
    public string UploadDisplay => IsUp ? NetworkFormatHelper.FormatSpeed(UploadBytesPerSec) : "--";
    public string TotalTrafficDisplay => $"↓ {NetworkFormatHelper.FormatBytes(TotalReceivedBytes)} / ↑ {NetworkFormatHelper.FormatBytes(TotalSentBytes)}";
}

/// <summary>
/// 单次网络监控遥测快照。
/// </summary>
public sealed class NetworkSnapshot
{
    public const string PhysicalAllAdapterId = "__physical_all__";
    public const string AllAdaptersId = "__all__";

    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string SelectedAdapterId { get; set; } = PhysicalAllAdapterId;
    public string ActiveAdapterName { get; set; } = "物理网卡合计";
    public double ActiveLinkSpeedMbps { get; set; }
    public string ActiveIpv4 { get; set; } = "--";
    public string ActiveGateway { get; set; } = "--";
    public string ActiveMac { get; set; } = "--";

    public double DownloadBytesPerSec { get; set; }
    public double UploadBytesPerSec { get; set; }
    public double PeakDownloadBytesPerSec { get; set; }
    public double PeakUploadBytesPerSec { get; set; }
    public long SessionReceivedBytes { get; set; }
    public long SessionSentBytes { get; set; }
    public long TotalReceivedBytes { get; set; }
    public long TotalSentBytes { get; set; }

    public int ActiveTcpConnections { get; set; }
    public int ActiveUdpListeners { get; set; }
    public bool UsedVirtualFallback { get; set; }

    public List<NetworkAdapterInfo> Adapters { get; set; } = new();
}

/// <summary>
/// 网络速率、字节量格式化与虚拟/TUN 适配器过滤工具。
/// </summary>
public static class NetworkFormatHelper
{
    private static readonly string[] VirtualKeywords =
    {
        "mihomo", "wintun", "clash", "tap-", "tap ", "tun", "hyper-v",
        "vmware", "virtualbox", "vethernet", "bluetooth", "蓝牙",
        "loopback", "npcap", "tailscale", "zerotier", "wireguard", "meta tunnel"
    };

    public static string FormatSpeed(double bytesPerSec)
    {
        double v = Math.Max(0.0, bytesPerSec);
        if (v < 1024.0) return $"{v:F0} B/s";
        if (v < 1024.0 * 1024.0) return $"{v / 1024.0:F1} KB/s";
        if (v < 1024.0 * 1024.0 * 1024.0) return $"{v / (1024.0 * 1024.0):F2} MB/s";
        return $"{v / (1024.0 * 1024.0 * 1024.0):F2} GB/s";
    }

    public static string FormatSpeedCompact(double bytesPerSec)
    {
        double v = Math.Max(0.0, bytesPerSec);
        if (v < 1.0) return "0";
        if (v < 1024.0) return $"{v:F0} B/s";
        if (v < 1024.0 * 1024.0)
        {
            double kb = v / 1024.0;
            return kb >= 100 ? $"{kb:F0} KB/s" : $"{kb:F0} KB/s";
        }
        double mb = v / (1024.0 * 1024.0);
        return mb >= 100 ? $"{mb:F0} MB/s" : $"{mb:F1} MB/s";
    }

    public static string FormatMbps(double bytesPerSec)
    {
        double mbps = Math.Max(0.0, bytesPerSec) * 8.0 / 1_000_000.0;
        return mbps >= 100 ? $"{mbps:F0} Mbps" : $"{mbps:F2} Mbps";
    }

    public static string FormatBytes(long bytes)
    {
        double v = Math.Max(0L, bytes);
        if (v < 1024.0) return $"{v:F0} B";
        if (v < 1024.0 * 1024.0) return $"{v / 1024.0:F1} KB";
        if (v < 1024.0 * 1024.0 * 1024.0) return $"{v / (1024.0 * 1024.0):F2} MB";
        if (v < 1024.0 * 1024.0 * 1024.0 * 1024.0) return $"{v / (1024.0 * 1024.0 * 1024.0):F2} GB";
        return $"{v / (1024.0 * 1024.0 * 1024.0 * 1024.0):F2} TB";
    }

    /// <summary>
    /// 识别 Loopback、Tunnel、PropVirtual（如 Clash/Mihomo TUN）及常见虚拟网卡，避免与物理网卡流量双计。
    /// </summary>
    public static bool IsVirtualOrTunAdapter(int interfaceTypeInt, string? name, string? description)
    {
        // 1=Unknown, 24=Loopback, 53=PropVirtual(Mihomo/Wintun), 131=Tunnel
        if (interfaceTypeInt is 1 or 24 or 53 or 131) return true;

        string n = (name ?? string.Empty).ToLowerInvariant();
        string d = (description ?? string.Empty).ToLowerInvariant();
        foreach (var kw in VirtualKeywords)
        {
            if (n.Contains(kw, StringComparison.Ordinal) || d.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public static string DescribeInterfaceType(int interfaceTypeInt, bool isVirtualOrTun)
    {
        if (isVirtualOrTun) return "虚拟/TUN";
        return interfaceTypeInt switch
        {
            6 => "以太网",
            71 => "Wi-Fi",
            62 or 69 => "光纤以太网",
            _ => "网络接口"
        };
    }
}
