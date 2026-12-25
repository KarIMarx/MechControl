using System.Windows;
using System.Windows.Media.Effects;
using MechControl.App.Helpers;
using MechControl.App.ViewModels;
using MechControl.Core.Models;

using Button = System.Windows.Controls.Button;

namespace MechControl.App.Views;

public partial class SimpleFlyoutWindow : Window
{
    private readonly MainViewModel _vm;

    public SimpleFlyoutWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        ThemeManager.ThemeChanged += OnThemeChanged;
        ApplyBackgroundLayer();
    }

    public void PositionBottomRight()
    {
        var work = SystemParameters.WorkArea;
        UpdateLayout();
        Left = work.Right - ActualWidth - 10;
        Top = work.Bottom - ActualHeight - 10;
    }

    private void OnThemeChanged() => ApplyBackgroundLayer();

    private void ApplyBackgroundLayer()
    {
        var cfg = _vm.ThemeConfig;
        bool isDark = ThemeManager.IsDarkEffective;
        double blurRadius = cfg.BackgroundBlurRadius;

        FlyoutGradientLayer.Visibility = Visibility.Collapsed;
        FlyoutImageLayer.Visibility = Visibility.Collapsed;
        FlyoutScrimLayer.Visibility = Visibility.Collapsed;

        if (!cfg.ApplyBackgroundToSimpleFlyout) return;

        if (cfg.BackgroundMode == AppBackgroundMode.BuiltInGradient)
        {
            FlyoutGradientLayer.Background = ThemeManager.CreateBuiltInWallpaperBrush(cfg.BuiltInWallpaper, isDark);
            FlyoutGradientLayer.Effect = blurRadius > 0
                ? new BlurEffect { Radius = blurRadius, RenderingBias = RenderingBias.Performance }
                : null;
            FlyoutGradientLayer.Visibility = Visibility.Visible;
            FlyoutScrimLayer.Fill = ThemeManager.GetOverlayScrimBrush(cfg, isDark);
            FlyoutScrimLayer.Visibility = Visibility.Visible;
        }
        else if (cfg.BackgroundMode == AppBackgroundMode.CustomImage)
        {
            var bmp = ThemeManager.TryLoadWallpaperImage(cfg.CustomBackgroundImagePath);
            if (bmp != null)
            {
                FlyoutImageLayer.Source = bmp;
                FlyoutImageLayer.Effect = blurRadius > 0
                    ? new BlurEffect { Radius = blurRadius, RenderingBias = RenderingBias.Performance }
                    : null;
                FlyoutImageLayer.Visibility = Visibility.Visible;
                FlyoutScrimLayer.Fill = ThemeManager.GetOverlayScrimBrush(cfg, isDark);
                FlyoutScrimLayer.Visibility = Visibility.Visible;
            }
            else
            {
                FlyoutImageLayer.Source = null;
            }
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (PinToggle.IsChecked == true) return;
        Hide();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private void QuickTheme_Click(object sender, RoutedEventArgs e) => _vm.ToggleQuickDarkLight();

    private void OpenDetailed_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _vm.OpenDetailed();
    }

    private void ProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            _vm.ApplyProfile(id);
        }
    }

    private void FanAuto_Click(object sender, RoutedEventArgs e) => _vm.QuickSetFanMode(FanControlMode.Auto);
    private void FanCustom_Click(object sender, RoutedEventArgs e) => _vm.QuickSetFanMode(FanControlMode.CustomCurve);
    private void FanBoost_Click(object sender, RoutedEventArgs e) => _vm.QuickSetFanMode(FanControlMode.Boost);

    private void GpuDgpu_Click(object sender, RoutedEventArgs e) => _vm.QuickSetOptimus(NvidiaOptimusMode.ForceDgpu);
    private void GpuIgpu_Click(object sender, RoutedEventArgs e) => _vm.QuickSetOptimus(NvidiaOptimusMode.PreferIgpu);
    private void GpuDefault_Click(object sender, RoutedEventArgs e) => _vm.QuickSetOptimus(NvidiaOptimusMode.DriverDefault);

    private void InternalHz_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int hz)
        {
            _vm.SetInternalRefreshRate(hz);
        }
    }

    private void HudToggle_Click(object sender, RoutedEventArgs e) => _vm.ToggleHud();
    private void KeyboardToggle_Click(object sender, RoutedEventArgs e) => _vm.ToggleKeyboardPower();
    private void WinLock_Click(object sender, RoutedEventArgs e) => _vm.ToggleWinKeyLock();

    private void GpuProcs_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _vm.OpenGpuProcessPage();
    }
}
