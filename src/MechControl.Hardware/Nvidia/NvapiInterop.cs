using System.Runtime.InteropServices;
using MechControl.Core.Logging;
using MechControl.Core.Models;
using MechControl.Core.Services;

namespace MechControl.Hardware.Nvidia;

/// <summary>
/// 复用并增强 reference/GpuPolicySwitcher.cs 中已在 RTX 5070 Ti 实测通过的 NVAPI DRS 封装。
/// 严格仅读写 SHIM_MCCOMPAT (0x10F9DC80) 与 SHIM_RENDERING_MODE (0x10F9DC81)，
/// 删除 SHIM_RENDERING_OPTIONS (0x10F9DC84)，绝不清空或重建 Base Profile。
/// </summary>
public static class NvapiInterop
{
    // 全局会话锁：防止后台遥测与切档/电源事件并发 NvAPI_Initialize/Unload 导致死锁
    private static readonly object _nvapiLock = new();

    // 已验证的 NVAPI 函数查询 ID
    private const uint ID_NvAPI_Initialize = 0x0150E828;
    private const uint ID_NvAPI_Unload = 0xD22BDD7E;
    private const uint ID_NvAPI_DRS_CreateSession = 0x0694D52E;
    private const uint ID_NvAPI_DRS_LoadSettings = 0x375DBD6B;
    private const uint ID_NvAPI_DRS_GetBaseProfile = 0xDA8466A0;
    private const uint ID_NvAPI_DRS_GetSetting = 0x73BF8338;
    private const uint ID_NvAPI_DRS_SetSetting = 0x577DD202;
    private const uint ID_NvAPI_DRS_DeleteProfileSetting = 0xE4A26362;
    private const uint ID_NvAPI_DRS_SaveSettings = 0xFCBC7E14;
    private const uint ID_NvAPI_DRS_DestroySession = 0xDAD9CFF8;

    // 已从本机 GPUInfoDLL.dll 核准的 GPU 超频与温控墙 NVAPI 查询 ID
    private const uint ID_NvAPI_EnumPhysicalGPUs = 0xE5AC921F;
    private const uint ID_NvAPI_GPU_SetPstates20 = 0x0F4DAE6B;
    private const uint ID_NvAPI_GPU_ClientThermalPoliciesGetInfo = 0x0D258BB5;
    private const uint ID_NvAPI_GPU_ClientThermalPoliciesGetStatus = 0xE9C425A1;
    private const uint ID_NvAPI_GPU_ClientThermalPoliciesSetStatus = 0x34C0B13D;
    private const uint ID_NvAPI_GPU_ThermalGetSensors = 0x65FE3AAD;

    // 持久高精度热传感器会话缓存（在 _nvapiLock 内使用，避免每秒 Init/Unload 开销）
    private static bool _thermalSessionInitialized;
    private static IntPtr _thermalGpuHandle;
    private static D_GpuBufferCall? _thermalGetSensorsFn;
    private static D_Unload? _thermalUnloadFn;
    private static DateTime _lastThermalInitFailUtc = DateTime.MinValue;
    private static readonly byte[] _thermalSensorBuf = new byte[168];

    // 严格对照 NvApiDriverSettings.h 的 Optimus SHIM Setting ID
    public const uint SETTING_SHIM_MCCOMPAT = 0x10F9DC80;
    public const uint SETTING_SHIM_RENDERING_MODE = 0x10F9DC81;
    public const uint SETTING_SHIM_RENDERING_OPTIONS = 0x10F9DC84;
    private const int NVAPI_SETTING_NOT_FOUND = -160;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_Init();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_Unload();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_CreateSession(out IntPtr hSession);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_LoadSettings(IntPtr hSession);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_GetBaseProfile(IntPtr hSession, out IntPtr hProfile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_GetSetting(IntPtr hSession, IntPtr hProfile, uint settingId, ref NVDRS_SETTING pSetting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_SetSetting(IntPtr hSession, IntPtr hProfile, ref NVDRS_SETTING pSetting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DeleteProfileSetting(IntPtr hSession, IntPtr hProfile, uint settingId);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_SaveSettings(IntPtr hSession);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_DestroySession(IntPtr hSession);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_EnumPhysicalGPUs([Out] IntPtr[] handles, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int D_GpuBufferCall(IntPtr gpuHandle, [In, Out] byte[] buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NVDRS_SETTING
    {
        public uint version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)]
        public string settingName;
        public uint settingId;
        public uint settingType;
        public uint settingLocation;
        public uint isCurrentPredefined;
        public uint isPredefinedValid;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4100)]
        public byte[] predefinedValue;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4100)]
        public byte[] currentValue;
    }

    public sealed class OptimusReadout
    {
        public bool Available { get; set; }
        public string? Error { get; set; }
        public uint? McCompat { get; set; }
        public uint? RenderingMode { get; set; }
        public uint? RenderingOptions { get; set; }

        public string Description
        {
            get
            {
                if (!Available) return $"不可用（{Error}）";
                if (McCompat == null && RenderingMode == null) return "驱动默认（自动）";
                if (McCompat == 1 && RenderingMode == 1) return "高性能独显优先（1/1）";
                if (McCompat == 0 && RenderingMode == 0) return "节能核显优先（0/0）";
                return $"自定义（MC={McCompat?.ToString() ?? "无"}, RM={RenderingMode?.ToString() ?? "无"}）";
            }
        }
    }

    public sealed record GpuThermalLimitReadout(
        bool Available,
        int MinC,
        int DefaultC,
        int MaxC,
        int CurrentC,
        uint Controller,
        string? Error);

    /// <summary>
    /// 使用 NvAPI_GPU_ThermalGetSensors（V2, 168 字节, 1/256°C 精度）读取 RTX 5070 Ti 实时核心与热点温度。
    /// 持有持久会话避免每秒 Init/Unload；失败时返回 false 由调用方回退至 NVML 整度。
    /// </summary>
    public static bool TryReadHighResGpuTemp(out double coreTempC, out double? hotspotTempC)
    {
        coreTempC = 0;
        hotspotTempC = null;
        lock (_nvapiLock)
        {
            if (!_thermalSessionInitialized)
            {
                if (DateTime.UtcNow - _lastThermalInitFailUtc < TimeSpan.FromSeconds(5))
                {
                    return false;
                }
                try
                {
                    var init = GetApi<D_Init>(ID_NvAPI_Initialize);
                    var unload = GetApi<D_Unload>(ID_NvAPI_Unload);
                    var enumGpus = GetApi<D_EnumPhysicalGPUs>(ID_NvAPI_EnumPhysicalGPUs);
                    var getSensors = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ThermalGetSensors);

                    if (init() != 0)
                    {
                        _lastThermalInitFailUtc = DateTime.UtcNow;
                        return false;
                    }

                    var gpus = new IntPtr[64];
                    if (enumGpus(gpus, out uint count) != 0 || count == 0)
                    {
                        try { unload(); } catch { }
                        _lastThermalInitFailUtc = DateTime.UtcNow;
                        return false;
                    }

                    _thermalGpuHandle = gpus[0];
                    _thermalGetSensorsFn = getSensors;
                    _thermalUnloadFn = unload;
                    _thermalSessionInitialized = true;
                }
                catch
                {
                    _lastThermalInitFailUtc = DateTime.UtcNow;
                    return false;
                }
            }

            try
            {
                Array.Clear(_thermalSensorBuf, 0, _thermalSensorBuf.Length);
                BitConverter.GetBytes(168u | (2u << 16)).CopyTo(_thermalSensorBuf, 0);
                BitConverter.GetBytes(0xFFu).CopyTo(_thermalSensorBuf, 4);

                int rc = _thermalGetSensorsFn!(_thermalGpuHandle, _thermalSensorBuf);
                if (rc != 0)
                {
                    ResetThermalSessionUnlocked();
                    return false;
                }

                double core = BitConverter.ToInt32(_thermalSensorBuf, 8 + 9 * 4) / 256.0;
                double hot = BitConverter.ToInt32(_thermalSensorBuf, 8 + 10 * 4) / 256.0;
                if (core <= 10 || core >= 120)
                {
                    return false;
                }

                coreTempC = core;
                if (hot > 10 && hot < 130)
                {
                    hotspotTempC = hot;
                }
                return true;
            }
            catch
            {
                ResetThermalSessionUnlocked();
                return false;
            }
        }
    }

    /// <summary>释放持久热传感器会话（睡眠唤醒或进程退出时调用）。</summary>
    public static void ResetThermalSession()
    {
        lock (_nvapiLock)
        {
            ResetThermalSessionUnlocked();
        }
    }

    private static void ResetThermalSessionUnlocked()
    {
        if (_thermalSessionInitialized)
        {
            try { _thermalUnloadFn?.Invoke(); } catch { }
        }
        _thermalSessionInitialized = false;
        _thermalGpuHandle = IntPtr.Zero;
        _thermalGetSensorsFn = null;
        _thermalUnloadFn = null;
        _lastThermalInitFailUtc = DateTime.MinValue;
    }

    /// <summary>
    /// 只读查询 RTX 5070 Ti 目标温度墙信息与当前值（精确匹配 GPUInfoDLL.dll 缓冲区布局）。
    /// </summary>
    public static GpuThermalLimitReadout ReadGpuThermalLimit()
    {
        lock (_nvapiLock)
        {
            return ReadGpuThermalLimitUnlocked();
        }
    }

    private static GpuThermalLimitReadout ReadGpuThermalLimitUnlocked()
    {
        try
        {
            var init = GetApi<D_Init>(ID_NvAPI_Initialize);
            var unload = GetApi<D_Unload>(ID_NvAPI_Unload);
            var enumGpus = GetApi<D_EnumPhysicalGPUs>(ID_NvAPI_EnumPhysicalGPUs);
            var getInfo = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ClientThermalPoliciesGetInfo);
            var getStatus = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ClientThermalPoliciesGetStatus);

            int r = init();
            if (r != 0) return new(false, 0, 0, 0, 0, 0, $"init={r}");
            try
            {
                var gpus = new IntPtr[64];
                if ((r = enumGpus(gpus, out uint count)) != 0 || count == 0)
                    return new(false, 0, 0, 0, 0, 0, $"enum={r},count={count}");

                byte[] infoBuf = new byte[0x0578];
                BitConverter.GetBytes(0x00030578u).CopyTo(infoBuf, 0);
                if ((r = getInfo(gpus[0], infoBuf)) != 0)
                    return new(false, 0, 0, 0, 0, 0, $"getInfo={r}");

                if ((infoBuf[0x04] & 1) == 0)
                    return new(false, 0, 0, 0, 0, 0, "validBit=0");

                byte entries = infoBuf[0x05];
                uint controller = BitConverter.ToUInt32(infoBuf, 0x08);
                int minC = (int)Math.Round(BitConverter.ToInt32(infoBuf, 0x14) / 256.0);
                int defC = (int)Math.Round(BitConverter.ToInt32(infoBuf, 0x18) / 256.0);
                int maxC = (int)Math.Round(BitConverter.ToInt32(infoBuf, 0x1C) / 256.0);

                byte[] statusBuf = new byte[0x0548];
                BitConverter.GetBytes(0x00030548u).CopyTo(statusBuf, 0);
                statusBuf[0x04] = Math.Max((byte)1, entries);
                BitConverter.GetBytes(controller).CopyTo(statusBuf, 0x08);
                int curC = defC;
                if (getStatus(gpus[0], statusBuf) == 0)
                {
                    // NV_GPU_THERMAL_POLICIES_STATUS_V2 中 target 位于 +0x10（而非 +0x0C）
                    curC = (int)Math.Round(BitConverter.ToInt32(statusBuf, 0x10) / 256.0);
                }

                return new(true, minC, defC, maxC, curC, controller, null);
            }
            finally
            {
                unload();
            }
        }
        catch (Exception ex)
        {
            return new(false, 0, 0, 0, 0, 0, ex.Message);
        }
    }

    /// <summary>
    /// 设置 GPU 目标温度墙（自动钳制到硬件区间与 SafetyGuard 安全上限）。
    /// </summary>
    public static (bool Ok, string Summary) SetGpuThermalLimit(int targetTempC)
    {
        lock (_nvapiLock)
        {
            return SetGpuThermalLimitUnlocked(targetTempC);
        }
    }

    private static (bool Ok, string Summary) SetGpuThermalLimitUnlocked(int targetTempC)
    {
        try
        {
            var init = GetApi<D_Init>(ID_NvAPI_Initialize);
            var unload = GetApi<D_Unload>(ID_NvAPI_Unload);
            var enumGpus = GetApi<D_EnumPhysicalGPUs>(ID_NvAPI_EnumPhysicalGPUs);
            var getInfo = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ClientThermalPoliciesGetInfo);
            var getStatus = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ClientThermalPoliciesGetStatus);
            var setStatus = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ClientThermalPoliciesSetStatus);

            int r = init();
            if (r != 0) return (false, $"init={r}");
            try
            {
                var gpus = new IntPtr[64];
                if ((r = enumGpus(gpus, out uint count)) != 0 || count == 0)
                    return (false, $"enum={r},count={count}");

                byte[] infoBuf = new byte[0x0578];
                BitConverter.GetBytes(0x00030578u).CopyTo(infoBuf, 0);
                if ((r = getInfo(gpus[0], infoBuf)) != 0) return (false, $"getInfo={r}");
                if ((infoBuf[0x04] & 1) == 0) return (false, "thermalPolicy unsupported");

                byte entries = Math.Max((byte)1, infoBuf[0x05]);
                int minC = (int)Math.Round(BitConverter.ToInt32(infoBuf, 0x14) / 256.0);
                int maxC = (int)Math.Round(BitConverter.ToInt32(infoBuf, 0x1C) / 256.0);
                int safeTemp = Math.Clamp(SafetyGuard.ClampGpuTargetTempC(targetTempC), minC, maxC);

                byte[] statusBuf = new byte[0x0548];
                BitConverter.GetBytes(0x00030548u).CopyTo(statusBuf, 0);
                statusBuf[0x04] = entries;
                for (int i = 0; i < entries; i++)
                {
                    uint ctrl = BitConverter.ToUInt32(infoBuf, 0x08 + i * 0x15C);
                    BitConverter.GetBytes(ctrl).CopyTo(statusBuf, 0x08 + i * 0x150);
                }

                if ((r = getStatus(gpus[0], statusBuf)) != 0) return (false, $"getStatus={r}");

                BitConverter.GetBytes(0x00030548u).CopyTo(statusBuf, 0);
                statusBuf[0x04] = 1;
                BitConverter.GetBytes(safeTemp * 256).CopyTo(statusBuf, 0x10);

                if ((r = setStatus(gpus[0], statusBuf)) != 0)
                {
                    return (false, $"setThermalLimit={r}");
                }

                string msg = $"GPU 目标温度墙 -> {safeTemp}°C (ok)";
                RingLogger.Default.Info("NVAPI", msg);
                return (true, msg);
            }
            finally
            {
                unload();
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 设置 GPU 核心与显存频率偏移（单位 MHz，通过已核准的 NvAPI_GPU_SetPstates20 布局下发）。
    /// </summary>
    public static (bool Ok, string Summary) SetGpuClockOffsets(int coreOffsetMHz, int memOffsetMHz)
    {
        lock (_nvapiLock)
        {
            return SetGpuClockOffsetsUnlocked(coreOffsetMHz, memOffsetMHz);
        }
    }

    private static (bool Ok, string Summary) SetGpuClockOffsetsUnlocked(int coreOffsetMHz, int memOffsetMHz)
    {
        int coreSafe = SafetyGuard.ClampGpuCoreOffsetMHz(coreOffsetMHz);
        int memSafe = SafetyGuard.ClampGpuMemOffsetMHz(memOffsetMHz);

        try
        {
            var init = GetApi<D_Init>(ID_NvAPI_Initialize);
            var unload = GetApi<D_Unload>(ID_NvAPI_Unload);
            var enumGpus = GetApi<D_EnumPhysicalGPUs>(ID_NvAPI_EnumPhysicalGPUs);
            var setPstates20 = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_SetPstates20);

            int r = init();
            if (r != 0) return (false, $"init={r}");
            try
            {
                var gpus = new IntPtr[64];
                if ((r = enumGpus(gpus, out uint count)) != 0 || count == 0)
                    return (false, $"enum={r},count={count}");

                // 核心偏移：version=0x00021CF8, domainId=0 (GRAPHICS), freqDelta=MHz*1000
                byte[] coreBuf = new byte[0x1CF8];
                BitConverter.GetBytes(0x00021CF8u).CopyTo(coreBuf, 0x00);
                BitConverter.GetBytes(1u).CopyTo(coreBuf, 0x08); // numPstates
                BitConverter.GetBytes(1u).CopyTo(coreBuf, 0x0C); // numClocks
                BitConverter.GetBytes(0u).CopyTo(coreBuf, 0x1C); // domainId = GRAPHICS
                BitConverter.GetBytes(coreSafe * 1000).CopyTo(coreBuf, 0x28);
                int rCore = setPstates20(gpus[0], coreBuf);

                // 显存偏移：version=0x00011C94, domainId=4 (MEMORY), freqDelta=MHz*1000
                byte[] memBuf = new byte[0x1CF8];
                BitConverter.GetBytes(0x00011C94u).CopyTo(memBuf, 0x00);
                BitConverter.GetBytes(1u).CopyTo(memBuf, 0x08); // numPstates
                BitConverter.GetBytes(1u).CopyTo(memBuf, 0x0C); // numClocks
                BitConverter.GetBytes(4u).CopyTo(memBuf, 0x1C); // domainId = MEMORY
                BitConverter.GetBytes(memSafe * 1000).CopyTo(memBuf, 0x28);
                int rMem = setPstates20(gpus[0], memBuf);

                bool ok = rCore == 0 && rMem == 0;
                string msg = $"GPU OC: 核心{coreSafe:+#;-#;0}MHz(r={rCore}) / 显存{memSafe:+#;-#;0}MHz(r={rMem})";
                if (ok) RingLogger.Default.Info("NVAPI", msg);
                else RingLogger.Default.Warn("NVAPI", msg);
                return (ok, msg);
            }
            finally
            {
                unload();
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 在单次 NVAPI 会话内合并下发 GPU 目标温度墙与核心/显存频率偏移，减少重复初始化开销。
    /// 任一参数传 null 则跳过对应设置。
    /// </summary>
    public static (bool ThermalOk, bool ClockOk, string Summary) ApplyThermalAndClockOffsets(
        int? targetTempC,
        int? coreOffsetMHz,
        int? memOffsetMHz)
    {
        lock (_nvapiLock)
        {
            return ApplyThermalAndClockOffsetsUnlocked(targetTempC, coreOffsetMHz, memOffsetMHz);
        }
    }

    private static (bool ThermalOk, bool ClockOk, string Summary) ApplyThermalAndClockOffsetsUnlocked(
        int? targetTempC,
        int? coreOffsetMHz,
        int? memOffsetMHz)
    {
        bool needThermal = targetTempC.HasValue;
        bool needClocks = coreOffsetMHz.HasValue || memOffsetMHz.HasValue;
        if (!needThermal && !needClocks) return (true, true, "skipped");

        try
        {
            var init = GetApi<D_Init>(ID_NvAPI_Initialize);
            var unload = GetApi<D_Unload>(ID_NvAPI_Unload);
            var enumGpus = GetApi<D_EnumPhysicalGPUs>(ID_NvAPI_EnumPhysicalGPUs);

            int r = init();
            if (r != 0) return (!needThermal, !needClocks, $"init={r}");
            try
            {
                var gpus = new IntPtr[64];
                if ((r = enumGpus(gpus, out uint count)) != 0 || count == 0)
                    return (!needThermal, !needClocks, $"enum={r},count={count}");

                bool thermalOk = true;
                bool clockOk = true;
                var parts = new List<string>(2);

                if (needThermal)
                {
                    var getInfo = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ClientThermalPoliciesGetInfo);
                    var getStatus = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ClientThermalPoliciesGetStatus);
                    var setStatus = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_ClientThermalPoliciesSetStatus);

                    byte[] infoBuf = new byte[0x0578];
                    BitConverter.GetBytes(0x00030578u).CopyTo(infoBuf, 0);
                    if ((r = getInfo(gpus[0], infoBuf)) != 0 || (infoBuf[0x04] & 1) == 0)
                    {
                        thermalOk = false;
                        parts.Add($"温度墙失败(r={r})");
                    }
                    else
                    {
                        byte entries = Math.Max((byte)1, infoBuf[0x05]);
                        int minC = (int)Math.Round(BitConverter.ToInt32(infoBuf, 0x14) / 256.0);
                        int maxC = (int)Math.Round(BitConverter.ToInt32(infoBuf, 0x1C) / 256.0);
                        int safeTemp = Math.Clamp(SafetyGuard.ClampGpuTargetTempC(targetTempC!.Value), minC, maxC);

                        byte[] statusBuf = new byte[0x0548];
                        BitConverter.GetBytes(0x00030548u).CopyTo(statusBuf, 0);
                        statusBuf[0x04] = entries;
                        for (int i = 0; i < entries; i++)
                        {
                            uint ctrl = BitConverter.ToUInt32(infoBuf, 0x08 + i * 0x15C);
                            BitConverter.GetBytes(ctrl).CopyTo(statusBuf, 0x08 + i * 0x150);
                        }

                        if ((r = getStatus(gpus[0], statusBuf)) != 0)
                        {
                            thermalOk = false;
                            parts.Add($"getStatus={r}");
                        }
                        else
                        {
                            BitConverter.GetBytes(0x00030548u).CopyTo(statusBuf, 0);
                            statusBuf[0x04] = 1;
                            BitConverter.GetBytes(safeTemp * 256).CopyTo(statusBuf, 0x10);
                            r = setStatus(gpus[0], statusBuf);
                            thermalOk = r == 0;
                            parts.Add(thermalOk ? $"温度墙{safeTemp}°C" : $"温度墙失败({r})");
                        }
                    }
                }

                if (needClocks)
                {
                    var setPstates20 = GetApi<D_GpuBufferCall>(ID_NvAPI_GPU_SetPstates20);
                    int coreSafe = SafetyGuard.ClampGpuCoreOffsetMHz(coreOffsetMHz ?? 0);
                    int memSafe = SafetyGuard.ClampGpuMemOffsetMHz(memOffsetMHz ?? 0);

                    byte[] coreBuf = new byte[0x1CF8];
                    BitConverter.GetBytes(0x00021CF8u).CopyTo(coreBuf, 0x00);
                    BitConverter.GetBytes(1u).CopyTo(coreBuf, 0x08);
                    BitConverter.GetBytes(1u).CopyTo(coreBuf, 0x0C);
                    BitConverter.GetBytes(0u).CopyTo(coreBuf, 0x1C);
                    BitConverter.GetBytes(coreSafe * 1000).CopyTo(coreBuf, 0x28);
                    int rCore = setPstates20(gpus[0], coreBuf);

                    byte[] memBuf = new byte[0x1CF8];
                    BitConverter.GetBytes(0x00011C94u).CopyTo(memBuf, 0x00);
                    BitConverter.GetBytes(1u).CopyTo(memBuf, 0x08);
                    BitConverter.GetBytes(1u).CopyTo(memBuf, 0x0C);
                    BitConverter.GetBytes(4u).CopyTo(memBuf, 0x1C);
                    BitConverter.GetBytes(memSafe * 1000).CopyTo(memBuf, 0x28);
                    int rMem = setPstates20(gpus[0], memBuf);

                    clockOk = rCore == 0 && rMem == 0;
                    parts.Add($"OC {coreSafe:+#;-#;0}/{memSafe:+#;-#;0}MHz");
                    if (!clockOk) parts.Add($"(r={rCore}/{rMem})");
                }

                string msg = string.Join(" · ", parts);
                if (thermalOk && clockOk) RingLogger.Default.Info("NVAPI", msg);
                else RingLogger.Default.Warn("NVAPI", msg);
                return (thermalOk, clockOk, msg);
            }
            finally
            {
                unload();
            }
        }
        catch (Exception ex)
        {
            return (!needThermal, !needClocks, ex.Message);
        }
    }

    public static OptimusReadout ReadOptimusSettings()
    {
        lock (_nvapiLock)
        {
            return ReadOptimusSettingsUnlocked();
        }
    }

    private static OptimusReadout ReadOptimusSettingsUnlocked()
    {
        var result = new OptimusReadout();
        try
        {
            var init = GetApi<D_Init>(ID_NvAPI_Initialize);
            var unload = GetApi<D_Unload>(ID_NvAPI_Unload);
            var createSession = GetApi<D_CreateSession>(ID_NvAPI_DRS_CreateSession);
            var loadSettings = GetApi<D_LoadSettings>(ID_NvAPI_DRS_LoadSettings);
            var getBaseProfile = GetApi<D_GetBaseProfile>(ID_NvAPI_DRS_GetBaseProfile);
            var getSetting = GetApi<D_GetSetting>(ID_NvAPI_DRS_GetSetting);
            var destroySession = GetApi<D_DestroySession>(ID_NvAPI_DRS_DestroySession);

            int r = init();
            if (r != 0) { result.Error = $"init={r}"; return result; }

            IntPtr hSession = IntPtr.Zero;
            try
            {
                if ((r = createSession(out hSession)) != 0) { result.Error = $"create={r}"; return result; }
                if ((r = loadSettings(hSession)) != 0) { result.Error = $"load={r}"; return result; }
                if ((r = getBaseProfile(hSession, out IntPtr hProfile)) != 0) { result.Error = $"profile={r}"; return result; }

                result.Available = true;
                result.McCompat = TryGetDword(getSetting, hSession, hProfile, SETTING_SHIM_MCCOMPAT);
                result.RenderingMode = TryGetDword(getSetting, hSession, hProfile, SETTING_SHIM_RENDERING_MODE);
                result.RenderingOptions = TryGetDword(getSetting, hSession, hProfile, SETTING_SHIM_RENDERING_OPTIONS);
            }
            finally
            {
                if (hSession != IntPtr.Zero) destroySession(hSession);
                unload();
            }
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }
        return result;
    }

    public static (bool Ok, string Summary) ApplyOptimusMode(NvidiaOptimusMode mode, bool isOnAcPower)
    {
        lock (_nvapiLock)
        {
            return ApplyOptimusModeUnlocked(mode, isOnAcPower);
        }
    }

    private static (bool Ok, string Summary) ApplyOptimusModeUnlocked(NvidiaOptimusMode mode, bool isOnAcPower)
    {
        try
        {
            var init = GetApi<D_Init>(ID_NvAPI_Initialize);
            var unload = GetApi<D_Unload>(ID_NvAPI_Unload);
            var createSession = GetApi<D_CreateSession>(ID_NvAPI_DRS_CreateSession);
            var loadSettings = GetApi<D_LoadSettings>(ID_NvAPI_DRS_LoadSettings);
            var getBaseProfile = GetApi<D_GetBaseProfile>(ID_NvAPI_DRS_GetBaseProfile);
            var setSetting = GetApi<D_SetSetting>(ID_NvAPI_DRS_SetSetting);
            var deleteSetting = GetApi<D_DeleteProfileSetting>(ID_NvAPI_DRS_DeleteProfileSetting);
            var saveSettings = GetApi<D_SaveSettings>(ID_NvAPI_DRS_SaveSettings);
            var destroySession = GetApi<D_DestroySession>(ID_NvAPI_DRS_DestroySession);

            int r = init();
            if (r != 0) return (false, $"init={r}");

            IntPtr hSession = IntPtr.Zero;
            try
            {
                if ((r = createSession(out hSession)) != 0) return (false, $"create={r}");
                if ((r = loadSettings(hSession)) != 0) return (false, $"load={r}");
                if ((r = getBaseProfile(hSession, out IntPtr hProfile)) != 0) return (false, $"profile={r}");

                if (mode == NvidiaOptimusMode.DriverDefault)
                {
                    int d1 = deleteSetting(hSession, hProfile, SETTING_SHIM_MCCOMPAT);
                    int d2 = deleteSetting(hSession, hProfile, SETTING_SHIM_RENDERING_MODE);
                    int d3 = deleteSetting(hSession, hProfile, SETTING_SHIM_RENDERING_OPTIONS);
                    int rSave = saveSettings(hSession);
                    string s = $"restore: del=({d1},{d2},{d3}), save={rSave}";
                    RingLogger.Default.Info("NVAPI", s);
                    return (rSave == 0 && NormNotFound(d1) == 0 && NormNotFound(d2) == 0 && NormNotFound(d3) == 0, s);
                }

                bool preferDgpu = mode == NvidiaOptimusMode.ForceDgpu ||
                                  (mode == NvidiaOptimusMode.AutoByPower && isOnAcPower);
                uint v = preferDgpu ? 1u : 0u;

                var s1 = CreateDwordSetting(SETTING_SHIM_MCCOMPAT, v);
                var s2 = CreateDwordSetting(SETTING_SHIM_RENDERING_MODE, v);
                int r1 = setSetting(hSession, hProfile, ref s1);
                int r2 = setSetting(hSession, hProfile, ref s2);
                // 始终删除 SHIM_RENDERING_OPTIONS，避免异常位掩码干扰渲染
                int dOpt = deleteSetting(hSession, hProfile, SETTING_SHIM_RENDERING_OPTIONS);
                int save = saveSettings(hSession);

                string summary = $"mode={mode}, val={v}, set=({r1},{r2}), delOpt={dOpt}, save={save}";
                RingLogger.Default.Info("NVAPI", summary);
                return (r1 == 0 && r2 == 0 && NormNotFound(dOpt) == 0 && save == 0, summary);
            }
            finally
            {
                if (hSession != IntPtr.Zero) destroySession(hSession);
                unload();
            }
        }
        catch (Exception ex)
        {
            RingLogger.Default.Error("NVAPI", $"ApplyOptimusMode 异常：{ex.Message}");
            return (false, ex.Message);
        }
    }

    private static int NormNotFound(int code) => code == NVAPI_SETTING_NOT_FOUND ? 0 : code;

    private static uint? TryGetDword(D_GetSetting getSetting, IntPtr hSession, IntPtr hProfile, uint settingId)
    {
        var s = CreateEmptySetting();
        int r = getSetting(hSession, hProfile, settingId, ref s);
        if (r != 0) return null;
        return BitConverter.ToUInt32(s.currentValue, 0);
    }

    private static NVDRS_SETTING CreateEmptySetting() => new()
    {
        version = (uint)(Marshal.SizeOf<NVDRS_SETTING>() | (1 << 16)),
        settingName = string.Empty,
        predefinedValue = new byte[4100],
        currentValue = new byte[4100]
    };

    private static NVDRS_SETTING CreateDwordSetting(uint settingId, uint value)
    {
        var s = CreateEmptySetting();
        s.settingId = settingId;
        s.settingType = 0; // NVDRS_DWORD_TYPE
        Buffer.BlockCopy(BitConverter.GetBytes(value), 0, s.currentValue, 0, 4);
        return s;
    }

    private static T GetApi<T>(uint id) where T : class
    {
        IntPtr ptr = QueryInterface(id);
        if (ptr == IntPtr.Zero)
        {
            throw new InvalidOperationException($"NVAPI 函数指针缺失：0x{id:X8}");
        }
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }
}
