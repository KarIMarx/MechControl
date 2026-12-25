using System.Runtime.InteropServices;
using System.Text;

namespace MechControl.Hardware.Nvidia;

/// <summary>
/// 轻量级 NVML 动态 P/Invoke 封装（使用系统自带 C:\Windows\System32\nvml.dll，零外部依赖）。
/// </summary>
public sealed class NvmlInterop : IDisposable
{
    private const uint NVML_TEMPERATURE_GPU = 0;
    private const uint NVML_CLOCK_GRAPHICS = 0;
    private const uint NVML_CLOCK_MEM = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint gpu;
        public uint memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlProcessInfoV3
    {
        public uint pid;
        public ulong usedGpuMemory;
        public uint gpuInstanceId;
        public uint computeInstanceId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlProcessInfoV2
    {
        public uint pid;
        public ulong usedGpuMemory;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_Init();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_Shutdown();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetCount(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetHandle(uint index, out IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetName(IntPtr handle, byte[] name, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetTemp(IntPtr handle, uint sensorType, out uint temp);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetUint(IntPtr handle, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetClock(IntPtr handle, uint clockType, out uint mhz);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetUtil(IntPtr handle, out NvmlUtilization util);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetMem(IntPtr handle, out NvmlMemory mem);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeviceGetPState(IntPtr handle, out int pstate);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_GetProcsV3(IntPtr handle, ref uint infoCount, [Out] NvmlProcessInfoV3[]? infos);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_GetProcsV2(IntPtr handle, ref uint infoCount, [Out] NvmlProcessInfoV2[]? infos);

    private readonly object _lock = new();
    private IntPtr _libHandle;
    private bool _initialized;
    private IntPtr _gpuHandle;
    private DateTime _lastInitFailUtc = DateTime.MinValue;
    private int _consecutiveEmptyReads;

    private D_Shutdown? _shutdown;
    private D_DeviceGetName? _getName;
    private D_DeviceGetTemp? _getTemp;
    private D_DeviceGetUint? _getPowerUsage;
    private D_DeviceGetUint? _getPowerLimit;
    private D_DeviceGetClock? _getClock;
    private D_DeviceGetUtil? _getUtil;
    private D_DeviceGetMem? _getMem;
    private D_DeviceGetPState? _getPState;
    private D_GetProcsV3? _getGraphicsProcsV3;
    private D_GetProcsV3? _getComputeProcsV3;
    private D_GetProcsV2? _getGraphicsProcsV2;
    private D_GetProcsV2? _getComputeProcsV2;

    public bool IsAvailable => _initialized && _gpuHandle != IntPtr.Zero;
    public string? LastError { get; private set; }

    /// <summary>关闭并重置 NVML 句柄（睡眠唤醒或驱动恢复后触发自动重连）。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (_initialized)
            {
                try { _shutdown?.Invoke(); } catch { }
                _initialized = false;
            }
            _gpuHandle = IntPtr.Zero;
            _lastInitFailUtc = DateTime.MinValue;
            _consecutiveEmptyReads = 0;
        }
    }

    public bool EnsureInitialized()
    {
        lock (_lock)
        {
            if (IsAvailable) return true;
            // 失败后退避 5 秒再重试，避免冷启动期驱动未就绪时高频轰炸
            if (DateTime.UtcNow - _lastInitFailUtc < TimeSpan.FromSeconds(5))
            {
                return false;
            }

            try
            {
                if (_libHandle == IntPtr.Zero)
                {
                    if (!NativeLibrary.TryLoad("nvml.dll", out _libHandle))
                    {
                        string sysPath = Path.Combine(Environment.SystemDirectory, "nvml.dll");
                        if (!NativeLibrary.TryLoad(sysPath, out _libHandle))
                        {
                            LastError = "未找到 nvml.dll";
                            _lastInitFailUtc = DateTime.UtcNow;
                            return false;
                        }
                    }
                }

                var init = GetExport<D_Init>("nvmlInit_v2") ?? GetExport<D_Init>("nvmlInit");
                _shutdown = GetExport<D_Shutdown>("nvmlShutdown");
                var getCount = GetExport<D_DeviceGetCount>("nvmlDeviceGetCount_v2") ?? GetExport<D_DeviceGetCount>("nvmlDeviceGetCount");
                var getHandle = GetExport<D_DeviceGetHandle>("nvmlDeviceGetHandleByIndex_v2") ?? GetExport<D_DeviceGetHandle>("nvmlDeviceGetHandleByIndex");

                if (init == null || getCount == null || getHandle == null)
                {
                    LastError = "NVML 入口函数缺失";
                    _lastInitFailUtc = DateTime.UtcNow;
                    return false;
                }

                int r = init();
                if (r != 0)
                {
                    LastError = $"nvmlInit 失败，错误码 {r}";
                    _lastInitFailUtc = DateTime.UtcNow;
                    return false;
                }
                _initialized = true;

                if (getCount(out uint count) != 0 || count == 0)
                {
                    LastError = "未检测到 NVIDIA GPU";
                    ShutdownUnlocked();
                    _lastInitFailUtc = DateTime.UtcNow;
                    return false;
                }

                if (getHandle(0, out _gpuHandle) != 0 || _gpuHandle == IntPtr.Zero)
                {
                    LastError = "获取 GPU0 句柄失败";
                    ShutdownUnlocked();
                    _lastInitFailUtc = DateTime.UtcNow;
                    return false;
                }

                _getName = GetExport<D_DeviceGetName>("nvmlDeviceGetName");
                _getTemp = GetExport<D_DeviceGetTemp>("nvmlDeviceGetTemperature");
                _getPowerUsage = GetExport<D_DeviceGetUint>("nvmlDeviceGetPowerUsage");
                _getPowerLimit = GetExport<D_DeviceGetUint>("nvmlDeviceGetEnforcedPowerLimit");
                _getClock = GetExport<D_DeviceGetClock>("nvmlDeviceGetClockInfo");
                _getUtil = GetExport<D_DeviceGetUtil>("nvmlDeviceGetUtilizationRates");
                _getMem = GetExport<D_DeviceGetMem>("nvmlDeviceGetMemoryInfo");
                _getPState = GetExport<D_DeviceGetPState>("nvmlDeviceGetPerformanceState");
                _getGraphicsProcsV3 = GetExport<D_GetProcsV3>("nvmlDeviceGetGraphicsRunningProcesses_v3");
                _getComputeProcsV3 = GetExport<D_GetProcsV3>("nvmlDeviceGetComputeRunningProcesses_v3");
                _getGraphicsProcsV2 = GetExport<D_GetProcsV2>("nvmlDeviceGetGraphicsRunningProcesses_v2");
                _getComputeProcsV2 = GetExport<D_GetProcsV2>("nvmlDeviceGetComputeRunningProcesses_v2");

                _consecutiveEmptyReads = 0;
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                ShutdownUnlocked();
                _lastInitFailUtc = DateTime.UtcNow;
                return false;
            }
        }
    }

    private void ShutdownUnlocked()
    {
        if (_initialized)
        {
            try { _shutdown?.Invoke(); } catch { }
            _initialized = false;
        }
        _gpuHandle = IntPtr.Zero;
    }

    public string GetName()
    {
        if (!EnsureInitialized() || _getName == null) return "NVIDIA GPU";
        byte[] buf = new byte[128];
        if (_getName(_gpuHandle, buf, (uint)buf.Length) == 0)
        {
            int len = Array.IndexOf(buf, (byte)0);
            if (len < 0) len = buf.Length;
            return Encoding.UTF8.GetString(buf, 0, len);
        }
        return "NVIDIA GPU";
    }

    public NvmlMetrics ReadMetrics()
    {
        var m = new NvmlMetrics();
        if (!EnsureInitialized()) return m;

        lock (_lock)
        {
            if (!IsAvailable) return m;
            m.Available = true;
            m.Name = GetNameUnlocked();

            bool anyOk = false;
            if (_getTemp != null && _getTemp(_gpuHandle, NVML_TEMPERATURE_GPU, out uint temp) == 0)
            {
                m.TempC = temp;
                anyOk = true;
            }
            if (_getPowerUsage != null && _getPowerUsage(_gpuHandle, out uint pwMw) == 0)
            {
                m.PowerW = pwMw / 1000.0;
                anyOk = true;
            }
            if (_getPowerLimit != null && _getPowerLimit(_gpuHandle, out uint plMw) == 0)
            {
                m.PowerLimitW = plMw / 1000.0;
            }
            if (_getClock != null)
            {
                if (_getClock(_gpuHandle, NVML_CLOCK_GRAPHICS, out uint gr) == 0) { m.CoreClockMHz = (int)gr; anyOk = true; }
                if (_getClock(_gpuHandle, NVML_CLOCK_MEM, out uint mem) == 0) m.MemClockMHz = (int)mem;
            }
            if (_getUtil != null && _getUtil(_gpuHandle, out NvmlUtilization util) == 0)
            {
                m.UsagePercent = (int)util.gpu;
                anyOk = true;
            }
            if (_getMem != null && _getMem(_gpuHandle, out NvmlMemory memInfo) == 0)
            {
                m.MemoryUsedMB = memInfo.used / (1024.0 * 1024.0);
                m.MemoryTotalMB = memInfo.total / (1024.0 * 1024.0);
            }
            if (_getPState != null && _getPState(_gpuHandle, out int ps) == 0)
            {
                m.PState = ps >= 0 ? $"P{ps}" : "N/A";
            }

            if (anyOk)
            {
                _consecutiveEmptyReads = 0;
            }
            else if (++_consecutiveEmptyReads >= 3)
            {
                // 连续 3 次核心指标全空，认为驱动已重置，自动回收句柄等待重连
                ShutdownUnlocked();
                _lastInitFailUtc = DateTime.MinValue;
                _consecutiveEmptyReads = 0;
                m.Available = false;
            }
        }

        return m;
    }

    private string GetNameUnlocked()
    {
        if (_getName == null || _gpuHandle == IntPtr.Zero) return "NVIDIA GPU";
        byte[] buf = new byte[128];
        if (_getName(_gpuHandle, buf, (uint)buf.Length) == 0)
        {
            int len = Array.IndexOf(buf, (byte)0);
            if (len < 0) len = buf.Length;
            return Encoding.UTF8.GetString(buf, 0, len);
        }
        return "NVIDIA GPU";
    }

    public Dictionary<uint, double> ReadRunningProcesses()
    {
        var map = new Dictionary<uint, double>();
        if (!EnsureInitialized()) return map;

        CollectProcs(map, _getGraphicsProcsV3, _getGraphicsProcsV2);
        CollectProcs(map, _getComputeProcsV3, _getComputeProcsV2);
        return map;
    }

    private void CollectProcs(Dictionary<uint, double> map, D_GetProcsV3? v3, D_GetProcsV2? v2)
    {
        if (v3 != null)
        {
            uint count = 64;
            var arr = new NvmlProcessInfoV3[count];
            int r = v3(_gpuHandle, ref count, arr);
            if (r == 7) // NVML_ERROR_INSUFFICIENT_SIZE
            {
                arr = new NvmlProcessInfoV3[count];
                r = v3(_gpuHandle, ref count, arr);
            }
            if (r == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if (arr[i].pid == 0) continue;
                    double mb = arr[i].usedGpuMemory == ulong.MaxValue ? 0 : arr[i].usedGpuMemory / (1024.0 * 1024.0);
                    map[arr[i].pid] = Math.Max(map.GetValueOrDefault(arr[i].pid), mb);
                }
                return;
            }
        }

        if (v2 != null)
        {
            uint count = 64;
            var arr = new NvmlProcessInfoV2[count];
            int r = v2(_gpuHandle, ref count, arr);
            if (r == 7)
            {
                arr = new NvmlProcessInfoV2[count];
                r = v2(_gpuHandle, ref count, arr);
            }
            if (r == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if (arr[i].pid == 0) continue;
                    double mb = arr[i].usedGpuMemory == ulong.MaxValue ? 0 : arr[i].usedGpuMemory / (1024.0 * 1024.0);
                    map[arr[i].pid] = Math.Max(map.GetValueOrDefault(arr[i].pid), mb);
                }
            }
        }
    }

    private T? GetExport<T>(string name) where T : class
    {
        if (_libHandle == IntPtr.Zero) return null;
        if (!NativeLibrary.TryGetExport(_libHandle, name, out IntPtr ptr) || ptr == IntPtr.Zero) return null;
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    public void Dispose()
    {
        if (_initialized)
        {
            try { _shutdown?.Invoke(); } catch { }
            _initialized = false;
        }
        _gpuHandle = IntPtr.Zero;
    }
}

public sealed class NvmlMetrics
{
    public bool Available { get; set; }
    public string Name { get; set; } = string.Empty;
    public double? TempC { get; set; }
    public double? PowerW { get; set; }
    public double? PowerLimitW { get; set; }
    public int? CoreClockMHz { get; set; }
    public int? MemClockMHz { get; set; }
    public int? UsagePercent { get; set; }
    public double? MemoryUsedMB { get; set; }
    public double? MemoryTotalMB { get; set; }
    public string PState { get; set; } = "N/A";
}
