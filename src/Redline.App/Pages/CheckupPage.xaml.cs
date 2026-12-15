using Microsoft.UI.Xaml.Controls;
using Redline.App.ViewModels;

namespace Redline.App.Pages;

public sealed partial class CheckupPage : UserControl
{
    public ShellViewModel Vm { get; }

    public CheckupPage(ShellViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        Loaded += async (_, _) => await vm.Checkup.RefreshAsync();
    }
}
