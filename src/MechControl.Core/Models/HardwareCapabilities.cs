namespace MechControl.Core.Models;

/// <summary>
/// 固化本机（MECHREVO JIAOLONG Series-X6xR55xK，8940HX + RTX 5070 Ti）实测硬件安全边界。
/// 数值来源：HKLM\SOFTWARE\OEM\GamingCenter2\SMAPCTable 与原厂实测。
/// </summary>
public static class HardwareCapabilities
{
    public const string ModelName = "MECHREVO JIAOLONG Series";
    public const string BoardName = "JIAOLONG Series-X6xR55xK";
    public const string CpuName = "AMD Ryzen 9 8940HX (16C/32T)";
    public const string IgpuName = "AMD Radeon(TM) 610M";
    public const string DgpuName = "NVIDIA GeForce RTX 5070 Ti Laptop GPU";
    public const string InternalPanelIdHint = "BOE0D55";
    public const string ExternalPanelIdHint = "SKG2783";

    // CPU 功耗与温控安全边界（W / °C）
    public const int CpuSplMin = 15;
    public const int CpuSplMax = 145;
    public const int CpuSpptMin = 15;
    public const int CpuSpptMax = 145;
    public const int CpuFpptMin = 15;
    public const int CpuFpptMax = 174;
    public const int CpuTccMin = 70;
    public const int CpuTccMax = 97;

    // GPU 功耗、温控与超频安全边界（W / °C / MHz）
    public const int GpuDefaultTgp = 65;
    public const int GpuConfigurableTgpMin = 65;
    public const int GpuConfigurableTgpMax = 115;
    public const int GpuDynamicBoostMin = 0;
    public const int GpuDynamicBoostMax = 25; // 115 + 25 = 140W 满血
    public const int GpuTargetTempMin = 75;
    public const int GpuTargetTempMax = 87;
    public const int GpuCoreOffsetMin = -200;
    public const int GpuCoreOffsetMax = 250;
    public const int GpuMemOffsetMin = -1000;
    public const int GpuMemOffsetMax = 1000;

    // 刷新率常量
    public const int InternalRefreshLowHz = 60;
    public const int InternalRefreshHighHz = 240;

    // 风扇曲线安全兜底阈值
    public const int SafetyTempHighC = 90;
    public const int SafetyDutyHighPercent = 80;
    public const int SafetyTempCriticalC = 95;
    public const int SafetyDutyCriticalPercent = 100;

    // 默认路径
    public const string OemControlCenterDir = @"C:\Program Files\OEM\机械革命控制中心\AiStoneService\MyControlCenter";
    public const string ProductionGpuPolicyDir = @"C:\ProgramData\GpuPowerPolicy";
    public const string ProductionManagedAppsPath = ProductionGpuPolicyDir + @"\managed_apps.txt";
}
