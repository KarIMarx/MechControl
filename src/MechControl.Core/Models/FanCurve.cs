using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MechControl.Core.Models;

/// <summary>
/// 单个风扇温控曲线节点（与原厂 RamFan1.5 / UserFanTables 16 点结构完全同构）。
/// UpTemp=255 表示该槽位未启用（尾部填充）。
/// </summary>
public sealed class FanCurvePoint : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private int _id;
    private int _upTemp;
    private int _downTemp;
    private int _duty;

    public int Id { get => _id; set => SetField(ref _id, value); }
    public int UpTemp { get => _upTemp; set => SetField(ref _upTemp, value); }
    public int DownTemp { get => _downTemp; set => SetField(ref _downTemp, value); }
    public int Duty { get => _duty; set => SetField(ref _duty, value); }

    public FanCurvePoint() { }

    public FanCurvePoint(int id, int upTemp, int downTemp, int duty)
    {
        _id = id;
        _upTemp = upTemp;
        _downTemp = downTemp;
        _duty = duty;
    }

    private void SetField(ref int field, int value, [CallerMemberName] string? propertyName = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public FanCurvePoint Clone() => new(Id, UpTemp, DownTemp, Duty);
}

/// <summary>
/// 双风扇 16 点自定义曲线配置方案。
/// </summary>
public sealed class FanCurveProfile : INotifyPropertyChanged
{
    public const int SlotCount = 16;

    public event PropertyChangedEventHandler? PropertyChanged;

    private string _id = "curve_balanced";
    private string _name = "默认均衡";
    private bool _respectiveControl;
    private int _cpuMaxActivePoints = 11;
    private int _gpuMaxActivePoints = 11;
    private List<FanCurvePoint> _cpuPoints = CreateDefaultCpuPoints();
    private List<FanCurvePoint> _gpuPoints = CreateDefaultGpuPoints();

    public string Id { get => _id; set => SetField(ref _id, value); }
    public string Name { get => _name; set => SetField(ref _name, value); }
    public bool RespectiveControl { get => _respectiveControl; set => SetField(ref _respectiveControl, value); }
    public int CpuMaxActivePoints { get => _cpuMaxActivePoints; set => SetField(ref _cpuMaxActivePoints, value); }
    public int GpuMaxActivePoints { get => _gpuMaxActivePoints; set => SetField(ref _gpuMaxActivePoints, value); }
    public List<FanCurvePoint> CpuPoints { get => _cpuPoints; set => SetField(ref _cpuPoints, value); }
    public List<FanCurvePoint> GpuPoints { get => _gpuPoints; set => SetField(ref _gpuPoints, value); }

    public override string ToString() => Name;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public FanCurveProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        RespectiveControl = RespectiveControl,
        CpuMaxActivePoints = CpuMaxActivePoints,
        GpuMaxActivePoints = GpuMaxActivePoints,
        CpuPoints = CpuPoints.Select(p => p.Clone()).ToList(),
        GpuPoints = GpuPoints.Select(p => p.Clone()).ToList()
    };

    public static List<FanCurvePoint> CreateDefaultCpuPoints() => new()
    {
        new(0, 0, 46, 0),
        new(1, 48, 50, 28),
        new(2, 52, 54, 34),
        new(3, 56, 58, 40),
        new(4, 60, 62, 46),
        new(5, 64, 66, 52),
        new(6, 68, 70, 58),
        new(7, 72, 74, 66),
        new(8, 76, 78, 76),
        new(9, 80, 82, 86),
        new(10, 85, 255, 100),
        new(11, 255, 255, 100),
        new(12, 255, 255, 100),
        new(13, 255, 255, 100),
        new(14, 255, 255, 100),
        new(15, 255, 255, 100)
    };

    public static List<FanCurvePoint> CreateDefaultGpuPoints() => new()
    {
        new(0, 0, 44, 0),
        new(1, 46, 48, 28),
        new(2, 50, 52, 34),
        new(3, 54, 56, 40),
        new(4, 58, 60, 46),
        new(5, 62, 64, 52),
        new(6, 66, 68, 58),
        new(7, 70, 72, 68),
        new(8, 74, 76, 78),
        new(9, 78, 80, 88),
        new(10, 81, 255, 100),
        new(11, 255, 255, 100),
        new(12, 255, 255, 100),
        new(13, 255, 255, 100),
        new(14, 255, 255, 100),
        new(15, 255, 255, 100)
    };

    public static FanCurveProfile CreatePassiveBatteryCurve() => new()
    {
        Id = "curve_passive",
        Name = "极静停转",
        CpuMaxActivePoints = 9,
        GpuMaxActivePoints = 9,
        CpuPoints = new()
        {
            new(0, 0, 60, 0), new(1, 68, 70, 15), new(2, 72, 74, 22), new(3, 76, 78, 30),
            new(4, 80, 82, 40), new(5, 84, 86, 55), new(6, 88, 89, 72), new(7, 90, 92, 82),
            new(8, 95, 255, 100), new(9, 255, 255, 100), new(10, 255, 255, 100),
            new(11, 255, 255, 100), new(12, 255, 255, 100), new(13, 255, 255, 100),
            new(14, 255, 255, 100), new(15, 255, 255, 100)
        },
        GpuPoints = new()
        {
            new(0, 0, 58, 0), new(1, 65, 68, 15), new(2, 70, 72, 24), new(3, 74, 76, 35),
            new(4, 78, 80, 50), new(5, 82, 84, 68), new(6, 86, 88, 82), new(7, 90, 92, 90),
            new(8, 95, 255, 100), new(9, 255, 255, 100), new(10, 255, 255, 100),
            new(11, 255, 255, 100), new(12, 255, 255, 100), new(13, 255, 255, 100),
            new(14, 255, 255, 100), new(15, 255, 255, 100)
        }
    };

    public static FanCurveProfile CreateSilentFallback() => new()
    {
        Id = "curve_m4t1",
        Name = "低温静音",
        CpuPoints = new()
        {
            new(0, 0, 46, 0), new(1, 48, 50, 20), new(2, 52, 54, 25), new(3, 56, 58, 30),
            new(4, 60, 62, 35), new(5, 64, 66, 42), new(6, 68, 70, 48), new(7, 72, 74, 55),
            new(8, 76, 78, 65), new(9, 80, 82, 78), new(10, 85, 255, 100),
            new(11, 255, 255, 100), new(12, 255, 255, 100), new(13, 255, 255, 100),
            new(14, 255, 255, 100), new(15, 255, 255, 100)
        },
        GpuPoints = new()
        {
            new(0, 0, 44, 0), new(1, 46, 48, 20), new(2, 50, 52, 25), new(3, 54, 56, 30),
            new(4, 58, 60, 35), new(5, 62, 64, 42), new(6, 66, 68, 48), new(7, 70, 72, 58),
            new(8, 74, 76, 70), new(9, 78, 80, 85), new(10, 81, 255, 100),
            new(11, 255, 255, 100), new(12, 255, 255, 100), new(13, 255, 255, 100),
            new(14, 255, 255, 100), new(15, 255, 255, 100)
        }
    };

    public static FanCurveProfile CreateUltimateFallback() => new()
    {
        Id = "curve_m4t2",
        Name = "极致散热",
        CpuPoints = new()
        {
            new(0, 0, 46, 0), new(1, 48, 50, 40), new(2, 52, 54, 50), new(3, 56, 58, 60),
            new(4, 60, 62, 70), new(5, 64, 66, 80), new(6, 68, 70, 85), new(7, 72, 74, 92),
            new(8, 76, 78, 98), new(9, 80, 82, 100), new(10, 85, 255, 100),
            new(11, 255, 255, 100), new(12, 255, 255, 100), new(13, 255, 255, 100),
            new(14, 255, 255, 100), new(15, 255, 255, 100)
        },
        GpuPoints = new()
        {
            new(0, 0, 44, 0), new(1, 46, 48, 40), new(2, 50, 52, 50), new(3, 54, 56, 60),
            new(4, 58, 60, 70), new(5, 62, 64, 80), new(6, 66, 68, 88), new(7, 70, 72, 95),
            new(8, 74, 76, 100), new(9, 78, 80, 100), new(10, 81, 255, 100),
            new(11, 255, 255, 100), new(12, 255, 255, 100), new(13, 255, 255, 100),
            new(14, 255, 255, 100), new(15, 255, 255, 100)
        }
    };
}

/// <summary>
/// 风扇曲线校验与安全规范化工具。
/// 保证 16 槽位结构合法、温度单调递增、迟滞合理，并可选强制高温安全兜底。
/// </summary>
public static class FanCurveValidator
{
    public static List<FanCurvePoint> Normalize(IEnumerable<FanCurvePoint>? input, bool enforceHighTempSafety)
    {
        var points = input?.Select(p => p.Clone()).ToList() ?? new List<FanCurvePoint>();
        var result = new List<FanCurvePoint>(FanCurveProfile.SlotCount);

        for (int i = 0; i < FanCurveProfile.SlotCount; i++)
        {
            if (i < points.Count)
            {
                var p = points[i];
                p.Id = i;
                p.Duty = Math.Clamp(p.Duty, 0, 100);
                result.Add(p);
            }
            else
            {
                result.Add(new FanCurvePoint(i, 255, 255, 100));
            }
        }

        // 识别有效槽位并修复单调性与迟滞
        int prevUp = -1;
        int prevDuty = 0;
        int lastActiveIndex = -1;
        bool reachedSentinel = false;

        for (int i = 0; i < result.Count; i++)
        {
            var p = result[i];
            if (reachedSentinel || p.UpTemp >= 255)
            {
                reachedSentinel = true;
                p.UpTemp = 255;
                p.DownTemp = 255;
                p.Duty = 100;
                continue;
            }

            if (i == 0)
            {
                p.UpTemp = Math.Clamp(p.UpTemp, 0, 95);
            }
            else
            {
                p.UpTemp = Math.Clamp(p.UpTemp, Math.Max(prevUp + 1, 20), 100);
            }

            p.Duty = Math.Clamp(Math.Max(p.Duty, prevDuty), 0, 100);

            if (enforceHighTempSafety)
            {
                if (p.UpTemp >= HardwareCapabilities.SafetyTempCriticalC)
                {
                    p.Duty = HardwareCapabilities.SafetyDutyCriticalPercent;
                }
                else if (p.UpTemp >= HardwareCapabilities.SafetyTempHighC && p.Duty < HardwareCapabilities.SafetyDutyHighPercent)
                {
                    p.Duty = HardwareCapabilities.SafetyDutyHighPercent;
                }
            }

            if (p.DownTemp >= 255)
            {
                p.DownTemp = 255;
            }
            else
            {
                p.DownTemp = Math.Clamp(Math.Max(p.DownTemp, p.UpTemp), p.UpTemp, 105);
            }

            prevUp = p.UpTemp;
            prevDuty = p.Duty;
            lastActiveIndex = i;
        }

        // 确保最后有效节点开启高温满转兜底
        if (lastActiveIndex >= 0)
        {
            var last = result[lastActiveIndex];
            if (enforceHighTempSafety && last.UpTemp > HardwareCapabilities.SafetyTempCriticalC)
            {
                last.UpTemp = HardwareCapabilities.SafetyTempCriticalC;
            }
            if (enforceHighTempSafety)
            {
                last.Duty = 100;
            }
            last.DownTemp = 255;
        }

        return result;
    }

    public static FanCurveProfile NormalizeProfile(FanCurveProfile profile, bool enforceHighTempSafety)
    {
        var copy = profile.Clone();
        copy.CpuPoints = Normalize(copy.CpuPoints, enforceHighTempSafety);
        copy.GpuPoints = Normalize(copy.GpuPoints, enforceHighTempSafety);
        copy.CpuMaxActivePoints = copy.CpuPoints.Count(p => p.UpTemp < 255);
        copy.GpuMaxActivePoints = copy.GpuPoints.Count(p => p.UpTemp < 255);
        return copy;
    }

    public static int EvaluateDuty(IReadOnlyList<FanCurvePoint> points, int currentTempC)
    {
        int duty = 0;
        foreach (var p in points)
        {
            if (p.UpTemp >= 255) break;
            if (currentTempC >= p.UpTemp)
            {
                duty = p.Duty;
            }
            else
            {
                break;
            }
        }
        return Math.Clamp(duty, 0, 100);
    }
}
