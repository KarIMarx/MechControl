using MechControl.Core.Models;

namespace MechControl.Core.Services;

/// <summary>
/// 硬件写入安全护栏。所有 CPU/GPU/EC 参数在提交硬件前必须经本类钳制。
/// </summary>
public static class SafetyGuard
{
    private static volatile bool _ecWriteUnlocked;

    public static bool IsEcWriteUnlocked
    {
        get => _ecWriteUnlocked;
        set => _ecWriteUnlocked = value;
    }

    public static void EnsureEcWriteAllowed(string actionDescription)
    {
        if (!_ecWriteUnlocked)
        {
            throw new InvalidOperationException(
                $"EC 硬件写入已处于安全锁定状态（已拦截：{actionDescription}）。" +
                "请先以管理员身份运行 MechControl.Probe.exe 核验寄存器读数，并在“系统与接管”页面显式解锁。");
        }
    }

    public static int ClampSplW(int w) => Math.Clamp(w, HardwareCapabilities.CpuSplMin, HardwareCapabilities.CpuSplMax);
    public static int ClampSpptW(int w) => Math.Clamp(w, HardwareCapabilities.CpuSpptMin, HardwareCapabilities.CpuSpptMax);
    public static int ClampFpptW(int w) => Math.Clamp(w, HardwareCapabilities.CpuFpptMin, HardwareCapabilities.CpuFpptMax);
    public static int ClampCpuTccC(int c) => Math.Clamp(c, HardwareCapabilities.CpuTccMin, HardwareCapabilities.CpuTccMax);

    public static int ClampGpuCtgpW(int w) => Math.Clamp(w, HardwareCapabilities.GpuConfigurableTgpMin, HardwareCapabilities.GpuConfigurableTgpMax);
    public static int ClampGpuDbW(int w) => Math.Clamp(w, HardwareCapabilities.GpuDynamicBoostMin, HardwareCapabilities.GpuDynamicBoostMax);
    public static int ClampGpuTargetTempC(int c) => Math.Clamp(c, HardwareCapabilities.GpuTargetTempMin, HardwareCapabilities.GpuTargetTempMax);
    public static int ClampGpuCoreOffsetMHz(int mhz) => Math.Clamp(mhz, HardwareCapabilities.GpuCoreOffsetMin, HardwareCapabilities.GpuCoreOffsetMax);
    public static int ClampGpuMemOffsetMHz(int mhz) => Math.Clamp(mhz, HardwareCapabilities.GpuMemOffsetMin, HardwareCapabilities.GpuMemOffsetMax);

    public static int ClampPercent(int p) => Math.Clamp(p, 0, 100);
    public static int ClampBoostMode(int mode) => Math.Clamp(mode, 0, 6);

    public static PerformanceProfile SanitizeProfile(PerformanceProfile raw)
    {
        var p = raw.Clone();
        p.SplW = ClampSplW(p.SplW);
        p.SpptW = Math.Max(ClampSpptW(p.SpptW), p.SplW);
        p.FpptW = Math.Max(ClampFpptW(p.FpptW), p.SpptW);
        p.TccTargetC = ClampCpuTccC(p.TccTargetC);
        p.BoostMode = ClampBoostMode(p.BoostMode);
        p.MaxCpuFreqMHz = p.MaxCpuFreqMHz <= 0 ? 0 : Math.Clamp(p.MaxCpuFreqMHz, 1200, 6000);
        p.MinCoresPercent = Math.Clamp(p.MinCoresPercent, 5, 100);
        p.MaxCoresPercent = Math.Max(Math.Clamp(p.MaxCoresPercent, 10, 100), p.MinCoresPercent);
        p.MaxProcessorStatePercent = Math.Clamp(p.MaxProcessorStatePercent, 30, 100);
        p.PcieAspmLevel = Math.Clamp(p.PcieAspmLevel, 0, 2);
        p.EppPercent = ClampPercent(p.EppPercent);
        p.ScreenBrightnessPercent = p.ScreenBrightnessPercent < 0 ? -1 : Math.Clamp(p.ScreenBrightnessPercent, 5, 100);
        p.ConfigurableTgpW = ClampGpuCtgpW(p.ConfigurableTgpW);
        p.DynamicBoostW = ClampGpuDbW(p.DynamicBoostW);
        p.TargetTempC = ClampGpuTargetTempC(p.TargetTempC);
        p.CoreClockOffsetMHz = ClampGpuCoreOffsetMHz(p.CoreClockOffsetMHz);
        p.MemClockOffsetMHz = ClampGpuMemOffsetMHz(p.MemClockOffsetMHz);
        return p;
    }
}
