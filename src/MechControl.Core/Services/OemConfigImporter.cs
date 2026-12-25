using System.Text;
using System.Text.Json;
using MechControl.Core.Models;

namespace MechControl.Core.Services;

/// <summary>
/// 只读导入原厂控制中心（Mode4_Profile*.json、M4T*.json）以及现行 managed_apps.txt。
/// 绝不修改原厂目录中的任何文件。
/// </summary>
public static class OemConfigImporter
{
    public static PerformanceProfile? ImportOemProfile(string jsonPath, string targetId, string fallbackName, string accentHex, string fanCurveId)
    {
        if (!File.Exists(jsonPath)) return null;

        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
        var root = doc.RootElement;

        string name = root.TryGetProperty("CustomizeName", out var cn) && !string.IsNullOrWhiteSpace(cn.GetString())
            ? cn.GetString()!
            : fallbackName;

        var profile = new PerformanceProfile
        {
            Id = targetId,
            Name = name,
            Subtitle = $"从原厂 {Path.GetFileName(jsonPath)} 导入",
            AccentHex = accentHex,
            IsBuiltIn = false,
            FanControlMode = FanControlMode.CustomCurve,
            FanCurveId = fanCurveId
        };

        if (root.TryGetProperty("CPU", out var cpu))
        {
            int spl = GetInt(cpu, "AmdSPL", GetInt(cpu, "PL1", 65));
            int sppt = GetInt(cpu, "AmdSPPT", GetInt(cpu, "PL2", spl));
            int fppt = GetInt(cpu, "AmdFPPT", GetInt(cpu, "PL4", sppt));
            int tcc = GetInt(cpu, "AmdTccTarget", GetInt(cpu, "TccOffset", 90));
            profile.SplW = spl;
            profile.SpptW = sppt;
            profile.FpptW = fppt;
            profile.TccTargetC = tcc;
        }

        if (root.TryGetProperty("GPU", out var gpu))
        {
            profile.ConfigurableTgpEnable = GetInt(gpu, "ConfigurableTGPSwitch", 0) != 0;
            profile.ConfigurableTgpW = GetInt(gpu, "ConfigurableTGPTarget", HardwareCapabilities.GpuDefaultTgp);
            profile.DynamicBoostEnable = GetInt(gpu, "DynamicBoostSwitch", 0) != 0;
            profile.DynamicBoostW = GetInt(gpu, "DynamicBoost", 0);
            profile.TargetTempC = GetInt(gpu, "TargetTemperature", 85);
            profile.CoreClockOffsetMHz = GetInt(gpu, "CoreClockOffset", 0);
            profile.MemClockOffsetMHz = GetInt(gpu, "MemoryClockOffset", 0);
        }

        return SafetyGuard.SanitizeProfile(profile);
    }

    public static FanCurveProfile? ImportOemFanTable(string jsonPath, string targetId, string fallbackName, bool enforceSafety = true)
    {
        if (!File.Exists(jsonPath)) return null;

        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
        var root = doc.RootElement;

        var table = new FanCurveProfile
        {
            Id = targetId,
            Name = root.TryGetProperty("Name", out var nm) && !string.IsNullOrWhiteSpace(nm.GetString())
                ? $"{fallbackName}（{nm.GetString()}）"
                : fallbackName,
            RespectiveControl = root.TryGetProperty("FanControlRespective", out var resp) && resp.GetBoolean(),
            CpuPoints = ParseFanPoints(root, "CPU"),
            GpuPoints = ParseFanPoints(root, "GPU")
        };

        return FanCurveValidator.NormalizeProfile(table, enforceSafety);
    }

    public static List<string> ImportManagedApps(string? explicitPath = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath)) candidates.Add(explicitPath);
        candidates.Add(HardwareCapabilities.ProductionManagedAppsPath);

        string localRef = Path.Combine(AppContext.BaseDirectory, "reference", "managed_apps.txt");
        candidates.Add(localRef);

        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;
            return File.ReadAllLines(path, Encoding.UTF8)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return new List<string>();
    }

    private static List<FanCurvePoint> ParseFanPoints(JsonElement root, string sectionName)
    {
        var list = new List<FanCurvePoint>(FanCurveProfile.SlotCount);
        if (!root.TryGetProperty(sectionName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            int id = GetInt(el, "ID", idx);
            int upT = GetInt(el, "UpT", 255);
            int downT = GetInt(el, "DownT", 255);
            int duty = GetInt(el, "Duty", 100);
            list.Add(new FanCurvePoint(id, upT, downT, duty));
            idx++;
        }

        return list;
    }

    private static int GetInt(JsonElement obj, string propName, int defaultValue)
    {
        if (!obj.TryGetProperty(propName, out var prop)) return defaultValue;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v)) return v;
        if (prop.ValueKind == JsonValueKind.True) return 1;
        if (prop.ValueKind == JsonValueKind.False) return 0;
        return defaultValue;
    }
}
