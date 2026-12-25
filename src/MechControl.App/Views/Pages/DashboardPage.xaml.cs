using System.Windows;
using MechControl.App.ViewModels;
using MechControl.Core.Models;

using Button = System.Windows.Controls.Button;

namespace MechControl.App.Views.Pages;

public partial class DashboardPage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;

    public DashboardPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 每次切回页面先从集中缓冲同步 60 秒历史曲线，再幂等重新订阅实时刷新事件
        TempChart.SetSeriesData(_vm.CpuTempHistory, _vm.GpuTempHistory);
        PowerFanChart.SetSeriesData(_vm.GpuPowerHistory, _vm.GpuUsageHistory);
        _vm.TelemetryUpdated -= OnTelemetryUpdated;
        _vm.TelemetryUpdated += OnTelemetryUpdated;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _vm.TelemetryUpdated -= OnTelemetryUpdated;
    }

    private void OnTelemetryUpdated(TelemetrySnapshot snap)
    {
        TempChart.PushSample(snap.CpuTempC ?? 0, snap.GpuTempC ?? 0);
        PowerFanChart.PushSample(snap.GpuPowerW ?? 0, snap.GpuUsagePercent ?? 0);
    }

    private void QuickProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            _vm.ApplyProfile(id);
        }
    }
}
