using System.ComponentModel;
using System.Windows;
using MechControl.App.ViewModels;
using MechControl.Core.Models;
using WpfButton = System.Windows.Controls.Button;

namespace MechControl.App.Views.Pages;

public partial class HudPage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;
    private bool _syncing;

    public HudPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        Loaded += (_, _) =>
        {
            _vm.HudConfig.PropertyChanged += OnHudConfigChanged;
            SyncLayoutRadios();
        };
        Unloaded += (_, _) =>
        {
            _vm.HudConfig.PropertyChanged -= OnHudConfigChanged;
        };

        SyncLayoutRadios();
    }

    private void OnHudConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HudOverlayConfig.LayoutMode))
        {
            SyncLayoutRadios();
        }
    }

    private void SyncLayoutRadios()
    {
        _syncing = true;
        try
        {
            bool isHoriz = _vm.HudConfig.LayoutMode == HudLayoutMode.HorizontalBar;
            RadioVertical.IsChecked = !isHoriz;
            RadioHorizontal.IsChecked = isHoriz;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ToggleLock_Click(object sender, RoutedEventArgs e) => _vm.ToggleHudClickThrough();

    private void LayoutRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        _vm.HudConfig.LayoutMode = RadioHorizontal.IsChecked == true
            ? HudLayoutMode.HorizontalBar
            : HudLayoutMode.VerticalClassic;
    }

    private void SnapCorner_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string corner)
        {
            _vm.SnapHudToCorner(corner);
        }
    }
}
