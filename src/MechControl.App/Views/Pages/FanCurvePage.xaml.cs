using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MechControl.App.ViewModels;
using MechControl.Core.Models;

namespace MechControl.App.Views.Pages;

public partial class FanCurvePage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;

    public FanCurvePage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncCurveBinding();
        CpuCanvas.CurrentTemp = _vm.Snapshot.CpuTempC ?? 0;
        GpuCanvas.CurrentTemp = _vm.Snapshot.GpuTempC ?? 0;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.TelemetryUpdated -= OnTelemetryUpdated;
        _vm.TelemetryUpdated += OnTelemetryUpdated;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.TelemetryUpdated -= OnTelemetryUpdated;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedCurve))
        {
            SyncCurveBinding();
        }
    }

    private void OnTelemetryUpdated(TelemetrySnapshot snap)
    {
        CpuCanvas.CurrentTemp = snap.CpuTempC ?? 0;
        GpuCanvas.CurrentTemp = snap.GpuTempC ?? 0;
    }

    private void SyncCurveBinding()
    {
        CpuCanvas.Points = _vm.SelectedCurve?.CpuPoints;
        GpuCanvas.Points = _vm.SelectedCurve?.GpuPoints;
        UpdatePointsGridSource();
    }

    private void UpdatePointsGridSource()
    {
        if (PointsGrid == null) return;
        bool showGpu = TabGpuPoints?.IsChecked == true;
        PointsGrid.ItemsSource = showGpu ? _vm.SelectedCurve?.GpuPoints : _vm.SelectedCurve?.CpuPoints;
        if (PointsTableTitle != null)
        {
            PointsTableTitle.Text = showGpu ? "GPU 16 槽位明细" : "CPU 16 槽位明细";
        }
    }

    private void PointsTab_Checked(object sender, RoutedEventArgs e) => UpdatePointsGridSource();

    private void PointsGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        // 等编辑提交到 FanCurvePoint 后再触发双画布重绘，实现表格 ⇄ 曲线双向实时同步
        Dispatcher.BeginInvoke(() =>
        {
            CpuCanvas.InvalidateVisual();
            GpuCanvas.InvalidateVisual();
        });
    }

    private void SaveCurve_Click(object sender, RoutedEventArgs e)
    {
        _vm.ApplySelectedCurveToEc();
        SyncCurveBinding();
    }

    private void ImportOem_Click(object sender, RoutedEventArgs e)
    {
        _vm.ImportOemProfilesAndCurves();
        SyncCurveBinding();
    }

    private void Boost_Click(object sender, RoutedEventArgs e) => _vm.QuickSetFanMode(FanControlMode.Boost);
    private void Auto_Click(object sender, RoutedEventArgs e) => _vm.QuickSetFanMode(FanControlMode.Auto);
}
