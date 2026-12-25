using System.Diagnostics;
using MechControl.Core.Models;

namespace MechControl.Hardware.Nvidia;

/// <summary>
/// 聚合 NVML 实时监控、活跃独显进程查询与 NVAPI 差分策略控制（避免重复 SaveSettings 开销）。
/// </summary>
public sealed class NvidiaGpuController : IDisposable
{
    private readonly NvmlInterop _nvml = new();
    private readonly object _writeCacheLock = new();
    private DateTime _lastProcessPollUtc = DateTime.MinValue;
    private List<GpuProcessInfo> _cachedProcesses = new();

    private int? _lastOptimusEffectiveVal; // -1=DriverDefault, 0=iGPU, 1=dGPU
    private int? _lastThermalLimitC;
    private (int Core, int Mem)? _lastClockOffsets;

    public bool IsAvailable => _nvml.EnsureInitialized();
    public string? LastError => _nvml.LastError;

    public NvmlMetrics ReadMetrics() => _nvml.ReadMetrics();

    public bool TryReadHighResTemp(out double coreTempC, out double? hotspotTempC)
        => NvapiInterop.TryReadHighResGpuTemp(out coreTempC, out hotspotTempC);

    public NvapiInterop.OptimusReadout ReadOptimusState() => NvapiInterop.ReadOptimusSettings();

    /// <summary>重置 NVML 与 NVAPI 热传感器连接句柄（睡眠唤醒或驱动恢复后自动重连）。</summary>
    public void ResetNvml()
    {
        _nvml.Reset();
        NvapiInterop.ResetThermalSession();
    }

    /// <summary>清空 NVAPI 写入差分缓存（睡眠/休眠唤醒后强制重新下发）。</summary>
    public void InvalidateWriteCache()
    {
        lock (_writeCacheLock)
        {
            _lastOptimusEffectiveVal = null;
            _lastThermalLimitC = null;
            _lastClockOffsets = null;
        }
    }

    public (bool Ok, string Summary) ApplyOptimusMode(NvidiaOptimusMode mode, bool isOnAcPower)
    {
        int effectiveVal = mode == NvidiaOptimusMode.DriverDefault
            ? -1
            : (mode == NvidiaOptimusMode.ForceDgpu || (mode == NvidiaOptimusMode.AutoByPower && isOnAcPower) ? 1 : 0);

        lock (_writeCacheLock)
        {
            if (_lastOptimusEffectiveVal == effectiveVal)
            {
                return (true, "未变更(跳过)");
            }
        }

        var res = NvapiInterop.ApplyOptimusMode(mode, isOnAcPower);
        if (res.Ok)
        {
            lock (_writeCacheLock) _lastOptimusEffectiveVal = effectiveVal;
        }
        return res;
    }

    public NvapiInterop.GpuThermalLimitReadout ReadThermalLimit() => NvapiInterop.ReadGpuThermalLimit();

    public (bool Ok, string Summary) SetThermalLimit(int targetTempC)
    {
        lock (_writeCacheLock)
        {
            if (_lastThermalLimitC == targetTempC)
            {
                return (true, "未变更(跳过)");
            }
        }

        var res = NvapiInterop.SetGpuThermalLimit(targetTempC);
        if (res.Ok)
        {
            lock (_writeCacheLock) _lastThermalLimitC = targetTempC;
        }
        return res;
    }

    public (bool Ok, string Summary) SetClockOffsets(int coreOffsetMHz, int memOffsetMHz)
    {
        lock (_writeCacheLock)
        {
            if (_lastClockOffsets == (coreOffsetMHz, memOffsetMHz))
            {
                return (true, "未变更(跳过)");
            }
        }

        var res = NvapiInterop.SetGpuClockOffsets(coreOffsetMHz, memOffsetMHz);
        if (res.Ok)
        {
            lock (_writeCacheLock) _lastClockOffsets = (coreOffsetMHz, memOffsetMHz);
        }
        return res;
    }

    /// <summary>
    /// 合并差分下发 GPU 目标温度墙与核心/显存偏移（单次 NVAPI 会话，目标未变直接 0ms 跳过）。
    /// </summary>
    public (bool ThermalOk, bool ClockOk, string Summary) ApplyThermalAndClockOffsets(
        int targetTempC,
        int coreOffsetMHz,
        int memOffsetMHz)
    {
        int? sendTemp;
        int? sendCore;
        int? sendMem;
        lock (_writeCacheLock)
        {
            sendTemp = _lastThermalLimitC == targetTempC ? null : targetTempC;
            bool clockChanged = _lastClockOffsets != (coreOffsetMHz, memOffsetMHz);
            sendCore = clockChanged ? coreOffsetMHz : null;
            sendMem = clockChanged ? memOffsetMHz : null;
        }

        if (!sendTemp.HasValue && !sendCore.HasValue && !sendMem.HasValue)
        {
            return (true, true, "未变更(跳过)");
        }

        var res = NvapiInterop.ApplyThermalAndClockOffsets(sendTemp, sendCore, sendMem);
        lock (_writeCacheLock)
        {
            if (sendTemp.HasValue && res.ThermalOk) _lastThermalLimitC = targetTempC;
            if ((sendCore.HasValue || sendMem.HasValue) && res.ClockOk) _lastClockOffsets = (coreOffsetMHz, memOffsetMHz);
        }
        return res;
    }

    /// <summary>
    /// 读取活跃占用独显的进程列表（默认 2 秒节流缓存，避免高频 Process 枚举开销）。
    /// </summary>
    public List<GpuProcessInfo> GetActiveProcesses(bool forceRefresh = false)
    {
        if (!forceRefresh && (DateTime.UtcNow - _lastProcessPollUtc) < TimeSpan.FromSeconds(2))
        {
            return _cachedProcesses;
        }

        _lastProcessPollUtc = DateTime.UtcNow;
        var list = new List<GpuProcessInfo>();
        try
        {
            var raw = _nvml.ReadRunningProcesses();
            foreach (var kv in raw)
            {
                var item = new GpuProcessInfo
                {
                    Pid = kv.Key,
                    DedicatedMemoryMB = kv.Value,
                    Source = "NVML"
                };

                try
                {
                    using var proc = Process.GetProcessById((int)kv.Key);
                    item.ProcessName = proc.ProcessName;
                    try
                    {
                        item.ExecutablePath = proc.MainModule?.FileName ?? string.Empty;
                    }
                    catch
                    {
                        // 权限受限进程无法读取 MainModule
                    }
                }
                catch
                {
                    item.ProcessName = $"PID {kv.Key}";
                }

                list.Add(item);
            }

            list = list
                .OrderByDescending(p => p.DedicatedMemoryMB)
                .ThenBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            // 忽略瞬时进程查询异常
        }

        _cachedProcesses = list;
        return list;
    }

    public void Dispose()
    {
        NvapiInterop.ResetThermalSession();
        _nvml.Dispose();
    }
}
