using System.Windows;
using System.Windows.Controls;
using MechControl.App.ViewModels;
using MechControl.Core.Models;

namespace MechControl.App.Views.Pages;

public partial class NetworkPage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;
    private bool _subscribed;

    public NetworkPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        Loaded += (_, _) =>
        {
            TrafficChart.SetSeriesData(_vm.NetDownHistory, _vm.NetUpHistory);
            if (!_subscribed)
            {
                _vm.NetworkUpdated += OnNetworkUpdated;
                _subscribed = true;
            }
        };
        Unloaded += (_, _) =>
        {
            if (_subscribed)
            {
                _vm.NetworkUpdated -= OnNetworkUpdated;
                _subscribed = false;
            }
        };
    }

    private void OnNetworkUpdated(NetworkSnapshot snap)
    {
        TrafficChart.PushSample(snap.DownloadBytesPerSec, snap.UploadBytesPerSec);
    }

    private void AdapterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 仅在用户主动切换不同目标值时清空曲线（排除 null 刷新瞬态）
        if (IsLoaded && e.RemovedItems.Count > 0 && e.AddedItems.Count > 0 &&
            e.RemovedItems[0] is SelectOption<string> oldOpt &&
            e.AddedItems[0] is SelectOption<string> newOpt &&
            oldOpt.Value != newOpt.Value)
        {
            TrafficChart.Clear();
        }
    }

    private void ResetSession_Click(object sender, RoutedEventArgs e)
    {
        _vm.ResetNetworkSessionCounters();
    }
}
