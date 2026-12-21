using System.ComponentModel;
using System.Windows;
using DnsMonitor.Desktop.ViewModels;
using DnsMonitor.Desktop.Views;

namespace DnsMonitor.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    // Każda strona ma dokładnie jeden widok tworzony przy pierwszym wejściu. Dzięki temu zachowuje stan
    // (przewinięcie, zaznaczenie), a model wykresu OxyPlot nigdy nie jest podpinany do dwóch kontrolek naraz.
    private readonly Dictionary<PageViewModel, FrameworkElement> _views = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.PropertyChanged += OnViewModelChanged;
        Loaded += async (_, _) => await _vm.StartAsync();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.CurrentPage)) return;
        var page = _vm.CurrentPage;
        if (page == null)
        {
            PageHost.Content = null;
            return;
        }
        if (!_views.TryGetValue(page, out var view))
        {
            view = CreateView(page);
            view.DataContext = page;
            _views[page] = view;
        }
        PageHost.Content = view;
    }

    private static FrameworkElement CreateView(PageViewModel page) => page switch
    {
        DashboardViewModel => new DashboardView(),
        LiveViewModel => new LiveView(),
        HistoryViewModel => new HistoryView(),
        StatisticsViewModel => new StatisticsView(),
        AlertsViewModel => new AlertsView(),
        ComputersViewModel => new ComputersView(),
        SettingsViewModel => new SettingsView(),
        _ => throw new InvalidOperationException("Brak widoku dla strony " + page.GetType().Name),
    };
}
