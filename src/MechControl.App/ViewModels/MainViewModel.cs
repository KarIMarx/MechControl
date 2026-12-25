using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using MechControl.App.Helpers;
using MechControl.Core.Logging;
using MechControl.Core.Models;
using MechControl.Core.Services;
using MechControl.Hardware.Display;
using MechControl.Hardware.Ec;
using MechControl.Hardware.Keyboard;
using MechControl.Hardware.Network;
using MechControl.Hardware.Nvidia;
using MechControl.Hardware.Power;
using MechControl.Hardware.SystemControl;
using MechControl.Hardware.Telemetry;
using MediaColor = System.Windows.Media.Color;

namespace MechControl.App.ViewModels;

/// <summary>下拉选项中文展示与强类型值映射。</summary>
public sealed record SelectOption<T>(string Label, T Value)
{
    public override string ToString() => Label;
}

/// <summary>
/// 全局单一状态中心 ViewModel，简单模式浮窗与详尽模式 8 页控制台完全共享实时状态。
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly ConfigStore _configStore = new();
    private readonly NvidiaGpuController _gpu = new();
    private readonly EcController _ec = new();
    private readonly KeyboardRgbController _keyboard;
    private readonly WasapiLoopbackAudioSampler _audioSampler = new();
    private readonly ScreenAmbientColorSampler _ambientSampler = new();
    private readonly NetworkMonitorService _network = new();
    private readonly EcHotkeyListener _hotkey = new();
    private readonly DisplayManager _display = new();
    private readonly WindowsPowerManager _power = new();
    private readonly PowerEventMonitor _powerEvents = new();
    private readonly OemTakeoverManager _takeover = new();
    private readonly TelemetryService _telemetry;
    private readonly AutomationEngine _automation = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _configSaveDebounce;

    private AppConfig _config;
    private TelemetrySnapshot _latestSnapshot = new();
    private NetworkSnapshot _latestNetwork = new();
    private OemServiceStatus _oemStatus = new();
    private PerformanceProfile? _selectedProfile;
    private FanCurveProfile? _selectedCurve;
    private AutomationRule? _selectedRule;
    private string _statusMessage = "就绪";
    private string _activePageTitle = "实时仪表盘";
    private bool _startupTaskEnabled;
    private bool _isDetailedVisible;
    private bool _isSimpleVisible;
    private bool _isHudVisible;
    private bool _backgroundStarted;
    private int _isPolling;
    private long _pollStartedTicks;
    private long _profileApplySeq;
    private bool _automationSeeded;
    private bool _startMinimized;
    private readonly SemaphoreSlim _ecIoLock = new(1, 1);
    private CancellationTokenSource? _bgCts;
    private volatile bool _needEcSlowRefresh = true;
    private MediaColor _previewColor = MediaColor.FromRgb(0x38, 0xBD, 0xF8);
    private bool _keyboardHwProbed;
    private bool _keyboardHwSupported;
    private string _keyboardHwStatusText = "待初始化";
    private double _latestNetworkTotalBps;
    private string _activeProfileAccentHex = "#38BDF8";
    private bool _isOnAcPowerCached = true;
    private double? _latestCpuTempCached;
    private double? _latestGpuTempCached;
    private string _activeProfileIdCached = "quiet_custom";
    private double _netWindowPeakDown;
    private double _netWindowPeakUp;
    private bool _keyboardSuppressedByProfile;

    private const int HistoryCapacity = 60;
    private readonly List<double> _cpuTempHistory = new(HistoryCapacity);
    private readonly List<double> _gpuTempHistory = new(HistoryCapacity);
    private readonly List<double> _gpuPowerHistory = new(HistoryCapacity);
    private readonly List<double> _gpuUsageHistory = new(HistoryCapacity);
    private readonly List<double> _netDownHistory = new(HistoryCapacity);
    private readonly List<double> _netUpHistory = new(HistoryCapacity);

    public IReadOnlyList<double> CpuTempHistory => _cpuTempHistory;
    public IReadOnlyList<double> GpuTempHistory => _gpuTempHistory;
    public IReadOnlyList<double> GpuPowerHistory => _gpuPowerHistory;
    public IReadOnlyList<double> GpuUsageHistory => _gpuUsageHistory;
    public IReadOnlyList<double> NetDownHistory => _netDownHistory;
    public IReadOnlyList<double> NetUpHistory => _netUpHistory;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<TelemetrySnapshot>? TelemetryUpdated;
    public event Action<NetworkSnapshot>? NetworkUpdated;
    public event Action<string, string>? OsdRequested;
    public event Action? RequestShowDetailed;
    public event Action? RequestShowSimple;
    public event Action? RequestNavigateGpuPage;
    public event Action<string>? RequestSnapHudCorner;

    public ObservableCollection<PerformanceProfile> Profiles { get; } = new();
    public ObservableCollection<FanCurveProfile> FanCurves { get; } = new();
    public ObservableCollection<AutomationRule> AutomationRules { get; } = new();
    public ObservableCollection<string> ManagedApps { get; } = new();
    public ObservableCollection<GpuProcessInfo> ActiveGpuProcesses { get; } = new();
    public ObservableCollection<DisplayDeviceInfo> Displays { get; } = new();
    public ObservableCollection<NetworkAdapterInfo> NetworkAdapters { get; } = new();
    public ObservableCollection<SelectOption<string>> NetworkAdapterOptions { get; } = new();
    public ObservableCollection<LogEntry> Logs { get; } = new();

    public AppConfig Config => _config;
    public TelemetrySnapshot Snapshot => _latestSnapshot;
    public OemServiceStatus OemStatus => _oemStatus;
    public bool IsAdmin => OemTakeoverManager.IsRunningAsAdmin();

    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    public string ActivePageTitle
    {
        get => _activePageTitle;
        set
        {
            if (_activePageTitle == value) return;
            _activePageTitle = value;
            OnPropertyChanged();
        }
    }

    public bool EcWriteUnlocked
    {
        get => _config.EcWriteUnlocked;
        set
        {
            _config.EcWriteUnlocked = value;
            SafetyGuard.IsEcWriteUnlocked = value;
            SaveConfig();
            OnPropertyChanged();
            UpdateKeyboardStatusText();
            _keyboard.InvalidateHardwareCache();
            StatusMessage = value ? "已解锁 EC 硬件写入（受 SafetyGuard 边界保护）" : "已开启 EC 写入安全锁（只读安全模式）";
            RingLogger.Default.Info("Safety", StatusMessage);
        }
    }

    public bool HighTempSafetyFallback
    {
        get => _config.HighTempSafetyFallback;
        set
        {
            _config.HighTempSafetyFallback = value;
            SaveConfig();
            OnPropertyChanged();
        }
    }

    public bool AutomationEnabled
    {
        get => _config.AutomationEnabled;
        set
        {
            _config.AutomationEnabled = value;
            SaveConfig();
            OnPropertyChanged();
            StatusMessage = value ? "自动化场景引擎已启用" : "自动化场景引擎已暂停";
        }
    }

    public bool AutoSwitchInternalRefreshRate
    {
        get => _config.AutoSwitchInternalRefreshRate;
        set { _config.AutoSwitchInternalRefreshRate = value; SaveConfig(); OnPropertyChanged(); }
    }

    public bool AutoSwitchUserGpuPreferences
    {
        get => _config.AutoSwitchUserGpuPreferences;
        set { _config.AutoSwitchUserGpuPreferences = value; SaveConfig(); OnPropertyChanged(); }
    }

    public bool AutoSwitchNvidiaOptimus
    {
        get => _config.AutoSwitchNvidiaOptimus;
        set { _config.AutoSwitchNvidiaOptimus = value; SaveConfig(); OnPropertyChanged(); }
    }

    public bool StartupTaskEnabled
    {
        get => _startupTaskEnabled;
        set
        {
            _startupTaskEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StartupStatusText));
        }
    }

    public string StartupStatusText => _startupTaskEnabled ? "已开启" : "未开启";
    public bool CanElevate => !IsAdmin;
    public string TakeoverButtonText => _oemStatus.IsFullyTakenOver ? "重新检测并停用冲突服务" : "一键停用冲突后台服务";

    // 下拉选项（中文标签 + 强类型枚举/数值）
    public IReadOnlyList<SelectOption<FanControlMode>> FanModeOptions { get; } = new[]
    {
        new SelectOption<FanControlMode>("自动控制", FanControlMode.Auto),
        new SelectOption<FanControlMode>("自定义曲线", FanControlMode.CustomCurve),
        new SelectOption<FanControlMode>("强冷 Boost", FanControlMode.Boost)
    };

    public IReadOnlyList<SelectOption<NvidiaOptimusMode>> OptimusModeOptions { get; } = new[]
    {
        new SelectOption<NvidiaOptimusMode>("随电源自动", NvidiaOptimusMode.AutoByPower),
        new SelectOption<NvidiaOptimusMode>("强制独显优先", NvidiaOptimusMode.ForceDgpu),
        new SelectOption<NvidiaOptimusMode>("节能核显优先", NvidiaOptimusMode.PreferIgpu),
        new SelectOption<NvidiaOptimusMode>("驱动默认", NvidiaOptimusMode.DriverDefault)
    };

    public IReadOnlyList<SelectOption<int>> RefreshRateOptions { get; } = new[]
    {
        new SelectOption<int>("保持不变", 0),
        new SelectOption<int>("60 Hz（省电）", 60),
        new SelectOption<int>("240 Hz（电竞）", 240),
        new SelectOption<int>("300 Hz（极速）", 300)
    };

    public IReadOnlyList<SelectOption<PowerSourceCondition>> PowerConditionOptions { get; } = new[]
    {
        new SelectOption<PowerSourceCondition>("任意", PowerSourceCondition.Any),
        new SelectOption<PowerSourceCondition>("仅插电 (AC)", PowerSourceCondition.AcOnly),
        new SelectOption<PowerSourceCondition>("仅电池 (DC)", PowerSourceCondition.DcOnly)
    };

    public IReadOnlyList<SelectOption<ExternalMonitorCondition>> MonitorConditionOptions { get; } = new[]
    {
        new SelectOption<ExternalMonitorCondition>("任意", ExternalMonitorCondition.Any),
        new SelectOption<ExternalMonitorCondition>("已接外接屏", ExternalMonitorCondition.Connected),
        new SelectOption<ExternalMonitorCondition>("未接外接屏", ExternalMonitorCondition.Disconnected)
    };

    public IReadOnlyList<SelectOption<NvidiaOptimusMode?>> OverrideOptimusOptions { get; } = new[]
    {
        new SelectOption<NvidiaOptimusMode?>("不覆盖", null),
        new SelectOption<NvidiaOptimusMode?>("随电源自动", NvidiaOptimusMode.AutoByPower),
        new SelectOption<NvidiaOptimusMode?>("强制独显优先", NvidiaOptimusMode.ForceDgpu),
        new SelectOption<NvidiaOptimusMode?>("节能核显优先", NvidiaOptimusMode.PreferIgpu),
        new SelectOption<NvidiaOptimusMode?>("驱动默认", NvidiaOptimusMode.DriverDefault)
    };

    public IReadOnlyList<SelectOption<int?>> OverrideRefreshRateOptions { get; } = new[]
    {
        new SelectOption<int?>("不覆盖", null),
        new SelectOption<int?>("60 Hz", 60),
        new SelectOption<int?>("240 Hz", 240),
        new SelectOption<int?>("300 Hz", 300)
    };

    public IReadOnlyList<SelectOption<int>> PcieAspmOptions { get; } = new[]
    {
        new SelectOption<int>("关闭（最高性能）", 0),
        new SelectOption<int>("中等节能", 1),
        new SelectOption<int>("最大节能（极限续航）", 2)
    };

    public string ActiveFanMode
    {
        get
        {
            if (_latestSnapshot.LiveEcPowerSummary.Contains("强冷", StringComparison.Ordinal))
                return FanControlMode.Boost.ToString();
            return (ActiveProfile?.FanControlMode ?? FanControlMode.Auto).ToString();
        }
    }

    public string ActiveOptimusMode
    {
        get
        {
            string state = _latestSnapshot.NvapiOptimusState ?? string.Empty;
            if (state.Contains("1/1", StringComparison.Ordinal)) return NvidiaOptimusMode.ForceDgpu.ToString();
            if (state.Contains("0/0", StringComparison.Ordinal)) return NvidiaOptimusMode.PreferIgpu.ToString();
            if (state.Contains("默认", StringComparison.Ordinal) || state.Contains("未设置", StringComparison.Ordinal))
                return NvidiaOptimusMode.DriverDefault.ToString();
            return (ActiveProfile?.OptimusMode ?? NvidiaOptimusMode.DriverDefault).ToString();
        }
    }

    public int InternalPanelRefreshRateHz =>
        _latestSnapshot.Displays.FirstOrDefault(d => d.IsInternalPanel)?.CurrentRefreshRateHz ?? 0;

    private static readonly int[] DefaultInternalRates = { 60, 240 };

    public IReadOnlyList<int> InternalPanelSupportedRates
    {
        get
        {
            var rates = _latestSnapshot.Displays.FirstOrDefault(d => d.IsInternalPanel)?.SupportedRefreshRatesHz;
            return (rates != null && rates.Count > 0) ? rates : DefaultInternalRates;
        }
    }

    public string InternalAutoRefreshLabel
    {
        get
        {
            int maxHz = InternalPanelSupportedRates.Max();
            return $"插拔电源自动切换内置屏 60Hz / {maxHz}Hz";
        }
    }

    public bool WinKeyLocked => _latestSnapshot.WinKeyLocked == true;

    public PerformanceProfile? SelectedProfile
    {
        get => _selectedProfile;
        set { _selectedProfile = value; OnPropertyChanged(); }
    }

    public FanCurveProfile? SelectedCurve
    {
        get => _selectedCurve;
        set { _selectedCurve = value; OnPropertyChanged(); }
    }

    public AutomationRule? SelectedRule
    {
        get => _selectedRule;
        set { _selectedRule = value; OnPropertyChanged(); }
    }

    public string ActiveProfileId => _config.ActiveProfileId;
    public PerformanceProfile? ActiveProfile => Profiles.FirstOrDefault(p => p.Id == _config.ActiveProfileId) ?? Profiles.FirstOrDefault();

    // 便捷展示属性（等宽数字显示防抖动）
    public string PowerBadgeText => _latestSnapshot.IsOnAcPower ? "AC 插电" : "DC 电池";
    public string AdminBadgeText => IsAdmin ? "管理员" : "标准权限";
    public string TakeoverBadgeText => _oemStatus.IsFullyTakenOver ? "已停用冲突服务" : "后台服务运行中";
    public string CpuTempText => _latestSnapshot.CpuTempC.HasValue ? $"{_latestSnapshot.CpuTempC:F1}°C" : "--°C";
    public string CpuUsageText => $"{_latestSnapshot.CpuUsagePercent:F0}%";
    public string CpuPowerText => _latestSnapshot.CpuPowerW.HasValue ? $"{_latestSnapshot.CpuPowerW:F1} W" : "-- W";
    public string CpuUsageAndPowerText => _latestSnapshot.CpuPowerW.HasValue
        ? $"占用 {_latestSnapshot.CpuUsagePercent:F0}% · {_latestSnapshot.CpuPowerW:F1} W"
        : $"占用 {_latestSnapshot.CpuUsagePercent:F0}%";
    public string CpuFreqText => _latestSnapshot.CpuFreqMHz > 0 ? $"{_latestSnapshot.CpuFreqMHz / 1000.0:F2} GHz" : "-- GHz";
    public string RamSummaryText => _latestSnapshot.RamTotalGB > 0
        ? $"{_latestSnapshot.RamUsedGB:F1} / {_latestSnapshot.RamTotalGB:F1} GB ({_latestSnapshot.RamUsagePercent}%)"
        : "-- GB";

    // 悬浮性能 HUD 绑定属性
    public HudOverlayConfig HudConfig => _config.Hud;

    // 外观主题与自定义背景绑定属性
    public UiThemeConfig ThemeConfig => _config.Theme;
    public bool IsDarkModeSelected => _config.Theme.ThemeMode == AppThemeMode.Dark;
    public bool IsLightModeSelected => _config.Theme.ThemeMode == AppThemeMode.Light;
    public bool IsFollowSystemSelected => _config.Theme.ThemeMode == AppThemeMode.FollowSystem;
    public bool IsEffectiveDark => ThemeManager.IsDarkEffective;
    public bool IsEffectiveLight => !ThemeManager.IsDarkEffective;
    public bool IsBackgroundSolid => _config.Theme.BackgroundMode == AppBackgroundMode.Solid;
    public bool IsBackgroundGradient => _config.Theme.BackgroundMode == AppBackgroundMode.BuiltInGradient;
    public bool IsBackgroundCustomImage => _config.Theme.BackgroundMode == AppBackgroundMode.CustomImage;
    public bool HasCustomBackgroundLayer => _config.Theme.BackgroundMode != AppBackgroundMode.Solid;
    public string CustomBackgroundFileDisplay => string.IsNullOrWhiteSpace(_config.Theme.CustomBackgroundImagePath)
        ? "未选择图片"
        : Path.GetFileName(_config.Theme.CustomBackgroundImagePath);
    public string QuickDarkLightButtonLabel => ThemeManager.IsDarkEffective ? "浅色" : "深色";
    public string AccentColorHex => _config.Theme.AccentColorHex;
    public BuiltInWallpaperPreset BuiltInWallpaper => _config.Theme.BuiltInWallpaper;
    public string HudToggleButtonText => _config.Hud.Enabled ? "HUD：开启" : "HUD：关闭";
    public string HudLockButtonText => _config.Hud.ClickThrough ? "解锁拖拽" : "锁定穿透";
    public string HudGpuLine
    {
        get
        {
            string t = _latestSnapshot.GpuTempC.HasValue ? $"{_latestSnapshot.GpuTempC:F1}°C" : "--°C";
            string u = _latestSnapshot.GpuUsagePercent.HasValue ? $"{_latestSnapshot.GpuUsagePercent,3}%" : " --%";
            string p = _latestSnapshot.GpuPowerW.HasValue ? $"{_latestSnapshot.GpuPowerW:F1}W" : "--W";
            string f = _latestSnapshot.GpuCoreClockMHz.HasValue ? $"{_latestSnapshot.GpuCoreClockMHz}MHz" : "--MHz";
            return $"{t}  {u}  {p}  {f}";
        }
    }
    public string HudVramLine
    {
        get
        {
            string used = _latestSnapshot.GpuMemoryUsedMB.HasValue ? $"{_latestSnapshot.GpuMemoryUsedMB:F0}" : "--";
            string tot = _latestSnapshot.GpuMemoryTotalMB.HasValue ? $"{_latestSnapshot.GpuMemoryTotalMB:F0}MB" : "--MB";
            string clk = _latestSnapshot.GpuMemClockMHz.HasValue ? $"{_latestSnapshot.GpuMemClockMHz}MHz" : "--MHz";
            return $"{used}/{tot}  {clk}";
        }
    }
    public string HudCpuLine
    {
        get
        {
            string t = _latestSnapshot.CpuTempC.HasValue ? $"{_latestSnapshot.CpuTempC:F1}°C" : "--°C";
            string u = $"{_latestSnapshot.CpuUsagePercent,3:F0}%";
            string p = _latestSnapshot.CpuPowerW.HasValue ? $"{_latestSnapshot.CpuPowerW:F1}W" : "--W";
            string f = _latestSnapshot.CpuFreqMHz > 0 ? $"{_latestSnapshot.CpuFreqMHz / 1000.0:F2}GHz" : "--GHz";
            return $"{t}  {u}  {p}  {f}";
        }
    }
    public string HudRamLine => _latestSnapshot.RamTotalGB > 0
        ? $"{_latestSnapshot.RamUsedGB:F1}/{_latestSnapshot.RamTotalGB:F1}GB  {_latestSnapshot.RamUsagePercent}%"
        : "--GB";
    public string HudFanLine => _latestSnapshot.CpuFanRpm.HasValue || _latestSnapshot.GpuFanRpm.HasValue
        ? $"C {_latestSnapshot.CpuFanRpm?.ToString() ?? "--"}  G {_latestSnapshot.GpuFanRpm?.ToString() ?? "--"} RPM"
        : (IsAdmin ? "-- RPM" : "需提权");
    public string HudNetLine => $"↓{NetworkFormatHelper.FormatSpeed(_latestNetwork.DownloadBytesPerSec)}  ↑{NetworkFormatHelper.FormatSpeed(_latestNetwork.UploadBytesPerSec)}";
    public string HudHorizontalLine
    {
        get
        {
            var parts = new List<string>(6);
            if (_config.Hud.ShowGpu) parts.Add($"GPU {HudGpuLine}");
            if (_config.Hud.ShowGpuVram) parts.Add($"MEM {HudVramLine}");
            if (_config.Hud.ShowCpu) parts.Add($"CPU {HudCpuLine}");
            if (_config.Hud.ShowRam) parts.Add($"RAM {HudRamLine}");
            if (_config.Hud.ShowFans) parts.Add($"FAN {HudFanLine}");
            if (_config.Hud.ShowNetwork) parts.Add($"NET {HudNetLine}");
            return parts.Count > 0 ? string.Join("  │  ", parts) : "MechControl HUD";
        }
    }
    public string GpuTempText => _latestSnapshot.GpuTempC.HasValue ? $"{_latestSnapshot.GpuTempC:F1}°C" : "--°C";
    public string GpuPowerText => _latestSnapshot.GpuPowerW.HasValue ? $"{_latestSnapshot.GpuPowerW:F1} W" : "-- W";
    public string GpuUsageText => _latestSnapshot.GpuUsagePercent.HasValue ? $"{_latestSnapshot.GpuUsagePercent}%" : "--%";
    public string GpuClocksText => _latestSnapshot.GpuCoreClockMHz.HasValue ? $"{_latestSnapshot.GpuCoreClockMHz} / {_latestSnapshot.GpuMemClockMHz} MHz" : "-- MHz";
    public string GpuVramText => _latestSnapshot.GpuMemoryUsedMB.HasValue ? $"{_latestSnapshot.GpuMemoryUsedMB:F0} / {_latestSnapshot.GpuMemoryTotalMB:F0} MB" : "-- MB";
    public string CpuFanText => _latestSnapshot.CpuFanRpm.HasValue ? $"{_latestSnapshot.CpuFanRpm} RPM" : (IsAdmin ? "-- RPM" : "需提权");
    public string GpuFanText => _latestSnapshot.GpuFanRpm.HasValue ? $"{_latestSnapshot.GpuFanRpm} RPM" : (IsAdmin ? "-- RPM" : "需提权");
    public string BatteryText => $"{_latestSnapshot.BatteryPercent}%{(_latestSnapshot.IsCharging ? " 充电中" : "")}";
    public string ActiveGpuProcessCountText => $"{ActiveGpuProcesses.Count} 个活跃独显进程";
    public string OptimuStateText => _latestSnapshot.NvapiOptimusState;
    public string LiveEcPowerSummary => _latestSnapshot.LiveEcPowerSummary;
    public string LogFilePath => RingLogger.Default.LogFilePath;

    // 键盘光效绑定属性
    public KeyboardLightingConfig KeyboardConfig => _config.KeyboardLighting;
    public bool IsKeyboardBacklightOn => !_keyboardSuppressedByProfile && _config.KeyboardLighting.Enabled && _config.KeyboardLighting.Effect != KeyboardEffectMode.Off;
    public string KeyboardPowerToggleText => IsKeyboardBacklightOn ? "背光：开启" : "背光：关闭";
    public string KeyboardHardwareStatusText => _keyboardHwStatusText;
    public bool KeyboardHardwareSupported => _keyboardHwSupported;
    public string ActiveKeyboardEffectName => IsKeyboardBacklightOn
        ? KeyboardEffectMath.GetEffectDisplayName(_config.KeyboardLighting.Effect)
        : "已关闭";
    public MediaColor PreviewColor
    {
        get => _previewColor;
        private set
        {
            if (_previewColor == value) return;
            _previewColor = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PreviewHexText));
            OnPropertyChanged(nameof(PreviewRgbText));
        }
    }
    public string PreviewHexText => $"#{_previewColor.R:X2}{_previewColor.G:X2}{_previewColor.B:X2}";
    public string PreviewRgbText => $"R {_previewColor.R} · G {_previewColor.G} · B {_previewColor.B}";

    // 网络监控绑定属性
    public NetworkSnapshot NetworkSnapshot => _latestNetwork;
    private SelectOption<string>? _selectedNetworkAdapterOption;
    public SelectOption<string>? SelectedNetworkAdapterOption
    {
        get => _selectedNetworkAdapterOption;
        set
        {
            if (value == null || _selectedNetworkAdapterOption?.Value == value.Value) return;
            _selectedNetworkAdapterOption = value;
            OnPropertyChanged();
            SelectedNetworkAdapterId = value.Value;
        }
    }
    public string SelectedNetworkAdapterId
    {
        get => _config.SelectedNetworkAdapterId;
        set
        {
            string next = string.IsNullOrWhiteSpace(value) ? NetworkSnapshot.PhysicalAllAdapterId : value;
            if (_config.SelectedNetworkAdapterId == next) return;
            _config.SelectedNetworkAdapterId = next;
            SaveConfig();
            _network.ResetSessionCounters();
            _netDownHistory.Clear();
            _netUpHistory.Clear();
            _netWindowPeakDown = 0;
            _netWindowPeakUp = 0;
            OnPropertyChanged();
            RaiseNetworkProperties();
            StatusMessage = "已切换网络监控目标";
            TriggerPollAsync();
        }
    }
    public string NetDownSpeedText => NetworkFormatHelper.FormatSpeed(_latestNetwork.DownloadBytesPerSec);
    public string NetDownMbpsText => NetworkFormatHelper.FormatMbps(_latestNetwork.DownloadBytesPerSec);
    public string NetDownPeakText => $"60s 峰值 {NetworkFormatHelper.FormatSpeed(_netWindowPeakDown)}";
    public string NetUpSpeedText => NetworkFormatHelper.FormatSpeed(_latestNetwork.UploadBytesPerSec);
    public string NetUpMbpsText => NetworkFormatHelper.FormatMbps(_latestNetwork.UploadBytesPerSec);
    public string NetUpPeakText => $"60s 峰值 {NetworkFormatHelper.FormatSpeed(_netWindowPeakUp)}";
    public string NetSessionTotalText => NetworkFormatHelper.FormatBytes(_latestNetwork.SessionReceivedBytes + _latestNetwork.SessionSentBytes);
    public string NetSessionDetailText => $"↓ {NetworkFormatHelper.FormatBytes(_latestNetwork.SessionReceivedBytes)} · ↑ {NetworkFormatHelper.FormatBytes(_latestNetwork.SessionSentBytes)}";
    public string NetLinkSpeedText => _latestNetwork.ActiveLinkSpeedMbps > 0
        ? (_latestNetwork.ActiveLinkSpeedMbps >= 1000 ? $"{_latestNetwork.ActiveLinkSpeedMbps / 1000.0:0.##} Gbps" : $"{_latestNetwork.ActiveLinkSpeedMbps:F0} Mbps")
        : "--";
    public string NetIpv4Text => $"IPv4 {_latestNetwork.ActiveIpv4}";
    public string NetConnectionsText => $"TCP {_latestNetwork.ActiveTcpConnections} · UDP {_latestNetwork.ActiveUdpListeners}";
    public string NetActiveAdapterSummary => _latestNetwork.ActiveAdapterName;

    public MainViewModel(bool isSmokeTest = false)
    {
        _config = _configStore.LoadOrCreateDefault();
        SafetyGuard.IsEcWriteUnlocked = _config.EcWriteUnlocked;
        _statusMessage = "就绪";

        foreach (var p in _config.Profiles) Profiles.Add(p);
        foreach (var c in _config.FanCurves) FanCurves.Add(c);
        foreach (var r in _config.AutomationRules) AutomationRules.Add(r);
        foreach (var a in _config.ManagedHighPerfApps) ManagedApps.Add(a);

        SelectedProfile = ActiveProfile;
        SelectedCurve = FanCurves.FirstOrDefault(c => c.Id == ActiveProfile?.FanCurveId) ?? FanCurves.FirstOrDefault();
        SelectedRule = AutomationRules.FirstOrDefault();

        _activeProfileIdCached = ActiveProfile?.Id ?? "quiet_custom";
        _activeProfileAccentHex = ActiveProfile?.AccentHex ?? "#38BDF8";
        _keyboardSuppressedByProfile = ActiveProfile?.DisableKeyboardBacklight == true;

        _telemetry = new TelemetryService(_gpu, _ec, _display, _power);
        _keyboard = new KeyboardRgbController(_ec);
        _keyboard.PreviewColorChanged += OnKeyboardPreviewChanged;

        _configSaveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _configSaveDebounce.Tick += (_, _) =>
        {
            _configSaveDebounce.Stop();
            SaveConfig();
        };

        _config.KeyboardLighting.PropertyChanged += OnKeyboardConfigChanged;
        _config.Hud.PropertyChanged += OnHudConfigChanged;
        _config.Theme.PropertyChanged += OnThemeConfigChanged;
        SyncDynamicKeyboardSamplers();

        NetworkAdapterOptions.Add(new SelectOption<string>("物理网卡合计（不含 TUN）", NetworkSnapshot.PhysicalAllAdapterId));
        NetworkAdapterOptions.Add(new SelectOption<string>("全部活动网卡", NetworkSnapshot.AllAdaptersId));
        _selectedNetworkAdapterOption = NetworkAdapterOptions.FirstOrDefault(o => o.Value == _config.SelectedNetworkAdapterId) ?? NetworkAdapterOptions[0];

        // 初始预览颜色
        var initFrame = KeyboardEffectMath.ComputeFrame(_config.KeyboardLighting, BuildKeyboardInputs());
        _previewColor = MediaColor.FromRgb(initFrame.R, initFrame.G, initFrame.B);
        UpdateKeyboardStatusText();

        foreach (var entry in RingLogger.Default.GetSnapshot()) Logs.Add(entry);
        RingLogger.Default.EntryAdded += OnLogAdded;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => TriggerPollAsync();

        if (isSmokeTest)
        {
            // 烟雾测试执行一次只读快照校验，不注册后台事件
            PollTelemetry();
            _latestNetwork = _network.Sample(_config.SelectedNetworkAdapterId);
            SyncNetworkCollections(_latestNetwork.Adapters);
            RaiseNetworkProperties();
        }
    }

    /// <summary>
    /// 在窗口与托盘图标就绪后异步启动后台服务与 1Hz 采样，保证界面瞬开零阻塞。
    /// </summary>
    public void StartBackgroundServices(bool startMinimized = false)
    {
        if (_backgroundStarted) return;
        _backgroundStarted = true;
        _startMinimized = startMinimized;
        _bgCts = new CancellationTokenSource();

        _powerEvents.PowerLineChanged += OnPowerLineChanged;
        _powerEvents.SystemResumed += OnSystemResumed;
        _powerEvents.DisplayChanged += OnDisplayChanged;
        _powerEvents.Start();

        // 后台一次性初始化原厂接管状态、开机自启（含自动升级电池安全 XML）与 EC 热键监听
        Task.Run(async () =>
        {
            var oem = _takeover.QueryStatus();
            string exePath = Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
            bool startupEn = StartupTaskManager.IsEnabled();

            if (IsAdmin && _config.AutoStartEnabled && !string.IsNullOrEmpty(exePath))
            {
                if (!startupEn || StartupTaskManager.NeedsUpgrade(exePath))
                {
                    var (ok, msg) = StartupTaskManager.SetEnabled(true, exePath);
                    if (ok)
                    {
                        startupEn = true;
                        RingLogger.Default.Info("Startup", $"已自动注册/升级电池安全开机自启任务：{msg}");
                    }
                    else
                    {
                        RingLogger.Default.Warn("Startup", $"自动升级开机自启任务失败：{msg}");
                    }
                }
            }

            if (IsAdmin)
            {
                _hotkey.ScanCodeReceived += OnScanCode;
                if (!_hotkey.Start())
                {
                    // 冷启动期 WMI 可能尚未完全就绪，异步退避重试 3 次
                    _ = Task.Run(async () =>
                    {
                        int[] delays = { 3000, 6000, 12000 };
                        foreach (int d in delays)
                        {
                            await Task.Delay(d);
                            if (_bgCts?.IsCancellationRequested == true) break;
                            if (_hotkey.Start()) break;
                        }
                    });
                }
            }

            var kbProbe = IsAdmin ? _keyboard.ProbeHardware() : null;

            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _oemStatus = oem;
                _startupTaskEnabled = startupEn;
                if (kbProbe != null)
                {
                    _keyboardHwProbed = kbProbe.Available;
                    _keyboardHwSupported = kbProbe.IsSupported;
                }
                UpdateKeyboardStatusText();
                OnPropertyChanged(nameof(OemStatus));
                OnPropertyChanged(nameof(TakeoverBadgeText));
                OnPropertyChanged(nameof(TakeoverButtonText));
                OnPropertyChanged(nameof(StartupTaskEnabled));
                OnPropertyChanged(nameof(StartupStatusText));
            });

            _keyboard.StartEffectLoop(
                configProvider: () =>
                {
                    var clone = _config.KeyboardLighting.Clone();
                    if (_keyboardSuppressedByProfile) clone.Enabled = false;
                    return clone;
                },
                inputProvider: BuildKeyboardInputs,
                canWriteHardware: () => IsAdmin && SafetyGuard.IsEcWriteUnlocked);

            // 若初始就解锁写锁，探测完成后刷新一次状态文本以显示实际驱动模式（如 200 级高刷 PWM）
            await Task.Delay(1200);
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(UpdateKeyboardStatusText);

            // 冷启动 +5s 宽限后强制重同步一次背光状态（防止开机后期 BIOS/ACPI 覆盖）
            await Task.Delay(3800);
            if (_bgCts?.IsCancellationRequested != true && IsKeyboardBacklightOn && IsAdmin && SafetyGuard.IsEcWriteUnlocked)
            {
                _keyboard.InvalidateHardwareCache();
            }
        });

        // 独立低优先级后台 EC 轮询循环（双风扇 2s，慢速信息 30s 或切档后刷新，写入期间自动让出）
        if (IsAdmin)
        {
            var token = _bgCts.Token;
            Task.Run(() => RunEcBackgroundLoopAsync(token), token);
        }

        _timer.Interval = _startMinimized ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1);
        TriggerPollAsync();
        _timer.Start();
    }

    private async Task RunEcBackgroundLoopAsync(CancellationToken ct)
    {
        DateTime lastSlowUtc = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await _ecIoLock.WaitAsync(0, ct))
                {
                    try
                    {
                        if (_needEcSlowRefresh || DateTime.UtcNow - lastSlowUtc >= TimeSpan.FromSeconds(30))
                        {
                            _needEcSlowRefresh = false;
                            _telemetry.SampleEcSlow();
                            lastSlowUtc = DateTime.UtcNow;
                        }
                        _telemetry.SampleEcFans();
                    }
                    finally
                    {
                        _ecIoLock.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                RingLogger.Default.Warn("EC", $"后台 EC 轮询异常：{ex.Message}");
            }

            int delayMs = (_isDetailedVisible || _isSimpleVisible) ? 2000 : 5000;
            try
            {
                await Task.Delay(delayMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public void EnsureTelemetryRunning()
    {
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
        TriggerPollAsync();
    }

    public void TriggerPollAsync()
    {
        // 看门狗：若上一轮采样卡死超过 8 秒，强制放行避免主页与网络页永久停摆
        if (Volatile.Read(ref _isPolling) == 1)
        {
            long elapsedMs = (Environment.TickCount64 - Interlocked.Read(ref _pollStartedTicks));
            if (elapsedMs > 8000)
            {
                RingLogger.Default.Warn("Telemetry", $"上一轮采样已超过 {elapsedMs} ms 未返回，看门狗强制放行新采样。");
                Interlocked.Exchange(ref _isPolling, 0);
            }
            else
            {
                return;
            }
        }

        if (Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0) return;
        Interlocked.Exchange(ref _pollStartedTicks, Environment.TickCount64);
        bool needProcs = _isDetailedVisible || _isSimpleVisible;
        string adapterId = _config.SelectedNetworkAdapterId;

        Task.Run(() =>
        {
            TelemetrySnapshot? snap = null;
            NetworkSnapshot? netSnap = null;
            try
            {
                snap = _telemetry.SampleFast(includeActiveProcesses: needProcs);
            }
            catch (Exception ex)
            {
                RingLogger.Default.Warn("Telemetry", $"硬件采样异常：{ex.Message}");
            }

            try
            {
                netSnap = _network.Sample(adapterId);
            }
            catch (Exception ex)
            {
                RingLogger.Default.Warn("Network", $"网络采样异常：{ex.Message}");
            }

            if (snap != null || netSnap != null)
            {
                var captured = snap;
                var capturedNet = netSnap;
                var disp = System.Windows.Application.Current?.Dispatcher;
                if (disp != null && !disp.HasShutdownStarted)
                {
                    disp.BeginInvoke(() =>
                    {
                        try
                        {
                            if (captured != null) ApplySnapshot(captured, needProcs);
                            if (capturedNet != null) ApplyNetworkSnapshot(capturedNet);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _isPolling, 0);
                        }
                    });
                    return;
                }
            }
            Interlocked.Exchange(ref _isPolling, 0);
        });
    }

    public void SetWindowVisibility(bool simpleVisible, bool detailedVisible, bool hudVisible = false)
    {
        bool wasAnyVisible = _isSimpleVisible || _isDetailedVisible || _isHudVisible;
        bool nowAnyVisible = simpleVisible || detailedVisible || hudVisible;
        _isSimpleVisible = simpleVisible;
        _isDetailedVisible = detailedVisible;
        _isHudVisible = hudVisible;

        _keyboard.SetUiPreviewActive(detailedVisible);

        // 窗口均隐藏且 HUD 未开启时自动降频至 5 秒；任意可见时保持 1 秒实时采样
        _timer.Interval = nowAnyVisible
            ? TimeSpan.FromSeconds(1)
            : TimeSpan.FromSeconds(5);

        if (nowAnyVisible && !wasAnyVisible)
        {
            EnsureTelemetryRunning();
        }
    }

    public void PollTelemetry()
    {
        bool needProcs = _isDetailedVisible || _isSimpleVisible;
        var snap = _telemetry.Sample(includeActiveProcesses: needProcs);
        ApplySnapshot(snap, needProcs);
    }

    private void ApplySnapshot(TelemetrySnapshot snap, bool updateCollections)
    {
        _latestSnapshot = snap;
        _isOnAcPowerCached = snap.IsOnAcPower;
        _latestCpuTempCached = snap.CpuTempC;
        _latestGpuTempCached = snap.GpuTempC;

        // 集中记录 60 秒历史曲线（无论当前是否停留在仪表盘页，切回即完整）
        AppendHistory(_cpuTempHistory, snap.CpuTempC ?? 0);
        AppendHistory(_gpuTempHistory, snap.GpuTempC ?? 0);
        AppendHistory(_gpuPowerHistory, snap.GpuPowerW ?? 0);
        AppendHistory(_gpuUsageHistory, snap.GpuUsagePercent ?? 0);

        if (updateCollections)
        {
            SyncObservable(ActiveGpuProcesses, snap.ActiveGpuProcesses, (a, b) => a.Pid == b.Pid && Math.Abs(a.DedicatedMemoryMB - b.DedicatedMemoryMB) < 0.5);
            SyncDisplays(snap.Displays);
        }

        RaiseTelemetryProperties();
        TelemetryUpdated?.Invoke(snap);

        if (_config.AutomationEnabled && _backgroundStarted && _timer.Interval.TotalSeconds <= 5)
        {
            // 启动首次采样时记录当前环境为基线，避免启动后立即覆盖用户上次保存的档位
            if (!_automationSeeded)
            {
                _automationSeeded = true;
                _automation.AcknowledgeManualOverride(
                    BuildAutomationContext(), _config.AutomationRules, _config.DefaultAcProfileId, _config.DefaultDcProfileId);
            }
            else
            {
                EvaluateAutomation();
            }
        }
    }

    private AutomationContext BuildAutomationContext()
    {
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in ActiveGpuProcesses)
        {
            if (!string.IsNullOrWhiteSpace(p.ProcessName)) running.Add(p.ProcessName);
        }

        return new AutomationContext
        {
            IsOnAcPower = _latestSnapshot.IsOnAcPower,
            ExternalMonitorConnected = _latestSnapshot.ExternalMonitorConnected,
            RunningProcessNames = running
        };
    }

    private static void AppendHistory(List<double> list, double value)
    {
        if (list.Count >= HistoryCapacity) list.RemoveAt(0);
        list.Add(value);
    }

    public void ApplyProfile(string profileId, bool manualTrigger = true)
    {
        _ = ApplyProfileAsync(profileId, manualTrigger);
    }

    public async Task ApplyProfileAsync(
        string profileId,
        bool manualTrigger = true,
        NvidiaOptimusMode? overrideOptimus = null,
        int? overrideRefreshHz = null,
        bool enableFanBoost = false)
    {
        var raw = Profiles.FirstOrDefault(p => p.Id == profileId);
        if (raw == null) return;

        long seq = Interlocked.Increment(ref _profileApplySeq);
        var swTotal = Stopwatch.StartNew();
        var p = SafetyGuard.SanitizeProfile(raw);
        var effectiveOptimus = overrideOptimus ?? p.OptimusMode;
        var effectiveHz = overrideRefreshHz ?? p.InternalRefreshRateHz;
        var effectiveFanMode = enableFanBoost ? FanControlMode.Boost : p.FanControlMode;

        _config.ActiveProfileId = p.Id;
        _activeProfileIdCached = p.Id;
        _activeProfileAccentHex = p.AccentHex;
        SelectedProfile = raw;

        if (manualTrigger)
        {
            // 记录当前环境决策键：在环境本身未变化前尊重用户的手动选择
            _automationSeeded = true;
            _automation.AcknowledgeManualOverride(
                BuildAutomationContext(), _config.AutomationRules, _config.DefaultAcProfileId, _config.DefaultDcProfileId);
        }

        SaveConfig();
        OnPropertyChanged(nameof(ActiveProfileId));
        OnPropertyChanged(nameof(ActiveProfile));
        OnPropertyChanged(nameof(ActiveFanMode));
        StatusMessage = $"正在应用「{p.Name}」...";

        bool isAc = _latestSnapshot.IsOnAcPower;
        bool autoOptimus = _config.AutoSwitchNvidiaOptimus || overrideOptimus.HasValue;
        bool autoUserPref = _config.AutoSwitchUserGpuPreferences;
        bool autoHz = _config.AutoSwitchInternalRefreshRate || overrideRefreshHz.HasValue;
        bool safetyFallback = _config.HighTempSafetyFallback;
        var managedSnapshot = ManagedApps.ToList();
        var curveSnapshot = effectiveFanMode == FanControlMode.CustomCurve
            ? FanCurves.FirstOrDefault(c => c.Id == p.FanCurveId)
            : null;
        bool ecWriteAllowed = IsAdmin && SafetyGuard.IsEcWriteUnlocked;

        var notes = await Task.Run(async () =>
        {
            var result = new List<string>();
            if (Volatile.Read(ref _profileApplySeq) != seq) return result;

            // 1. Windows 电源方案深度 CPU / PCIe / GPU 偏好调度 + 系统能源模式覆盖层
            uint? gpuPref = effectiveOptimus switch
            {
                NvidiaOptimusMode.PreferIgpu => 1u,
                NvidiaOptimusMode.ForceDgpu => 2u,
                NvidiaOptimusMode.AutoByPower => isAc ? 2u : 1u,
                _ => null
            };
            bool pwrOk = _power.ApplyProcessorSettings(
                isAc,
                p.BoostMode,
                p.MaxCpuFreqMHz,
                p.MinCoresPercent,
                p.MaxCoresPercent,
                p.EppPercent,
                p.MaxProcessorStatePercent,
                p.PcieAspmLevel,
                gpuPref);
            result.Add(pwrOk ? "CPU调度已应用" : "CPU调度未应用");
            if (Volatile.Read(ref _profileApplySeq) != seq) return result;

            // 2. NVAPI Optimus 策略（单次串行写入，避免并发 DRS 覆盖）
            if (autoOptimus)
            {
                var (ok, _) = _gpu.ApplyOptimusMode(effectiveOptimus, isAc);
                _telemetry.InvalidateNvapiCache();
                result.Add(ok ? "GPU策略已切换" : "GPU策略失败");
            }
            if (Volatile.Read(ref _profileApplySeq) != seq) return result;

            // 3. 受管高负载应用 UserGpuPreferences
            if (autoUserPref && managedSnapshot.Count > 0)
            {
                int pref = effectiveOptimus == NvidiaOptimusMode.PreferIgpu ||
                           (effectiveOptimus == NvidiaOptimusMode.AutoByPower && !isAc) ? 1 : 2;
                UserGpuPreferenceStore.ApplyPreferences(managedSnapshot, pref);
            }

            // 4. 内置屏 BOE0D55 刷新率
            if (autoHz && effectiveHz > 0)
            {
                var (ok, _) = _display.SetInternalPanelRefreshRate(effectiveHz);
                _telemetry.InvalidateDisplayCache();
                if (ok) result.Add($"内置屏{effectiveHz}Hz");
            }
            if (Volatile.Read(ref _profileApplySeq) != seq) return result;

            // 4.5 内置屏亮度联动与离档自动恢复（基线持久化于 config.json，跨重启同样可恢复）
            if (p.ScreenBrightnessPercent >= 0)
            {
                if (!_config.SavedBrightnessBeforeProfile.HasValue && _display.TryGetInternalPanelBrightness(out int curBright))
                {
                    _config.SavedBrightnessBeforeProfile = curBright;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(SaveConfig);
                }
                var (bOk, bMsg) = _display.SetInternalPanelBrightness(p.ScreenBrightnessPercent);
                if (bOk) result.Add(bMsg);
            }
            else if (_config.SavedBrightnessBeforeProfile.HasValue)
            {
                int restore = _config.SavedBrightnessBeforeProfile.Value;
                _config.SavedBrightnessBeforeProfile = null;
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(SaveConfig);
                var (bOk, _) = _display.SetInternalPanelBrightness(restore);
                if (bOk) result.Add($"亮度恢复{restore}%");
            }
            if (Volatile.Read(ref _profileApplySeq) != seq) return result;

            // 5. GPU 目标温度墙与核心/显存频率偏移（单次 NVAPI 合并会话 + 差分跳过）
            var (tlOk, ocOk, _) = _gpu.ApplyThermalAndClockOffsets(p.TargetTempC, p.CoreClockOffsetMHz, p.MemClockOffsetMHz);
            if (tlOk) result.Add($"GPU墙{p.TargetTempC}°C");
            if (ocOk && (p.CoreClockOffsetMHz != 0 || p.MemClockOffsetMHz != 0))
            {
                result.Add($"OC {p.CoreClockOffsetMHz:+#;-#;0}/{p.MemClockOffsetMHz:+#;-#;0}");
            }
            if (Volatile.Read(ref _profileApplySeq) != seq) return result;

            // 6. EC 功耗墙与风扇曲线（支持被新切档请求抢占取消）
            if (ecWriteAllowed)
            {
                await _ecIoLock.WaitAsync();
                try
                {
                    if (Volatile.Read(ref _profileApplySeq) != seq) return result;

                    _ec.ApplyPowerLimits(p);
                    if (Volatile.Read(ref _profileApplySeq) != seq) return result;

                    if (effectiveFanMode == FanControlMode.Boost)
                    {
                        _ec.SetFanBoost(true);
                    }
                    else if (effectiveFanMode == FanControlMode.CustomCurve)
                    {
                        if (curveSnapshot != null)
                        {
                            bool curveOk = _ec.ApplyRamFanCurve(
                                curveSnapshot,
                                safetyFallback,
                                shouldCancel: () => Volatile.Read(ref _profileApplySeq) != seq);
                            if (!curveOk && Volatile.Read(ref _profileApplySeq) != seq) return result;
                        }
                        if (Volatile.Read(ref _profileApplySeq) != seq) return result;
                        _ec.SetFanMode(FanControlMode.CustomCurve);
                    }
                    else
                    {
                        _ec.SetFanMode(FanControlMode.Auto);
                    }
                    _needEcSlowRefresh = true;
                    _telemetry.SampleEcSlow();
                    _telemetry.SampleEcFans();
                    result.Add("EC功耗/风扇已写入");
                }
                catch (Exception ex)
                {
                    result.Add($"EC失败:{ex.Message}");
                }
                finally
                {
                    _ecIoLock.Release();
                }
            }
            else
            {
                result.Add("EC只读跳过");
            }

            return result;
        });

        // 若已被更新的切档请求取代，则静默退出，不覆盖最新状态提示或弹出旧 OSD
        if (Volatile.Read(ref _profileApplySeq) != seq) return;

        // 键盘背光采用运行时抑制标志（绝不污染持久化 config.json 的 Enabled=true！）
        if (p.DisableKeyboardBacklight)
        {
            if (!_keyboardSuppressedByProfile)
            {
                _keyboardSuppressedByProfile = true;
                notes.Add("键盘灯临时休眠");
                SyncDynamicKeyboardSamplers();
                _keyboard.NotifyConfigChanged();
                RaiseKeyboardStateProperties();
            }
        }
        else if (_keyboardSuppressedByProfile)
        {
            _keyboardSuppressedByProfile = false;
            notes.Add("键盘灯已恢复");
            SyncDynamicKeyboardSamplers();
            _keyboard.InvalidateHardwareCache();
            RaiseKeyboardStateProperties();
        }

        swTotal.Stop();
        StatusMessage = $"已应用「{p.Name}」（{swTotal.ElapsedMilliseconds} ms · {string.Join(" · ", notes)}）";
        RingLogger.Default.Info("Profile", StatusMessage);
        if (manualTrigger)
        {
            OsdRequested?.Invoke(p.Name, p.SummaryLine);
        }
        TriggerPollAsync();
    }

    public void QuickSetFanMode(FanControlMode mode)
    {
        var active = ActiveProfile;
        if (active != null)
        {
            active.FanControlMode = mode;
            SaveConfig();
            OnPropertyChanged(nameof(ActiveFanMode));
        }

        if (!IsAdmin)
        {
            StatusMessage = "切换风扇模式需要管理员权限运行。";
            return;
        }
        if (!SafetyGuard.IsEcWriteUnlocked)
        {
            StatusMessage = "EC 写锁未解锁，请在“系统与接管”页核验并解锁后再写入风扇模式。";
            return;
        }

        StatusMessage = $"正在切换风扇模式：{mode}...";
        _ = Task.Run(async () =>
        {
            string msg;
            await _ecIoLock.WaitAsync();
            try
            {
                if (mode == FanControlMode.Boost) _ec.SetFanBoost(true);
                else _ec.SetFanMode(mode);
                _needEcSlowRefresh = true;
                _telemetry.SampleEcFans();
                msg = mode switch
                {
                    FanControlMode.Boost => "已开启双风扇强冷 Boost",
                    FanControlMode.CustomCurve => "已切换至自定义风扇曲线",
                    _ => "已恢复自动风扇控制"
                };
            }
            catch (Exception ex)
            {
                msg = ex.Message;
            }
            finally
            {
                _ecIoLock.Release();
            }
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = msg;
                TriggerPollAsync();
            });
        });
    }

    public void QuickSetOptimus(NvidiaOptimusMode mode)
    {
        bool isAc = _latestSnapshot.IsOnAcPower;
        bool autoUserPref = _config.AutoSwitchUserGpuPreferences;
        var managedSnapshot = ManagedApps.ToList();
        StatusMessage = $"正在切换 NVIDIA 策略：{mode}...";

        _ = Task.Run(() =>
        {
            var (ok, summary) = _gpu.ApplyOptimusMode(mode, isAc);
            _telemetry.InvalidateNvapiCache();
            if (autoUserPref && managedSnapshot.Count > 0 && mode != NvidiaOptimusMode.DriverDefault)
            {
                int pref = mode == NvidiaOptimusMode.PreferIgpu ||
                           (mode == NvidiaOptimusMode.AutoByPower && !isAc) ? 1 : 2;
                UserGpuPreferenceStore.ApplyPreferences(managedSnapshot, pref);
            }
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = ok ? $"已切换 NVIDIA 策略：{mode}" : $"切换 NVIDIA 策略失败：{summary}";
                TriggerPollAsync();
            });
        });
    }

    public void SetDisplayRefreshRate(string deviceName, int hz)
    {
        var (ok, summary) = _display.SetRefreshRate(deviceName, hz);
        _telemetry.InvalidateDisplayCache();
        StatusMessage = summary;
        if (ok) TriggerPollAsync();
    }

    public void SetInternalRefreshRate(int hz)
    {
        var (ok, summary) = _display.SetInternalPanelRefreshRate(hz);
        _telemetry.InvalidateDisplayCache();
        StatusMessage = summary;
        if (ok) TriggerPollAsync();
    }

    public void ToggleWinKeyLock()
    {
        if (!IsAdmin || !SafetyGuard.IsEcWriteUnlocked)
        {
            StatusMessage = "切换 WinKey 锁需要管理员权限并解锁 EC 写锁。";
            return;
        }
        bool target = !(_latestSnapshot.WinKeyLocked ?? false);
        StatusMessage = target ? "正在锁定 Win 键..." : "正在解锁 Win 键...";
        _ = Task.Run(async () =>
        {
            string msg;
            await _ecIoLock.WaitAsync();
            try
            {
                _ec.ToggleWinKeyLock(target);
                _needEcSlowRefresh = true;
                msg = target ? "已请求锁定 Win 键" : "已请求解锁 Win 键";
            }
            catch (Exception ex)
            {
                msg = ex.Message;
            }
            finally
            {
                _ecIoLock.Release();
            }
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => StatusMessage = msg);
        });
    }

    public void CreateNewProfile()
    {
        var baseProfile = SelectedProfile ?? ActiveProfile ?? PerformanceProfile.CreateDefaultProfiles()[1];
        var copy = baseProfile.Clone(Guid.NewGuid().ToString("N")[..8], $"{baseProfile.Name} 副本");
        Profiles.Add(copy);
        _config.Profiles.Add(copy);
        SelectedProfile = copy;
        SaveConfig();
        StatusMessage = $"已创建自定义档位「{copy.Name}」";
    }

    public void DeleteSelectedProfile()
    {
        if (SelectedProfile == null || SelectedProfile.IsBuiltIn || Profiles.Count <= 1)
        {
            StatusMessage = "内置预设不可删除，请选择自定义档位。";
            return;
        }
        var target = SelectedProfile;
        Profiles.Remove(target);
        _config.Profiles.Remove(target);
        if (_config.ActiveProfileId == target.Id)
        {
            _config.ActiveProfileId = Profiles[0].Id;
        }
        SelectedProfile = Profiles[0];
        SaveConfig();
        StatusMessage = $"已删除档位「{target.Name}」";
    }

    public void SetSelectedAsAcDefault()
    {
        if (SelectedProfile == null) return;
        _config.DefaultAcProfileId = SelectedProfile.Id;
        SaveConfig();
        StatusMessage = $"已将「{SelectedProfile.Name}」设为插电（AC）默认档位。";
    }

    public void SetSelectedAsDcDefault()
    {
        if (SelectedProfile == null) return;
        _config.DefaultDcProfileId = SelectedProfile.Id;
        SaveConfig();
        StatusMessage = $"已将「{SelectedProfile.Name}」设为电池（DC）默认档位。";
    }

    public void ImportOemProfilesAndCurves()
    {
        int count = 0;
        var p1 = OemConfigImporter.ImportOemProfile(
            Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserPofiles\Mode4_Profile1.json"),
            "oem_m4p1", "原厂低温静音", "#38BDF8", "curve_m4t1");
        if (p1 != null) { UpsertProfile(p1); count++; }

        var p2 = OemConfigImporter.ImportOemProfile(
            Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserPofiles\Mode4_Profile2.json"),
            "oem_m4p2", "原厂极致性能", "#F97316", "curve_m4t2");
        if (p2 != null) { UpsertProfile(p2); count++; }

        var t1 = OemConfigImporter.ImportOemFanTable(
            Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T1.json"),
            "curve_m4t1", "低温静音", _config.HighTempSafetyFallback);
        if (t1 != null) { UpsertCurve(t1); count++; }

        var t2 = OemConfigImporter.ImportOemFanTable(
            Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T2.json"),
            "curve_m4t2", "极致散热", _config.HighTempSafetyFallback);
        if (t2 != null) { UpsertCurve(t2); count++; }

        SaveConfig();
        StatusMessage = count > 0 ? $"已从原厂只读导入 {count} 项配置。" : "未找到原厂 Mode4 / M4T 配置文件。";
    }

    public void ApplySelectedCurveToEc()
    {
        if (SelectedCurve == null) return;
        var normalized = FanCurveValidator.NormalizeProfile(SelectedCurve, _config.HighTempSafetyFallback);
        int idx = FanCurves.IndexOf(SelectedCurve);
        if (idx >= 0)
        {
            FanCurves[idx] = normalized;
            _config.FanCurves[idx] = normalized;
            SelectedCurve = normalized;
        }
        SaveConfig();

        if (!IsAdmin || !SafetyGuard.IsEcWriteUnlocked)
        {
            StatusMessage = $"已校验并保存曲线「{normalized.Name}」（EC 写锁未解锁，暂未写入硬件）。";
            return;
        }

        bool safetyFallback = _config.HighTempSafetyFallback;
        StatusMessage = $"正在差分写入风扇曲线「{normalized.Name}」...";
        _ = Task.Run(async () =>
        {
            string msg;
            await _ecIoLock.WaitAsync();
            try
            {
                bool ok = _ec.ApplyRamFanCurve(normalized, safetyFallback);
                _needEcSlowRefresh = true;
                _telemetry.SampleEcSlow();
                msg = ok ? $"风扇曲线「{normalized.Name}」已写入 EC！" : "写入风扇曲线失败，请查看诊断日志。";
            }
            catch (Exception ex)
            {
                msg = ex.Message;
            }
            finally
            {
                _ecIoLock.Release();
            }
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = msg;
                TriggerPollAsync();
            });
        });
    }

    public void AddManagedApp(string exePath)
    {
        string trimmed = exePath.Trim();
        if (trimmed.Length == 0 || ManagedApps.Any(x => string.Equals(x, trimmed, StringComparison.OrdinalIgnoreCase))) return;
        ManagedApps.Add(trimmed);
        _config.ManagedHighPerfApps.Add(trimmed);
        SaveConfig();
        StatusMessage = $"已添加受管高负载应用：{Path.GetFileName(trimmed)}";
    }

    public void RemoveManagedApp(string exePath)
    {
        if (ManagedApps.Remove(exePath))
        {
            _config.ManagedHighPerfApps.Remove(exePath);
            SaveConfig();
            StatusMessage = $"已移除：{Path.GetFileName(exePath)}";
        }
    }

    public void ImportManagedAppsFromOem()
    {
        var apps = OemConfigImporter.ImportManagedApps();
        int added = 0;
        foreach (var a in apps)
        {
            if (!ManagedApps.Any(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase)))
            {
                ManagedApps.Add(a);
                _config.ManagedHighPerfApps.Add(a);
                added++;
            }
        }
        SaveConfig();
        StatusMessage = $"已从 managed_apps.txt 导入 {added} 项新应用。";
    }

    public void AddAutomationRule()
    {
        var rule = new AutomationRule { Name = "新自动化规则", Priority = AutomationRules.Count * 10 + 30 };
        AutomationRules.Add(rule);
        _config.AutomationRules.Add(rule);
        SelectedRule = rule;
        SaveConfig();
    }

    public void DeleteSelectedRule()
    {
        if (SelectedRule == null) return;
        var r = SelectedRule;
        AutomationRules.Remove(r);
        _config.AutomationRules.Remove(r);
        SelectedRule = AutomationRules.FirstOrDefault();
        SaveConfig();
    }

    public void RefreshOemStatus()
    {
        _oemStatus = _takeover.QueryStatus();
        OnPropertyChanged(nameof(OemStatus));
        OnPropertyChanged(nameof(TakeoverBadgeText));
        OnPropertyChanged(nameof(TakeoverButtonText));
    }

    public async Task EnableFullTakeoverAsync()
    {
        var (ok, msg) = await _takeover.EnableFullTakeoverAsync(disableLegacyGpuPolicyTask: true);
        StatusMessage = msg;
        RefreshOemStatus();
        if (!ok) RingLogger.Default.Warn("Takeover", msg);
    }

    public async Task RestoreOemAsync()
    {
        var (ok, msg) = await _takeover.RestoreOemAsync();
        StatusMessage = msg;
        RefreshOemStatus();
    }

    public void ToggleStartupTask()
    {
        string exe = Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
        if (string.IsNullOrEmpty(exe)) return;
        bool next = !_startupTaskEnabled;
        var (ok, msg) = StartupTaskManager.SetEnabled(next, exe);
        StatusMessage = msg;
        if (ok)
        {
            StartupTaskEnabled = next;
            _config.AutoStartEnabled = next;
            SaveConfig();
        }
    }

    public void RestartAsAdmin()
    {
        try
        {
            string exe = Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
            if (string.IsNullOrEmpty(exe)) return;
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            StatusMessage = $"提权重启取消或失败：{ex.Message}";
        }
    }

    public void OpenDetailed() => RequestShowDetailed?.Invoke();
    public void OpenSimple() => RequestShowSimple?.Invoke();
    public void OpenGpuProcessPage() => RequestNavigateGpuPage?.Invoke();

    public void SaveConfig()
    {
        _configStore.Save(_config);
    }

    private void OnPowerLineChanged(bool isOnAc)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            RingLogger.Default.Info("Power", isOnAc ? "检测到插电（AC）" : "检测到切换至电池（DC）");
            OsdRequested?.Invoke(isOnAc ? "已接通电源 (AC)" : "已切换至电池 (DC)", isOnAc ? "联动高刷新率与高性能策略" : "联动 60Hz 与节能策略");
            if (_config.AutoSwitchInternalRefreshRate)
            {
                if (isOnAc)
                {
                    if (_config.InternalRefreshRateAcHz >= 240)
                    {
                        var (_, summary) = _display.SetInternalPanelHighestRefreshRate();
                        _telemetry.InvalidateDisplayCache();
                        StatusMessage = summary;
                    }
                    else
                    {
                        SetInternalRefreshRate(_config.InternalRefreshRateAcHz);
                    }
                }
                else
                {
                    SetInternalRefreshRate(_config.InternalRefreshRateDcHz);
                }
            }
            if (_config.AutoSwitchNvidiaOptimus)
            {
                QuickSetOptimus(isOnAc ? NvidiaOptimusMode.ForceDgpu : NvidiaOptimusMode.PreferIgpu);
            }
            EvaluateAutomation();
            TriggerPollAsync();
        });
    }

    private void OnSystemResumed()
    {
        // 睡眠/休眠唤醒后 EC、NVML 与 WMI 热键监听可能失效，清空连接和缓存并在 2.5s 后恢复
        _ec.Client.ResetConnection();
        _ec.InvalidateCache();
        _keyboard.InvalidateHardwareCache();
        _gpu.ResetNvml();
        _gpu.InvalidateWriteCache();
        _telemetry.InvalidateNvapiCache();
        _telemetry.InvalidateDisplayCache();
        _needEcSlowRefresh = true;
        if (IsAdmin)
        {
            _hotkey.Stop();
            _hotkey.Start();
        }
        Task.Run(async () =>
        {
            await Task.Delay(2500);
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                RingLogger.Default.Info("Power", "系统从睡眠/休眠唤醒，正在自动重应用当前性能档位与遥测...");
                EnsureTelemetryRunning();
                ApplyProfile(_config.ActiveProfileId, manualTrigger: false);
            });
        });
    }

    private void OnDisplayChanged()
    {
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            _telemetry.InvalidateDisplayCache();
            TriggerPollAsync();
        });
    }

    private void OnScanCode(int code)
    {
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (code == EcRegisterMap.ScanFanBoostUpdate)
            {
                StatusMessage = "收到硬件强冷键事件";
                TriggerPollAsync();
            }
            else if (code == EcRegisterMap.ScanModeSwitch || code == EcRegisterMap.ScanCustomMode)
            {
                // 循环切换下一个性能档位
                if (Profiles.Count > 1)
                {
                    int idx = Profiles.ToList().FindIndex(p => p.Id == _config.ActiveProfileId);
                    var next = Profiles[(idx + 1) % Profiles.Count];
                    ApplyProfile(next.Id);
                }
            }
            else if (code == EcRegisterMap.ScanCallApp)
            {
                OpenSimple();
            }
            else if (code >= EcRegisterMap.ScanKbLedLevel0 && code <= EcRegisterMap.ScanKbLedLevel4)
            {
                int lvl = code - EcRegisterMap.ScanKbLedLevel0;
                SyncKeyboardBrightnessFromHardware(lvl);
            }
            else if (code == EcRegisterMap.ScanBacklightLevelChange || code == EcRegisterMap.ScanBacklightPowerChange)
            {
                if (_keyboard.ReadHardwareBrightnessLevel(out int lvl))
                {
                    SyncKeyboardBrightnessFromHardware(lvl);
                }
            }
        });
    }

    private void SyncKeyboardBrightnessFromHardware(int level0To4)
    {
        int pct = Math.Clamp(level0To4, 0, 4) * 25;
        _config.KeyboardLighting.Enabled = level0To4 > 0;
        if (level0To4 > 0)
        {
            _config.KeyboardLighting.BrightnessPercent = pct;
        }
        OsdRequested?.Invoke("键盘背光", level0To4 == 0 ? "已关闭" : $"亮度 {pct}%");
    }

    public void SelectKeyboardEffect(KeyboardEffectMode mode)
    {
        var kb = _config.KeyboardLighting;
        if (mode == KeyboardEffectMode.Off)
        {
            kb.Enabled = false;
            kb.Effect = KeyboardEffectMode.Off;
        }
        else
        {
            _keyboardSuppressedByProfile = false;
            kb.Enabled = true;
            kb.Effect = mode;
            _keyboard.InvalidateHardwareCache();
        }
        SyncDynamicKeyboardSamplers();
        RaiseKeyboardStateProperties();
        StatusMessage = $"已切换键盘光效：{KeyboardEffectMath.GetEffectDisplayName(mode)}";
    }

    public void ToggleKeyboardPower()
    {
        var kb = _config.KeyboardLighting;
        if (IsKeyboardBacklightOn)
        {
            kb.Enabled = false;
            StatusMessage = "已关闭键盘背光";
        }
        else
        {
            _keyboardSuppressedByProfile = false;
            kb.Enabled = true;
            if (kb.Effect == KeyboardEffectMode.Off) kb.Effect = KeyboardEffectMode.Static;
            _keyboard.InvalidateHardwareCache();
            StatusMessage = $"已开启键盘背光：{KeyboardEffectMath.GetEffectDisplayName(kb.Effect)}";
        }
        SyncDynamicKeyboardSamplers();
        RaiseKeyboardStateProperties();
    }

    public void SetKeyboardPrimaryHex(string hex)
    {
        if (RgbColor.TryParseHex(hex, out var parsed))
        {
            _keyboardSuppressedByProfile = false;
            _config.KeyboardLighting.PrimaryHex = parsed.ToHex();
            if (!_config.KeyboardLighting.Enabled) _config.KeyboardLighting.Enabled = true;
            if (_config.KeyboardLighting.Effect == KeyboardEffectMode.Off) _config.KeyboardLighting.Effect = KeyboardEffectMode.Static;
            _keyboard.InvalidateHardwareCache();
            RaiseKeyboardStateProperties();
            StatusMessage = $"已更新主色：{parsed.ToHex()}";
        }
    }

    public void SetKeyboardSecondaryHex(string hex)
    {
        if (RgbColor.TryParseHex(hex, out var parsed))
        {
            _config.KeyboardLighting.SecondaryHex = parsed.ToHex();
            StatusMessage = $"已更新辅色：{parsed.ToHex()}";
        }
    }

    public void ApplyKeyboardPalette(string primaryHex, string secondaryHex, string paletteName)
    {
        _keyboardSuppressedByProfile = false;
        if (RgbColor.TryParseHex(primaryHex, out var p)) _config.KeyboardLighting.PrimaryHex = p.ToHex();
        if (RgbColor.TryParseHex(secondaryHex, out var s)) _config.KeyboardLighting.SecondaryHex = s.ToHex();
        if (!_config.KeyboardLighting.Enabled) _config.KeyboardLighting.Enabled = true;
        if (_config.KeyboardLighting.Effect == KeyboardEffectMode.Off) _config.KeyboardLighting.Effect = KeyboardEffectMode.DualColorAurora;
        _keyboard.InvalidateHardwareCache();
        RaiseKeyboardStateProperties();
        StatusMessage = $"已应用主题配色：{paletteName}";
    }

    private void RaiseKeyboardStateProperties()
    {
        OnPropertyChanged(nameof(IsKeyboardBacklightOn));
        OnPropertyChanged(nameof(KeyboardPowerToggleText));
        OnPropertyChanged(nameof(ActiveKeyboardEffectName));
    }

    public void ToggleHud()
    {
        _config.Hud.Enabled = !_config.Hud.Enabled;
        StatusMessage = _config.Hud.Enabled ? "已开启全透明性能 HUD（Alt+F12 可快速隐藏）" : "已隐藏性能 HUD";
    }

    public void ToggleHudClickThrough()
    {
        _config.Hud.ClickThrough = !_config.Hud.ClickThrough;
        if (!_config.Hud.ClickThrough && !_config.Hud.Enabled)
        {
            _config.Hud.Enabled = true;
        }
        StatusMessage = _config.Hud.ClickThrough ? "已锁定 HUD 鼠标穿透" : "已解锁 HUD 拖拽模式，可按住左键移动位置";
    }

    public void SnapHudToCorner(string corner)
    {
        if (!_config.Hud.Enabled) _config.Hud.Enabled = true;
        RequestSnapHudCorner?.Invoke(corner);
        StatusMessage = corner switch
        {
            "TopRight" => "HUD 已停靠至右上角",
            "BottomLeft" => "HUD 已停靠至左下角",
            "BottomRight" => "HUD 已停靠至右下角",
            _ => "HUD 已停靠至左上角"
        };
    }

    private void SyncDynamicKeyboardSamplers()
    {
        var kb = _config.KeyboardLighting;
        bool on = IsKeyboardBacklightOn;
        _audioSampler.SetActive(on && kb.Effect == KeyboardEffectMode.AudioReactive);
        _ambientSampler.SetActive(on && kb.Effect == KeyboardEffectMode.ScreenAmbient);
    }

    private void OnHudConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HudOverlayConfig.Enabled))
        {
            StatusMessage = _config.Hud.Enabled ? "已开启全透明性能 HUD（Alt+F12 可快速隐藏）" : "已隐藏性能 HUD";
        }
        OnPropertyChanged(nameof(HudToggleButtonText));
        OnPropertyChanged(nameof(HudLockButtonText));
        OnPropertyChanged(nameof(HudHorizontalLine));
        _configSaveDebounce.Stop();
        _configSaveDebounce.Start();
    }

    public void SetThemeMode(AppThemeMode mode)
    {
        if (_config.Theme.ThemeMode == mode) return;
        _config.Theme.ThemeMode = mode;
        StatusMessage = mode switch
        {
            AppThemeMode.Light => "已切换至浅色模式",
            AppThemeMode.FollowSystem => "已切换为跟随系统明暗主题",
            _ => "已切换至深色模式"
        };
    }

    public void ToggleQuickDarkLight()
    {
        SetThemeMode(ThemeManager.IsDarkEffective ? AppThemeMode.Light : AppThemeMode.Dark);
    }

    public void SetAccentColorHex(string hex)
    {
        _config.Theme.AccentColorHex = hex;
        string name = AntPaletteCalculator.AccentPresets.FirstOrDefault(p =>
            string.Equals(p.Hex, _config.Theme.AccentColorHex, StringComparison.OrdinalIgnoreCase))?.Name ?? _config.Theme.AccentColorHex;
        StatusMessage = $"已切换主题色：{name}";
    }

    public void SetBackgroundMode(AppBackgroundMode mode)
    {
        if (_config.Theme.BackgroundMode == mode) return;
        _config.Theme.BackgroundMode = mode;
        StatusMessage = mode switch
        {
            AppBackgroundMode.BuiltInGradient => "已启用内置渐变壁纸背景",
            AppBackgroundMode.CustomImage => string.IsNullOrWhiteSpace(_config.Theme.CustomBackgroundImagePath)
                ? "请选择一张本地图片作为背景"
                : "已启用自定义图片背景",
            _ => "已切换为纯色简约背景"
        };
    }

    public void SetBuiltInWallpaper(BuiltInWallpaperPreset preset)
    {
        _config.Theme.BuiltInWallpaper = preset;
        if (_config.Theme.BackgroundMode != AppBackgroundMode.BuiltInGradient)
        {
            _config.Theme.BackgroundMode = AppBackgroundMode.BuiltInGradient;
        }
        StatusMessage = "已切换内置壁纸预设";
    }

    public void SetCustomBackgroundImage(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        _config.Theme.CustomBackgroundImagePath = filePath;
        _config.Theme.BackgroundMode = AppBackgroundMode.CustomImage;
        StatusMessage = $"已应用自定义背景：{Path.GetFileName(filePath)}";
    }

    public void ClearCustomBackgroundImage()
    {
        _config.Theme.CustomBackgroundImagePath = string.Empty;
        if (_config.Theme.BackgroundMode == AppBackgroundMode.CustomImage)
        {
            _config.Theme.BackgroundMode = AppBackgroundMode.Solid;
        }
        StatusMessage = "已清除自定义背景图片";
    }

    public void ResetThemeDefaults()
    {
        _config.Theme.ResetToDefaults();
        StatusMessage = "已恢复默认外观主题（深色 · 拂晓蓝 · 纯色简约）";
    }

    private void OnThemeConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        ThemeManager.ApplyTheme(_config.Theme);
        RaiseThemeProperties();
        _configSaveDebounce.Stop();
        _configSaveDebounce.Start();
    }

    private void RaiseThemeProperties()
    {
        OnPropertyChanged(nameof(ThemeConfig));
        OnPropertyChanged(nameof(IsDarkModeSelected));
        OnPropertyChanged(nameof(IsLightModeSelected));
        OnPropertyChanged(nameof(IsFollowSystemSelected));
        OnPropertyChanged(nameof(IsEffectiveDark));
        OnPropertyChanged(nameof(IsEffectiveLight));
        OnPropertyChanged(nameof(IsBackgroundSolid));
        OnPropertyChanged(nameof(IsBackgroundGradient));
        OnPropertyChanged(nameof(IsBackgroundCustomImage));
        OnPropertyChanged(nameof(HasCustomBackgroundLayer));
        OnPropertyChanged(nameof(CustomBackgroundFileDisplay));
        OnPropertyChanged(nameof(QuickDarkLightButtonLabel));
        OnPropertyChanged(nameof(AccentColorHex));
        OnPropertyChanged(nameof(BuiltInWallpaper));
    }

    public void SaveKeyboardBootDefault()
    {
        if (!IsAdmin || !SafetyGuard.IsEcWriteUnlocked)
        {
            StatusMessage = "保存开机默认背光色需要管理员权限并解锁 EC 写锁。";
            return;
        }

        var color = RgbColor.FromHex(_config.KeyboardLighting.PrimaryHex, RgbColor.DefaultCyan);
        _ = Task.Run(() =>
        {
            string msg;
            try
            {
                bool ok = _keyboard.SaveBootDefaultColor(color);
                msg = ok ? $"已保存开机默认背光色：{color.ToHex()}" : "保存开机默认背光色失败，请查看诊断日志。";
            }
            catch (Exception ex)
            {
                msg = ex.Message;
            }
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => StatusMessage = msg);
        });
    }

    public void ResetNetworkSessionCounters()
    {
        _network.ResetSessionCounters();
        _netWindowPeakDown = 0;
        _netWindowPeakUp = 0;
        _latestNetwork.SessionReceivedBytes = 0;
        _latestNetwork.SessionSentBytes = 0;
        RaiseNetworkProperties();
        StatusMessage = "已清零本次会话网络统计。";
    }

    private KeyboardEffectInputs BuildKeyboardInputs() => new(
        ElapsedSeconds: 0,
        CpuTempC: _latestCpuTempCached,
        GpuTempC: _latestGpuTempCached,
        ActiveProfileId: _activeProfileIdCached,
        ActiveProfileAccentHex: _activeProfileAccentHex,
        IsOnAcPower: _isOnAcPowerCached,
        NetworkTotalBytesPerSec: Volatile.Read(ref _latestNetworkTotalBps),
        AudioLevel: _audioSampler.Level,
        AudioBeatPunch: _audioSampler.BeatPunch,
        AmbientScreenColor: _ambientSampler.CurrentColor);

    private void OnKeyboardConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        SyncDynamicKeyboardSamplers();
        _keyboard.NotifyConfigChanged();
        OnPropertyChanged(nameof(IsKeyboardBacklightOn));
        OnPropertyChanged(nameof(KeyboardPowerToggleText));
        OnPropertyChanged(nameof(ActiveKeyboardEffectName));

        _configSaveDebounce.Stop();
        _configSaveDebounce.Start();
    }

    private void OnKeyboardPreviewChanged(RgbColor color)
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp == null || disp.HasShutdownStarted) return;
        disp.BeginInvoke(() =>
        {
            PreviewColor = MediaColor.FromRgb(color.R, color.G, color.B);
        });
    }

    private void UpdateKeyboardStatusText()
    {
        if (!IsAdmin)
        {
            _keyboardHwStatusText = "需管理员权限（当前仅预览）";
        }
        else if (!SafetyGuard.IsEcWriteUnlocked)
        {
            _keyboardHwStatusText = "EC 写锁未解锁（当前仅预览）";
        }
        else if (_keyboardHwProbed && !_keyboardHwSupported)
        {
            _keyboardHwStatusText = "未检测到单区 RGB 标记";
        }
        else
        {
            _keyboardHwStatusText = $"硬件已连接（{_keyboard.DriverModeDescription}）";
        }
        OnPropertyChanged(nameof(KeyboardHardwareStatusText));
        OnPropertyChanged(nameof(KeyboardHardwareSupported));
    }

    private void ApplyNetworkSnapshot(NetworkSnapshot netSnap)
    {
        _latestNetwork = netSnap;
        Volatile.Write(ref _latestNetworkTotalBps, netSnap.DownloadBytesPerSec + netSnap.UploadBytesPerSec);

        AppendHistory(_netDownHistory, netSnap.DownloadBytesPerSec);
        AppendHistory(_netUpHistory, netSnap.UploadBytesPerSec);
        _netWindowPeakDown = _netDownHistory.Count > 0 ? _netDownHistory.Max() : 0;
        _netWindowPeakUp = _netUpHistory.Count > 0 ? _netUpHistory.Max() : 0;

        SyncNetworkCollections(netSnap.Adapters);
        RaiseNetworkProperties();
        NetworkUpdated?.Invoke(netSnap);
    }

    private void SyncNetworkCollections(List<NetworkAdapterInfo> adapters)
    {
        NetworkAdapters.Clear();
        foreach (var a in adapters) NetworkAdapters.Add(a);

        // 保留索引 0、1 的两项固定条目，仅对索引 >= 2 的网卡项做差量同步，避免 Clear() 清空 ComboBox 选中项
        if (NetworkAdapterOptions.Count == 0)
        {
            NetworkAdapterOptions.Add(new SelectOption<string>("物理网卡合计（不含 TUN）", NetworkSnapshot.PhysicalAllAdapterId));
        }
        if (NetworkAdapterOptions.Count == 1)
        {
            NetworkAdapterOptions.Add(new SelectOption<string>("全部活动网卡", NetworkSnapshot.AllAdaptersId));
        }

        var desired = new List<SelectOption<string>>(adapters.Count);
        foreach (var a in adapters)
        {
            string tag = a.IsVirtualOrTun ? "虚拟" : (a.IsUp ? "在线" : "离线");
            desired.Add(new SelectOption<string>($"{a.Name}（{tag}）", a.Id));
        }

        // 移除已消失网卡
        for (int i = NetworkAdapterOptions.Count - 1; i >= 2; i--)
        {
            if (!desired.Any(d => d.Value == NetworkAdapterOptions[i].Value))
            {
                NetworkAdapterOptions.RemoveAt(i);
            }
        }

        // 更新标签变化项或追加新增网卡
        for (int j = 0; j < desired.Count; j++)
        {
            var d = desired[j];
            int idx = -1;
            for (int i = 2; i < NetworkAdapterOptions.Count; i++)
            {
                if (NetworkAdapterOptions[i].Value == d.Value)
                {
                    idx = i;
                    break;
                }
            }

            if (idx >= 0)
            {
                if (NetworkAdapterOptions[idx].Label != d.Label)
                {
                    NetworkAdapterOptions[idx] = d;
                }
            }
            else
            {
                NetworkAdapterOptions.Add(d);
            }
        }

        var matched = NetworkAdapterOptions.FirstOrDefault(o => o.Value == _config.SelectedNetworkAdapterId) ?? NetworkAdapterOptions[0];
        if (!ReferenceEquals(_selectedNetworkAdapterOption, matched))
        {
            _selectedNetworkAdapterOption = matched;
            if (_config.SelectedNetworkAdapterId != matched.Value)
            {
                _config.SelectedNetworkAdapterId = matched.Value;
                OnPropertyChanged(nameof(SelectedNetworkAdapterId));
            }
            OnPropertyChanged(nameof(SelectedNetworkAdapterOption));
        }
    }

    private void RaiseNetworkProperties()
    {
        OnPropertyChanged(nameof(NetworkSnapshot));
        OnPropertyChanged(nameof(NetDownSpeedText));
        OnPropertyChanged(nameof(NetDownMbpsText));
        OnPropertyChanged(nameof(NetDownPeakText));
        OnPropertyChanged(nameof(NetUpSpeedText));
        OnPropertyChanged(nameof(NetUpMbpsText));
        OnPropertyChanged(nameof(NetUpPeakText));
        OnPropertyChanged(nameof(NetSessionTotalText));
        OnPropertyChanged(nameof(NetSessionDetailText));
        OnPropertyChanged(nameof(NetLinkSpeedText));
        OnPropertyChanged(nameof(NetIpv4Text));
        OnPropertyChanged(nameof(NetConnectionsText));
        OnPropertyChanged(nameof(NetActiveAdapterSummary));
        OnPropertyChanged(nameof(HudNetLine));
        OnPropertyChanged(nameof(HudHorizontalLine));
    }

    public void SaveAutomationRules()
    {
        SaveConfig();
        _automation.ResetDebounce();
        StatusMessage = "自动化规则已保存并重新生效。";
    }

    private void EvaluateAutomation()
    {
        var decision = _automation.EvaluateWithDebounce(
            BuildAutomationContext(), _config.AutomationRules, _config.DefaultAcProfileId, _config.DefaultDcProfileId, DateTime.UtcNow);
        if (decision != null && decision.TargetProfileId != _config.ActiveProfileId)
        {
            RingLogger.Default.Info("Automation", decision.Reason);
            _ = ApplyProfileAsync(
                decision.TargetProfileId,
                manualTrigger: false,
                overrideOptimus: decision.OverrideOptimusMode,
                overrideRefreshHz: decision.OverrideInternalRefreshRateHz,
                enableFanBoost: decision.EnableFanBoost);
        }
    }

    private void UpsertProfile(PerformanceProfile profile)
    {
        int idx = _config.Profiles.FindIndex(x => x.Id == profile.Id);
        if (idx >= 0) { _config.Profiles[idx] = profile; Profiles[idx] = profile; }
        else { _config.Profiles.Add(profile); Profiles.Add(profile); }
    }

    private void UpsertCurve(FanCurveProfile curve)
    {
        int idx = _config.FanCurves.FindIndex(x => x.Id == curve.Id);
        if (idx >= 0) { _config.FanCurves[idx] = curve; FanCurves[idx] = curve; }
        else { _config.FanCurves.Add(curve); FanCurves.Add(curve); }
    }

    private void OnLogAdded(LogEntry entry)
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp == null) return;
        disp.BeginInvoke(() =>
        {
            if (Logs.Count >= 300) Logs.RemoveAt(0);
            Logs.Add(entry);
        });
    }

    private void SyncDisplays(List<DisplayDeviceInfo> fresh)
    {
        bool changed = fresh.Count != Displays.Count;
        if (!changed)
        {
            for (int i = 0; i < fresh.Count; i++)
            {
                if (Displays[i].DeviceName != fresh[i].DeviceName ||
                    Displays[i].CurrentRefreshRateHz != fresh[i].CurrentRefreshRateHz ||
                    Displays[i].Width != fresh[i].Width)
                {
                    changed = true;
                    break;
                }
            }
        }
        if (changed)
        {
            Displays.Clear();
            foreach (var d in fresh) Displays.Add(d);
        }
    }

    private static void SyncObservable<T>(ObservableCollection<T> target, List<T> source, Func<T, T, bool> same)
    {
        bool changed = target.Count != source.Count;
        if (!changed)
        {
            for (int i = 0; i < source.Count; i++)
            {
                if (!same(target[i], source[i])) { changed = true; break; }
            }
        }
        if (changed)
        {
            target.Clear();
            foreach (var item in source) target.Add(item);
        }
    }

    private void RaiseTelemetryProperties()
    {
        OnPropertyChanged(nameof(PowerBadgeText));
        OnPropertyChanged(nameof(CpuTempText));
        OnPropertyChanged(nameof(CpuUsageText));
        OnPropertyChanged(nameof(CpuPowerText));
        OnPropertyChanged(nameof(CpuUsageAndPowerText));
        OnPropertyChanged(nameof(CpuFreqText));
        OnPropertyChanged(nameof(RamSummaryText));
        OnPropertyChanged(nameof(HudGpuLine));
        OnPropertyChanged(nameof(HudVramLine));
        OnPropertyChanged(nameof(HudCpuLine));
        OnPropertyChanged(nameof(HudRamLine));
        OnPropertyChanged(nameof(HudFanLine));
        OnPropertyChanged(nameof(HudNetLine));
        OnPropertyChanged(nameof(HudHorizontalLine));
        OnPropertyChanged(nameof(GpuTempText));
        OnPropertyChanged(nameof(GpuPowerText));
        OnPropertyChanged(nameof(GpuUsageText));
        OnPropertyChanged(nameof(GpuClocksText));
        OnPropertyChanged(nameof(GpuVramText));
        OnPropertyChanged(nameof(CpuFanText));
        OnPropertyChanged(nameof(GpuFanText));
        OnPropertyChanged(nameof(BatteryText));
        OnPropertyChanged(nameof(ActiveGpuProcessCountText));
        OnPropertyChanged(nameof(OptimuStateText));
        OnPropertyChanged(nameof(LiveEcPowerSummary));
        OnPropertyChanged(nameof(ActiveFanMode));
        OnPropertyChanged(nameof(ActiveOptimusMode));
        OnPropertyChanged(nameof(InternalPanelRefreshRateHz));
        OnPropertyChanged(nameof(InternalPanelSupportedRates));
        OnPropertyChanged(nameof(InternalAutoRefreshLabel));
        OnPropertyChanged(nameof(WinKeyLocked));
        OnPropertyChanged(nameof(Snapshot));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        _timer.Stop();
        _configSaveDebounce.Stop();
        _config.KeyboardLighting.PropertyChanged -= OnKeyboardConfigChanged;
        _config.Hud.PropertyChanged -= OnHudConfigChanged;
        _config.Theme.PropertyChanged -= OnThemeConfigChanged;
        _keyboard.PreviewColorChanged -= OnKeyboardPreviewChanged;
        _keyboard.Dispose();
        _audioSampler.Dispose();
        _ambientSampler.Dispose();
        _bgCts?.Cancel();
        _bgCts?.Dispose();
        RingLogger.Default.EntryAdded -= OnLogAdded;
        _powerEvents.Dispose();
        _hotkey.Dispose();
        _telemetry.Dispose();
        _gpu.Dispose();
        _ec.Dispose();
        _ecIoLock.Dispose();
    }
}
