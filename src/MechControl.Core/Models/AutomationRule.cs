using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MechControl.Core.Models;

public enum PowerSourceCondition
{
    Any = 0,
    AcOnly = 1,
    DcOnly = 2
}

public enum ExternalMonitorCondition
{
    Any = 0,
    Connected = 1,
    Disconnected = 2
}

public enum ProcessMatchScope
{
    AnyRunning = 0,
    ForegroundOnly = 1
}

/// <summary>
/// 自动化场景联动规则（实现 INotifyPropertyChanged 以实时更新表格条件摘要）。
/// </summary>
public sealed class AutomationRule : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _name = "新场景规则";
    private bool _enabled = true;
    private int _priority = 10;

    private PowerSourceCondition _powerCondition = PowerSourceCondition.Any;
    private ExternalMonitorCondition _monitorCondition = ExternalMonitorCondition.Any;
    private ProcessMatchScope _processScope = ProcessMatchScope.AnyRunning;
    private List<string> _processNames = new();

    private string _targetProfileId = "gaming";
    private NvidiaOptimusMode? _overrideOptimusMode;
    private int? _overrideInternalRefreshRateHz;
    private bool _enableFanBoost;

    public string Id { get => _id; set => SetField(ref _id, value); }
    public string Name { get => _name; set => SetField(ref _name, value); }
    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
    public int Priority { get => _priority; set => SetField(ref _priority, value); }

    // 匹配条件
    public PowerSourceCondition PowerCondition
    {
        get => _powerCondition;
        set { if (SetField(ref _powerCondition, value)) OnPropertyChanged(nameof(ConditionSummary)); }
    }
    public ExternalMonitorCondition MonitorCondition
    {
        get => _monitorCondition;
        set { if (SetField(ref _monitorCondition, value)) OnPropertyChanged(nameof(ConditionSummary)); }
    }
    public ProcessMatchScope ProcessScope
    {
        get => _processScope;
        set { if (SetField(ref _processScope, value)) OnPropertyChanged(nameof(ConditionSummary)); }
    }
    /// <summary>逗号或分号分隔的进程名（不含或含 .exe 均可），留空表示不限制进程。</summary>
    public List<string> ProcessNames
    {
        get => _processNames;
        set
        {
            if (SetField(ref _processNames, value ?? new List<string>()))
            {
                OnPropertyChanged(nameof(ProcessNamesText));
                OnPropertyChanged(nameof(ConditionSummary));
            }
        }
    }

    // 触发动作
    public string TargetProfileId { get => _targetProfileId; set => SetField(ref _targetProfileId, value); }
    public NvidiaOptimusMode? OverrideOptimusMode { get => _overrideOptimusMode; set => SetField(ref _overrideOptimusMode, value); }
    public int? OverrideInternalRefreshRateHz { get => _overrideInternalRefreshRateHz; set => SetField(ref _overrideInternalRefreshRateHz, value); }
    public bool EnableFanBoost { get => _enableFanBoost; set => SetField(ref _enableFanBoost, value); }

    public string ProcessNamesText
    {
        get => string.Join(", ", _processNames);
        set
        {
            _processNames = (value ?? string.Empty)
                .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProcessNames));
            OnPropertyChanged(nameof(ConditionSummary));
        }
    }

    public string ConditionSummary
    {
        get
        {
            var parts = new List<string>();
            if (_powerCondition == PowerSourceCondition.AcOnly) parts.Add("插电");
            else if (_powerCondition == PowerSourceCondition.DcOnly) parts.Add("电池");
            if (_monitorCondition == ExternalMonitorCondition.Connected) parts.Add("已接外接屏");
            else if (_monitorCondition == ExternalMonitorCondition.Disconnected) parts.Add("未接外接屏");
            if (_processNames.Count > 0)
            {
                string scope = _processScope == ProcessMatchScope.ForegroundOnly ? "前台" : "运行中";
                parts.Add($"{scope}: {string.Join("/", _processNames.Take(3))}");
            }
            return parts.Count == 0 ? "始终匹配" : string.Join(" + ", parts);
        }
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

    public AutomationRule Clone() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        Priority = Priority,
        PowerCondition = PowerCondition,
        MonitorCondition = MonitorCondition,
        ProcessScope = ProcessScope,
        ProcessNames = new List<string>(ProcessNames),
        TargetProfileId = TargetProfileId,
        OverrideOptimusMode = OverrideOptimusMode,
        OverrideInternalRefreshRateHz = OverrideInternalRefreshRateHz,
        EnableFanBoost = EnableFanBoost
    };

    public static List<AutomationRule> CreateDefaultRules() => new()
    {
        new()
        {
            Id = "rule_dc_eco",
            Name = "拔电自动静音续航",
            Enabled = true,
            Priority = 10,
            PowerCondition = PowerSourceCondition.DcOnly,
            MonitorCondition = ExternalMonitorCondition.Any,
            TargetProfileId = "silent",
            OverrideOptimusMode = NvidiaOptimusMode.PreferIgpu,
            OverrideInternalRefreshRateHz = 60
        },
        new()
        {
            Id = "rule_ac_ext_game",
            Name = "插电 + 外接屏游戏档",
            Enabled = false,
            Priority = 20,
            PowerCondition = PowerSourceCondition.AcOnly,
            MonitorCondition = ExternalMonitorCondition.Connected,
            TargetProfileId = "gaming",
            OverrideOptimusMode = NvidiaOptimusMode.ForceDgpu,
            OverrideInternalRefreshRateHz = 240
        },
        new()
        {
            Id = "rule_ac_quiet",
            Name = "插电日常低温静音",
            Enabled = true,
            Priority = 50,
            PowerCondition = PowerSourceCondition.AcOnly,
            MonitorCondition = ExternalMonitorCondition.Any,
            TargetProfileId = "quiet_custom",
            OverrideOptimusMode = NvidiaOptimusMode.ForceDgpu,
            OverrideInternalRefreshRateHz = 240
        }
    };
}
