using System.Runtime.InteropServices;
using System.Text;
using MechControl.Core.Logging;

namespace MechControl.Hardware.Power;

public sealed class ProcessorPowerSettings
{
    public string SchemeName { get; set; } = "未知";
    public string SchemeGuid { get; set; } = string.Empty;
    public uint? BoostModeAc { get; set; }
    public uint? BoostModeDc { get; set; }
    public uint? MaxFreqMHzAc { get; set; }
    public uint? MaxFreqMHzDc { get; set; }
    public uint? MinCoresAc { get; set; }
    public uint? MinCoresDc { get; set; }
    public uint? MaxCoresAc { get; set; }
    public uint? MaxCoresDc { get; set; }
    public uint? EppAc { get; set; }
    public uint? EppDc { get; set; }
    public uint? GpuPrefPolicyAc { get; set; }
    public uint? GpuPrefPolicyDc { get; set; }
    public uint? PcieAspmAc { get; set; }
    public uint? PcieAspmDc { get; set; }
}

/// <summary>
/// 封装 PowrProf.dll 直接读写当前活动 Windows 电源方案的 CPU/GPU/PCIe 高级调度项。
/// </summary>
public sealed class WindowsPowerManager
{
    private static readonly Guid SUB_PROCESSOR = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid PERFBOOSTMODE = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid PROCFREQMAX = new("75b0ae3f-bce9-45a7-8c89-c9611c25e100");
    private static readonly Guid PROCTHROTTLEMIN = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid PROCTHROTTLEMAX = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid CPMINCORES = new("0cc5b647-c1df-4637-891a-dec35c318583");
    private static readonly Guid CPMAXCORES = new("ea062031-0e34-4ff1-9b6d-eb1059334028");
    private static readonly Guid PERFEPP = new("36687f9e-e3a5-4dbf-b1dc-15eb381c50ef");

    private static readonly Guid SUB_GRAPHICS = new("5fb4938d-1ee8-4b0f-9a3c-5036b0ab995c");
    private static readonly Guid GPUPREFERENCEPOLICY = new("dd848b2a-8a5d-4451-9ae2-39cd41658f6c");

    private static readonly Guid SUB_PCIEXPRESS = new("501a4d13-42af-4429-9fd1-a8218c268e20");
    private static readonly Guid ASPM = new("ee12f906-d277-404b-b6da-e5fa1a576df5");

    // Windows 11 系统能源模式覆盖层 GUID
    private static readonly Guid OVERLAY_BEST_POWER_EFFICIENCY = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid OVERLAY_BALANCED = Guid.Empty;
    private static readonly Guid OVERLAY_BEST_PERFORMANCE = new("ded574b5-45a0-4f42-8737-46345c09c238");

    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid OverlaySchemeGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr RootPowerKey, ref Guid SchemeGuid, ref Guid SubGroupGuid, ref Guid SettingGuid, out uint ValueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr RootPowerKey, ref Guid SchemeGuid, ref Guid SubGroupGuid, ref Guid SettingGuid, out uint ValueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(IntPtr RootPowerKey, ref Guid SchemeGuid, ref Guid SubGroupGuid, ref Guid SettingGuid, uint ValueIndex);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteDCValueIndex(IntPtr RootPowerKey, ref Guid SchemeGuid, ref Guid SubGroupGuid, ref Guid SettingGuid, uint ValueIndex);
    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)] private static extern uint PowerReadFriendlyName(IntPtr RootPowerKey, ref Guid SchemeGuid, IntPtr SubGroupGuid, IntPtr SettingGuid, byte[]? Buffer, ref uint BufferSize);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr hMem);

    public bool TryGetActiveScheme(out Guid schemeGuid, out string friendlyName)
    {
        schemeGuid = Guid.Empty;
        friendlyName = "平衡";
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out ptr) != 0 || ptr == IntPtr.Zero) return false;
            schemeGuid = Marshal.PtrToStructure<Guid>(ptr);
            uint size = 0;
            PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, null, ref size);
            if (size > 0)
            {
                byte[] buf = new byte[size];
                if (PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buf, ref size) == 0)
                {
                    friendlyName = Encoding.Unicode.GetString(buf).TrimEnd('\0');
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (ptr != IntPtr.Zero) LocalFree(ptr);
        }
    }

    public ProcessorPowerSettings ReadCurrentSettings()
    {
        var s = new ProcessorPowerSettings();
        if (!TryGetActiveScheme(out Guid scheme, out string name)) return s;

        s.SchemeGuid = scheme.ToString();
        s.SchemeName = name;

        s.BoostModeAc = ReadValue(scheme, SUB_PROCESSOR, PERFBOOSTMODE, true);
        s.BoostModeDc = ReadValue(scheme, SUB_PROCESSOR, PERFBOOSTMODE, false);
        s.MaxFreqMHzAc = ReadValue(scheme, SUB_PROCESSOR, PROCFREQMAX, true);
        s.MaxFreqMHzDc = ReadValue(scheme, SUB_PROCESSOR, PROCFREQMAX, false);
        s.MinCoresAc = ReadValue(scheme, SUB_PROCESSOR, CPMINCORES, true);
        s.MinCoresDc = ReadValue(scheme, SUB_PROCESSOR, CPMINCORES, false);
        s.MaxCoresAc = ReadValue(scheme, SUB_PROCESSOR, CPMAXCORES, true);
        s.MaxCoresDc = ReadValue(scheme, SUB_PROCESSOR, CPMAXCORES, false);
        s.EppAc = ReadValue(scheme, SUB_PROCESSOR, PERFEPP, true);
        s.EppDc = ReadValue(scheme, SUB_PROCESSOR, PERFEPP, false);
        s.GpuPrefPolicyAc = ReadValue(scheme, SUB_GRAPHICS, GPUPREFERENCEPOLICY, true);
        s.GpuPrefPolicyDc = ReadValue(scheme, SUB_GRAPHICS, GPUPREFERENCEPOLICY, false);
        s.PcieAspmAc = ReadValue(scheme, SUB_PCIEXPRESS, ASPM, true);
        s.PcieAspmDc = ReadValue(scheme, SUB_PCIEXPRESS, ASPM, false);

        return s;
    }

    public bool ApplyProcessorSettings(bool isOnAcPower, int boostMode, int maxFreqMHz, int minCoresPercent, int maxCoresPercent, int eppPercent)
        => ApplyProcessorSettings(isOnAcPower, boostMode, maxFreqMHz, minCoresPercent, maxCoresPercent, eppPercent, 100, 0, gpuPrefPolicy: null);

    /// <summary>
    /// 深度应用 CPU/PCIe/GPU 偏好调度及 Windows 11 系统能源模式覆盖层。
    /// </summary>
    public bool ApplyProcessorSettings(
        bool isOnAcPower,
        int boostMode,
        int maxFreqMHz,
        int minCoresPercent,
        int maxCoresPercent,
        int eppPercent,
        int maxProcessorStatePercent,
        int pcieAspmLevel,
        uint? gpuPrefPolicy)
    {
        if (!TryGetActiveScheme(out Guid scheme, out _)) return false;

        int succeeded = 0;
        if (WriteValue(scheme, SUB_PROCESSOR, PERFBOOSTMODE, (uint)Math.Clamp(boostMode, 0, 6), isOnAcPower)) succeeded++;
        if (WriteValue(scheme, SUB_PROCESSOR, PROCFREQMAX, (uint)Math.Max(0, maxFreqMHz), isOnAcPower)) succeeded++;
        if (WriteValue(scheme, SUB_PROCESSOR, CPMINCORES, (uint)Math.Clamp(minCoresPercent, 0, 100), isOnAcPower)) succeeded++;
        if (WriteValue(scheme, SUB_PROCESSOR, CPMAXCORES, (uint)Math.Clamp(maxCoresPercent, 0, 100), isOnAcPower)) succeeded++;
        if (WriteValue(scheme, SUB_PROCESSOR, PROCTHROTTLEMIN, 5u, isOnAcPower)) succeeded++;
        if (WriteValue(scheme, SUB_PROCESSOR, PROCTHROTTLEMAX, (uint)Math.Clamp(maxProcessorStatePercent, 30, 100), isOnAcPower)) succeeded++;
        if (WriteValue(scheme, SUB_PROCESSOR, PERFEPP, (uint)Math.Clamp(eppPercent, 0, 100), isOnAcPower)) succeeded++;
        if (WriteValue(scheme, SUB_PCIEXPRESS, ASPM, (uint)Math.Clamp(pcieAspmLevel, 0, 2), isOnAcPower)) succeeded++;
        if (gpuPrefPolicy.HasValue && WriteValue(scheme, SUB_GRAPHICS, GPUPREFERENCEPOLICY, gpuPrefPolicy.Value, isOnAcPower)) succeeded++;

        PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        TrySetOverlayByEpp(eppPercent);

        RingLogger.Default.Info("Power",
            $"已应用深度电源调度 {succeeded} 项（AC={isOnAcPower}）：Boost={boostMode}, MaxFreq={maxFreqMHz}MHz, Cores={minCoresPercent}-{maxCoresPercent}%, ProcMax={maxProcessorStatePercent}%, EPP={eppPercent}%, ASPM={pcieAspmLevel}");
        return succeeded > 0;
    }

    private static void TrySetOverlayByEpp(int eppPercent)
    {
        try
        {
            var overlay = eppPercent >= 85
                ? OVERLAY_BEST_POWER_EFFICIENCY
                : (eppPercent <= 20 ? OVERLAY_BEST_PERFORMANCE : OVERLAY_BALANCED);
            PowerSetActiveOverlayScheme(overlay);
        }
        catch
        {
            // 低版本 Windows 若不支持 Overlay API 则静默跳过
        }
    }

    private static uint? ReadValue(Guid scheme, Guid subGroup, Guid setting, bool ac)
    {
        uint val;
        uint r = ac
            ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, out val)
            : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, out val);
        return r == 0 ? val : null;
    }

    private static bool WriteValue(Guid scheme, Guid subGroup, Guid setting, uint value, bool ac)
    {
        uint r = ac
            ? PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, value)
            : PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, value);
        return r == 0;
    }
}
