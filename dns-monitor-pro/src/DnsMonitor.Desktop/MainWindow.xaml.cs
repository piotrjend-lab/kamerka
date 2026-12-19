using System.Windows;
using DnsMonitor.Desktop.ViewModels;

namespace DnsMonitor.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        var vm = new MainViewModel();
        DataContext = vm;
        Loaded += async (_, _) => await vm.StartAsync();
    }
}
