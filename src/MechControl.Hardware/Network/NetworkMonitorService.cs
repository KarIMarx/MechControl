using System.Net.NetworkInformation;
using System.Net.Sockets;
using MechControl.Core.Models;

namespace MechControl.Hardware.Network;

/// <summary>
/// 纯托管实时网络遥测服务（无 WMI 轮询，单次采集 &lt; 2ms）。
/// 默认仅汇总物理网卡流量，自动过滤 Mihomo/Wintun/Loopback 等虚拟接口以避免双倍计数。
/// </summary>
public sealed class NetworkMonitorService
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (long Rx, long Tx, DateTime Utc)> _prevCounters = new(StringComparer.Ordinal);
    private string _lastSelectedId = NetworkSnapshot.PhysicalAllAdapterId;
    private long _sessionRxBytes;
    private long _sessionTxBytes;
    private double _peakDownBps;
    private double _peakUpBps;
    private bool _hasBaseline;

    public void ResetSessionCounters()
    {
        lock (_lock)
        {
            _sessionRxBytes = 0;
            _sessionTxBytes = 0;
            _peakDownBps = 0;
            _peakUpBps = 0;
        }
    }

    public NetworkSnapshot Sample(string? selectedAdapterId)
    {
        string targetId = string.IsNullOrWhiteSpace(selectedAdapterId)
            ? NetworkSnapshot.PhysicalAllAdapterId
            : selectedAdapterId;

        DateTime nowUtc = DateTime.UtcNow;
        var adapters = new List<NetworkAdapterInfo>();
        var rawDeltas = new Dictionary<string, (long RxDelta, long TxDelta)>(StringComparer.Ordinal);

        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return new NetworkSnapshot { SelectedAdapterId = targetId, Timestamp = DateTime.Now };
        }

        foreach (var ni in interfaces)
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            int typeInt = (int)ni.NetworkInterfaceType;
            bool isVirtual = NetworkFormatHelper.IsVirtualOrTunAdapter(typeInt, ni.Name, ni.Description);
            bool isUp = ni.OperationalStatus == OperationalStatus.Up;

            long rxBytes = 0;
            long txBytes = 0;
            try
            {
                var stats = ni.GetIPStatistics();
                rxBytes = Math.Max(0L, stats.BytesReceived);
                txBytes = Math.Max(0L, stats.BytesSent);
            }
            catch { }

            double downBps = 0;
            double upBps = 0;
            long rxDelta = 0;
            long txDelta = 0;

            lock (_lock)
            {
                if (_prevCounters.TryGetValue(ni.Id, out var prev))
                {
                    double dt = (nowUtc - prev.Utc).TotalSeconds;
                    if (dt >= 0.15)
                    {
                        rxDelta = rxBytes >= prev.Rx ? rxBytes - prev.Rx : 0;
                        txDelta = txBytes >= prev.Tx ? txBytes - prev.Tx : 0;
                        downBps = rxDelta / dt;
                        upBps = txDelta / dt;
                        _prevCounters[ni.Id] = (rxBytes, txBytes, nowUtc);
                    }
                }
                else
                {
                    _prevCounters[ni.Id] = (rxBytes, txBytes, nowUtc);
                }
            }

            rawDeltas[ni.Id] = (rxDelta, txDelta);

            string ipv4 = "--";
            string gateway = "--";
            string dns = "--";
            try
            {
                var ipProps = ni.GetIPProperties();
                var v4 = ipProps.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
                if (v4 != null) ipv4 = v4.Address.ToString();

                var gw = ipProps.GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
                if (gw != null) gateway = gw.Address.ToString();

                var dnsList = ipProps.DnsAddresses
                    .Where(d => d.AddressFamily == AddressFamily.InterNetwork)
                    .Take(2)
                    .Select(d => d.ToString())
                    .ToList();
                if (dnsList.Count > 0) dns = string.Join(", ", dnsList);
            }
            catch { }

            string mac = FormatMac(ni);
            double speedMbps = ni.Speed > 0 ? ni.Speed / 1_000_000.0 : 0;

            adapters.Add(new NetworkAdapterInfo
            {
                Id = ni.Id,
                Name = ni.Name,
                Description = ni.Description,
                InterfaceTypeLabel = NetworkFormatHelper.DescribeInterfaceType(typeInt, isVirtual),
                IsUp = isUp,
                IsVirtualOrTun = isVirtual,
                SpeedMbps = speedMbps,
                Ipv4Address = ipv4,
                GatewayAddress = gateway,
                DnsSummary = dns,
                MacAddress = mac,
                DownloadBytesPerSec = downBps,
                UploadBytesPerSec = upBps,
                TotalReceivedBytes = rxBytes,
                TotalSentBytes = txBytes
            });
        }

        // 排序：已连接优先 -> 物理网卡优先 -> 速率降序 -> 名称升序
        adapters = adapters
            .OrderByDescending(a => a.IsUp)
            .ThenBy(a => a.IsVirtualOrTun)
            .ThenByDescending(a => a.DownloadBytesPerSec + a.UploadBytesPerSec)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // 根据选择目标聚合当前监控速率与累计流量
        bool usedVirtualFallback = false;
        List<NetworkAdapterInfo> selectedGroup;
        string activeName;

        if (targetId == NetworkSnapshot.PhysicalAllAdapterId)
        {
            selectedGroup = adapters.Where(a => a.IsUp && !a.IsVirtualOrTun).ToList();
            if (selectedGroup.Count == 0)
            {
                selectedGroup = adapters.Where(a => a.IsUp).ToList();
                usedVirtualFallback = selectedGroup.Count > 0;
            }
            activeName = usedVirtualFallback ? "活动接口合计（无物理在线）" : "物理网卡合计";
        }
        else if (targetId == NetworkSnapshot.AllAdaptersId)
        {
            selectedGroup = adapters.Where(a => a.IsUp).ToList();
            activeName = "全部活动网卡";
        }
        else
        {
            var exact = adapters.FirstOrDefault(a => a.Id == targetId);
            if (exact != null)
            {
                selectedGroup = new List<NetworkAdapterInfo> { exact };
                activeName = exact.Name;
            }
            else
            {
                selectedGroup = adapters.Where(a => a.IsUp && !a.IsVirtualOrTun).ToList();
                activeName = "物理网卡合计";
                targetId = NetworkSnapshot.PhysicalAllAdapterId;
            }
        }

        double downSum = selectedGroup.Sum(a => a.DownloadBytesPerSec);
        double upSum = selectedGroup.Sum(a => a.UploadBytesPerSec);
        long totalRx = selectedGroup.Sum(a => a.TotalReceivedBytes);
        long totalTx = selectedGroup.Sum(a => a.TotalSentBytes);

        long deltaRxSum = 0;
        long deltaTxSum = 0;
        foreach (var a in selectedGroup)
        {
            if (rawDeltas.TryGetValue(a.Id, out var d))
            {
                deltaRxSum += d.RxDelta;
                deltaTxSum += d.TxDelta;
            }
        }

        long sessionRx;
        long sessionTx;
        double peakDown;
        double peakUp;
        lock (_lock)
        {
            if (!string.Equals(_lastSelectedId, targetId, StringComparison.Ordinal))
            {
                _lastSelectedId = targetId;
                _sessionRxBytes = 0;
                _sessionTxBytes = 0;
                _peakDownBps = 0;
                _peakUpBps = 0;
            }
            else if (_hasBaseline)
            {
                _sessionRxBytes += deltaRxSum;
                _sessionTxBytes += deltaTxSum;
                if (downSum > _peakDownBps) _peakDownBps = downSum;
                if (upSum > _peakUpBps) _peakUpBps = upSum;
            }
            _hasBaseline = true;
            sessionRx = _sessionRxBytes;
            sessionTx = _sessionTxBytes;
            peakDown = _peakDownBps;
            peakUp = _peakUpBps;
        }

        var primaryAdapter = selectedGroup.OrderByDescending(a => a.DownloadBytesPerSec + a.UploadBytesPerSec)
            .ThenByDescending(a => a.SpeedMbps)
            .FirstOrDefault();

        int tcpCount = 0;
        int udpCount = 0;
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            tcpCount = props.GetActiveTcpConnections().Length;
            udpCount = props.GetActiveUdpListeners().Length;
        }
        catch { }

        return new NetworkSnapshot
        {
            Timestamp = DateTime.Now,
            SelectedAdapterId = targetId,
            ActiveAdapterName = activeName,
            ActiveLinkSpeedMbps = primaryAdapter?.SpeedMbps ?? 0,
            ActiveIpv4 = primaryAdapter?.Ipv4Address ?? "--",
            ActiveGateway = primaryAdapter?.GatewayAddress ?? "--",
            ActiveMac = primaryAdapter?.MacAddress ?? "--",
            DownloadBytesPerSec = downSum,
            UploadBytesPerSec = upSum,
            PeakDownloadBytesPerSec = peakDown,
            PeakUploadBytesPerSec = peakUp,
            SessionReceivedBytes = sessionRx,
            SessionSentBytes = sessionTx,
            TotalReceivedBytes = totalRx,
            TotalSentBytes = totalTx,
            ActiveTcpConnections = tcpCount,
            ActiveUdpListeners = udpCount,
            UsedVirtualFallback = usedVirtualFallback,
            Adapters = adapters
        };
    }

    private static string FormatMac(NetworkInterface ni)
    {
        try
        {
            var bytes = ni.GetPhysicalAddress().GetAddressBytes();
            if (bytes.Length == 0) return "--";
            return string.Join("-", bytes.Select(b => b.ToString("X2")));
        }
        catch
        {
            return "--";
        }
    }
}
