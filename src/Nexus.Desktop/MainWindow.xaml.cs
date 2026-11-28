using System.ComponentModel;
using System.Windows;
using Nexus.Desktop.ViewModels;

namespace Nexus.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _shutdownCompleted;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_shutdownCompleted)
        {
            e.Cancel = true;
            IsEnabled = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var disposeTask = _viewModel.DisposeAsync().AsTask();
                await Task.WhenAny(disposeTask, Task.Delay(Timeout.Infinite, cts.Token));
            }
            catch
            {
                // Best-effort bounded shutdown.
            }
            _shutdownCompleted = true;
            Close();
        }
        base.OnClosing(e);
    }
}
