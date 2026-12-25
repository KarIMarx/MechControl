namespace MechControl.Core.Models;

/// <summary>
/// 单台显示器的实时枚举信息。
/// </summary>
public sealed class DisplayDeviceInfo
{
    public string DeviceName { get; set; } = string.Empty;
    public string AdapterName { get; set; } = string.Empty;
    public string MonitorHardwareId { get; set; } = string.Empty;
    public string FriendlyName { get; set; } = string.Empty;
    public bool IsInternalPanel { get; set; }
    public bool IsPrimary { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int BitsPerPel { get; set; }
    public int CurrentRefreshRateHz { get; set; }
    public List<int> SupportedRefreshRatesHz { get; set; } = new();

    public string ResolutionText => $"{Width} × {Height}";
    public string BadgeText => IsInternalPanel ? "内置屏 · 核显" : "外接屏 · 独显直连";
}

/// <summary>
/// 活跃占用独显（NVIDIA）的进程项。
/// </summary>
public sealed class GpuProcessInfo
{
    public uint Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public double DedicatedMemoryMB { get; set; }
    public string Source { get; set; } = "NVML";

    public string MemoryDisplay => DedicatedMemoryMB > 0.1 ? $"{DedicatedMemoryMB:F0} MB" : "共享/N/A";
}

/// <summary>
/// 原厂控制中心服务与旧脚本状态快照。
/// </summary>
public sealed class OemServiceStatus
{
    public string GcuBridgeServiceStatus { get; set; } = "未知";
    public string GcuBridgeStartType { get; set; } = "未知";
    public bool GcuServiceProcessRunning { get; set; }
    public int GcuServiceProcessCount { get; set; }
    public string GpuPolicyTaskStatus { get; set; } = "未知";
    public bool IsFullyTakenOver =>
        !string.Equals(GcuBridgeServiceStatus, "Running", StringComparison.OrdinalIgnoreCase) &&
        !GcuServiceProcessRunning;
}

/// <summary>
/// 全局实时遥测快照（1Hz 刷新，供简单模式与详尽模式共享）。
/// </summary>
public sealed class TelemetrySnapshot
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public bool IsAdmin { get; set; }
    public bool IsOnAcPower { get; set; } = true;

    // CPU
    public double CpuUsagePercent { get; set; }
    public int CpuFreqMHz { get; set; }
    public double? CpuTempC { get; set; }
    public double? CpuPowerW { get; set; }
    public string CpuTempSource { get; set; } = "N/A";

    // 物理内存
    public double RamUsedGB { get; set; }
    public double RamTotalGB { get; set; }
    public int RamUsagePercent { get; set; }

    // GPU (NVIDIA RTX 5070 Ti)
    public bool GpuAvailable { get; set; }
    public string GpuName { get; set; } = HardwareCapabilities.DgpuName;
    public double? GpuTempC { get; set; }
    public double? GpuPowerW { get; set; }
    public double? GpuPowerLimitW { get; set; }
    public int? GpuCoreClockMHz { get; set; }
    public int? GpuMemClockMHz { get; set; }
    public int? GpuUsagePercent { get; set; }
    public double? GpuMemoryUsedMB { get; set; }
    public double? GpuMemoryTotalMB { get; set; }
    public string GpuPState { get; set; } = "N/A";
    public string NvapiOptimusState { get; set; } = "未知";
    public List<GpuProcessInfo> ActiveGpuProcesses { get; set; } = new();

    // 双风扇（需管理员权限读取 EC）
    public bool FanTelemetryAvailable { get; set; }
    public int? CpuFanRpm { get; set; }
    public int? GpuFanRpm { get; set; }
    public int? CpuFanDutyPercent { get; set; }
    public int? GpuFanDutyPercent { get; set; }

    // 电池
    public int BatteryPercent { get; set; } = 100;
    public bool IsCharging { get; set; }
    public int? BatteryLifeRemainingSeconds { get; set; }
    public int? BatteryDesignCapacityMWh { get; set; }
    public int? BatteryFullChargeCapacityMWh { get; set; }
    public int? BatteryCycleCount { get; set; }
    public double? BatteryTempC { get; set; }

    public string BatteryHealthText
    {
        get
        {
            if (BatteryDesignCapacityMWh is > 0 && BatteryFullChargeCapacityMWh is > 0)
            {
                double health = Math.Min(100.0, BatteryFullChargeCapacityMWh.Value * 100.0 / BatteryDesignCapacityMWh.Value);
                return $"{health:F1}%";
            }
            return "N/A";
        }
    }

    // 显示器与 EC 信息
    public string EcVersion { get; set; } = "N/A";
    public string LiveEcPowerSummary { get; set; } = "EC 实效：等待采样";
    public int? GpuTargetTempC { get; set; }
    public bool ExternalMonitorConnected { get; set; }
    public List<DisplayDeviceInfo> Displays { get; set; } = new();
    public string ActivePowerSchemeName { get; set; } = "平衡";
    public bool? WinKeyLocked { get; set; }
}
