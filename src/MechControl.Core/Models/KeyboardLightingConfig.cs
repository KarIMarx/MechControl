using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MechControl.Core.Models;

/// <summary>
/// 单区 RGB 键盘光效模式。
/// </summary>
public enum KeyboardEffectMode
{
    Off,
    Static,
    Breathing,
    SpectrumCycle,
    DualColorAurora,
    ThermalSync,
    ProfileSync,
    HeartbeatPulse,
    CyberShimmer,
    NetworkPulse,
    WledFire,
    FastLedPacifica,
    WledLava,
    StormLightning,
    SynthwaveSunset,
    OpenRgbPlasma,
    AudioReactive,
    ScreenAmbient
}

/// <summary>
/// 轻量级 24 位 RGB 颜色值对象（避免 Core 层引入 WPF/Drawing 依赖）。
/// </summary>
public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static readonly RgbColor Black = new(0, 0, 0);
    public static readonly RgbColor White = new(255, 255, 255);
    public static readonly RgbColor DefaultCyan = new(0x38, 0xBD, 0xF8);
    public static readonly RgbColor DefaultPurple = new(0xA8, 0x55, 0xF7);

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";

    public static bool TryParseHex(string? hex, out RgbColor color)
    {
        color = Black;
        if (string.IsNullOrWhiteSpace(hex)) return false;

        string s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 3)
        {
            s = string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]);
        }
        if (s.Length != 6) return false;

        if (!byte.TryParse(s[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) ||
            !byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) ||
            !byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return false;
        }

        color = new RgbColor(r, g, b);
        return true;
    }

    public static RgbColor FromHex(string? hex, RgbColor fallback)
        => TryParseHex(hex, out var parsed) ? parsed : fallback;
}

/// <summary>
/// 键盘光效持久化配置（支持实时绑定与通知）。
/// </summary>
public sealed class KeyboardLightingConfig : INotifyPropertyChanged
{
    private bool _enabled = true;
    private KeyboardEffectMode _effect = KeyboardEffectMode.Static;
    private int _brightnessPercent = 80;
    private int _speed = 5;
    private string _primaryHex = "#38BDF8";
    private string _secondaryHex = "#A855F7";
    private bool _dimOnBattery = true;
    private int _batteryBrightnessPercent = 25;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled == value) return; _enabled = value; OnPropertyChanged(); }
    }

    public KeyboardEffectMode Effect
    {
        get => _effect;
        set { if (_effect == value) return; _effect = value; OnPropertyChanged(); }
    }

    public int BrightnessPercent
    {
        get => _brightnessPercent;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (_brightnessPercent == clamped) return;
            _brightnessPercent = clamped;
            OnPropertyChanged();
        }
    }

    public int Speed
    {
        get => _speed;
        set
        {
            int clamped = Math.Clamp(value, 1, 10);
            if (_speed == clamped) return;
            _speed = clamped;
            OnPropertyChanged();
        }
    }

    public string PrimaryHex
    {
        get => _primaryHex;
        set
        {
            var norm = RgbColor.FromHex(value, RgbColor.DefaultCyan).ToHex();
            if (_primaryHex == norm) return;
            _primaryHex = norm;
            OnPropertyChanged();
        }
    }

    public string SecondaryHex
    {
        get => _secondaryHex;
        set
        {
            var norm = RgbColor.FromHex(value, RgbColor.DefaultPurple).ToHex();
            if (_secondaryHex == norm) return;
            _secondaryHex = norm;
            OnPropertyChanged();
        }
    }

    public bool DimOnBattery
    {
        get => _dimOnBattery;
        set { if (_dimOnBattery == value) return; _dimOnBattery = value; OnPropertyChanged(); }
    }

    public int BatteryBrightnessPercent
    {
        get => _batteryBrightnessPercent;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (_batteryBrightnessPercent == clamped) return;
            _batteryBrightnessPercent = clamped;
            OnPropertyChanged();
        }
    }

    public KeyboardLightingConfig Clone() => new()
    {
        Enabled = Enabled,
        Effect = Effect,
        BrightnessPercent = BrightnessPercent,
        Speed = Speed,
        PrimaryHex = PrimaryHex,
        SecondaryHex = SecondaryHex,
        DimOnBattery = DimOnBattery,
        BatteryBrightnessPercent = BatteryBrightnessPercent
    };

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
