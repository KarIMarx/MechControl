using System.Windows;
using System.Windows.Controls;
using MechControl.App.ViewModels;

namespace MechControl.App.Views.Pages;

public partial class PerformancePage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;

    public PerformancePage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e) => _vm.CreateNewProfile();
    private void DeleteProfile_Click(object sender, RoutedEventArgs e) => _vm.DeleteSelectedProfile();
    private void SetAcDefault_Click(object sender, RoutedEventArgs e) => _vm.SetSelectedAsAcDefault();
    private void SetDcDefault_Click(object sender, RoutedEventArgs e) => _vm.SetSelectedAsDcDefault();
    private void ImportOem_Click(object sender, RoutedEventArgs e) => _vm.ImportOemProfilesAndCurves();

    private void ApplySelected_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile != null)
        {
            _vm.ApplyProfile(_vm.SelectedProfile.Id);
        }
    }
}
