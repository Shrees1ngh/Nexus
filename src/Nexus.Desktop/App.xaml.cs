using System.Windows;
using System.Windows.Threading;
using Nexus.Desktop.ViewModels;
using Nexus.Runtime;

namespace Nexus.Desktop;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var controller = new NexusHostRuntime();
        var dispatcher = new WpfUiDispatcher(Dispatcher);
        _mainViewModel = new MainViewModel(
            controller,
            dispatcher,
            confirmRevoke: deviceName => MessageBox.Show(
                $"Revoke '{deviceName}'?\n\nThis will immediately disconnect the device and block future connections until re-paired via QR.",
                "Confirm Device Revocation",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) == MessageBoxResult.Yes);

        var window = new MainWindow(_mainViewModel);
        MainWindow = window;
        window.Show();
    }

    private sealed class WpfUiDispatcher : IUiDispatcher
    {
        private readonly Dispatcher _dispatcher;

        public WpfUiDispatcher(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
        }

        public void Invoke(Action action)
        {
            if (_dispatcher.CheckAccess())
            {
                action();
            }
            else if (!_dispatcher.HasShutdownStarted)
            {
                _dispatcher.BeginInvoke(action);
            }
        }
    }
}
