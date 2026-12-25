using MechControl.Core.Models;
using MechControl.Core.Services;
using MechControl.Hardware.Ec;
using MechControl.Hardware.Keyboard;
using MechControl.Hardware.Power;
using MechControl.Hardware.SystemControl;
using Xunit;

namespace MechControl.Tests;

public class MechControlCoreTests
{
    [Fact]
    public void FanCurveValidator_EnforcesMonotonicAndHighTempSafety()
    {
        var raw = new List<FanCurvePoint>
        {
            new(0, 0, 40, 0),
            new(1, 55, 50, 30),
            new(2, 50, 50, 20), // 故意倒序与降速
            new(3, 91, 90, 40), // 低于安全兜底 80%
            new(4, 96, 95, 50)  // 低于临界兜底 100%
        };

        var norm = FanCurveValidator.Normalize(raw, enforceHighTempSafety: true);

        Assert.Equal(FanCurveProfile.SlotCount, norm.Count);
        Assert.True(norm[2].UpTemp > norm[1].UpTemp);
        Assert.True(norm[2].Duty >= norm[1].Duty);
        Assert.True(norm[3].Duty >= HardwareCapabilities.SafetyDutyHighPercent);
        Assert.Equal(HardwareCapabilities.SafetyDutyCriticalPercent, norm[4].Duty);
        Assert.Equal(255, norm[4].DownTemp);
        Assert.Equal(255, norm[5].UpTemp);
    }

    [Fact]
    public void UserGpuPreference_ReplacesOnlyGpuPreferenceToken()
    {
        string existing = "SwapEffectUpgradeEnable=1;GpuPreference=2;DirectXUserGlobalSettings=AutoHDREnable=1;";
        string updatedToIgpu = UserGpuPreferenceStore.BuildUpdatedPreference(existing, 1);
        Assert.Contains("SwapEffectUpgradeEnable=1;", updatedToIgpu);
        Assert.Contains("DirectXUserGlobalSettings=AutoHDREnable=1;", updatedToIgpu);
        Assert.Contains("GpuPreference=1;", updatedToIgpu);
        Assert.DoesNotContain("GpuPreference=2;", updatedToIgpu);

        string noToken = "SwapEffectUpgradeEnable=1";
        Assert.Equal("SwapEffectUpgradeEnable=1;GpuPreference=2;", UserGpuPreferenceStore.BuildUpdatedPreference(noToken, 2));
        Assert.Equal("GpuPreference=1;", UserGpuPreferenceStore.BuildUpdatedPreference(null, 1));
    }

    [Fact]
    public void SafetyGuard_ClampsOutOfRangeParametersAndBlocksLockedEcWrite()
    {
        var raw = new PerformanceProfile
        {
            SplW = 300,
            SpptW = 5,
            FpptW = 999,
            TccTargetC = 120,
            ConfigurableTgpW = 200,
            DynamicBoostW = 80,
            TargetTempC = 100,
            CoreClockOffsetMHz = 900,
            MemClockOffsetMHz = -5000
        };

        var safe = SafetyGuard.SanitizeProfile(raw);
        Assert.Equal(HardwareCapabilities.CpuSplMax, safe.SplW);
        Assert.Equal(HardwareCapabilities.CpuSpptMax, safe.SpptW);
        Assert.Equal(HardwareCapabilities.CpuFpptMax, safe.FpptW);
        Assert.Equal(HardwareCapabilities.CpuTccMax, safe.TccTargetC);
        Assert.Equal(HardwareCapabilities.GpuConfigurableTgpMax, safe.ConfigurableTgpW);
        Assert.Equal(HardwareCapabilities.GpuDynamicBoostMax, safe.DynamicBoostW);
        Assert.Equal(HardwareCapabilities.GpuTargetTempMax, safe.TargetTempC);
        Assert.Equal(HardwareCapabilities.GpuCoreOffsetMax, safe.CoreClockOffsetMHz);
        Assert.Equal(HardwareCapabilities.GpuMemOffsetMin, safe.MemClockOffsetMHz);

        SafetyGuard.IsEcWriteUnlocked = false;
        Assert.Throws<InvalidOperationException>(() => SafetyGuard.EnsureEcWriteAllowed("单元测试写操作"));
    }

    [Fact]
    public void AutomationEngine_MatchesByPriorityAndFallsBack()
    {
        var rules = new List<AutomationRule>
        {
            new()
            {
                Id = "low_prio",
                Name = "插电默认",
                Priority = 50,
                PowerCondition = PowerSourceCondition.AcOnly,
                TargetProfileId = "quiet_custom"
            },
            new()
            {
                Id = "high_prio_game",
                Name = "运行游戏",
                Priority = 5,
                PowerCondition = PowerSourceCondition.AcOnly,
                ProcessNames = new() { "javaw.exe" },
                TargetProfileId = "ultimate"
            }
        };

        var ctxGame = new AutomationContext
        {
            IsOnAcPower = true,
            RunningProcessNames = new(StringComparer.OrdinalIgnoreCase) { "javaw" }
        };
        var d1 = AutomationEngine.Evaluate(ctxGame, rules, "quiet_custom", "silent");
        Assert.Equal("ultimate", d1.TargetProfileId);

        var ctxDc = new AutomationContext { IsOnAcPower = false };
        var d2 = AutomationEngine.Evaluate(ctxDc, rules, "quiet_custom", "silent");
        Assert.Null(d2.MatchedRule);
        Assert.Equal("silent", d2.TargetProfileId);
    }

    [Fact]
    public void AutomationEngine_ManualOverride_StaysActiveUntilSceneChanges()
    {
        var engine = new AutomationEngine { DebounceDuration = TimeSpan.FromSeconds(2) };
        var rules = AutomationRule.CreateDefaultRules();
        var ac = new AutomationContext { IsOnAcPower = true, ExternalMonitorConnected = false };
        var dc = new AutomationContext { IsOnAcPower = false, ExternalMonitorConnected = false };
        var t0 = new DateTime(2026, 12, 23, 14, 0, 0, DateTimeKind.Utc);

        // 用户在插电环境下手动切换为「高能游戏」，记录当前环境决策键
        engine.AcknowledgeManualOverride(ac, rules, "quiet_custom", "silent");

        // 持续插电环境下，即使超过 2 秒防抖或 60 秒也不得强行弹回 quiet_custom
        Assert.Null(engine.EvaluateWithDebounce(ac, rules, "quiet_custom", "silent", t0));
        Assert.Null(engine.EvaluateWithDebounce(ac, rules, "quiet_custom", "silent", t0.AddSeconds(3)));
        Assert.Null(engine.EvaluateWithDebounce(ac, rules, "quiet_custom", "silent", t0.AddSeconds(60)));

        // 拔电切换为电池环境，2 秒防抖后正常触发 silent 规则
        Assert.Null(engine.EvaluateWithDebounce(dc, rules, "quiet_custom", "silent", t0.AddSeconds(61)));
        var dcDecision = engine.EvaluateWithDebounce(dc, rules, "quiet_custom", "silent", t0.AddSeconds(63));
        Assert.NotNull(dcDecision);
        Assert.Equal("silent", dcDecision!.TargetProfileId);

        // 重新插电，2 秒防抖后正常触发插电规则 quiet_custom
        Assert.Null(engine.EvaluateWithDebounce(ac, rules, "quiet_custom", "silent", t0.AddSeconds(64)));
        var acDecision = engine.EvaluateWithDebounce(ac, rules, "quiet_custom", "silent", t0.AddSeconds(66));
        Assert.NotNull(acDecision);
        Assert.Equal("quiet_custom", acDecision!.TargetProfileId);
    }

    [Fact]
    public void OemConfigImporter_ReadsLocalReferenceAndOemFiles()
    {
        string p1Path = Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserPofiles\Mode4_Profile1.json");
        if (File.Exists(p1Path))
        {
            var p1 = OemConfigImporter.ImportOemProfile(p1Path, "t1", "低温静音", "#38BDF8", "c1");
            Assert.NotNull(p1);
            Assert.Equal(55, p1!.SplW);
            Assert.Equal(60, p1.SpptW);
            Assert.Equal(65, p1.FpptW);
            Assert.Equal(85, p1.TccTargetC);
            Assert.Equal(90, p1.ConfigurableTgpW);
        }

        string p2Path = Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserPofiles\Mode4_Profile2.json");
        if (File.Exists(p2Path))
        {
            var p2 = OemConfigImporter.ImportOemProfile(p2Path, "t2", "极致性能", "#F97316", "c2");
            Assert.NotNull(p2);
            Assert.Equal(145, p2!.SplW);
            Assert.Equal(174, p2.FpptW);
            Assert.Equal(140, p2.TotalGpuTgpW);
            Assert.Equal(180, p2.CoreClockOffsetMHz);
            Assert.Equal(400, p2.MemClockOffsetMHz);
        }

        string t1Path = Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T1.json");
        if (File.Exists(t1Path))
        {
            var table = OemConfigImporter.ImportOemFanTable(t1Path, "m4t1", "M4T1");
            Assert.NotNull(table);
            Assert.Equal(16, table!.CpuPoints.Count);
            Assert.Equal(11, table.CpuMaxActivePoints);
        }

        string refApps = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\reference\managed_apps.txt"));
        if (File.Exists(refApps))
        {
            var apps = OemConfigImporter.ImportManagedApps(refApps);
            Assert.True(apps.Count >= 5);
        }
    }

    [Fact]
    public void EcCodec_RamFan1p5_RoundTripMatchesRealM4T1Bytes()
    {
        // 本机实测从 0x0F00~0x0F5F 抓取的 Mode4_Profile1 (M4T1.json) 原始 96 字节
        byte[] realRaw = new byte[96];
        byte[] cpuUp   = { 48, 52, 56, 60, 64, 68, 72, 76, 80, 85, 255, 255, 255, 255, 255, 255 };
        byte[] cpuDown = {  0, 46, 50, 54, 58, 62, 66, 70, 74, 78,  82, 255, 255, 255, 255, 255 };
        byte[] cpuDuty = {  0, 40, 50, 60, 70, 84, 96, 110, 130, 156, 200, 200, 200, 200, 200, 200 };
        byte[] gpuUp   = { 46, 50, 54, 58, 62, 66, 70, 74, 78, 81, 255, 255, 255, 255, 255, 255 };
        byte[] gpuDown = {  0, 44, 48, 52, 56, 60, 64, 68, 72, 76,  80, 255, 255, 255, 255, 255 };
        byte[] gpuDuty = {  0, 40, 50, 60, 70, 84, 96, 116, 140, 170, 200, 200, 200, 200, 200, 200 };

        Buffer.BlockCopy(cpuUp,   0, realRaw, 0x00, 16);
        Buffer.BlockCopy(cpuDown, 0, realRaw, 0x10, 16);
        Buffer.BlockCopy(cpuDuty, 0, realRaw, 0x20, 16);
        Buffer.BlockCopy(gpuUp,   0, realRaw, 0x30, 16);
        Buffer.BlockCopy(gpuDown, 0, realRaw, 0x40, 16);
        Buffer.BlockCopy(gpuDuty, 0, realRaw, 0x50, 16);

        var decoded = EcController.DecodeRamFan1p5(realRaw);
        Assert.Equal(11, decoded.CpuMaxActivePoints);
        Assert.Equal(11, decoded.GpuMaxActivePoints);

        // 核验与本机真实 M4T1.json 完全一致
        string t1Path = Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T1.json");
        if (File.Exists(t1Path))
        {
            var m4t1 = OemConfigImporter.ImportOemFanTable(t1Path, "cmp", "M4T1", enforceSafety: false)!;
            for (int i = 0; i < 16; i++)
            {
                Assert.Equal(m4t1.CpuPoints[i].UpTemp, decoded.CpuPoints[i].UpTemp);
                Assert.Equal(m4t1.CpuPoints[i].DownTemp, decoded.CpuPoints[i].DownTemp);
                Assert.Equal(m4t1.CpuPoints[i].Duty, decoded.CpuPoints[i].Duty);
                Assert.Equal(m4t1.GpuPoints[i].UpTemp, decoded.GpuPoints[i].UpTemp);
                Assert.Equal(m4t1.GpuPoints[i].DownTemp, decoded.GpuPoints[i].DownTemp);
                Assert.Equal(m4t1.GpuPoints[i].Duty, decoded.GpuPoints[i].Duty);
            }
        }

        // 往返重新编码必须与实测 96 字节逐字节完全相同
        byte[] reencoded = EcController.EncodeRamFan1p5(decoded);
        Assert.Equal(realRaw, reencoded);
    }

    [Fact]
    public void EcCodec_PowerAndTgpBytes_MatchRealMode4Profile1And2()
    {
        var p1 = new PerformanceProfile
        {
            SplW = 55, SpptW = 60, FpptW = 65, TccTargetC = 85,
            ConfigurableTgpEnable = true, ConfigurableTgpW = 90,
            DynamicBoostEnable = false, DynamicBoostW = 5
        };
        var b1 = EcController.EncodePowerLimitBytes(p1);
        Assert.Equal(55, b1.Spl);
        Assert.Equal(60, b1.Sppt);
        Assert.Equal(65, b1.Fppt);
        Assert.Equal(0xD5, b1.TccByte);
        Assert.Equal(0x05, b1.CtgpDbCtrl);
        Assert.Equal(25, b1.CtgpDelta);
        Assert.Equal(0, b1.DbTotalPowerTarget);
        Assert.Equal(0, b1.DbWatts);

        var p2 = new PerformanceProfile
        {
            SplW = 145, SpptW = 145, FpptW = 174, TccTargetC = 97,
            ConfigurableTgpEnable = true, ConfigurableTgpW = 115,
            DynamicBoostEnable = true, DynamicBoostW = 25
        };
        var b2 = EcController.EncodePowerLimitBytes(p2);
        Assert.Equal(145, b2.Spl);
        Assert.Equal(145, b2.Sppt);
        Assert.Equal(174, b2.Fppt);
        Assert.Equal(0xE1, b2.TccByte);
        Assert.Equal(0x07, b2.CtgpDbCtrl);
        Assert.Equal(50, b2.CtgpDelta);
        Assert.Equal(255, b2.DbTotalPowerTarget);
        Assert.Equal(25, b2.DbWatts);
    }

    [Fact]
    public void EcCodec_FanDutyAndBatteryTemp_DecodeAccurately()
    {
        Assert.Equal(55, EcFanReadout.DecodeDutyRaw(110));
        Assert.Equal(60, EcFanReadout.DecodeDutyRaw(120));
        Assert.Equal(40, EcFanReadout.DecodeDutyRaw(80));
        Assert.Equal(100, EcFanReadout.DecodeDutyRaw(200));

        // 0x0BC2 = 3010 (0.1K) => 27.9°C
        Assert.Equal(27.9, EcBatteryReadout.DecodeTemperatureC(0x0BC2));
    }

    [Fact]
    public void UltimateFallbackCurve_MatchesRealM4T2Json()
    {
        var fallback = FanCurveProfile.CreateUltimateFallback();
        string t2Path = Path.Combine(HardwareCapabilities.OemControlCenterDir, @"UserFanTables\M4T2.json");
        if (File.Exists(t2Path))
        {
            var m4t2 = OemConfigImporter.ImportOemFanTable(t2Path, "m4t2", "M4T2", enforceSafety: false)!;
            for (int i = 0; i < 16; i++)
            {
                Assert.Equal(m4t2.CpuPoints[i].UpTemp, fallback.CpuPoints[i].UpTemp);
                Assert.Equal(m4t2.CpuPoints[i].DownTemp, fallback.CpuPoints[i].DownTemp);
                Assert.Equal(m4t2.CpuPoints[i].Duty, fallback.CpuPoints[i].Duty);
                Assert.Equal(m4t2.GpuPoints[i].UpTemp, fallback.GpuPoints[i].UpTemp);
                Assert.Equal(m4t2.GpuPoints[i].DownTemp, fallback.GpuPoints[i].DownTemp);
                Assert.Equal(m4t2.GpuPoints[i].Duty, fallback.GpuPoints[i].Duty);
            }
        }
    }

    [Fact]
    public void KeyboardEffectMath_ComputesAllEffectsAndScalesToEcRange()
    {
        Assert.Equal(0, KeyboardEffectMath.ScaleToEcLevel(0));
        Assert.Equal(25, KeyboardEffectMath.ScaleToEcLevel(128));
        Assert.Equal(50, KeyboardEffectMath.ScaleToEcLevel(255));

        var cfg = new KeyboardLightingConfig
        {
            Enabled = true,
            Effect = KeyboardEffectMode.Off,
            BrightnessPercent = 100,
            Speed = 5,
            PrimaryHex = "#38BDF8",
            SecondaryHex = "#A855F7",
            DimOnBattery = true,
            BatteryBrightnessPercent = 25
        };

        var acInput = new KeyboardEffectInputs(1.25, 42, 40, "quiet_custom", "#38BDF8", true, 0);
        Assert.Equal(RgbColor.Black, KeyboardEffectMath.ComputeFrame(cfg, acInput));

        // 静态纯色与电池调暗验证
        cfg.Effect = KeyboardEffectMode.Static;
        var acStatic = KeyboardEffectMath.ComputeFrame(cfg, acInput);
        var dcStatic = KeyboardEffectMath.ComputeFrame(cfg, acInput with { IsOnAcPower = false });
        Assert.Equal(new RgbColor(0x38, 0xBD, 0xF8), acStatic);
        Assert.True(dcStatic.B < acStatic.B / 2);

        // 温控变色：低温冰青（蓝 > 红） -> 高温炽红（红 > 蓝）
        cfg.Effect = KeyboardEffectMode.ThermalSync;
        var cold = KeyboardEffectMath.ComputeFrame(cfg, acInput with { CpuTempC = 40, GpuTempC = 38 });
        var hot = KeyboardEffectMath.ComputeFrame(cfg, acInput with { CpuTempC = 95, GpuTempC = 90 });
        Assert.True(cold.B > cold.R);
        Assert.True(hot.R > hot.B);

        // 流量律动：高吞吐明显高于空闲亮度
        cfg.Effect = KeyboardEffectMode.NetworkPulse;
        var idle = KeyboardEffectMath.ComputeFrame(cfg, acInput with { ElapsedSeconds = 0.0, NetworkTotalBytesPerSec = 0 });
        var busy = KeyboardEffectMath.ComputeFrame(cfg, acInput with { ElapsedSeconds = 0.0, NetworkTotalBytesPerSec = 80 * 1024 * 1024 });
        int idleLum = idle.R + idle.G + idle.B;
        int busyLum = busy.R + busy.G + busy.B;
        Assert.True(busyLum > idleLum);

        // 其余全部动态模式均正常输出非异常颜色
        var dynamicModes = new[]
        {
            KeyboardEffectMode.Breathing,
            KeyboardEffectMode.SpectrumCycle,
            KeyboardEffectMode.DualColorAurora,
            KeyboardEffectMode.ProfileSync,
            KeyboardEffectMode.HeartbeatPulse,
            KeyboardEffectMode.CyberShimmer
        };
        foreach (var mode in dynamicModes)
        {
            cfg.Effect = mode;
            var frame = KeyboardEffectMath.ComputeFrame(cfg, acInput with { ElapsedSeconds = 0.16, ActiveProfileId = "ultimate" });
            Assert.True(frame.R + frame.G + frame.B > 0, $"模式 {mode} 输出应非全黑");
        }
    }

    [Fact]
    public void NetworkHelpers_FormatSpeedAndFilterVirtualTunAdapters()
    {
        Assert.Equal("512 B/s", NetworkFormatHelper.FormatSpeed(512));
        Assert.Equal("10.0 KB/s", NetworkFormatHelper.FormatSpeed(10 * 1024));
        Assert.Equal("2.50 MB/s", NetworkFormatHelper.FormatSpeed(2.5 * 1024 * 1024));
        Assert.Equal("1.50 GB", NetworkFormatHelper.FormatBytes((long)(1.5 * 1024 * 1024 * 1024)));

        // Clash/Mihomo TUN (PropVirtual = 53)、Loopback (24)、Tunnel (131) 必须被识别为虚拟网卡
        Assert.True(NetworkFormatHelper.IsVirtualOrTunAdapter(53, "Mihomo", "Meta Tunnel"));
        Assert.True(NetworkFormatHelper.IsVirtualOrTunAdapter(24, "Loopback", "Software Loopback"));
        Assert.True(NetworkFormatHelper.IsVirtualOrTunAdapter(6, "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter"));
        Assert.True(NetworkFormatHelper.IsVirtualOrTunAdapter(6, "Clash TUN", "Wintun Userspace Tunnel"));

        // 物理以太网 (6) 与 Wi-Fi (71) 必须保留
        Assert.False(NetworkFormatHelper.IsVirtualOrTunAdapter(6, "以太网", "Realtek PCIe 2.5GbE Family Controller"));
        Assert.False(NetworkFormatHelper.IsVirtualOrTunAdapter(71, "WLAN", "MediaTek Wi-Fi 6E MT7922"));
    }

    [Fact]
    public void StartupTaskManager_BuildsBatterySafeUnlimitedXml()
    {
        string xml = StartupTaskManager.BuildTaskXml(@"C:\Tools\Mech & App\MechControl.App.exe", "S-1-5-21-1000");
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", xml);
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml);
        Assert.Contains("<Delay>PT3S</Delay>", xml);
        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<Arguments>--minimized</Arguments>", xml);
        Assert.Contains("Mech &amp; App", xml);
    }

    [Fact]
    public void KeyboardEffectMath_LinearPwm200_ProducesSmooth200StepGradient()
    {
        var cfg = new KeyboardLightingConfig
        {
            Enabled = true,
            Effect = KeyboardEffectMode.DualColorAurora,
            BrightnessPercent = 100,
            Speed = 5,
            PrimaryHex = "#38BDF8",
            SecondaryHex = "#A855F7"
        };

        Assert.Equal(0, KeyboardEffectMath.ScaleToPwm200(0.0));
        Assert.Equal(100, KeyboardEffectMath.ScaleToPwm200(0.5));
        Assert.Equal(200, KeyboardEffectMath.ScaleToPwm200(1.0));

        // 采样 0.0~3.0s 期间的 120 帧（25ms/帧），核验 200 级灰阶输出的不同取值数量明显细于 50 级灰阶
        var unique50 = new HashSet<int>();
        var unique200 = new HashSet<int>();
        for (int i = 0; i < 120; i++)
        {
            double t = i * 0.025;
            var input = new KeyboardEffectInputs(t, 45, 45, "quiet_custom", "#38BDF8", true, 0);
            var linear = KeyboardEffectMath.ComputeFrameLinear(cfg, input);
            var rgb = KeyboardEffectMath.ComputeFrame(cfg, input);
            Assert.Equal(linear.ToRgbColor(), rgb);

            unique50.Add(KeyboardEffectMath.ScaleToEcLevel(rgb.R));
            unique200.Add(KeyboardEffectMath.ScaleToPwm200(linear.R));
        }

        Assert.True(unique200.Count > unique50.Count * 2,
            $"200 级 PWM 灰阶数 ({unique200.Count}) 应明显大于 50 级 ({unique50.Count})");
    }

    [Fact]
    public void EcWmiClient_DecodeAmdSmnTempC_DecodesNormalAndRangeOffset()
    {
        // 实测本机 0x6B5B0000: (0x6B5B0000 >> 21) = 858, 858 * 0.125 = 107.25, sel=3, rng=1 => -49.0 = 58.25°C
        Assert.Equal(58.25, EcWmiClient.DecodeAmdSmnTempC(0x6B5B0000u, quarterDegreeStep: false));

        // 常规模式（sel=0, rng=0）：520 * 0.125 = 65.0°C（不减 49.0）
        uint rawNormal = 520u << 21;
        Assert.Equal(65.0, EcWmiClient.DecodeAmdSmnTempC(rawNormal, quarterDegreeStep: false));

        // 仅 rangeSel=1（bit19=1, sel=0）：920 * 0.125 - 49.0 = 66.0°C
        uint rawRange = (920u << 21) | (1u << 19);
        Assert.Equal(66.0, EcWmiClient.DecodeAmdSmnTempC(rawRange, quarterDegreeStep: false));

        // 0.25°C 步进模式（sel=0, rng=0）：260 * 0.25 = 65.0°C
        uint rawQuarter = 260u << 21;
        Assert.Equal(65.0, EcWmiClient.DecodeAmdSmnTempC(rawQuarter, quarterDegreeStep: true));

        // 无效值过滤
        Assert.Null(EcWmiClient.DecodeAmdSmnTempC(0u, false));
        Assert.Null(EcWmiClient.DecodeAmdSmnTempC(uint.MaxValue, false));
        Assert.Null(EcWmiClient.DecodeAmdSmnTempC(40u << 21, false)); // 5°C 越下界
    }

    [Fact]
    public void KeyboardEffectMath_NewOpenSourceAndReactiveEffects_ProduceValidDynamicOutput()
    {
        var modes = new[]
        {
            KeyboardEffectMode.WledFire,
            KeyboardEffectMode.FastLedPacifica,
            KeyboardEffectMode.WledLava,
            KeyboardEffectMode.StormLightning,
            KeyboardEffectMode.SynthwaveSunset,
            KeyboardEffectMode.OpenRgbPlasma
        };

        foreach (var mode in modes)
        {
            var cfg = new KeyboardLightingConfig
            {
                Enabled = true,
                Effect = mode,
                BrightnessPercent = 100,
                Speed = 5,
                PrimaryHex = "#38BDF8",
                SecondaryHex = "#A855F7"
            };

            var colors = new HashSet<RgbColor>();
            for (int i = 0; i < 30; i++)
            {
                var input = new KeyboardEffectInputs(i * 0.25, 55, 50, "quiet_custom", "#38BDF8", true, 0);
                var lin = KeyboardEffectMath.ComputeFrameLinear(cfg, input);
                Assert.InRange(lin.R, 0.0, 1.0);
                Assert.InRange(lin.G, 0.0, 1.0);
                Assert.InRange(lin.B, 0.0, 1.0);
                colors.Add(lin.ToRgbColor());
            }
            Assert.True(colors.Count >= 4, $"光效 {mode} 应随时间产生明显动态色彩变化，实际仅 {colors.Count} 种");
        }

        // 音频律动：高声强/节拍亮度应显著高于静音
        var audioCfg = new KeyboardLightingConfig { Enabled = true, Effect = KeyboardEffectMode.AudioReactive, BrightnessPercent = 100 };
        var quiet = KeyboardEffectMath.ComputeFrameLinear(audioCfg, new KeyboardEffectInputs(1, 50, 50, "quiet_custom", "#38BDF8", true, 0, AudioLevel: 0.0, AudioBeatPunch: 0.0));
        var loud = KeyboardEffectMath.ComputeFrameLinear(audioCfg, new KeyboardEffectInputs(1, 50, 50, "quiet_custom", "#38BDF8", true, 0, AudioLevel: 0.9, AudioBeatPunch: 0.8));
        Assert.True((loud.R + loud.G + loud.B) > (quiet.R + quiet.G + quiet.B) * 2.0);

        // 屏幕环境光：直接追踪传入的画面主色调
        var ambCfg = new KeyboardLightingConfig { Enabled = true, Effect = KeyboardEffectMode.ScreenAmbient, BrightnessPercent = 100 };
        var target = new RgbLinear(0.9, 0.2, 0.1);
        var ambOut = KeyboardEffectMath.ComputeFrameLinear(ambCfg, new KeyboardEffectInputs(1, 50, 50, "quiet_custom", "#38BDF8", true, 0, AmbientScreenColor: target));
        Assert.Equal(target.ToRgbColor(), ambOut.ToRgbColor());
    }

    [Fact]
    public void HudOverlayConfig_DefaultsAndClamping_MatchTransparentSpec()
    {
        var hud = new HudOverlayConfig();
        Assert.False(hud.Enabled);
        Assert.True(hud.ClickThrough);
        Assert.Equal(0, hud.BackgroundOpacityPercent); // 默认 0% 全透明
        Assert.Equal(100, hud.TextOpacityPercent);
        Assert.Equal(HudLayoutMode.VerticalClassic, hud.LayoutMode);

        hud.FontSize = 99;
        Assert.Equal(20, hud.FontSize);
        hud.FontSize = 2;
        Assert.Equal(10, hud.FontSize);
        hud.BackgroundOpacityPercent = 120;
        Assert.Equal(80, hud.BackgroundOpacityPercent);
        hud.TextOpacityPercent = 5;
        Assert.Equal(40, hud.TextOpacityPercent);
    }

    [Fact]
    public void UiThemeConfig_AndAntPaletteCalculator_ClampAndDeriveTokens()
    {
        var theme = new UiThemeConfig();
        Assert.Equal(AppThemeMode.Dark, theme.ThemeMode);
        Assert.Equal("#1677FF", theme.AccentColorHex);
        Assert.Equal(AppBackgroundMode.Solid, theme.BackgroundMode);
        Assert.Equal(12, theme.BackgroundBlurRadius);
        Assert.Equal(45, theme.BackgroundOverlayOpacityPercent);
        Assert.Equal(84, theme.CardOpacityPercent);

        theme.BackgroundBlurRadius = 999;
        Assert.Equal(40, theme.BackgroundBlurRadius);
        theme.BackgroundBlurRadius = -5;
        Assert.Equal(0, theme.BackgroundBlurRadius);

        theme.BackgroundOverlayOpacityPercent = 2;
        Assert.Equal(10, theme.BackgroundOverlayOpacityPercent);
        theme.BackgroundOverlayOpacityPercent = 120;
        Assert.Equal(90, theme.BackgroundOverlayOpacityPercent);

        theme.CardOpacityPercent = 10;
        Assert.Equal(55, theme.CardOpacityPercent);
        theme.CardOpacityPercent = 150;
        Assert.Equal(100, theme.CardOpacityPercent);

        theme.AccentColorHex = "not-a-hex";
        Assert.Equal(AntPaletteCalculator.DefaultAccentHex, theme.AccentColorHex);

        foreach (var preset in AntPaletteCalculator.AccentPresets)
        {
            var light = AntPaletteCalculator.ComputeAccentTokens(preset.Hex, isDark: false);
            var dark = AntPaletteCalculator.ComputeAccentTokens(preset.Hex, isDark: true);
            Assert.NotEqual(light.Primary, light.Hover);
            Assert.NotEqual(light.Primary, light.Active);
            Assert.NotEqual(light.Primary, light.Bg);
            Assert.NotEqual(dark.Primary, dark.Hover);
            Assert.NotEqual(dark.Primary, dark.Bg);
            Assert.NotEqual(light.Bg, dark.Bg);
        }

        theme.ThemeMode = AppThemeMode.Light;
        theme.BackgroundMode = AppBackgroundMode.CustomImage;
        theme.CustomBackgroundImagePath = @"C:\wall.png";
        theme.ResetToDefaults();
        Assert.Equal(AppThemeMode.Dark, theme.ThemeMode);
        Assert.Equal(AppBackgroundMode.Solid, theme.BackgroundMode);
        Assert.Equal(string.Empty, theme.CustomBackgroundImagePath);
    }

    [Fact]
    public void ConfigStore_RoundTripsThemeSettings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MechControlThemeTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(tempDir);
            var cfg = AppConfig.CreateDefault();
            cfg.Theme.ThemeMode = AppThemeMode.Light;
            cfg.Theme.AccentColorHex = "#722ED1";
            cfg.Theme.BackgroundMode = AppBackgroundMode.BuiltInGradient;
            cfg.Theme.BuiltInWallpaper = BuiltInWallpaperPreset.SunsetSilk;
            cfg.Theme.BackgroundBlurRadius = 18;
            cfg.Theme.BackgroundOverlayOpacityPercent = 60;
            cfg.Theme.CardOpacityPercent = 78;
            cfg.Theme.ApplyBackgroundToSimpleFlyout = false;
            store.Save(cfg);

            var loaded = store.LoadOrCreateDefault();
            Assert.Equal(AppThemeMode.Light, loaded.Theme.ThemeMode);
            Assert.Equal("#722ED1", loaded.Theme.AccentColorHex);
            Assert.Equal(AppBackgroundMode.BuiltInGradient, loaded.Theme.BackgroundMode);
            Assert.Equal(BuiltInWallpaperPreset.SunsetSilk, loaded.Theme.BuiltInWallpaper);
            Assert.Equal(18, loaded.Theme.BackgroundBlurRadius);
            Assert.Equal(60, loaded.Theme.BackgroundOverlayOpacityPercent);
            Assert.Equal(78, loaded.Theme.CardOpacityPercent);
            Assert.False(loaded.Theme.ApplyBackgroundToSimpleFlyout);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PassiveBatteryCurve_StopsFansBelowThresholdAndEnforcesSafety()
    {
        var rawCurve = FanCurveProfile.CreatePassiveBatteryCurve();
        var norm = FanCurveValidator.NormalizeProfile(rawCurve, enforceHighTempSafety: true);

        Assert.Equal("curve_passive", norm.Id);
        // 低温区严格 0% 占空比停转依赖被动散热
        Assert.Equal(0, FanCurveValidator.EvaluateDuty(norm.CpuPoints, 45));
        Assert.Equal(0, FanCurveValidator.EvaluateDuty(norm.CpuPoints, 65));
        Assert.Equal(0, FanCurveValidator.EvaluateDuty(norm.GpuPoints, 45));
        Assert.Equal(0, FanCurveValidator.EvaluateDuty(norm.GpuPoints, 64));

        // 升温后平滑起转，并严格满足 90°C >= 80% / 95°C = 100% 安全兜底
        Assert.True(FanCurveValidator.EvaluateDuty(norm.CpuPoints, 68) > 0);
        Assert.True(FanCurveValidator.EvaluateDuty(norm.CpuPoints, 90) >= 80);
        Assert.Equal(100, FanCurveValidator.EvaluateDuty(norm.CpuPoints, 95));
        Assert.True(FanCurveValidator.EvaluateDuty(norm.GpuPoints, 90) >= 80);
        Assert.Equal(100, FanCurveValidator.EvaluateDuty(norm.GpuPoints, 95));

        // RamFan1.5 编码首槽位 Duty 原始字节严格为 0
        byte[] encoded = EcController.EncodeRamFan1p5(norm);
        Assert.Equal(0, encoded[0x20]); // CPU[0].Duty
        Assert.Equal(0, encoded[0x50]); // GPU[0].Duty
    }

    [Fact]
    public void SilentProfile_AndSchemaMigration_ConfigureExtremeBatteryMode()
    {
        var silent = PerformanceProfile.CreateDefaultProfiles().First(p => p.Id == "silent");
        Assert.Equal(15, silent.SplW);
        Assert.Equal(15, silent.SpptW);
        Assert.Equal(18, silent.FpptW);
        Assert.Equal(80, silent.TccTargetC);
        Assert.Equal(0, silent.BoostMode);
        Assert.Equal(1800, silent.MaxCpuFreqMHz);
        Assert.Equal(5, silent.MinCoresPercent);
        Assert.Equal(25, silent.MaxCoresPercent);
        Assert.Equal(65, silent.MaxProcessorStatePercent);
        Assert.Equal(2, silent.PcieAspmLevel);
        Assert.Equal(100, silent.EppPercent);
        Assert.Equal(FanControlMode.CustomCurve, silent.FanControlMode);
        Assert.Equal("curve_passive", silent.FanCurveId);
        Assert.Equal(NvidiaOptimusMode.PreferIgpu, silent.OptimusMode);
        Assert.Equal(60, silent.InternalRefreshRateHz);
        Assert.Equal(30, silent.ScreenBrightnessPercent);
        Assert.True(silent.DisableKeyboardBacklight);

        // 验证 Schema v1 -> v2 自动迁移
        string tempDir = Path.Combine(Path.GetTempPath(), "MechControlMigrateTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(tempDir);
            var legacy = new AppConfig
            {
                SchemaVersion = 1,
                FanCurves = new() { FanCurveProfile.CreateSilentFallback() },
                Profiles = new()
                {
                    new PerformanceProfile
                    {
                        Id = "silent", Name = "静音省电", IsBuiltIn = true,
                        SplW = 45, SpptW = 45, FpptW = 45, MaxCoresPercent = 100,
                        FanControlMode = FanControlMode.Auto, FanCurveId = "curve_m4t1"
                    }
                }
            };
            store.Save(legacy);

            var migrated = store.LoadOrCreateDefault();
            Assert.Equal(2, migrated.SchemaVersion);
            Assert.Contains(migrated.FanCurves, c => c.Id == "curve_passive");
            var ms = migrated.Profiles.First(p => p.Id == "silent");
            Assert.Equal(15, ms.SplW);
            Assert.Equal(25, ms.MaxCoresPercent);
            Assert.Equal("curve_passive", ms.FanCurveId);
            Assert.Equal(30, ms.ScreenBrightnessPercent);
            Assert.True(ms.DisableKeyboardBacklight);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void KeyboardBacklightDriftDetection_CoversEnablePowerOffAndPwmZero()
    {
        // 正常状态：0x078C 档位=4 (0x80) 且 PowerOff=0，PWM 接近目标值
        Assert.False(KeyboardRgbController.IsHardwareBacklightDrifted(0x80, 100, 120, 140, 100, 120, 140));
        Assert.False(KeyboardRgbController.IsHardwareBacklightDrifted(0x80, 105, 118, 138, 100, 120, 140));

        // 异常 1：PowerOffBit (0x02) 被 EC 置位
        Assert.True(KeyboardRgbController.IsHardwareBacklightDrifted(0x82, 100, 120, 140, 100, 120, 140));
        // 异常 2：亮度档被重置为 0 或 2
        Assert.True(KeyboardRgbController.IsHardwareBacklightDrifted(0x00, 100, 120, 140, 100, 120, 140));
        Assert.True(KeyboardRgbController.IsHardwareBacklightDrifted(0x40, 100, 120, 140, 100, 120, 140));
        // 异常 3：目标非黑但硬件三通道 PWM 全归零
        Assert.True(KeyboardRgbController.IsHardwareBacklightDrifted(0x80, 0, 0, 0, 60, 80, 100));
        // 异常 4：单通道偏差超过 12
        Assert.True(KeyboardRgbController.IsHardwareBacklightDrifted(0x80, 40, 120, 140, 100, 120, 140));
    }

    [Fact]
    public void SavedBrightnessBeforeProfile_RoundTripsAndAudioFloorIsVisible()
    {
        // AudioReactive 静音底光保持清晰可见（>=0.25）且爆发时仍大于静音 2 倍
        var audioCfg = new KeyboardLightingConfig { Enabled = true, Effect = KeyboardEffectMode.AudioReactive, BrightnessPercent = 100, PrimaryHex = "#38BDF8" };
        var quiet = KeyboardEffectMath.ComputeFrameLinear(audioCfg, new KeyboardEffectInputs(1, 50, 50, "quiet_custom", "#38BDF8", true, 0, AudioLevel: 0.0, AudioBeatPunch: 0.0));
        var loud = KeyboardEffectMath.ComputeFrameLinear(audioCfg, new KeyboardEffectInputs(1, 50, 50, "quiet_custom", "#38BDF8", true, 0, AudioLevel: 0.95, AudioBeatPunch: 0.9));
        Assert.True(quiet.B >= 0.24, $"静音底光蓝色分量应清晰可见，实际={quiet.B:F3}");
        Assert.True((loud.R + loud.G + loud.B) > (quiet.R + quiet.G + quiet.B) * 2.0);

        // SavedBrightnessBeforeProfile 持久化往返
        string tempDir = Path.Combine(Path.GetTempPath(), "MechControlBrightTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(tempDir);
            var cfg = AppConfig.CreateDefault();
            cfg.SavedBrightnessBeforeProfile = 72;
            store.Save(cfg);
            var loaded = store.LoadOrCreateDefault();
            Assert.Equal(72, loaded.SavedBrightnessBeforeProfile);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
