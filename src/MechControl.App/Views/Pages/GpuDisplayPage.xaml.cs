using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MechControl.App.ViewModels;
using MechControl.Core.Models;
using Microsoft.Win32;

using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Button = System.Windows.Controls.Button;

namespace MechControl.App.Views.Pages;

public partial class GpuDisplayPage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;

    public GpuDisplayPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private void ForceDgpu_Click(object sender, RoutedEventArgs e) => _vm.QuickSetOptimus(NvidiaOptimusMode.ForceDgpu);
    private void PreferIgpu_Click(object sender, RoutedEventArgs e) => _vm.QuickSetOptimus(NvidiaOptimusMode.PreferIgpu);
    private void RestoreDefault_Click(object sender, RoutedEventArgs e) => _vm.QuickSetOptimus(NvidiaOptimusMode.DriverDefault);

    private void DisplayHz_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not int hz) return;
        DependencyObject? cur = btn;
        while (cur != null && cur is not ItemsControl)
        {
            cur = VisualTreeHelper.GetParent(cur);
        }
        if (cur is ItemsControl ic && ic.Tag is string devName)
        {
            _vm.SetDisplayRefreshRate(devName, hz);
        }
    }

    private void AddApp_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要联动独显的高负载程序",
            Filter = "可执行文件 (*.exe)|*.exe"
        };
        if (dlg.ShowDialog() == true)
        {
            _vm.AddManagedApp(dlg.FileName);
        }
    }

    private void ImportApps_Click(object sender, RoutedEventArgs e) => _vm.ImportManagedAppsFromOem();

    private void RemoveApp_Click(object sender, RoutedEventArgs e)
    {
        if (ManagedAppsList.SelectedItem is string path)
        {
            _vm.RemoveManagedApp(path);
        }
    }

    private void OpenProcFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ProcGrid.SelectedItem is GpuProcessInfo info && File.Exists(info.ExecutablePath))
        {
            Process.Start("explorer.exe", $"/select,\"{info.ExecutablePath}\"");
        }
    }

    private void KillProc_Click(object sender, RoutedEventArgs e)
    {
        if (ProcGrid.SelectedItem is not GpuProcessInfo info) return;
        var res = MessageBox.Show($"确定要结束进程「{info.ProcessName} (PID {info.Pid})」吗？",
            "确认结束进程", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            using var p = Process.GetProcessById((int)info.Pid);
            p.Kill();
            _vm.StatusMessage = $"已结束进程：{info.ProcessName} ({info.Pid})";
            _vm.PollTelemetry();
        }
        catch (Exception ex)
        {
            _vm.StatusMessage = $"结束进程失败：{ex.Message}";
        }
    }
}
