using System.Diagnostics;
using System.IO;
using System.Windows;
using MechControl.App.Helpers;
using MechControl.App.ViewModels;
using MechControl.Core.Models;
using Microsoft.Win32;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MessageBox = System.Windows.MessageBox;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using WpfButton = System.Windows.Controls.Button;

namespace MechControl.App.Views.Pages;

public partial class SystemPage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;
    private readonly Dictionary<string, WpfButton> _accentButtons;
    private readonly Dictionary<BuiltInWallpaperPreset, WpfButton> _wallpaperButtons;

    public SystemPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        _accentButtons = new Dictionary<string, WpfButton>(StringComparer.OrdinalIgnoreCase)
        {
            ["#1677FF"] = AccentBlueBtn,
            ["#722ED1"] = AccentPurpleBtn,
            ["#13C2C2"] = AccentCyanBtn,
            ["#52C41A"] = AccentGreenBtn,
            ["#FA541C"] = AccentOrangeBtn,
            ["#EB2F96"] = AccentMagentaBtn
        };

        _wallpaperButtons = new Dictionary<BuiltInWallpaperPreset, WpfButton>
        {
            [BuiltInWallpaperPreset.AntAurora] = WpAuroraBtn,
            [BuiltInWallpaperPreset.MistOcean] = WpOceanBtn,
            [BuiltInWallpaperPreset.SunsetSilk] = WpSunsetBtn,
            [BuiltInWallpaperPreset.VioletNebula] = WpVioletBtn,
            [BuiltInWallpaperPreset.EmeraldBreeze] = WpEmeraldBtn,
            [BuiltInWallpaperPreset.GraphiteMesh] = WpGraphiteBtn
        };

        Loaded += (_, _) =>
        {
            ThemeManager.ThemeChanged += OnThemeChanged;
            SyncAppearanceUi();
        };
        Unloaded += (_, _) =>
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
        };

        SyncAppearanceUi();
    }

    private void OnThemeChanged() => SyncAppearanceUi();

    private bool _syncingUi;

    private void SyncAppearanceUi()
    {
        if (_vm == null || BuiltInWallpaperPanel == null) return;
        var cfg = _vm.ThemeConfig;
        bool isDark = ThemeManager.IsDarkEffective;
        _syncingUi = true;
        try
        {
            // 切换可见的背景子面板
            BuiltInWallpaperPanel.Visibility = cfg.BackgroundMode == AppBackgroundMode.BuiltInGradient
                ? Visibility.Visible : Visibility.Collapsed;
            CustomImagePanel.Visibility = cfg.BackgroundMode == AppBackgroundMode.CustomImage
                ? Visibility.Visible : Visibility.Collapsed;
            BackgroundTuningPanel.Visibility = cfg.BackgroundMode != AppBackgroundMode.Solid
                ? Visibility.Visible : Visibility.Collapsed;

            // 更新 6 款内置渐变缩略图（随深/浅色模式动态刷新）
            WpAuroraPreview.Background = ThemeManager.CreateBuiltInWallpaperBrush(BuiltInWallpaperPreset.AntAurora, isDark);
            WpOceanPreview.Background = ThemeManager.CreateBuiltInWallpaperBrush(BuiltInWallpaperPreset.MistOcean, isDark);
            WpSunsetPreview.Background = ThemeManager.CreateBuiltInWallpaperBrush(BuiltInWallpaperPreset.SunsetSilk, isDark);
            WpVioletPreview.Background = ThemeManager.CreateBuiltInWallpaperBrush(BuiltInWallpaperPreset.VioletNebula, isDark);
            WpEmeraldPreview.Background = ThemeManager.CreateBuiltInWallpaperBrush(BuiltInWallpaperPreset.EmeraldBreeze, isDark);
            WpGraphitePreview.Background = ThemeManager.CreateBuiltInWallpaperBrush(BuiltInWallpaperPreset.GraphiteMesh, isDark);

            // 强调色选中态外环
            var ringBrush = isDark
                ? new SolidColorBrush(MediaColor.FromRgb(0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(MediaColor.FromRgb(0x1F, 0x1F, 0x1F));
            ringBrush.Freeze();

            foreach (var (hex, btn) in _accentButtons)
            {
                bool selected = string.Equals(cfg.AccentColorHex, hex, StringComparison.OrdinalIgnoreCase);
                btn.BorderBrush = selected ? ringBrush : MediaBrushes.Transparent;
                btn.BorderThickness = selected ? new Thickness(2.5) : new Thickness(1);
            }

            // 内置壁纸选中高亮
            foreach (var (preset, btn) in _wallpaperButtons)
            {
                bool selected = cfg.BuiltInWallpaper == preset;
                btn.Background = selected ? ThemeManager.DynamicBrushes.ActiveBg : ThemeManager.DynamicBrushes.InactiveBg;
                btn.BorderBrush = selected ? ThemeManager.DynamicBrushes.ActiveBorder : ThemeManager.DynamicBrushes.InactiveBorder;
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void ThemeModeDark_Checked(object sender, RoutedEventArgs e)
    {
        if (!_syncingUi && IsLoaded) _vm.SetThemeMode(AppThemeMode.Dark);
    }

    private void ThemeModeLight_Checked(object sender, RoutedEventArgs e)
    {
        if (!_syncingUi && IsLoaded) _vm.SetThemeMode(AppThemeMode.Light);
    }

    private void ThemeModeSystem_Checked(object sender, RoutedEventArgs e)
    {
        if (!_syncingUi && IsLoaded) _vm.SetThemeMode(AppThemeMode.FollowSystem);
    }

    private void AccentSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string hex)
        {
            _vm.SetAccentColorHex(hex);
            SyncAppearanceUi();
        }
    }

    private void BgSolid_Checked(object sender, RoutedEventArgs e)
    {
        if (!_syncingUi && IsLoaded)
        {
            _vm.SetBackgroundMode(AppBackgroundMode.Solid);
            SyncAppearanceUi();
        }
    }

    private void BgGradient_Checked(object sender, RoutedEventArgs e)
    {
        if (!_syncingUi && IsLoaded)
        {
            _vm.SetBackgroundMode(AppBackgroundMode.BuiltInGradient);
            SyncAppearanceUi();
        }
    }

    private void BgImage_Checked(object sender, RoutedEventArgs e)
    {
        if (!_syncingUi && IsLoaded)
        {
            _vm.SetBackgroundMode(AppBackgroundMode.CustomImage);
            SyncAppearanceUi();
        }
    }

    private void WallpaperPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string tag &&
            Enum.TryParse<BuiltInWallpaperPreset>(tag, out var preset))
        {
            _vm.SetBuiltInWallpaper(preset);
            SyncAppearanceUi();
        }
    }

    private void PickBackgroundImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择自定义背景图片",
            Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
        {
            _vm.SetCustomBackgroundImage(dialog.FileName);
            SyncAppearanceUi();
        }
    }

    private void ClearBackgroundImage_Click(object sender, RoutedEventArgs e)
    {
        _vm.ClearCustomBackgroundImage();
        SyncAppearanceUi();
    }

    private void ResetTheme_Click(object sender, RoutedEventArgs e)
    {
        _vm.ResetThemeDefaults();
        SyncAppearanceUi();
    }

    private void RefreshOem_Click(object sender, RoutedEventArgs e) => _vm.RefreshOemStatus();

    private async void Takeover_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "将停止并禁用原厂 GCUBridge 服务、结束 GCUService 进程，并禁用旧版 GpuPowerPolicyAutoSwitch 任务。\n\n随时可通过「一键无损恢复原厂」完全还原。确定继续吗？",
            "确认完全接管原厂控制中心",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        await _vm.EnableFullTakeoverAsync();
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        await _vm.RestoreOemAsync();
    }

    private void Elevate_Click(object sender, RoutedEventArgs e) => _vm.RestartAsAdmin();
    private void ToggleStartup_Click(object sender, RoutedEventArgs e) => _vm.ToggleStartupTask();

    private void OpenLogDir_Click(object sender, RoutedEventArgs e)
    {
        string? dir = Path.GetDirectoryName(_vm.LogFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        }
    }
}
