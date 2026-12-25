using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MechControl.Core.Models;

/// <summary>界面明暗主题模式。</summary>
public enum AppThemeMode
{
    Dark,
    Light,
    FollowSystem
}

/// <summary>界面背景模式。</summary>
public enum AppBackgroundMode
{
    Solid,
    BuiltInGradient,
    CustomImage
}

/// <summary>内置 Ant Design 风格微光渐变壁纸预设。</summary>
public enum BuiltInWallpaperPreset
{
    AntAurora,
    MistOcean,
    SunsetSilk,
    VioletNebula,
    EmeraldBreeze,
    GraphiteMesh
}

/// <summary>Ant Design v5 品牌强调色预设。</summary>
public sealed record AntAccentPreset(string Name, string Hex);

/// <summary>Ant Design v5 派生主题色阶（均使用 RGB 数据结构以便跨层复用与单元测试）。</summary>
public sealed record AntAccentTokens(
    RgbColor Primary,
    RgbColor Hover,
    RgbColor Active,
    RgbColor Bg,
    RgbColor BgHover,
    RgbColor Border,
    RgbColor Text);

/// <summary>
/// Ant Design v5 强调色色阶派生工具。
/// </summary>
public static class AntPaletteCalculator
{
    public const string DefaultAccentHex = "#1677FF";

    public static IReadOnlyList<AntAccentPreset> AccentPresets { get; } = new[]
    {
        new AntAccentPreset("拂晓蓝", "#1677FF"),
        new AntAccentPreset("酱紫", "#722ED1"),
        new AntAccentPreset("明青", "#13C2C2"),
        new AntAccentPreset("极光绿", "#52C41A"),
        new AntAccentPreset("火山橙", "#FA541C"),
        new AntAccentPreset("法式洋红", "#EB2F96")
    };

    public static string NormalizeAccentHex(string? hex)
    {
        return RgbColor.TryParseHex(hex, out var color) ? color.ToHex() : DefaultAccentHex;
    }

    public static AntAccentTokens ComputeAccentTokens(string? seedHex, bool isDark)
    {
        var seed = RgbColor.FromHex(NormalizeAccentHex(seedHex), RgbColor.FromHex(DefaultAccentHex, new RgbColor(0x16, 0x77, 0xFF)));
        var white = new RgbColor(0xFF, 0xFF, 0xFF);
        var black = new RgbColor(0x00, 0x00, 0x00);
        var darkSurface = new RgbColor(0x14, 0x14, 0x14);

        if (isDark)
        {
            return new AntAccentTokens(
                Primary: Mix(seed, black, 0.10),
                Hover: Mix(seed, white, 0.18),
                Active: Mix(seed, black, 0.24),
                Bg: Mix(seed, darkSurface, 0.84),
                BgHover: Mix(seed, darkSurface, 0.72),
                Border: Mix(seed, darkSurface, 0.54),
                Text: Mix(seed, white, 0.26));
        }

        return new AntAccentTokens(
            Primary: seed,
            Hover: Mix(seed, white, 0.22),
            Active: Mix(seed, black, 0.18),
            Bg: Mix(seed, white, 0.89),
            BgHover: Mix(seed, white, 0.78),
            Border: Mix(seed, white, 0.48),
            Text: seed);
    }

    /// <summary>按权重 t (0..1) 从 a 向 b 线性插值。</summary>
    public static RgbColor Mix(RgbColor a, RgbColor b, double t)
    {
        double k = Math.Clamp(t, 0.0, 1.0);
        byte r = (byte)Math.Clamp((int)Math.Round(a.R + (b.R - a.R) * k), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(a.G + (b.G - a.G) * k), 0, 255);
        byte bl = (byte)Math.Clamp((int)Math.Round(a.B + (b.B - a.B) * k), 0, 255);
        return new RgbColor(r, g, bl);
    }
}

/// <summary>
/// 界面主题与自定义背景持久化配置。
/// </summary>
public sealed class UiThemeConfig : INotifyPropertyChanged
{
    private AppThemeMode _themeMode = AppThemeMode.Dark;
    private string _accentColorHex = AntPaletteCalculator.DefaultAccentHex;
    private AppBackgroundMode _backgroundMode = AppBackgroundMode.Solid;
    private BuiltInWallpaperPreset _builtInWallpaper = BuiltInWallpaperPreset.AntAurora;
    private string _customBackgroundImagePath = string.Empty;
    private int _backgroundBlurRadius = 12;
    private int _backgroundOverlayOpacityPercent = 45;
    private int _cardOpacityPercent = 84;
    private bool _applyBackgroundToSimpleFlyout = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppThemeMode ThemeMode
    {
        get => _themeMode;
        set { if (_themeMode == value) return; _themeMode = value; OnPropertyChanged(); }
    }

    public string AccentColorHex
    {
        get => _accentColorHex;
        set
        {
            string normalized = AntPaletteCalculator.NormalizeAccentHex(value);
            if (string.Equals(_accentColorHex, normalized, StringComparison.OrdinalIgnoreCase)) return;
            _accentColorHex = normalized;
            OnPropertyChanged();
        }
    }

    public AppBackgroundMode BackgroundMode
    {
        get => _backgroundMode;
        set { if (_backgroundMode == value) return; _backgroundMode = value; OnPropertyChanged(); }
    }

    public BuiltInWallpaperPreset BuiltInWallpaper
    {
        get => _builtInWallpaper;
        set { if (_builtInWallpaper == value) return; _builtInWallpaper = value; OnPropertyChanged(); }
    }

    public string CustomBackgroundImagePath
    {
        get => _customBackgroundImagePath;
        set
        {
            string next = value ?? string.Empty;
            if (_customBackgroundImagePath == next) return;
            _customBackgroundImagePath = next;
            OnPropertyChanged();
        }
    }

    public int BackgroundBlurRadius
    {
        get => _backgroundBlurRadius;
        set
        {
            int clamped = Math.Clamp(value, 0, 40);
            if (_backgroundBlurRadius == clamped) return;
            _backgroundBlurRadius = clamped;
            OnPropertyChanged();
        }
    }

    public int BackgroundOverlayOpacityPercent
    {
        get => _backgroundOverlayOpacityPercent;
        set
        {
            int clamped = Math.Clamp(value, 10, 90);
            if (_backgroundOverlayOpacityPercent == clamped) return;
            _backgroundOverlayOpacityPercent = clamped;
            OnPropertyChanged();
        }
    }

    public int CardOpacityPercent
    {
        get => _cardOpacityPercent;
        set
        {
            int clamped = Math.Clamp(value, 55, 100);
            if (_cardOpacityPercent == clamped) return;
            _cardOpacityPercent = clamped;
            OnPropertyChanged();
        }
    }

    public bool ApplyBackgroundToSimpleFlyout
    {
        get => _applyBackgroundToSimpleFlyout;
        set { if (_applyBackgroundToSimpleFlyout == value) return; _applyBackgroundToSimpleFlyout = value; OnPropertyChanged(); }
    }

    public void ResetToDefaults()
    {
        ThemeMode = AppThemeMode.Dark;
        AccentColorHex = AntPaletteCalculator.DefaultAccentHex;
        BackgroundMode = AppBackgroundMode.Solid;
        BuiltInWallpaper = BuiltInWallpaperPreset.AntAurora;
        CustomBackgroundImagePath = string.Empty;
        BackgroundBlurRadius = 12;
        BackgroundOverlayOpacityPercent = 45;
        CardOpacityPercent = 84;
        ApplyBackgroundToSimpleFlyout = true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
