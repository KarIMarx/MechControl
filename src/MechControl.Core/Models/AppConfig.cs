namespace MechControl.Core.Models;

/// <summary>
/// 应用持久化配置（存储于 %APPDATA%\MechControl\config.json）。
/// </summary>
public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 2;

    // 界面偏好
    public bool StartInSimpleMode { get; set; } = true;
    public bool SimpleFlyoutPinned { get; set; } = false;
    /// <summary>开机自动启动（最高权限静默托盘，防拔电强杀）。</summary>
    public bool AutoStartEnabled { get; set; } = true;

    // 安全与电池偏好
    /// <summary>EC 硬件写锁，默认关闭（只读安全模式），经 Probe 实测核验后由用户显式解锁。</summary>
    public bool EcWriteUnlocked { get; set; } = false;
    /// <summary>强制启用 90°C >= 80% / 95°C = 100% 高温风扇兜底。</summary>
    public bool HighTempSafetyFallback { get; set; } = true;
    /// <summary>用户偏好：保持电池正常充满，不开启充电上限截断。</summary>
    public bool KeepBatteryFullCharge { get; set; } = true;

    // 自动化与电源联动
    public bool AutomationEnabled { get; set; } = true;
    public bool AutoSwitchInternalRefreshRate { get; set; } = true;
    public int InternalRefreshRateAcHz { get; set; } = HardwareCapabilities.InternalRefreshHighHz;
    public int InternalRefreshRateDcHz { get; set; } = HardwareCapabilities.InternalRefreshLowHz;
    public bool AutoSwitchUserGpuPreferences { get; set; } = true;
    public bool AutoSwitchNvidiaOptimus { get; set; } = true;

    // 当前选中的档位与默认回退档位
    public string ActiveProfileId { get; set; } = "quiet_custom";
    public string DefaultAcProfileId { get; set; } = "quiet_custom";
    public string DefaultDcProfileId { get; set; } = "silent";
    /// <summary>切入省电档前的屏幕亮度基线（跨重启记住以便离档恢复）。</summary>
    public int? SavedBrightnessBeforeProfile { get; set; }

    // 受管高负载应用清单（浏览器默认不加入）
    public List<string> ManagedHighPerfApps { get; set; } = new();

    // 键盘光效、悬浮 HUD、外观主题与网络监控偏好
    public KeyboardLightingConfig KeyboardLighting { get; set; } = new();
    public HudOverlayConfig Hud { get; set; } = new();
    public UiThemeConfig Theme { get; set; } = new();
    public string SelectedNetworkAdapterId { get; set; } = NetworkSnapshot.PhysicalAllAdapterId;

    // 性能档位、风扇曲线、自动化规则
    public List<PerformanceProfile> Profiles { get; set; } = PerformanceProfile.CreateDefaultProfiles();
    public List<FanCurveProfile> FanCurves { get; set; } = new()
    {
        FanCurveProfile.CreatePassiveBatteryCurve(),
        FanCurveProfile.CreateSilentFallback(),
        new FanCurveProfile(),
        FanCurveProfile.CreateUltimateFallback()
    };
    public List<AutomationRule> AutomationRules { get; set; } = AutomationRule.CreateDefaultRules();

    public static AppConfig CreateDefault() => new();
}
