using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace MechControl.Core.Models;

public enum FanControlMode
{
    Auto = 0,
    Boost = 1,
    CustomCurve = 2
}

public enum NvidiaOptimusMode
{
    AutoByPower = 0,
    ForceDgpu = 1,
    PreferIgpu = 2,
    DriverDefault = 3
}

/// <summary>
/// 完整的性能档位配置（支持无限自定义档位，实现 INotifyPropertyChanged 以实时联动摘要与滑块）。
/// </summary>
public sealed class PerformanceProfile : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _name = "新自定义档位";
    private string _subtitle = string.Empty;
    private string _accentHex = "#38BDF8";
    private bool _isBuiltIn;

    private int _splW = 65;
    private int _spptW = 75;
    private int _fpptW = 90;
    private int _tccTargetC = 90;

    private int _boostMode = 2;
    private int _maxCpuFreqMHz;
    private int _minCoresPercent = 100;
    private int _maxCoresPercent = 100;
    private int _maxProcessorStatePercent = 100;
    private int _pcieAspmLevel;
    private int _eppPercent = 30;

    private bool _configurableTgpEnable = true;
    private int _configurableTgpW = 115;
    private bool _dynamicBoostEnable = true;
    private int _dynamicBoostW = 15;
    private int _targetTempC = 85;
    private int _coreClockOffsetMHz;
    private int _memClockOffsetMHz;

    private FanControlMode _fanControlMode = FanControlMode.CustomCurve;
    private string _fanCurveId = "curve_balanced";
    private NvidiaOptimusMode _optimusMode = NvidiaOptimusMode.AutoByPower;
    private int _internalRefreshRateHz;
    private int _screenBrightnessPercent = -1;
    private bool _disableKeyboardBacklight;

    public string Id { get => _id; set => SetField(ref _id, value); }
    public string Name { get => _name; set => SetField(ref _name, value); }
    public string Subtitle { get => _subtitle; set => SetField(ref _subtitle, value); }
    public string AccentHex { get => _accentHex; set => SetField(ref _accentHex, value); }
    public bool IsBuiltIn { get => _isBuiltIn; set => SetField(ref _isBuiltIn, value); }

    // CPU 功耗与温控（通过 EC 写入，受 EC 写锁与 SafetyGuard 保护）
    public int SplW
    {
        get => _splW;
        set { if (SetField(ref _splW, value)) OnPropertyChanged(nameof(SummaryLine)); }
    }
    public int SpptW
    {
        get => _spptW;
        set { if (SetField(ref _spptW, value)) OnPropertyChanged(nameof(SummaryLine)); }
    }
    public int FpptW
    {
        get => _fpptW;
        set { if (SetField(ref _fpptW, value)) OnPropertyChanged(nameof(SummaryLine)); }
    }
    public int TccTargetC
    {
        get => _tccTargetC;
        set { if (SetField(ref _tccTargetC, value)) OnPropertyChanged(nameof(SummaryLine)); }
    }

    // CPU Windows 电源方案高级调度（无需 EC 写锁即可实时生效）
    /// <summary>0=禁用, 1=启用, 2=激进, 3=高效启用, 4=高效激进</summary>
    public int BoostMode { get => _boostMode; set => SetField(ref _boostMode, value); }
    /// <summary>0=不限制，否则为最大频率 MHz</summary>
    public int MaxCpuFreqMHz { get => _maxCpuFreqMHz; set => SetField(ref _maxCpuFreqMHz, value); }
    public int MinCoresPercent { get => _minCoresPercent; set => SetField(ref _minCoresPercent, value); }
    public int MaxCoresPercent { get => _maxCoresPercent; set => SetField(ref _maxCoresPercent, value); }
    /// <summary>最大处理器状态百分比（30–100%）。</summary>
    public int MaxProcessorStatePercent
    {
        get => _maxProcessorStatePercent;
        set => SetField(ref _maxProcessorStatePercent, Math.Clamp(value, 30, 100));
    }
    /// <summary>PCIe 链接状态电源管理 ASPM：0=关闭, 1=中等节能, 2=最大节能。</summary>
    public int PcieAspmLevel
    {
        get => _pcieAspmLevel;
        set => SetField(ref _pcieAspmLevel, Math.Clamp(value, 0, 2));
    }
    /// <summary>能效偏好 0（极致性能）~ 100（极致省电）</summary>
    public int EppPercent { get => _eppPercent; set => SetField(ref _eppPercent, value); }

    // GPU 控制
    public bool ConfigurableTgpEnable
    {
        get => _configurableTgpEnable;
        set { if (SetField(ref _configurableTgpEnable, value)) NotifyGpuSummary(); }
    }
    public int ConfigurableTgpW
    {
        get => _configurableTgpW;
        set { if (SetField(ref _configurableTgpW, value)) NotifyGpuSummary(); }
    }
    public bool DynamicBoostEnable
    {
        get => _dynamicBoostEnable;
        set { if (SetField(ref _dynamicBoostEnable, value)) NotifyGpuSummary(); }
    }
    public int DynamicBoostW
    {
        get => _dynamicBoostW;
        set { if (SetField(ref _dynamicBoostW, value)) NotifyGpuSummary(); }
    }
    public int TargetTempC
    {
        get => _targetTempC;
        set { if (SetField(ref _targetTempC, value)) OnPropertyChanged(nameof(SummaryLine)); }
    }
    public int CoreClockOffsetMHz { get => _coreClockOffsetMHz; set => SetField(ref _coreClockOffsetMHz, value); }
    public int MemClockOffsetMHz { get => _memClockOffsetMHz; set => SetField(ref _memClockOffsetMHz, value); }

    // 风扇控制
    public FanControlMode FanControlMode { get => _fanControlMode; set => SetField(ref _fanControlMode, value); }
    public string FanCurveId { get => _fanCurveId; set => SetField(ref _fanCurveId, value); }

    // 供电与显示联动
    public NvidiaOptimusMode OptimusMode { get => _optimusMode; set => SetField(ref _optimusMode, value); }
    /// <summary>0=保持不变，60 / 240 表示锁定内置屏 BOE0D55 刷新率</summary>
    public int InternalRefreshRateHz { get => _internalRefreshRateHz; set => SetField(ref _internalRefreshRateHz, value); }
    /// <summary>内置屏目标亮度（-1=保持不变，5..100=目标百分比）。</summary>
    public int ScreenBrightnessPercent
    {
        get => _screenBrightnessPercent;
        set
        {
            int next = value < 0 ? -1 : Math.Clamp(value, 5, 100);
            if (!SetField(ref _screenBrightnessPercent, next)) return;
            OnPropertyChanged(nameof(OverrideScreenBrightness));
            OnPropertyChanged(nameof(EffectiveScreenBrightnessSlider));
            OnPropertyChanged(nameof(ScreenBrightnessDisplay));
        }
    }
    /// <summary>进入此档位时是否自动关闭键盘背光（离开时自动恢复）。</summary>
    public bool DisableKeyboardBacklight { get => _disableKeyboardBacklight; set => SetField(ref _disableKeyboardBacklight, value); }

    [JsonIgnore]
    public bool OverrideScreenBrightness
    {
        get => _screenBrightnessPercent >= 0;
        set
        {
            if (value)
            {
                if (_screenBrightnessPercent < 0) ScreenBrightnessPercent = 30;
            }
            else
            {
                ScreenBrightnessPercent = -1;
            }
        }
    }

    [JsonIgnore]
    public int EffectiveScreenBrightnessSlider
    {
        get => _screenBrightnessPercent >= 0 ? _screenBrightnessPercent : 30;
        set => ScreenBrightnessPercent = Math.Clamp(value, 5, 100);
    }

    [JsonIgnore]
    public string ScreenBrightnessDisplay => _screenBrightnessPercent >= 0 ? $"{_screenBrightnessPercent}%" : "不更改";

    public int TotalGpuTgpW => _configurableTgpEnable
        ? _configurableTgpW + (_dynamicBoostEnable ? _dynamicBoostW : 0)
        : HardwareCapabilities.GpuDefaultTgp;

    public string SummaryLine => $"CPU {_splW}/{_spptW}/{_fpptW}W · {_tccTargetC}°C  |  GPU {TotalGpuTgpW}W · {_targetTempC}°C";

    public override string ToString() => Name;

    private void NotifyGpuSummary()
    {
        OnPropertyChanged(nameof(TotalGpuTgpW));
        OnPropertyChanged(nameof(SummaryLine));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public PerformanceProfile Clone(string? newId = null, string? newName = null) => new()
    {
        Id = newId ?? Id,
        Name = newName ?? Name,
        Subtitle = Subtitle,
        AccentHex = AccentHex,
        IsBuiltIn = newId == null && IsBuiltIn,
        SplW = SplW,
        SpptW = SpptW,
        FpptW = FpptW,
        TccTargetC = TccTargetC,
        BoostMode = BoostMode,
        MaxCpuFreqMHz = MaxCpuFreqMHz,
        MinCoresPercent = MinCoresPercent,
        MaxCoresPercent = MaxCoresPercent,
        MaxProcessorStatePercent = MaxProcessorStatePercent,
        PcieAspmLevel = PcieAspmLevel,
        EppPercent = EppPercent,
        ConfigurableTgpEnable = ConfigurableTgpEnable,
        ConfigurableTgpW = ConfigurableTgpW,
        DynamicBoostEnable = DynamicBoostEnable,
        DynamicBoostW = DynamicBoostW,
        TargetTempC = TargetTempC,
        CoreClockOffsetMHz = CoreClockOffsetMHz,
        MemClockOffsetMHz = MemClockOffsetMHz,
        FanControlMode = FanControlMode,
        FanCurveId = FanCurveId,
        OptimusMode = OptimusMode,
        InternalRefreshRateHz = InternalRefreshRateHz,
        ScreenBrightnessPercent = ScreenBrightnessPercent,
        DisableKeyboardBacklight = DisableKeyboardBacklight
    };

    public static List<PerformanceProfile> CreateDefaultProfiles() => new()
    {
        new()
        {
            Id = "silent",
            Name = "静音省电",
            Subtitle = string.Empty,
            AccentHex = "#22C55E",
            IsBuiltIn = true,
            SplW = 15, SpptW = 15, FpptW = 18, TccTargetC = 80,
            BoostMode = 0, MaxCpuFreqMHz = 1800, MinCoresPercent = 5, MaxCoresPercent = 25,
            MaxProcessorStatePercent = 65, PcieAspmLevel = 2, EppPercent = 100,
            ConfigurableTgpEnable = true, ConfigurableTgpW = 65, DynamicBoostEnable = false, DynamicBoostW = 0,
            TargetTempC = 75, CoreClockOffsetMHz = 0, MemClockOffsetMHz = 0,
            FanControlMode = FanControlMode.CustomCurve, FanCurveId = "curve_passive",
            OptimusMode = NvidiaOptimusMode.PreferIgpu, InternalRefreshRateHz = 60,
            ScreenBrightnessPercent = 30, DisableKeyboardBacklight = true
        },
        new()
        {
            Id = "quiet_custom",
            Name = "低温静音",
            Subtitle = string.Empty,
            AccentHex = "#38BDF8",
            IsBuiltIn = true,
            SplW = 55, SpptW = 60, FpptW = 65, TccTargetC = 85,
            BoostMode = 3, MaxCpuFreqMHz = 0, MinCoresPercent = 75, MaxCoresPercent = 100,
            MaxProcessorStatePercent = 100, PcieAspmLevel = 1, EppPercent = 50,
            ConfigurableTgpEnable = true, ConfigurableTgpW = 90, DynamicBoostEnable = false, DynamicBoostW = 0,
            TargetTempC = 80, CoreClockOffsetMHz = 0, MemClockOffsetMHz = 0,
            FanControlMode = FanControlMode.CustomCurve, FanCurveId = "curve_m4t1",
            OptimusMode = NvidiaOptimusMode.AutoByPower, InternalRefreshRateHz = 0,
            ScreenBrightnessPercent = -1, DisableKeyboardBacklight = false
        },
        new()
        {
            Id = "gaming",
            Name = "高能游戏",
            Subtitle = string.Empty,
            AccentHex = "#A78BFA",
            IsBuiltIn = true,
            SplW = 75, SpptW = 85, FpptW = 100, TccTargetC = 92,
            BoostMode = 2, MaxCpuFreqMHz = 0, MinCoresPercent = 100, MaxCoresPercent = 100, EppPercent = 20,
            ConfigurableTgpEnable = true, ConfigurableTgpW = 115, DynamicBoostEnable = true, DynamicBoostW = 15,
            TargetTempC = 85, CoreClockOffsetMHz = 0, MemClockOffsetMHz = 0,
            FanControlMode = FanControlMode.CustomCurve, FanCurveId = "curve_balanced",
            OptimusMode = NvidiaOptimusMode.ForceDgpu, InternalRefreshRateHz = 240
        },
        new()
        {
            Id = "ultimate",
            Name = "极致性能",
            Subtitle = string.Empty,
            AccentHex = "#F97316",
            IsBuiltIn = true,
            SplW = 145, SpptW = 145, FpptW = 174, TccTargetC = 97,
            BoostMode = 2, MaxCpuFreqMHz = 0, MinCoresPercent = 100, MaxCoresPercent = 100, EppPercent = 0,
            ConfigurableTgpEnable = true, ConfigurableTgpW = 115, DynamicBoostEnable = true, DynamicBoostW = 25,
            TargetTempC = 87, CoreClockOffsetMHz = 180, MemClockOffsetMHz = 400,
            FanControlMode = FanControlMode.CustomCurve, FanCurveId = "curve_m4t2",
            OptimusMode = NvidiaOptimusMode.ForceDgpu, InternalRefreshRateHz = 240
        }
    };
}
