using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MechControl.Core.Models;

namespace MechControl.Core.Services;

/// <summary>
/// 应用配置原子持久化服务（%APPDATA%\MechControl\config.json）。
/// </summary>
public sealed class ConfigStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string ConfigDirectory { get; }
    public string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    public ConfigStore(string? customDirectory = null)
    {
        ConfigDirectory = customDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MechControl");
    }

    public AppConfig LoadOrCreateDefault()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath, Encoding.UTF8);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    EnsureMinimumCollections(cfg);
                    bool migrated = MigrateSchemaIfNeeded(cfg);
                    if (CleanLegacyLabels(cfg) || migrated)
                    {
                        Save(cfg);
                    }
                    return cfg;
                }
            }
        }
        catch
        {
            // 损坏时回退默认配置并保留原文件以防丢数据
        }

        var defaults = AppConfig.CreateDefault();
        TrySeedFromOem(defaults);
        Save(defaults);
        return defaults;
    }

    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(ConfigDirectory);
        string tmpPath = ConfigPath + ".tmp";
        string json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(tmpPath, json, Encoding.UTF8);
        File.Move(tmpPath, ConfigPath, overwrite: true);
    }

    /// <summary>将旧版本配置平滑升级至当前 Schema（保留用户自定义项，仅一次性升级内置静音省电档）。</summary>
    private static bool MigrateSchemaIfNeeded(AppConfig cfg)
    {
        if (cfg.SchemaVersion >= 2) return false;

        if (!cfg.FanCurves.Any(c => string.Equals(c.Id, "curve_passive", StringComparison.OrdinalIgnoreCase)))
        {
            cfg.FanCurves.Insert(0, FanCurveProfile.CreatePassiveBatteryCurve());
        }

        var silent = cfg.Profiles.FirstOrDefault(p => string.Equals(p.Id, "silent", StringComparison.OrdinalIgnoreCase));
        if (silent != null)
        {
            var freshSilent = PerformanceProfile.CreateDefaultProfiles().First(p => p.Id == "silent");
            silent.SplW = freshSilent.SplW;
            silent.SpptW = freshSilent.SpptW;
            silent.FpptW = freshSilent.FpptW;
            silent.TccTargetC = freshSilent.TccTargetC;
            silent.BoostMode = freshSilent.BoostMode;
            silent.MaxCpuFreqMHz = freshSilent.MaxCpuFreqMHz;
            silent.MinCoresPercent = freshSilent.MinCoresPercent;
            silent.MaxCoresPercent = freshSilent.MaxCoresPercent;
            silent.MaxProcessorStatePercent = freshSilent.MaxProcessorStatePercent;
            silent.PcieAspmLevel = freshSilent.PcieAspmLevel;
            silent.EppPercent = freshSilent.EppPercent;
            silent.ConfigurableTgpEnable = freshSilent.ConfigurableTgpEnable;
            silent.ConfigurableTgpW = freshSilent.ConfigurableTgpW;
            silent.DynamicBoostEnable = freshSilent.DynamicBoostEnable;
            silent.DynamicBoostW = freshSilent.DynamicBoostW;
            silent.TargetTempC = freshSilent.TargetTempC;
            silent.FanControlMode = freshSilent.FanControlMode;
            silent.FanCurveId = freshSilent.FanCurveId;
            silent.OptimusMode = freshSilent.OptimusMode;
            silent.InternalRefreshRateHz = freshSilent.InternalRefreshRateHz;
            silent.ScreenBrightnessPercent = freshSilent.ScreenBrightnessPercent;
            silent.DisableKeyboardBacklight = freshSilent.DisableKeyboardBacklight;
        }

        var quiet = cfg.Profiles.FirstOrDefault(p => string.Equals(p.Id, "quiet_custom", StringComparison.OrdinalIgnoreCase));
        if (quiet != null && quiet.PcieAspmLevel == 0)
        {
            quiet.PcieAspmLevel = 1;
        }

        cfg.SchemaVersion = 2;
        return true;
    }

    private static bool CleanLegacyLabels(AppConfig cfg)
    {
        bool changed = false;
        foreach (var p in cfg.Profiles)
        {
            if (!string.IsNullOrEmpty(p.Subtitle) &&
                (p.Subtitle.Contains("Mode4", StringComparison.OrdinalIgnoreCase) ||
                 p.Subtitle.Contains("原厂", StringComparison.OrdinalIgnoreCase) ||
                 p.IsBuiltIn))
            {
                p.Subtitle = string.Empty;
                changed = true;
            }
        }

        foreach (var c in cfg.FanCurves)
        {
            string cleaned = c.Name
                .Replace("（M4T1）", string.Empty)
                .Replace("（M4T2）", string.Empty)
                .Replace("(M4T1)", string.Empty)
                .Replace("(M4T2)", string.Empty)
                .Trim();
            if (cleaned == "默认均衡曲线") cleaned = "默认均衡";
            if (cleaned != c.Name && cleaned.Length > 0)
            {
                c.Name = cleaned;
                changed = true;
            }
        }

        return changed;
    }

    private static void EnsureMinimumCollections(AppConfig cfg)
    {
        if (cfg.Profiles == null || cfg.Profiles.Count == 0)
        {
            cfg.Profiles = PerformanceProfile.CreateDefaultProfiles();
        }
        if (cfg.FanCurves == null || cfg.FanCurves.Count == 0)
        {
            cfg.FanCurves = new List<FanCurveProfile>
            {
                FanCurveProfile.CreatePassiveBatteryCurve(),
                FanCurveProfile.CreateSilentFallback(),
                new FanCurveProfile(),
                FanCurveProfile.CreateUltimateFallback()
            };
        }
        if (cfg.AutomationRules == null)
        {
            cfg.AutomationRules = AutomationRule.CreateDefaultRules();
        }
        if (cfg.ManagedHighPerfApps == null)
        {
            cfg.ManagedHighPerfApps = new List<string>();
        }
        if (cfg.KeyboardLighting == null)
        {
            cfg.KeyboardLighting = new KeyboardLightingConfig();
        }
        if (cfg.Hud == null)
        {
            cfg.Hud = new HudOverlayConfig();
        }
        if (cfg.Theme == null)
        {
            cfg.Theme = new UiThemeConfig();
        }
        if (string.IsNullOrWhiteSpace(cfg.SelectedNetworkAdapterId))
        {
            cfg.SelectedNetworkAdapterId = NetworkSnapshot.PhysicalAllAdapterId;
        }
    }

    private static void TrySeedFromOem(AppConfig cfg)
    {
        try
        {
            string m4t1 = Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T1.json");
            var t1 = OemConfigImporter.ImportOemFanTable(m4t1, "curve_m4t1", "低温静音", cfg.HighTempSafetyFallback);
            if (t1 != null)
            {
                int i = cfg.FanCurves.FindIndex(c => c.Id == "curve_m4t1");
                if (i >= 0) cfg.FanCurves[i] = t1;
            }

            string m4t2 = Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T2.json");
            var t2 = OemConfigImporter.ImportOemFanTable(m4t2, "curve_m4t2", "极致散热", cfg.HighTempSafetyFallback);
            if (t2 != null)
            {
                int i = cfg.FanCurves.FindIndex(c => c.Id == "curve_m4t2");
                if (i >= 0) cfg.FanCurves[i] = t2;
            }

            var apps = OemConfigImporter.ImportManagedApps();
            if (apps.Count > 0)
            {
                cfg.ManagedHighPerfApps = apps;
            }
        }
        catch
        {
            // 首次初始化忽略原厂读取失败
        }
    }
}
