using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using MechControl.App.Helpers;
using MechControl.App.ViewModels;
using MechControl.App.Views.Pages;
using MechControl.Core.Models;

namespace MechControl.App.Views;

public partial class DetailedDashboardWindow : Window
{
    private static readonly Geometry MaximizeIconGeometry = Geometry.Parse("M 0.5,0.5 H 9.5 V 9.5 H 0.5 Z");
    private static readonly Geometry RestoreIconGeometry = Geometry.Parse("M 2.5,0.5 H 9.5 V 7.5 H 7.5 V 2.5 H 2.5 Z M 0.5,2.5 H 7.5 V 9.5 H 0.5 Z");

    private readonly MainViewModel _vm;
    private readonly DashboardPage _dashboardPage;
    private readonly PerformancePage _performancePage;
    private readonly FanCurvePage _fanCurvePage;
    private readonly GpuDisplayPage _gpuDisplayPage;
    private readonly KeyboardLightingPage _keyboardLightingPage;
    private readonly NetworkPage _networkPage;
    private readonly HudPage _hudPage;
    private readonly AutomationPage _automationPage;
    private readonly SystemPage _systemPage;

    public bool AllowTrueClose { get; set; }

    public DetailedDashboardWindow(MainViewModel vm)
    {
        InitializeComponent();
        WindowChromeHelper.ApplyWindowTheme(this, ThemeManager.IsDarkEffective, requestMica: false);
        _vm = vm;
        DataContext = vm;

        _dashboardPage = new DashboardPage(vm);
        _performancePage = new PerformancePage(vm);
        _fanCurvePage = new FanCurvePage(vm);
        _gpuDisplayPage = new GpuDisplayPage(vm);
        _keyboardLightingPage = new KeyboardLightingPage(vm);
        _networkPage = new NetworkPage(vm);
        _hudPage = new HudPage(vm);
        _automationPage = new AutomationPage(vm);
        _systemPage = new SystemPage(vm);

        PageHost.Content = _dashboardPage;
        _vm.ActivePageTitle = "实时仪表盘";

        StateChanged += (_, _) => UpdateWindowChromeForState();
        ThemeManager.ThemeChanged += OnThemeChanged;
        ApplyBackgroundLayer();
        UpdateWindowChromeForState();
    }

    public IEnumerable<FrameworkElement> AllPagesForSmokeTest()
    {
        yield return _dashboardPage;
        yield return _performancePage;
        yield return _fanCurvePage;
        yield return _gpuDisplayPage;
        yield return _keyboardLightingPage;
        yield return _networkPage;
        yield return _hudPage;
        yield return _automationPage;
        yield return _systemPage;
    }

    public void NavigateToGpuPage()
    {
        NavGpuDisplay.IsChecked = true;
        PageHost.Content = _gpuDisplayPage;
        _vm.ActivePageTitle = "显卡与多屏显示";
    }

    public void NavigateToSystemPage()
    {
        NavSystem.IsChecked = true;
        PageHost.Content = _systemPage;
        _vm.ActivePageTitle = "系统与设置";
    }

    private void UpdateWindowChromeForState()
    {
        if (RootChromeContainer == null || MaxRestoreIcon == null || MaxRestoreButton == null) return;
        if (WindowState == WindowState.Maximized)
        {
            // 最大化时补偿 Win32 非客户区外扩边框，防止边缘与控制按钮被裁切
            RootChromeContainer.Margin = new Thickness(7);
            MaxRestoreIcon.Data = RestoreIconGeometry;
            MaxRestoreButton.ToolTip = "向下还原";
        }
        else
        {
            RootChromeContainer.Margin = new Thickness(0);
            MaxRestoreIcon.Data = MaximizeIconGeometry;
            MaxRestoreButton.ToolTip = "最大化";
        }
    }

    private void OnThemeChanged()
    {
        ApplyBackgroundLayer();
    }

    private void ApplyBackgroundLayer()
    {
        var cfg = _vm.ThemeConfig;
        bool isDark = ThemeManager.IsDarkEffective;
        double blurRadius = cfg.BackgroundBlurRadius;

        GradientBgLayer.Visibility = Visibility.Collapsed;
        ImageBgLayer.Visibility = Visibility.Collapsed;
        OverlayScrimLayer.Visibility = Visibility.Collapsed;

        if (cfg.BackgroundMode == AppBackgroundMode.BuiltInGradient)
        {
            GradientBgLayer.Background = ThemeManager.CreateBuiltInWallpaperBrush(cfg.BuiltInWallpaper, isDark);
            GradientBgLayer.Effect = blurRadius > 0
                ? new BlurEffect { Radius = blurRadius, RenderingBias = RenderingBias.Performance }
                : null;
            GradientBgLayer.Visibility = Visibility.Visible;
            OverlayScrimLayer.Fill = ThemeManager.GetOverlayScrimBrush(cfg, isDark);
            OverlayScrimLayer.Visibility = Visibility.Visible;
        }
        else if (cfg.BackgroundMode == AppBackgroundMode.CustomImage)
        {
            var bmp = ThemeManager.TryLoadWallpaperImage(cfg.CustomBackgroundImagePath);
            if (bmp != null)
            {
                ImageBgLayer.Source = bmp;
                ImageBgLayer.Effect = blurRadius > 0
                    ? new BlurEffect { Radius = blurRadius, RenderingBias = RenderingBias.Performance }
                    : null;
                ImageBgLayer.Visibility = Visibility.Visible;
                OverlayScrimLayer.Fill = ThemeManager.GetOverlayScrimBrush(cfg, isDark);
                OverlayScrimLayer.Visibility = Visibility.Visible;
            }
            else
            {
                ImageBgLayer.Source = null;
            }
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHost == null) return;
        if (sender == NavDashboard) { PageHost.Content = _dashboardPage; _vm.ActivePageTitle = "实时仪表盘"; }
        else if (sender == NavPerformance) { PageHost.Content = _performancePage; _vm.ActivePageTitle = "性能与功耗调度"; }
        else if (sender == NavFanCurve) { PageHost.Content = _fanCurvePage; _vm.ActivePageTitle = "双风扇曲线"; }
        else if (sender == NavGpuDisplay) { PageHost.Content = _gpuDisplayPage; _vm.ActivePageTitle = "显卡与多屏显示"; }
        else if (sender == NavKeyboard) { PageHost.Content = _keyboardLightingPage; _vm.ActivePageTitle = "键盘光效"; }
        else if (sender == NavNetwork) { PageHost.Content = _networkPage; _vm.ActivePageTitle = "网络监控"; }
        else if (sender == NavHud) { PageHost.Content = _hudPage; _vm.ActivePageTitle = "性能 HUD"; }
        else if (sender == NavAutomation) { PageHost.Content = _automationPage; _vm.ActivePageTitle = "自动化场景规则"; }
        else if (sender == NavSystem) { PageHost.Content = _systemPage; _vm.ActivePageTitle = "系统与设置"; }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxRestore_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseToTray_Click(object sender, RoutedEventArgs e) => Close();

    private void QuickDark_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !ThemeManager.IsDarkEffective) _vm.SetThemeMode(AppThemeMode.Dark);
    }

    private void QuickLight_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && ThemeManager.IsDarkEffective) _vm.SetThemeMode(AppThemeMode.Light);
    }

    private void SwitchSimple_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _vm.OpenSimple();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!AllowTrueClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        ThemeManager.ThemeChanged -= OnThemeChanged;
    }
}
