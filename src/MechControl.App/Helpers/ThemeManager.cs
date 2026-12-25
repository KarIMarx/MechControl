using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MechControl.Core.Models;
using Microsoft.Win32;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using MediaPoint = System.Windows.Point;
using WpfApp = System.Windows.Application;

namespace MechControl.App.Helpers;

/// <summary>
/// 全局 Ant Design v5 主题与背景管理器（支持 Dark / Light / FollowSystem、6 款强调色及自定义壁纸）。
/// </summary>
public static class ThemeManager
{
    private static bool _systemEventsHooked;
    private static string? _cachedImagePath;
    private static DateTime _cachedImageWriteUtc;
    private static BitmapImage? _cachedImage;

    public static bool IsDarkEffective { get; private set; } = true;
    public static UiThemeConfig CurrentConfig { get; private set; } = new();
    public static bool HasActiveBackground { get; private set; }

    public static event Action? ThemeChanged;

    /// <summary>
    /// 未冻结的运行时动态画刷集合，仅供 Converter 与代码高亮引用（切勿放入 Sealed Style Setter）。
    /// </summary>
    public static class DynamicBrushes
    {
        public static readonly SolidColorBrush ActiveBg = new(Rgb(0x11, 0x1A, 0x2C));
        public static readonly SolidColorBrush InactiveBg = new(Rgb(0x1F, 0x1F, 0x1F));
        public static readonly SolidColorBrush ActiveBorder = new(Rgb(0x16, 0x68, 0xDC));
        public static readonly SolidColorBrush InactiveBorder = new(Rgb(0x42, 0x42, 0x42));
        public static readonly SolidColorBrush ActiveFg = new(Rgb(0x4F, 0x99, 0xFF));
        public static readonly SolidColorBrush InactiveFg = new(Rgb(0xF0, 0xF0, 0xF0));

        public static readonly SolidColorBrush TagSuccessBg = new(Rgb(0x16, 0x23, 0x12));
        public static readonly SolidColorBrush TagSuccessBorder = new(Rgb(0x27, 0x49, 0x16));
        public static readonly SolidColorBrush TagSuccessFg = new(Rgb(0x6A, 0xBE, 0x39));

        public static readonly SolidColorBrush TagWarningBg = new(Rgb(0x2B, 0x21, 0x11));
        public static readonly SolidColorBrush TagWarningBorder = new(Rgb(0x59, 0x42, 0x14));
        public static readonly SolidColorBrush TagWarningFg = new(Rgb(0xE8, 0xB3, 0x39));

        public static readonly SolidColorBrush TagInfoBg = new(Rgb(0x11, 0x1A, 0x2C));
        public static readonly SolidColorBrush TagInfoBorder = new(Rgb(0x15, 0x39, 0x5B));
        public static readonly SolidColorBrush TagInfoFg = new(Rgb(0x4F, 0x99, 0xFF));

        public static readonly SolidColorBrush TagErrorBg = new(Rgb(0x2A, 0x12, 0x15));
        public static readonly SolidColorBrush TagErrorBorder = new(Rgb(0x58, 0x18, 0x1C));
        public static readonly SolidColorBrush TagErrorFg = new(Rgb(0xFF, 0x78, 0x75));

        public static readonly SolidColorBrush TagNeutralBg = new(Rgb(0x1D, 0x1D, 0x1D));
        public static readonly SolidColorBrush TagNeutralBorder = new(Rgb(0x30, 0x30, 0x30));
        public static readonly SolidColorBrush TagNeutralFg = new(Rgb(0xA6, 0xA6, 0xA6));

        public static readonly SolidColorBrush AccentGreen = new(Rgb(0x52, 0xC4, 0x1A));
        public static readonly SolidColorBrush AccentOrange = new(Rgb(0xFA, 0x8C, 0x16));
        public static readonly SolidColorBrush AccentAmber = new(Rgb(0xFA, 0xAD, 0x14));
        public static readonly SolidColorBrush AccentCyan = new(Rgb(0x4F, 0x99, 0xFF));
        public static readonly SolidColorBrush AccentRed = new(Rgb(0xFF, 0x4D, 0x4F));

        public static readonly SolidColorBrush TextPrimary = new(Rgb(0xF0, 0xF0, 0xF0));
        public static readonly SolidColorBrush TextSecondary = new(Rgb(0xA6, 0xA6, 0xA6));
        public static readonly SolidColorBrush TextMuted = new(Rgb(0x73, 0x73, 0x73));
    }

    public static void HookSystemThemeListener()
    {
        if (_systemEventsHooked) return;
        _systemEventsHooked = true;
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
    }

    public static void UnhookSystemThemeListener()
    {
        if (!_systemEventsHooked) return;
        _systemEventsHooked = false;
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
    }

    private static void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (CurrentConfig.ThemeMode != AppThemeMode.FollowSystem) return;
        var disp = WpfApp.Current?.Dispatcher;
        if (disp == null || disp.HasShutdownStarted) return;
        disp.BeginInvoke(() => ApplyTheme(CurrentConfig));
    }

    public static bool ReadWindowsAppsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? val = key?.GetValue("AppsUseLightTheme");
            if (val is int intVal)
            {
                return intVal == 0;
            }
        }
        catch
        {
            // 注册表不可读时默认深色
        }
        return true;
    }

    public static bool ResolveIsDark(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => false,
        AppThemeMode.FollowSystem => ReadWindowsAppsDarkMode(),
        _ => true
    };

    public static bool IsCustomImageAvailable(UiThemeConfig config)
        => !string.IsNullOrWhiteSpace(config.CustomBackgroundImagePath) &&
           File.Exists(config.CustomBackgroundImagePath);

    public static bool ComputeHasActiveBackground(UiThemeConfig config) => config.BackgroundMode switch
    {
        AppBackgroundMode.BuiltInGradient => true,
        AppBackgroundMode.CustomImage => IsCustomImageAvailable(config),
        _ => false
    };

    public static void ApplyTheme(UiThemeConfig config)
    {
        CurrentConfig = config;
        bool isDark = ResolveIsDark(config.ThemeMode);
        IsDarkEffective = isDark;
        bool hasBg = ComputeHasActiveBackground(config);
        HasActiveBackground = hasBg;

        var accent = AntPaletteCalculator.ComputeAccentTokens(config.AccentColorHex, isDark);

        byte cardAlpha = hasBg ? PercentToAlpha(config.CardOpacityPercent) : (byte)255;
        byte sidebarAlpha = hasBg ? PercentToAlpha(Math.Min(100, config.CardOpacityPercent + 4)) : (byte)255;
        byte controlAlpha = hasBg ? PercentToAlpha(Math.Min(100, config.CardOpacityPercent + 10)) : (byte)255;
        byte inputAlpha = hasBg ? (byte)246 : (byte)255;
        byte popupAlpha = (byte)252;

        // 构造全新的 Token 资源字典替换 MergedDictionaries[0]
        var dict = new ResourceDictionary();
        AddThemeTokens(dict, isDark, hasBg, accent, cardAlpha, sidebarAlpha, controlAlpha, inputAlpha, popupAlpha);

        var app = WpfApp.Current;
        if (app != null)
        {
            var merged = app.Resources.MergedDictionaries;
            if (merged.Count > 0)
            {
                merged[0] = dict;
            }
            else
            {
                merged.Insert(0, dict);
            }
        }

        // 就地更新 DynamicBrushes（通知绑定到 Converter 的元素实时重绘）
        UpdateDynamicBrushes(isDark, hasBg, accent, controlAlpha);

        // 同步所有带系统标题栏的打开窗口 DWM 深/浅色外框
        if (app != null)
        {
            foreach (Window win in app.Windows)
            {
                if (win.WindowStyle != WindowStyle.None)
                {
                    WindowChromeHelper.ApplyWindowTheme(win, isDark);
                }
            }
        }

        ThemeChanged?.Invoke();
    }

    public static MediaBrush? TryGetDynamicBrush(string key) => key switch
    {
        "ActiveBg" => DynamicBrushes.ActiveBg,
        "InactiveBg" => DynamicBrushes.InactiveBg,
        "ActiveBorder" => DynamicBrushes.ActiveBorder,
        "InactiveBorder" => DynamicBrushes.InactiveBorder,
        "ActiveFg" => DynamicBrushes.ActiveFg,
        "InactiveFg" => DynamicBrushes.InactiveFg,
        "TagSuccessBg" => DynamicBrushes.TagSuccessBg,
        "TagSuccessBorder" => DynamicBrushes.TagSuccessBorder,
        "TagSuccessFg" => DynamicBrushes.TagSuccessFg,
        "TagWarningBg" => DynamicBrushes.TagWarningBg,
        "TagWarningBorder" => DynamicBrushes.TagWarningBorder,
        "TagWarningFg" => DynamicBrushes.TagWarningFg,
        "TagInfoBg" => DynamicBrushes.TagInfoBg,
        "TagInfoBorder" => DynamicBrushes.TagInfoBorder,
        "TagInfoFg" => DynamicBrushes.TagInfoFg,
        "TagErrorBg" => DynamicBrushes.TagErrorBg,
        "TagErrorBorder" => DynamicBrushes.TagErrorBorder,
        "TagErrorFg" => DynamicBrushes.TagErrorFg,
        "TagNeutralBg" => DynamicBrushes.TagNeutralBg,
        "TagNeutralBorder" => DynamicBrushes.TagNeutralBorder,
        "TagNeutralFg" => DynamicBrushes.TagNeutralFg,
        "AccentGreen" => DynamicBrushes.AccentGreen,
        "AccentOrange" => DynamicBrushes.AccentOrange,
        "AccentAmber" => DynamicBrushes.AccentAmber,
        "AccentCyan" => DynamicBrushes.AccentCyan,
        "AccentRed" => DynamicBrushes.AccentRed,
        "TextPrimary" => DynamicBrushes.TextPrimary,
        "TextSecondary" => DynamicBrushes.TextSecondary,
        "TextMuted" => DynamicBrushes.TextMuted,
        _ => null
    };

    /// <summary>获取背景主题色遮罩画刷，保证任意壁纸上文字与卡片均清晰易读。</summary>
    public static SolidColorBrush GetOverlayScrimBrush(UiThemeConfig config, bool isDark)
    {
        byte alpha = PercentToAlpha(config.BackgroundOverlayOpacityPercent);
        var color = isDark ? MediaColor.FromArgb(alpha, 0x0B, 0x0C, 0x0E) : MediaColor.FromArgb(alpha, 0xF5, 0xF5, 0xF5);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>获取用于主窗口/浮窗或缩略图的内置渐变壁纸画刷。</summary>
    public static MediaBrush CreateBuiltInWallpaperBrush(BuiltInWallpaperPreset preset, bool isDark)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new MediaPoint(0, 0),
            EndPoint = new MediaPoint(1, 1)
        };

        if (isDark)
        {
            switch (preset)
            {
                case BuiltInWallpaperPreset.MistOcean:
                    AddStops(brush, Rgb(0x06, 0x1A, 0x2F), Rgb(0x0C, 0x4A, 0x6E), Rgb(0x0D, 0x3B, 0x4F));
                    break;
                case BuiltInWallpaperPreset.SunsetSilk:
                    AddStops(brush, Rgb(0x2B, 0x10, 0x28), Rgb(0x6B, 0x21, 0x3A), Rgb(0x7C, 0x3A, 0x1E));
                    break;
                case BuiltInWallpaperPreset.VioletNebula:
                    AddStops(brush, Rgb(0x14, 0x0F, 0x2D), Rgb(0x3B, 0x1E, 0x6D), Rgb(0x16, 0x3A, 0x63));
                    break;
                case BuiltInWallpaperPreset.EmeraldBreeze:
                    AddStops(brush, Rgb(0x07, 0x20, 0x19), Rgb(0x0D, 0x4F, 0x43), Rgb(0x12, 0x3C, 0x52));
                    break;
                case BuiltInWallpaperPreset.GraphiteMesh:
                    AddStops(brush, Rgb(0x11, 0x13, 0x18), Rgb(0x22, 0x27, 0x33), Rgb(0x18, 0x1C, 0x24));
                    break;
                default: // AntAurora
                    AddStops(brush, Rgb(0x0A, 0x16, 0x2E), Rgb(0x10, 0x35, 0x6B), Rgb(0x1F, 0x1B, 0x45));
                    break;
            }
        }
        else
        {
            switch (preset)
            {
                case BuiltInWallpaperPreset.MistOcean:
                    AddStops(brush, Rgb(0xD6, 0xF1, 0xFF), Rgb(0xE0, 0xF7, 0xFA), Rgb(0xC9, 0xE7, 0xFA));
                    break;
                case BuiltInWallpaperPreset.SunsetSilk:
                    AddStops(brush, Rgb(0xFF, 0xE7, 0xDE), Rgb(0xFF, 0xD6, 0xE7), Rgb(0xFF, 0xF1, 0xD6));
                    break;
                case BuiltInWallpaperPreset.VioletNebula:
                    AddStops(brush, Rgb(0xE6, 0xDF, 0xFF), Rgb(0xDC, 0xEC, 0xFF), Rgb(0xF3, 0xE2, 0xFF));
                    break;
                case BuiltInWallpaperPreset.EmeraldBreeze:
                    AddStops(brush, Rgb(0xD9, 0xF7, 0xBE), Rgb(0xD4, 0xF5, 0xEE), Rgb(0xE0, 0xF2, 0xFE));
                    break;
                case BuiltInWallpaperPreset.GraphiteMesh:
                    AddStops(brush, Rgb(0xE5, 0xE7, 0xEB), Rgb(0xF3, 0xF4, 0xF6), Rgb(0xD8, 0xDE, 0xE9));
                    break;
                default: // AntAurora
                    AddStops(brush, Rgb(0xD6, 0xE4, 0xFF), Rgb(0xE6, 0xF4, 0xFF), Rgb(0xEE, 0xE6, 0xFF));
                    break;
            }
        }

        brush.Freeze();
        return brush;
    }

    /// <summary>安全加载本地壁纸图片（不锁文件、限制最大解码宽度以节省内存）。</summary>
    public static BitmapImage? TryLoadWallpaperImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var writeUtc = File.GetLastWriteTimeUtc(path);
            if (_cachedImage != null &&
                string.Equals(_cachedImagePath, path, StringComparison.OrdinalIgnoreCase) &&
                _cachedImageWriteUtc == writeUtc)
            {
                return _cachedImage;
            }

            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 1920;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            _cachedImagePath = path;
            _cachedImageWriteUtc = writeUtc;
            _cachedImage = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>在浅色模式下适当降低过亮折线色亮度，确保白底可读性。</summary>
    public static MediaColor AdaptChartSeriesColor(MediaColor raw)
    {
        if (IsDarkEffective) return raw;
        double lum = 0.299 * raw.R + 0.587 * raw.G + 0.114 * raw.B;
        if (lum < 155) return raw;
        return MediaColor.FromRgb(
            (byte)Math.Round(raw.R * 0.78),
            (byte)Math.Round(raw.G * 0.78),
            (byte)Math.Round(raw.B * 0.78));
    }

    private static void AddStops(LinearGradientBrush brush, MediaColor c0, MediaColor c1, MediaColor c2)
    {
        brush.GradientStops.Add(new GradientStop(c0, 0.0));
        brush.GradientStops.Add(new GradientStop(c1, 0.52));
        brush.GradientStops.Add(new GradientStop(c2, 1.0));
    }

    private static void AddThemeTokens(
        ResourceDictionary dict,
        bool isDark,
        bool hasBg,
        AntAccentTokens accent,
        byte cardAlpha,
        byte sidebarAlpha,
        byte controlAlpha,
        byte inputAlpha,
        byte popupAlpha)
    {
        var primary = ToMedia(accent.Primary);
        var hover = ToMedia(accent.Hover);
        var active = ToMedia(accent.Active);
        var primaryBg = WithAlpha(ToMedia(accent.Bg), hasBg ? PercentToAlpha(Math.Min(96, CurrentConfig.CardOpacityPercent + 8)) : (byte)255);
        var primaryBgHover = ToMedia(accent.BgHover);
        var primaryBorder = ToMedia(accent.Border);
        var primaryText = ToMedia(accent.Text);

        if (isDark)
        {
            SetColorAndBrush(dict, "BgBase", Rgb(0x0B, 0x0C, 0x0E));
            SetColorAndBrush(dict, "BgSidebar", WithAlpha(Rgb(0x14, 0x14, 0x14), sidebarAlpha));
            SetColorAndBrush(dict, "BgSurface", WithAlpha(Rgb(0x14, 0x14, 0x14), cardAlpha));
            SetColorAndBrush(dict, "BgCard", WithAlpha(Rgb(0x1A, 0x1A, 0x1A), cardAlpha));
            SetColorAndBrush(dict, "BgSubtle", WithAlpha(Rgb(0x1F, 0x1F, 0x1F), cardAlpha));
            SetColorAndBrush(dict, "BgCardHover", WithAlpha(Rgb(0x26, 0x26, 0x26), controlAlpha));
            SetColorAndBrush(dict, "BgInput", WithAlpha(Rgb(0x14, 0x14, 0x14), inputAlpha));
            SetColorAndBrush(dict, "BgControl", WithAlpha(Rgb(0x1F, 0x1F, 0x1F), controlAlpha));
            SetColorAndBrush(dict, "BgControlHover", WithAlpha(Rgb(0x2A, 0x2A, 0x2A), controlAlpha));
            SetColorAndBrush(dict, "BgControlPressed", WithAlpha(Rgb(0x17, 0x17, 0x17), controlAlpha));
            SetColorAndBrush(dict, "BgPopup", WithAlpha(Rgb(0x1F, 0x1F, 0x1F), popupAlpha));
            SetColorAndBrush(dict, "BgSegmentedTrack", WithAlpha(Rgb(0x0F, 0x0F, 0x0F), controlAlpha));
            SetColorAndBrush(dict, "BgSegmentedActive", Rgb(0x26, 0x26, 0x26));
            SetColorAndBrush(dict, "BgNavHover", WithAlpha(Rgb(0x24, 0x24, 0x24), hasBg ? (byte)170 : (byte)255));
            SetColorAndBrush(dict, "BgTrack", Rgb(0x30, 0x30, 0x30));
            SetColorAndBrush(dict, "BgDataGridHeader", WithAlpha(Rgb(0x1D, 0x1D, 0x1D), cardAlpha));
            SetColorAndBrush(dict, "BgDataGridRow", WithAlpha(Rgb(0x14, 0x14, 0x14), hasBg ? (byte)185 : (byte)255));
            SetColorAndBrush(dict, "BgDataGridAltRow", WithAlpha(Rgb(0x18, 0x18, 0x18), hasBg ? (byte)185 : (byte)255));
            SetColorAndBrush(dict, "BgDataGridHover", WithAlpha(Rgb(0x26, 0x26, 0x26), (byte)230));

            SetColorAndBrush(dict, "BorderSubtle", Rgb(0x2B, 0x2B, 0x2B));
            SetColorAndBrush(dict, "BorderStrong", Rgb(0x42, 0x42, 0x42));
            SetColorAndBrush(dict, "BorderGridLine", Rgb(0x26, 0x26, 0x26));

            SetColorAndBrush(dict, "TextPrimary", Rgb(0xF0, 0xF0, 0xF0));
            SetColorAndBrush(dict, "TextSecondary", Rgb(0xA6, 0xA6, 0xA6));
            SetColorAndBrush(dict, "TextMuted", Rgb(0x73, 0x73, 0x73));

            SetColorAndBrush(dict, "AccentOrange", Rgb(0xFA, 0x8C, 0x16));
            SetColorAndBrush(dict, "AccentGreen", Rgb(0x52, 0xC4, 0x1A));
            SetColorAndBrush(dict, "AccentPurple", Rgb(0x92, 0x54, 0xDE));
            SetColorAndBrush(dict, "AccentRed", Rgb(0xFF, 0x4D, 0x4F));
            SetColorAndBrush(dict, "AccentAmber", Rgb(0xFA, 0xAD, 0x14));

            SetColorAndBrush(dict, "TooltipBg", Rgb(0x26, 0x26, 0x26));
            SetColorAndBrush(dict, "TooltipFg", Rgb(0xF5, 0xF5, 0xF5));
            SetColorAndBrush(dict, "ScrollThumb", Rgb(0x43, 0x43, 0x43));
            SetColorAndBrush(dict, "ScrollThumbHover", Rgb(0x5C, 0x5C, 0x5C));
            SetColorAndBrush(dict, "OsdBg", MediaColor.FromArgb(0xEB, 0x1A, 0x1A, 0x1A));

            SetColorAndBrush(dict, "TagSuccessBg", Rgb(0x16, 0x23, 0x12));
            SetColorAndBrush(dict, "TagSuccessBorder", Rgb(0x27, 0x49, 0x16));
            SetColorAndBrush(dict, "TagSuccessFg", Rgb(0x6A, 0xBE, 0x39));
            SetColorAndBrush(dict, "TagWarningBg", Rgb(0x2B, 0x21, 0x11));
            SetColorAndBrush(dict, "TagWarningBorder", Rgb(0x59, 0x42, 0x14));
            SetColorAndBrush(dict, "TagWarningFg", Rgb(0xE8, 0xB3, 0x39));
            SetColorAndBrush(dict, "TagErrorBg", Rgb(0x2A, 0x12, 0x15));
            SetColorAndBrush(dict, "TagErrorBorder", Rgb(0x58, 0x18, 0x1C));
            SetColorAndBrush(dict, "TagErrorFg", Rgb(0xFF, 0x78, 0x75));
            SetColorAndBrush(dict, "TagNeutralBg", Rgb(0x1D, 0x1D, 0x1D));
            SetColorAndBrush(dict, "TagNeutralBorder", Rgb(0x30, 0x30, 0x30));
            SetColorAndBrush(dict, "TagNeutralFg", Rgb(0xA6, 0xA6, 0xA6));
        }
        else
        {
            SetColorAndBrush(dict, "BgBase", Rgb(0xF5, 0xF5, 0xF5));
            SetColorAndBrush(dict, "BgSidebar", WithAlpha(Rgb(0xFF, 0xFF, 0xFF), sidebarAlpha));
            SetColorAndBrush(dict, "BgSurface", WithAlpha(Rgb(0xFF, 0xFF, 0xFF), cardAlpha));
            SetColorAndBrush(dict, "BgCard", WithAlpha(Rgb(0xFF, 0xFF, 0xFF), cardAlpha));
            SetColorAndBrush(dict, "BgSubtle", WithAlpha(Rgb(0xFA, 0xFA, 0xFA), cardAlpha));
            SetColorAndBrush(dict, "BgCardHover", WithAlpha(Rgb(0xF5, 0xF5, 0xF5), controlAlpha));
            SetColorAndBrush(dict, "BgInput", WithAlpha(Rgb(0xFF, 0xFF, 0xFF), inputAlpha));
            SetColorAndBrush(dict, "BgControl", WithAlpha(Rgb(0xFF, 0xFF, 0xFF), controlAlpha));
            SetColorAndBrush(dict, "BgControlHover", WithAlpha(Rgb(0xFA, 0xFA, 0xFA), controlAlpha));
            SetColorAndBrush(dict, "BgControlPressed", WithAlpha(Rgb(0xF0, 0xF0, 0xF0), controlAlpha));
            SetColorAndBrush(dict, "BgPopup", WithAlpha(Rgb(0xFF, 0xFF, 0xFF), popupAlpha));
            SetColorAndBrush(dict, "BgSegmentedTrack", WithAlpha(Rgb(0xF0, 0xF0, 0xF0), controlAlpha));
            SetColorAndBrush(dict, "BgSegmentedActive", Rgb(0xFF, 0xFF, 0xFF));
            SetColorAndBrush(dict, "BgNavHover", WithAlpha(Rgb(0xF2, 0xF2, 0xF2), hasBg ? (byte)190 : (byte)255));
            SetColorAndBrush(dict, "BgTrack", Rgb(0xE8, 0xE8, 0xE8));
            SetColorAndBrush(dict, "BgDataGridHeader", WithAlpha(Rgb(0xFA, 0xFA, 0xFA), cardAlpha));
            SetColorAndBrush(dict, "BgDataGridRow", WithAlpha(Rgb(0xFF, 0xFF, 0xFF), hasBg ? (byte)195 : (byte)255));
            SetColorAndBrush(dict, "BgDataGridAltRow", WithAlpha(Rgb(0xFC, 0xFC, 0xFC), hasBg ? (byte)195 : (byte)255));
            SetColorAndBrush(dict, "BgDataGridHover", WithAlpha(Rgb(0xF5, 0xF5, 0xF5), (byte)230));

            SetColorAndBrush(dict, "BorderSubtle", Rgb(0xE8, 0xE8, 0xE8));
            SetColorAndBrush(dict, "BorderStrong", Rgb(0xD9, 0xD9, 0xD9));
            SetColorAndBrush(dict, "BorderGridLine", Rgb(0xF0, 0xF0, 0xF0));

            SetColorAndBrush(dict, "TextPrimary", Rgb(0x1F, 0x1F, 0x1F));
            SetColorAndBrush(dict, "TextSecondary", Rgb(0x59, 0x59, 0x59));
            SetColorAndBrush(dict, "TextMuted", Rgb(0x8C, 0x8C, 0x8C));

            SetColorAndBrush(dict, "AccentOrange", Rgb(0xD4, 0x6B, 0x08));
            SetColorAndBrush(dict, "AccentGreen", Rgb(0x38, 0x9E, 0x0D));
            SetColorAndBrush(dict, "AccentPurple", Rgb(0x72, 0x2E, 0xD1));
            SetColorAndBrush(dict, "AccentRed", Rgb(0xCF, 0x13, 0x22));
            SetColorAndBrush(dict, "AccentAmber", Rgb(0xD4, 0x88, 0x06));

            SetColorAndBrush(dict, "TooltipBg", Rgb(0x1F, 0x1F, 0x1F));
            SetColorAndBrush(dict, "TooltipFg", Rgb(0xFF, 0xFF, 0xFF));
            SetColorAndBrush(dict, "ScrollThumb", Rgb(0xC4, 0xC4, 0xC4));
            SetColorAndBrush(dict, "ScrollThumbHover", Rgb(0x99, 0x99, 0x99));
            SetColorAndBrush(dict, "OsdBg", MediaColor.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));

            SetColorAndBrush(dict, "TagSuccessBg", Rgb(0xF6, 0xFF, 0xED));
            SetColorAndBrush(dict, "TagSuccessBorder", Rgb(0xB7, 0xEB, 0x8F));
            SetColorAndBrush(dict, "TagSuccessFg", Rgb(0x38, 0x9E, 0x0D));
            SetColorAndBrush(dict, "TagWarningBg", Rgb(0xFF, 0xFB, 0xE6));
            SetColorAndBrush(dict, "TagWarningBorder", Rgb(0xFF, 0xE5, 0x8F));
            SetColorAndBrush(dict, "TagWarningFg", Rgb(0xD4, 0x6B, 0x08));
            SetColorAndBrush(dict, "TagErrorBg", Rgb(0xFF, 0xF2, 0xF0));
            SetColorAndBrush(dict, "TagErrorBorder", Rgb(0xFF, 0xCC, 0xC7));
            SetColorAndBrush(dict, "TagErrorFg", Rgb(0xCF, 0x13, 0x22));
            SetColorAndBrush(dict, "TagNeutralBg", Rgb(0xFA, 0xFA, 0xFA));
            SetColorAndBrush(dict, "TagNeutralBorder", Rgb(0xD9, 0xD9, 0xD9));
            SetColorAndBrush(dict, "TagNeutralFg", Rgb(0x59, 0x59, 0x59));
        }

        // Ant Design 品牌主题色阶
        SetColorAndBrush(dict, "AccentPrimary", primary);
        SetColorAndBrush(dict, "AccentPrimaryHover", hover);
        SetColorAndBrush(dict, "AccentPrimaryActive", active);
        SetColorAndBrush(dict, "AccentPrimaryBg", primaryBg);
        SetColorAndBrush(dict, "AccentPrimaryBgHover", primaryBgHover);
        SetColorAndBrush(dict, "AccentPrimaryBorder", primaryBorder);
        SetColorAndBrush(dict, "AccentPrimaryText", primaryText);

        // Info 标签与兼容别名（全站主指标、焦点和激活状态均跟随 Ant 品牌色）
        SetColorAndBrush(dict, "TagInfoBg", primaryBg);
        SetColorAndBrush(dict, "TagInfoBorder", primaryBorder);
        SetColorAndBrush(dict, "TagInfoFg", primaryText);
        SetColorAndBrush(dict, "AccentCyan", primaryText);
        SetColorAndBrush(dict, "AccentCyanDim", primaryBg);
        SetColorAndBrush(dict, "PrimaryButtonFg", Rgb(0xFF, 0xFF, 0xFF));
    }

    private static void UpdateDynamicBrushes(bool isDark, bool hasBg, AntAccentTokens accent, byte controlAlpha)
    {
        var pBg = WithAlpha(ToMedia(accent.Bg), hasBg ? PercentToAlpha(Math.Min(96, CurrentConfig.CardOpacityPercent + 8)) : (byte)255);
        var pBorder = ToMedia(accent.Border);
        var pText = ToMedia(accent.Text);

        DynamicBrushes.ActiveBg.Color = pBg;
        DynamicBrushes.ActiveBorder.Color = pBorder;
        DynamicBrushes.ActiveFg.Color = pText;
        DynamicBrushes.TagInfoBg.Color = pBg;
        DynamicBrushes.TagInfoBorder.Color = pBorder;
        DynamicBrushes.TagInfoFg.Color = pText;
        DynamicBrushes.AccentCyan.Color = pText;

        if (isDark)
        {
            DynamicBrushes.InactiveBg.Color = WithAlpha(Rgb(0x1F, 0x1F, 0x1F), controlAlpha);
            DynamicBrushes.InactiveBorder.Color = Rgb(0x42, 0x42, 0x42);
            DynamicBrushes.InactiveFg.Color = Rgb(0xF0, 0xF0, 0xF0);

            DynamicBrushes.TagSuccessBg.Color = Rgb(0x16, 0x23, 0x12);
            DynamicBrushes.TagSuccessBorder.Color = Rgb(0x27, 0x49, 0x16);
            DynamicBrushes.TagSuccessFg.Color = Rgb(0x6A, 0xBE, 0x39);

            DynamicBrushes.TagWarningBg.Color = Rgb(0x2B, 0x21, 0x11);
            DynamicBrushes.TagWarningBorder.Color = Rgb(0x59, 0x42, 0x14);
            DynamicBrushes.TagWarningFg.Color = Rgb(0xE8, 0xB3, 0x39);

            DynamicBrushes.TagErrorBg.Color = Rgb(0x2A, 0x12, 0x15);
            DynamicBrushes.TagErrorBorder.Color = Rgb(0x58, 0x18, 0x1C);
            DynamicBrushes.TagErrorFg.Color = Rgb(0xFF, 0x78, 0x75);

            DynamicBrushes.TagNeutralBg.Color = Rgb(0x1D, 0x1D, 0x1D);
            DynamicBrushes.TagNeutralBorder.Color = Rgb(0x30, 0x30, 0x30);
            DynamicBrushes.TagNeutralFg.Color = Rgb(0xA6, 0xA6, 0xA6);

            DynamicBrushes.AccentGreen.Color = Rgb(0x52, 0xC4, 0x1A);
            DynamicBrushes.AccentOrange.Color = Rgb(0xFA, 0x8C, 0x16);
            DynamicBrushes.AccentAmber.Color = Rgb(0xFA, 0xAD, 0x14);
            DynamicBrushes.AccentRed.Color = Rgb(0xFF, 0x4D, 0x4F);

            DynamicBrushes.TextPrimary.Color = Rgb(0xF0, 0xF0, 0xF0);
            DynamicBrushes.TextSecondary.Color = Rgb(0xA6, 0xA6, 0xA6);
            DynamicBrushes.TextMuted.Color = Rgb(0x73, 0x73, 0x73);
        }
        else
        {
            DynamicBrushes.InactiveBg.Color = WithAlpha(Rgb(0xFF, 0xFF, 0xFF), controlAlpha);
            DynamicBrushes.InactiveBorder.Color = Rgb(0xD9, 0xD9, 0xD9);
            DynamicBrushes.InactiveFg.Color = Rgb(0x1F, 0x1F, 0x1F);

            DynamicBrushes.TagSuccessBg.Color = Rgb(0xF6, 0xFF, 0xED);
            DynamicBrushes.TagSuccessBorder.Color = Rgb(0xB7, 0xEB, 0x8F);
            DynamicBrushes.TagSuccessFg.Color = Rgb(0x38, 0x9E, 0x0D);

            DynamicBrushes.TagWarningBg.Color = Rgb(0xFF, 0xFB, 0xE6);
            DynamicBrushes.TagWarningBorder.Color = Rgb(0xFF, 0xE5, 0x8F);
            DynamicBrushes.TagWarningFg.Color = Rgb(0xD4, 0x6B, 0x08);

            DynamicBrushes.TagErrorBg.Color = Rgb(0xFF, 0xF2, 0xF0);
            DynamicBrushes.TagErrorBorder.Color = Rgb(0xFF, 0xCC, 0xC7);
            DynamicBrushes.TagErrorFg.Color = Rgb(0xCF, 0x13, 0x22);

            DynamicBrushes.TagNeutralBg.Color = Rgb(0xFA, 0xFA, 0xFA);
            DynamicBrushes.TagNeutralBorder.Color = Rgb(0xD9, 0xD9, 0xD9);
            DynamicBrushes.TagNeutralFg.Color = Rgb(0x59, 0x59, 0x59);

            DynamicBrushes.AccentGreen.Color = Rgb(0x38, 0x9E, 0x0D);
            DynamicBrushes.AccentOrange.Color = Rgb(0xD4, 0x6B, 0x08);
            DynamicBrushes.AccentAmber.Color = Rgb(0xD4, 0x88, 0x06);
            DynamicBrushes.AccentRed.Color = Rgb(0xCF, 0x13, 0x22);

            DynamicBrushes.TextPrimary.Color = Rgb(0x1F, 0x1F, 0x1F);
            DynamicBrushes.TextSecondary.Color = Rgb(0x59, 0x59, 0x59);
            DynamicBrushes.TextMuted.Color = Rgb(0x8C, 0x8C, 0x8C);
        }
    }

    private static void SetColorAndBrush(ResourceDictionary dict, string keyPrefix, MediaColor color)
    {
        dict[keyPrefix + "Color"] = color;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        dict[keyPrefix + "Brush"] = brush;
    }

    private static MediaColor Rgb(byte r, byte g, byte b) => MediaColor.FromRgb(r, g, b);
    private static MediaColor ToMedia(RgbColor c) => MediaColor.FromRgb(c.R, c.G, c.B);
    private static MediaColor WithAlpha(MediaColor c, byte alpha) => MediaColor.FromArgb(alpha, c.R, c.G, c.B);
    private static byte PercentToAlpha(int percent) => (byte)Math.Clamp((int)Math.Round(percent * 2.55), 0, 255);
}
