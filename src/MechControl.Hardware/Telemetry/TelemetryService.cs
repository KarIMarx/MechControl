using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MechControl.Core.Models;
using MechControl.Hardware.Display;
using MechControl.Hardware.Ec;
using MechControl.Hardware.Nvidia;
using MechControl.Hardware.Power;
using MechControl.Hardware.SystemControl;

namespace MechControl.Hardware.Telemetry;

/// <summary>
/// 聚合低开销实时硬件遥测采样引擎：
/// - SampleFast()：零 EC WMI 阻塞，&lt;30ms 刷新 CPU/GPU/动态频率/电池并合并缓存的 EC 数据；
/// - SampleEcFans()：仅读取 6 字节双风扇 RPM/Duty（独立后台循环每 2s 调用）；
/// - SampleEcSlow()：读取 EC 版本、实时功耗墙、电池温/循环/容量与 Win 锁（低频或切档后调用）。
/// </summary>
public sealed class TelemetryService : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint Low;
        public uint High;
        public ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESSOR_POWER_INFORMATION
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(int InformationLevel, IntPtr InputBuffer, uint InputBufferLength, IntPtr OutputBuffer, uint OutputBufferLength);

    private readonly NvidiaGpuController _gpu;
    private readonly EcController _ec;
    private readonly DisplayManager _display;
    private readonly WindowsPowerManager _power;
    private readonly object _cacheLock = new();

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevTimes;
    private readonly bool _isAdmin;

    private DateTime _lastDisplayPollUtc = DateTime.MinValue;
    private List<DisplayDeviceInfo> _cachedDisplays = new();

    // EC 风扇缓存（由独立后台循环 SampleEcFans 更新）
    private bool _cachedFanAvailable;
    private int? _cachedCpuFanRpm;
    private int? _cachedGpuFanRpm;
    private int? _cachedCpuFanDuty;
    private int? _cachedGpuFanDuty;

    // EC 低频扩展信息缓存（由独立后台循环 SampleEcSlow 更新）
    private DateTime _lastSlowEcPollUtc = DateTime.MinValue;
    private string _cachedEcVersion = "N/A";
    private int? _cachedCycleCount;
    private double? _cachedBatteryTempC;
    private int? _cachedDesignCapMWh;
    private int? _cachedFullChargeCapMWh;
    private bool? _cachedWinLock;
    private string _cachedLiveEcSummary = "EC 实效：等待采样";

    // NVAPI / 电源方案缓存
    private DateTime _lastNvapiPollUtc = DateTime.MinValue;
    private string _cachedOptimusState = "未知";
    private string _cachedSchemeName = "平衡";
    private int? _cachedGpuTargetTempC;

    // 动态 CPU 频率与封装功耗（RAPL）计数器（后台延迟初始化，避免冷启动阻塞 UI / 首次采样）
    private PerformanceCounter? _cpuPerfCounter;
    private PerformanceCounter? _cpuPowerCounter;
    private int _cpuPerfInitState; // 0=未开始, 1=初始化中, 2=已完成
    private int _baseMaxCpuMhz;

    private PerformanceCounter? _thermalCounter;
    private int _thermalInitState;
    private bool _disposed;

    public TelemetryService(NvidiaGpuController gpu, EcController ec, DisplayManager display, WindowsPowerManager power)
    {
        _gpu = gpu;
        _ec = ec;
        _display = display;
        _power = power;
        _isAdmin = OemTakeoverManager.IsRunningAsAdmin();
        _baseMaxCpuMhz = QueryCpuBaseMaxMhz();
    }

    /// <summary>
    /// 极速采样（零 EC WMI 访问）：适用于 1Hz 主仪表盘刷新。
    /// </summary>
    public TelemetrySnapshot SampleFast(bool includeActiveProcesses = true)
    {
        EnsureCpuPerfCounterInitAsync();

        var snap = new TelemetrySnapshot
        {
            Timestamp = DateTime.Now,
            IsAdmin = _isAdmin,
            IsOnAcPower = PowerEventMonitor.IsOnAcPower(),
            CpuUsagePercent = SampleCpuUsage(),
            CpuFreqMHz = SampleCpuDynamicMhz(),
            CpuPowerW = SampleCpuPowerW()
        };

        // 物理内存占用（Win32 GlobalMemoryStatusEx，<0.01ms）
        try
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
            {
                const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;
                double totalGb = mem.ullTotalPhys / bytesPerGb;
                double usedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / bytesPerGb;
                snap.RamTotalGB = Math.Round(totalGb, 1);
                snap.RamUsedGB = Math.Round(Math.Max(0.0, usedGb), 1);
                snap.RamUsagePercent = (int)Math.Clamp((long)mem.dwMemoryLoad, 0, 100);
            }
        }
        catch { }

        // CPU 温度（管理员走 MSAcpi_ThermalZoneTemperature ~8ms；非管理员走懒加载计数器）
        try
        {
            var (cpuTemp, cpuTempSrc) = SampleCpuTemp();
            snap.CpuTempC = cpuTemp;
            snap.CpuTempSource = cpuTempSrc;
        }
        catch
        {
            snap.CpuTempC = null;
            snap.CpuTempSource = "采样异常";
        }

        // GPU 实时遥测（NVML）
        try
        {
            var gpuMetrics = _gpu.ReadMetrics();
            snap.GpuAvailable = gpuMetrics.Available;
            if (gpuMetrics.Available)
            {
                snap.GpuName = gpuMetrics.Name;
                // 优先采用 NvAPI_GPU_ThermalGetSensors (1/256°C 精度)，失败时保留 NVML 整度读数
                snap.GpuTempC = _gpu.TryReadHighResTemp(out double hiGpuC, out _)
                    ? Math.Round(hiGpuC, 1)
                    : gpuMetrics.TempC;
                snap.GpuPowerW = gpuMetrics.PowerW;
                snap.GpuPowerLimitW = gpuMetrics.PowerLimitW;
                snap.GpuCoreClockMHz = gpuMetrics.CoreClockMHz;
                snap.GpuMemClockMHz = gpuMetrics.MemClockMHz;
                snap.GpuUsagePercent = gpuMetrics.UsagePercent;
                snap.GpuMemoryUsedMB = gpuMetrics.MemoryUsedMB;
                snap.GpuMemoryTotalMB = gpuMetrics.MemoryTotalMB;
                snap.GpuPState = gpuMetrics.PState;
            }
        }
        catch
        {
            snap.GpuAvailable = false;
        }

        if (includeActiveProcesses)
        {
            try
            {
                snap.ActiveGpuProcesses = _gpu.GetActiveProcesses();
            }
            catch { }
        }

        // 低频刷新 NVAPI Optimus 状态、GPU 温控墙与电源方案名（30 秒周期，切档时即时失效刷新）
        if (DateTime.UtcNow - _lastNvapiPollUtc > TimeSpan.FromSeconds(30))
        {
            _lastNvapiPollUtc = DateTime.UtcNow;
            try
            {
                var opt = _gpu.ReadOptimusState();
                var tl = _gpu.ReadThermalLimit();
                string schemeName = _power.TryGetActiveScheme(out _, out string sn) ? sn : "平衡";
                lock (_cacheLock)
                {
                    _cachedOptimusState = opt.Description;
                    _cachedGpuTargetTempC = tl.Available ? tl.CurrentC : null;
                    _cachedSchemeName = schemeName;
                }
            }
            catch { }
        }

        // 电池基础遥测（Win32，无需管理员）
        try
        {
            var ps = SystemInformation.PowerStatus;
            snap.BatteryPercent = (int)Math.Round(Math.Clamp(ps.BatteryLifePercent, 0f, 1f) * 100);
            snap.IsCharging = (ps.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0;
            snap.BatteryLifeRemainingSeconds = ps.BatteryLifeRemaining >= 0 ? ps.BatteryLifeRemaining : null;
        }
        catch { }

        // 低频刷新显示器列表
        if (DateTime.UtcNow - _lastDisplayPollUtc > TimeSpan.FromSeconds(4))
        {
            _lastDisplayPollUtc = DateTime.UtcNow;
            try
            {
                var displays = _display.EnumerateDisplays();
                lock (_cacheLock)
                {
                    _cachedDisplays = displays;
                }
            }
            catch { }
        }

        // 合并缓存的 EC 风扇、慢速 EC、NVAPI 与显示器数据
        lock (_cacheLock)
        {
            snap.NvapiOptimusState = _cachedOptimusState;
            snap.GpuTargetTempC = _cachedGpuTargetTempC;
            snap.ActivePowerSchemeName = _cachedSchemeName;

            snap.FanTelemetryAvailable = _cachedFanAvailable;
            snap.CpuFanRpm = _cachedCpuFanRpm;
            snap.GpuFanRpm = _cachedGpuFanRpm;
            snap.CpuFanDutyPercent = _cachedCpuFanDuty;
            snap.GpuFanDutyPercent = _cachedGpuFanDuty;

            snap.EcVersion = _cachedEcVersion;
            snap.LiveEcPowerSummary = _cachedLiveEcSummary;
            snap.BatteryCycleCount = _cachedCycleCount;
            snap.BatteryTempC = _cachedBatteryTempC;
            snap.BatteryDesignCapacityMWh = _cachedDesignCapMWh;
            snap.BatteryFullChargeCapacityMWh = _cachedFullChargeCapMWh;
            snap.WinKeyLocked = _cachedWinLock;

            snap.Displays = _cachedDisplays;
            snap.ExternalMonitorConnected = _cachedDisplays.Any(d => !d.IsInternalPanel);
        }

        return snap;
    }

    /// <summary>
    /// 独立采样 EC 双风扇 RPM 与 Duty（仅 6 字节 WMI 读）。
    /// </summary>
    public void SampleEcFans()
    {
        if (!_isAdmin || _disposed) return;
        var fan = _ec.ReadFans();
        if (!fan.Available) return;

        lock (_cacheLock)
        {
            _cachedFanAvailable = true;
            _cachedCpuFanRpm = fan.CpuRpmBest;
            _cachedGpuFanRpm = fan.GpuRpmBest;
            _cachedCpuFanDuty = fan.CpuDutyPercent;
            _cachedGpuFanDuty = fan.GpuDutyPercent;
        }
    }

    /// <summary>
    /// 独立采样 EC 慢速扩展数据（版本、功耗墙、电池温/循环/容量、Win 锁）。
    /// </summary>
    public void SampleEcSlow()
    {
        if (!_isAdmin || _disposed) return;
        _lastSlowEcPollUtc = DateTime.UtcNow;

        string? ecVer = _ec.TryReadVersion(out string v) ? v : null;
        var livePwr = _ec.ReadLivePowerLimits();
        var bat = _ec.ReadBattery();
        bool hasWl = _ec.TryReadWinKeyLocked(out bool wl);

        lock (_cacheLock)
        {
            if (ecVer != null) _cachedEcVersion = ecVer;
            _cachedLiveEcSummary = livePwr.Summary;
            _cachedCycleCount = bat.CycleCount;
            _cachedBatteryTempC = bat.TemperatureC;
            _cachedDesignCapMWh = bat.DesignCapacityMWh;
            _cachedFullChargeCapMWh = bat.FullChargeCapacityMWh;
            if (hasWl) _cachedWinLock = wl;
        }
    }

    /// <summary>
    /// 兼容入口（主要用于烟雾测试或单次完整采样）。
    /// </summary>
    public TelemetrySnapshot Sample(bool includeActiveProcesses = true)
    {
        if (_isAdmin)
        {
            SampleEcFans();
            if (DateTime.UtcNow - _lastSlowEcPollUtc > TimeSpan.FromSeconds(30))
            {
                SampleEcSlow();
            }
        }
        return SampleFast(includeActiveProcesses);
    }

    public void InvalidateDisplayCache() => _lastDisplayPollUtc = DateTime.MinValue;
    public void InvalidateNvapiCache() => _lastNvapiPollUtc = DateTime.MinValue;
    public void InvalidateEcSlowCache() => _lastSlowEcPollUtc = DateTime.MinValue;

    private void EnsureCpuPerfCounterInitAsync()
    {
        if (Interlocked.CompareExchange(ref _cpuPerfInitState, 1, 0) != 0) return;
        Task.Run(() =>
        {
            try
            {
                var pc = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
                pc.NextValue(); // 预热第一次采样
                if (_disposed)
                {
                    pc.Dispose();
                    return;
                }
                _cpuPerfCounter = pc;
            }
            catch
            {
                _cpuPerfCounter = null;
            }

            try
            {
                if (!_disposed && PerformanceCounterCategory.Exists("Energy Meter"))
                {
                    var cat = new PerformanceCounterCategory("Energy Meter");
                    string[] names = cat.GetInstanceNames();
                    string? pkg = names.FirstOrDefault(n => string.Equals(n, "RAPL_Package0_PKG", StringComparison.OrdinalIgnoreCase))
                        ?? names.FirstOrDefault(n => n.Contains("PKG", StringComparison.OrdinalIgnoreCase));
                    if (pkg != null)
                    {
                        var pw = new PerformanceCounter("Energy Meter", "Power", pkg, true);
                        pw.NextValue();
                        if (_disposed) pw.Dispose();
                        else _cpuPowerCounter = pw;
                    }
                }
            }
            catch
            {
                _cpuPowerCounter = null;
            }
            finally
            {
                Interlocked.Exchange(ref _cpuPerfInitState, 2);
            }
        });
    }

    private double? SampleCpuPowerW()
    {
        var pw = _cpuPowerCounter;
        if (pw == null) return null;
        try
        {
            float mw = pw.NextValue();
            double watts = mw / 1000.0;
            if (watts >= 0.1 && watts <= 300.0)
            {
                return Math.Round(watts, 1);
            }
        }
        catch { }
        return null;
    }

    private double SampleCpuUsage()
    {
        if (!GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user)) return 0;
        ulong i = idle.ToUInt64();
        ulong k = kernel.ToUInt64();
        ulong u = user.ToUInt64();

        if (!_hasPrevTimes)
        {
            _prevIdle = i; _prevKernel = k; _prevUser = u;
            _hasPrevTimes = true;
            return 0;
        }

        ulong di = i - _prevIdle;
        ulong dt = (k - _prevKernel) + (u - _prevUser);
        _prevIdle = i; _prevKernel = k; _prevUser = u;

        if (dt == 0) return 0;
        return Math.Clamp((dt - di) * 100.0 / dt, 0.0, 100.0);
    }

    private int SampleCpuDynamicMhz()
    {
        var pc = _cpuPerfCounter;
        if (pc != null && _baseMaxCpuMhz > 0)
        {
            try
            {
                float pct = pc.NextValue();
                if (pct > 5f && pct < 400f)
                {
                    return (int)Math.Round(_baseMaxCpuMhz * (pct / 100.0));
                }
            }
            catch { }
        }
        return _baseMaxCpuMhz > 0 ? _baseMaxCpuMhz : QueryCpuBaseMaxMhz();
    }

    private static int QueryCpuBaseMaxMhz()
    {
        int count = Environment.ProcessorCount;
        int structSize = Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>();
        uint bufSize = (uint)(count * structSize);
        IntPtr ptr = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            // InformationLevel 11 = ProcessorInformation（锐龙上返回基准频率，如 2401 MHz）
            if (CallNtPowerInformation(11, IntPtr.Zero, 0, ptr, bufSize) != 0) return 0;
            uint maxMhz = 0;
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<PROCESSOR_POWER_INFORMATION>(ptr + i * structSize);
                if (info.MaxMhz > maxMhz) maxMhz = info.MaxMhz;
                else if (info.CurrentMhz > maxMhz) maxMhz = info.CurrentMhz;
            }
            return (int)maxMhz;
        }
        catch
        {
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private (double? TempC, string Source) SampleCpuTemp()
    {
        // 第一优先级（管理员）：直接通过 \\.\ACPIDriver SMN 0x00059800 读取 AMD 硅片实时温度（<0.5ms，零 WMI、零 ACPI.sys 缓存）
        if (_isAdmin && _ec.TryReadAmdCpuTempC(out double smnTemp))
        {
            return (smnTemp, "AMD-SMN");
        }

        // 第二优先级（回退）：查询 ACPI 热区 WMI（设置 2s 超时避免冷启动期挂起）
        if (_isAdmin)
        {
            try
            {
                var scope = new ManagementScope(@"root\WMI");
                var query = new ObjectQuery("SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
                var options = new System.Management.EnumerationOptions
                {
                    Timeout = TimeSpan.FromSeconds(2),
                    ReturnImmediately = true,
                    Rewindable = false
                };
                using var searcher = new ManagementObjectSearcher(scope, query, options);
                double? ectz = null;
                double? tz01 = null;
                double? first = null;
                foreach (ManagementObject obj in searcher.Get())
                {
                    double tenthsK = Convert.ToDouble(obj["CurrentTemperature"]);
                    double c = tenthsK / 10.0 - 273.15;
                    if (c <= 10 || c >= 120) continue;
                    string inst = obj["InstanceName"]?.ToString() ?? string.Empty;
                    if (inst.Contains("ECTZ", StringComparison.OrdinalIgnoreCase)) ectz = c;
                    else if (inst.Contains("TZ01", StringComparison.OrdinalIgnoreCase)) tz01 = c;
                    first ??= c;
                }

                // 优先选取 TZ01（SSDG 直读 AMD 8940HX 硅片实时 THM_TCON_CUR_TMP，0.125°C 精度）
                // ECTZ 为 EC 0x043E 慢速 1°C 整度均值，仅作为回退
                double? picked = tz01 ?? ectz ?? first;
                if (picked.HasValue)
                {
                    return (Math.Round(picked.Value, 1), tz01.HasValue ? "MSAcpi(TZ01)" : (ectz.HasValue ? "MSAcpi(ECTZ)" : "MSAcpi"));
                }
            }
            catch { }
        }

        if (Interlocked.CompareExchange(ref _thermalInitState, 1, 0) == 0)
        {
            Task.Run(() =>
            {
                try
                {
                    if (PerformanceCounterCategory.Exists("Thermal Zone Information"))
                    {
                        var cat = new PerformanceCounterCategory("Thermal Zone Information");
                        string[] names = cat.GetInstanceNames();
                        string? picked = names.FirstOrDefault(n => n.Contains("TZ01", StringComparison.OrdinalIgnoreCase))
                            ?? names.FirstOrDefault(n => n.Contains("ECTZ", StringComparison.OrdinalIgnoreCase))
                            ?? names.FirstOrDefault(n => n.Contains("TZ00", StringComparison.OrdinalIgnoreCase))
                            ?? names.FirstOrDefault();
                        if (picked != null)
                        {
                            var tc = new PerformanceCounter("Thermal Zone Information", "Temperature", picked, true);
                            tc.NextValue();
                            if (_disposed) tc.Dispose();
                            else _thermalCounter = tc;
                        }
                    }
                }
                catch
                {
                    _thermalCounter = null;
                }
                finally
                {
                    Interlocked.Exchange(ref _thermalInitState, 2);
                }
            });
        }

        var counter = _thermalCounter;
        if (counter != null)
        {
            try
            {
                float kelvin = counter.NextValue();
                if (kelvin > 200 && kelvin < 450)
                {
                    return (Math.Round(kelvin - 273.15, 1), "ThermalZone");
                }
            }
            catch { }
        }

        return (null, "待管理员/ACPI");
    }

    public void Dispose()
    {
        _disposed = true;
        _cpuPerfCounter?.Dispose();
        _cpuPowerCounter?.Dispose();
        _thermalCounter?.Dispose();
    }
}
