using System.Windows;
using System.Windows.Controls;
using MechControl.App.ViewModels;

namespace MechControl.App.Views.Pages;

public partial class AutomationPage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;

    public AutomationPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private void AddRule_Click(object sender, RoutedEventArgs e) => _vm.AddAutomationRule();
    private void DeleteRule_Click(object sender, RoutedEventArgs e) => _vm.DeleteSelectedRule();

    private void SaveRules_Click(object sender, RoutedEventArgs e)
    {
        _vm.SaveAutomationRules();
    }
}
