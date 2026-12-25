using MechControl.Core.Models;

namespace MechControl.Core.Services;

/// <summary>
/// 归一化高精度线性 RGB（0.0 ~ 1.0），供 200 级硬件 PWM 直写避免 8-bit 截断造成暗部跳阶。
/// </summary>
public readonly record struct RgbLinear(double R, double G, double B)
{
    public static readonly RgbLinear Black = new(0.0, 0.0, 0.0);

    public RgbColor ToRgbColor() => new(
        (byte)Math.Clamp((int)Math.Round(R * 255.0), 0, 255),
        (byte)Math.Clamp((int)Math.Round(G * 255.0), 0, 255),
        (byte)Math.Clamp((int)Math.Round(B * 255.0), 0, 255));
}

/// <summary>
/// 动态光效计算所需的瞬时环境输入。
/// </summary>
public readonly record struct KeyboardEffectInputs(
    double ElapsedSeconds,
    double? CpuTempC,
    double? GpuTempC,
    string ActiveProfileId,
    string? ActiveProfileAccentHex,
    bool IsOnAcPower,
    double NetworkTotalBytesPerSec,
    double AudioLevel = 0.0,
    double AudioBeatPunch = 0.0,
    RgbLinear? AmbientScreenColor = null);

/// <summary>
/// 纯确定性单区键盘光效颜色算法引擎（零 UI 与硬件依赖，便于单元测试与实时复用）。
/// </summary>
public static class KeyboardEffectMath
{
    /// <summary>
    /// 计算高精度浮点 RGB 帧（0.0 ~ 1.0）。
    /// </summary>
    public static RgbLinear ComputeFrameLinear(KeyboardLightingConfig cfg, KeyboardEffectInputs input)
    {
        if (!cfg.Enabled || cfg.Effect == KeyboardEffectMode.Off)
        {
            return RgbLinear.Black;
        }

        double effectiveBrightnessPct = (!input.IsOnAcPower && cfg.DimOnBattery)
            ? Math.Min(cfg.BrightnessPercent, cfg.BatteryBrightnessPercent)
            : cfg.BrightnessPercent;
        double bright = Math.Clamp(effectiveBrightnessPct / 100.0, 0.0, 1.0);
        if (bright <= 0.001)
        {
            return RgbLinear.Black;
        }

        double t = Math.Max(0.0, input.ElapsedSeconds);
        double speed = 0.35 + Math.Clamp(cfg.Speed, 1, 10) * 0.22;
        var primary = ToLinear(RgbColor.FromHex(cfg.PrimaryHex, RgbColor.DefaultCyan));
        var secondary = ToLinear(RgbColor.FromHex(cfg.SecondaryHex, RgbColor.DefaultPurple));

        RgbLinear raw = cfg.Effect switch
        {
            KeyboardEffectMode.Static => primary,
            KeyboardEffectMode.Breathing => ScaleLinear(primary, 0.08 + 0.92 * Math.Pow(Math.Sin(t * speed * 1.15), 2)),
            KeyboardEffectMode.SpectrumCycle => HsvToLinear((t * speed * 38.0) % 360.0, 1.0, 1.0),
            KeyboardEffectMode.DualColorAurora => ComputeAuroraLinear(primary, secondary, t, speed),
            KeyboardEffectMode.ThermalSync => ComputeThermalSyncLinear(input.CpuTempC, input.GpuTempC, t),
            KeyboardEffectMode.ProfileSync => ComputeProfileSyncLinear(input.ActiveProfileId, input.ActiveProfileAccentHex, t),
            KeyboardEffectMode.HeartbeatPulse => ComputeHeartbeatLinear(primary, secondary, t, cfg.Speed),
            KeyboardEffectMode.CyberShimmer => ComputeCyberShimmerLinear(primary, secondary, t, speed),
            KeyboardEffectMode.NetworkPulse => ComputeNetworkPulseLinear(primary, secondary, input.NetworkTotalBytesPerSec, t, speed),
            KeyboardEffectMode.WledFire => ComputeWledFireLinear(t, speed),
            KeyboardEffectMode.FastLedPacifica => ComputePacificaLinear(t, speed),
            KeyboardEffectMode.WledLava => ComputeLavaLinear(t, speed),
            KeyboardEffectMode.StormLightning => ComputeStormLinear(t, speed),
            KeyboardEffectMode.SynthwaveSunset => ComputeSynthwaveLinear(t, speed),
            KeyboardEffectMode.OpenRgbPlasma => ComputePlasmaLinear(t, speed),
            KeyboardEffectMode.AudioReactive => ComputeAudioReactiveLinear(primary, secondary, input.AudioLevel, input.AudioBeatPunch),
            KeyboardEffectMode.ScreenAmbient => ComputeScreenAmbientLinear(primary, input.AmbientScreenColor, t),
            _ => RgbLinear.Black
        };

        return ScaleLinear(raw, bright);
    }

    public static RgbColor ComputeFrame(KeyboardLightingConfig cfg, KeyboardEffectInputs input)
        => ComputeFrameLinear(cfg, input).ToRgbColor();

    private static RgbLinear ComputeAuroraLinear(RgbLinear primary, RgbLinear secondary, double t, double speed)
    {
        double mix = 0.5 - 0.5 * Math.Cos(t * speed * 0.95);
        double breath = 0.78 + 0.22 * Math.Sin(t * speed * 1.9);
        return ScaleLinear(LerpLinear(primary, secondary, mix), breath);
    }

    private static RgbLinear ComputeThermalSyncLinear(double? cpuTempC, double? gpuTempC, double t)
    {
        double maxTemp = Math.Max(cpuTempC ?? 45.0, gpuTempC ?? 45.0);
        var cool = ToLinear(new RgbColor(0x00, 0xD4, 0xFF));   // <= 45°C 冰青
        var mild = ToLinear(new RgbColor(0x22, 0xC5, 0x5E));   // 65°C 翠绿
        var warm = ToLinear(new RgbColor(0xF9, 0x73, 0x16));   // 80°C 炽橙
        var hot = ToLinear(new RgbColor(0xEF, 0x44, 0x44));    // >= 92°C 绯红

        RgbLinear color;
        if (maxTemp <= 45.0) color = cool;
        else if (maxTemp < 65.0) color = LerpLinear(cool, mild, (maxTemp - 45.0) / 20.0);
        else if (maxTemp < 80.0) color = LerpLinear(mild, warm, (maxTemp - 65.0) / 15.0);
        else if (maxTemp < 92.0) color = LerpLinear(warm, hot, (maxTemp - 80.0) / 12.0);
        else color = hot;

        if (maxTemp >= 90.0)
        {
            double pulse = 0.65 + 0.35 * (0.5 + 0.5 * Math.Sin(t * 4.2));
            color = ScaleLinear(color, pulse);
        }
        return color;
    }

    private static RgbLinear ComputeProfileSyncLinear(string profileId, string? accentHex, double t)
    {
        RgbColor baseColor = (profileId ?? string.Empty).ToLowerInvariant() switch
        {
            "silent" => new RgbColor(0x34, 0xD3, 0x99),
            "quiet_custom" => new RgbColor(0x38, 0xBD, 0xF8),
            "gaming" => new RgbColor(0xA7, 0x8B, 0xFA),
            "ultimate" => new RgbColor(0xFB, 0x92, 0x3C),
            _ => RgbColor.FromHex(accentHex, RgbColor.DefaultCyan)
        };
        double breath = 0.85 + 0.15 * (0.5 + 0.5 * Math.Sin(t * 1.4));
        return ScaleLinear(ToLinear(baseColor), breath);
    }

    private static RgbLinear ComputeHeartbeatLinear(RgbLinear primary, RgbLinear secondary, double t, int speedSetting)
    {
        double period = 1.65 / (0.6 + Math.Clamp(speedSetting, 1, 10) * 0.12);
        double u = (t % period) / period;

        double p1 = Math.Exp(-Math.Pow((u - 0.10) / 0.042, 2));
        double p2 = 0.72 * Math.Exp(-Math.Pow((u - 0.26) / 0.048, 2));
        double pulse = Math.Clamp(Math.Max(p1, p2), 0.0, 1.0);

        var dimBase = ScaleLinear(primary, 0.18);
        var peakColor = LerpLinear(primary, secondary, 0.45);
        return LerpLinear(dimBase, peakColor, pulse);
    }

    private static RgbLinear ComputeCyberShimmerLinear(RgbLinear primary, RgbLinear secondary, double t, double speed)
    {
        double wave = 0.5 + 0.5 * Math.Sin(t * speed * 1.3);
        double shimmer = 0.5 + 0.5 * Math.Sin(t * speed * 5.7) * Math.Cos(t * speed * 3.1 + 0.8);
        double spark = Math.Pow(Math.Clamp(shimmer, 0.0, 1.0), 6.0);

        var baseMix = LerpLinear(primary, secondary, wave * 0.75);
        var brightMix = ScaleLinear(baseMix, 0.55 + 0.45 * shimmer);
        var flashWhite = ToLinear(new RgbColor(0xE0, 0xF2, 0xFE));
        return LerpLinear(brightMix, flashWhite, spark * 0.55);
    }

    private static RgbLinear ComputeNetworkPulseLinear(RgbLinear primary, RgbLinear secondary, double totalBps, double t, double speed)
    {
        double safeBps = Math.Max(0.0, totalBps);
        double load = Math.Clamp(Math.Log10(1.0 + safeBps / 1024.0) / 5.0, 0.0, 1.0);
        double breathFreq = 0.9 + load * 3.6;
        double wave = 0.5 + 0.5 * Math.Sin(t * breathFreq * (0.6 + speed * 0.35));

        double baseIntensity = 0.35 + 0.65 * load;
        double intensity = Math.Clamp(baseIntensity * (0.72 + 0.28 * wave), 0.22, 1.0);

        var cyanBoost = ToLinear(new RgbColor(0x7D, 0xD3, 0xFC));
        var hueMix = load < 0.6
            ? LerpLinear(primary, secondary, load / 0.6)
            : LerpLinear(secondary, cyanBoost, (load - 0.6) / 0.4);
        return ScaleLinear(hueMix, intensity);
    }

    // WLED / FastLED 风格：多频非谐波热力学火焰模拟（深红 -> 炽橙 -> 暖金闪烁）
    private static RgbLinear ComputeWledFireLinear(double t, double speed)
    {
        double s = t * speed * 1.65;
        double flicker =
            0.46 * (0.5 + 0.5 * Math.Sin(s * 2.13)) +
            0.29 * (0.5 + 0.5 * Math.Sin(s * 5.47 + 1.3)) +
            0.15 * (0.5 + 0.5 * Math.Sin(s * 11.71 + 2.7)) +
            0.10 * (0.5 + 0.5 * Math.Sin(s * 19.33 + 0.4));
        double heat = Math.Clamp(0.18 + flicker * 0.92, 0.0, 1.0);

        var ember = ToLinear(new RgbColor(0x99, 0x1B, 0x1B));
        var flame = ToLinear(new RgbColor(0xF9, 0x73, 0x16));
        var gold = ToLinear(new RgbColor(0xFD, 0xE0, 0x47));

        if (heat < 0.55)
        {
            return ScaleLinear(LerpLinear(ember, flame, heat / 0.55), 0.52 + 0.48 * heat);
        }
        return LerpLinear(flame, gold, (heat - 0.55) / 0.45);
    }

    // FastLED Pacifica 风格：四层正弦波叠加模拟深海潮汐起伏与浪尖反光
    private static RgbLinear ComputePacificaLinear(double t, double speed)
    {
        double s = t * speed * 0.62;
        double w1 = 0.5 + 0.5 * Math.Sin(s * 1.00);
        double w2 = 0.5 + 0.5 * Math.Sin(s * 1.63 + 1.4);
        double w3 = 0.5 + 0.5 * Math.Sin(s * 2.71 + 3.1);
        double w4 = 0.5 + 0.5 * Math.Sin(s * 4.19 + 0.8);
        double mix = Math.Clamp(0.38 * w1 + 0.28 * w2 + 0.20 * w3 + 0.14 * w4, 0.0, 1.0);
        double crest = Math.Pow(Math.Clamp(w3 * w4 * 1.35, 0.0, 1.0), 2.5);

        var deep = ToLinear(new RgbColor(0x03, 0x19, 0x36));
        var azure = ToLinear(new RgbColor(0x02, 0x84, 0xC7));
        var teal = ToLinear(new RgbColor(0x06, 0xB6, 0xD4));
        var foam = ToLinear(new RgbColor(0x67, 0xE8, 0xF9));

        var baseWave = mix < 0.5
            ? LerpLinear(deep, azure, mix / 0.5)
            : LerpLinear(azure, teal, (mix - 0.5) / 0.5);
        return LerpLinear(baseWave, foam, crest * 0.65);
    }

    // WLED Lava 风格：低频粘稠熔岩对流与金核脉动
    private static RgbLinear ComputeLavaLinear(double t, double speed)
    {
        double s = t * speed * 0.72;
        double flow = 0.5 + 0.5 * Math.Sin(s * 0.95 + 0.5 * Math.Sin(s * 2.17));
        double core = Math.Pow(0.5 + 0.5 * Math.Cos(s * 1.73 - 0.7), 3.0);
        double v = Math.Clamp(flow * 0.72 + core * 0.35, 0.0, 1.0);

        var crust = ToLinear(new RgbColor(0x45, 0x0A, 0x0A));
        var crimson = ToLinear(new RgbColor(0xDC, 0x26, 0x26));
        var magma = ToLinear(new RgbColor(0xFB, 0x92, 0x3C));
        var hotCore = ToLinear(new RgbColor(0xFE, 0xF0, 0x8A));

        if (v < 0.4) return LerpLinear(crust, crimson, v / 0.4);
        if (v < 0.78) return LerpLinear(crimson, magma, (v - 0.4) / 0.38);
        return LerpLinear(magma, hotCore, (v - 0.78) / 0.22);
    }

    // 雷暴闪电：深靛夜空底色 + 周期性伪随机双连电弧白青闪光与余辉衰减
    private static RgbLinear ComputeStormLinear(double t, double speed)
    {
        double cyclePeriod = Math.Max(1.6, 5.2 / (0.65 + speed * 0.28));
        long cycleIdx = (long)Math.Floor(t / cyclePeriod);
        double local = t - cycleIdx * cyclePeriod;

        // 确定性哈希控制每轮雷击触发时刻
        double h1 = Math.Abs(Math.Sin(cycleIdx * 12.9898 + 78.233) * 43758.5453) % 1.0;
        double strikeAt = 0.4 + h1 * (cyclePeriod * 0.55);
        double d1 = local - strikeAt;
        double d2 = local - (strikeAt + 0.14);

        double flash = 0.0;
        if (d1 >= 0 && d1 < 0.45) flash = Math.Max(flash, Math.Exp(-d1 * 18.0));
        if (d2 >= 0 && d2 < 0.65) flash = Math.Max(flash, 0.92 * Math.Exp(-d2 * 10.5));

        double skyBreath = 0.78 + 0.22 * Math.Sin(t * speed * 0.75);
        var nightSky = ScaleLinear(ToLinear(new RgbColor(0x1E, 0x1B, 0x4B)), skyBreath);
        var arcColor = ToLinear(new RgbColor(0xE0, 0xF2, 0xFE));
        return LerpLinear(nightSky, arcColor, Math.Clamp(flash, 0.0, 1.0));
    }

    // 赛博落日 Synthwave：品红 -> 落日橙 -> 紫外 -> 霓虹青多节点平滑流转
    private static RgbLinear ComputeSynthwaveLinear(double t, double speed)
    {
        var magenta = ToLinear(new RgbColor(0xEC, 0x48, 0x99));
        var sunset = ToLinear(new RgbColor(0xF9, 0x73, 0x16));
        var violet = ToLinear(new RgbColor(0x7C, 0x3A, 0xED));
        var neonCyan = ToLinear(new RgbColor(0x06, 0xB6, 0xD4));

        double pos = (t * speed * 0.28) % 1.0;
        if (pos < 0) pos += 1.0;
        double seg = pos * 4.0;
        if (seg < 1.0) return LerpLinear(magenta, sunset, seg);
        if (seg < 2.0) return LerpLinear(sunset, violet, seg - 1.0);
        if (seg < 3.0) return LerpLinear(violet, neonCyan, seg - 2.0);
        return LerpLinear(neonCyan, magenta, seg - 3.0);
    }

    // OpenRGB Effects Plugin 风格等离子体：经典非线性三角干涉色域
    private static RgbLinear ComputePlasmaLinear(double t, double speed)
    {
        double s = t * speed * 0.95;
        double p = Math.Sin(s * 1.1) + Math.Cos(s * 1.73 + Math.Sin(s * 0.61));
        double hue = ((p * 95.0) + s * 42.0) % 360.0;
        double sat = 0.85 + 0.15 * Math.Sin(s * 2.13);
        double val = 0.72 + 0.28 * (0.5 + 0.5 * Math.Sin(s * 1.37 + 0.9));
        return HsvToLinear(hue, sat, val);
    }

    // WASAPI 系统音频回环律动：静默保留 26% 主色微光避免误判灭灯，随 RMS 与节拍瞬态爆发
    private static RgbLinear ComputeAudioReactiveLinear(RgbLinear primary, RgbLinear secondary, double audioLevel, double beatPunch)
    {
        double lvl = Math.Clamp(audioLevel, 0.0, 1.0);
        double punch = Math.Clamp(beatPunch, 0.0, 1.0);
        double energy = Math.Clamp(Math.Max(lvl, punch), 0.0, 1.0);
        double intensity = Math.Clamp(0.26 + energy * 0.74, 0.26, 1.0);

        var body = LerpLinear(primary, secondary, Math.Clamp(lvl * 1.15, 0.0, 1.0));
        var whitePeak = ToLinear(new RgbColor(0xF8, 0xFA, 0xFC));
        var mixed = punch > 0.45 ? LerpLinear(body, whitePeak, (punch - 0.45) * 0.65) : body;
        return ScaleLinear(mixed, intensity);
    }

    // 屏幕环境光 Ambilight：跟随当前桌面主色调平滑过渡，未采样时回退主色微光
    private static RgbLinear ComputeScreenAmbientLinear(RgbLinear primary, RgbLinear? ambient, double t)
    {
        if (ambient.HasValue)
        {
            return ambient.Value;
        }
        double breath = 0.45 + 0.15 * Math.Sin(t * 1.8);
        return ScaleLinear(primary, breath);
    }

    /// <summary>
    /// 线性映射到本机单区 EC RGB 寄存器级数（0..50）。
    /// </summary>
    public static byte ScaleToEcLevel(byte channel255)
        => (byte)Math.Clamp((int)Math.Round(channel255 * 50.0 / 255.0), 0, 50);

    /// <summary>
    /// 线性映射到本机 ITE EC 硬件 PWM 直写寄存器级数（0..200，4 倍于 0..50 的细腻灰阶）。
    /// </summary>
    public static byte ScaleToPwm200(double normalized0To1)
        => (byte)Math.Clamp((int)Math.Round(Math.Clamp(normalized0To1, 0.0, 1.0) * 200.0), 0, 200);

    public static RgbLinear ToLinear(RgbColor c) => new(c.R / 255.0, c.G / 255.0, c.B / 255.0);

    public static RgbLinear LerpLinear(RgbLinear a, RgbLinear b, double t)
    {
        double k = Math.Clamp(t, 0.0, 1.0);
        return new RgbLinear(
            a.R + (b.R - a.R) * k,
            a.G + (b.G - a.G) * k,
            a.B + (b.B - a.B) * k);
    }

    public static RgbLinear ScaleLinear(RgbLinear c, double factor)
    {
        double k = Math.Clamp(factor, 0.0, 1.0);
        return new RgbLinear(c.R * k, c.G * k, c.B * k);
    }

    public static RgbLinear HsvToLinear(double h, double s, double v)
    {
        double hue = ((h % 360.0) + 360.0) % 360.0;
        double sat = Math.Clamp(s, 0.0, 1.0);
        double val = Math.Clamp(v, 0.0, 1.0);

        double c = val * sat;
        double x = c * (1.0 - Math.Abs((hue / 60.0) % 2.0 - 1.0));
        double m = val - c;

        double r1, g1, b1;
        if (hue < 60) { r1 = c; g1 = x; b1 = 0; }
        else if (hue < 120) { r1 = x; g1 = c; b1 = 0; }
        else if (hue < 180) { r1 = 0; g1 = c; b1 = x; }
        else if (hue < 240) { r1 = 0; g1 = x; b1 = c; }
        else if (hue < 300) { r1 = x; g1 = 0; b1 = c; }
        else { r1 = c; g1 = 0; b1 = x; }

        return new RgbLinear(
            Math.Clamp(r1 + m, 0.0, 1.0),
            Math.Clamp(g1 + m, 0.0, 1.0),
            Math.Clamp(b1 + m, 0.0, 1.0));
    }

    public static RgbColor Lerp(RgbColor a, RgbColor b, double t)
        => LerpLinear(ToLinear(a), ToLinear(b), t).ToRgbColor();

    public static RgbColor Scale(RgbColor color, double factor)
        => ScaleLinear(ToLinear(color), factor).ToRgbColor();

    public static RgbColor HsvToRgb(double h, double s, double v)
        => HsvToLinear(h, s, v).ToRgbColor();

    public static string GetEffectDisplayName(KeyboardEffectMode mode) => mode switch
    {
        KeyboardEffectMode.Static => "静态纯色",
        KeyboardEffectMode.Breathing => "柔光呼吸",
        KeyboardEffectMode.SpectrumCycle => "霓虹光谱",
        KeyboardEffectMode.DualColorAurora => "极光双色",
        KeyboardEffectMode.ThermalSync => "温控变色",
        KeyboardEffectMode.ProfileSync => "档位联动",
        KeyboardEffectMode.HeartbeatPulse => "脉冲心跳",
        KeyboardEffectMode.CyberShimmer => "赛博星闪",
        KeyboardEffectMode.NetworkPulse => "流量律动",
        KeyboardEffectMode.WledFire => "壁炉火焰",
        KeyboardEffectMode.FastLedPacifica => "海洋潮汐",
        KeyboardEffectMode.WledLava => "熔岩脉动",
        KeyboardEffectMode.StormLightning => "雷暴闪电",
        KeyboardEffectMode.SynthwaveSunset => "赛博落日",
        KeyboardEffectMode.OpenRgbPlasma => "等离子体",
        KeyboardEffectMode.AudioReactive => "音频律动",
        KeyboardEffectMode.ScreenAmbient => "屏幕环境光",
        KeyboardEffectMode.Off => "关闭背光",
        _ => "静态纯色"
    };
}
