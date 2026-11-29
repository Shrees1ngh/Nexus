using System.ComponentModel;
using System.Windows;
using Nexus.Desktop.ViewModels;

namespace Nexus.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly Func<bool> _canHideToTray;
    private readonly Action<string, string> _showTrayNotice;
    private readonly Func<Task> _onFullExitRequested;

    private WindowState _lastNonMinimizedState = WindowState.Normal;
    private bool _isExplicitExit;

    public MainWindow(
        MainViewModel viewModel,
        Func<bool>? canHideToTray = null,
        Action<string, string>? showTrayNotice = null,
        Func<Task>? onFullExitRequested = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _canHideToTray = canHideToTray ?? (() => false);
        _showTrayNotice = showTrayNotice ?? ((_, _) => { });
        _onFullExitRequested = onFullExitRequested ?? (() => _viewModel.DisposeAsync().AsTask());
        DataContext = _viewModel;
        _viewModel.SetHideToTrayAction(Hide);
        _viewModel.SetTransferNoticeAction(_showTrayNotice);
        _viewModel.SetFilePickers(
            pickFile: () =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Select File to Send to Android"
                };
                return dlg.ShowDialog(this) == true ? dlg.FileName : null;
            },
            pickFolder: () =>
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Select Destination Folder for Received Files"
                };
                return dlg.ShowDialog(this) == true ? dlg.FolderName : null;
            });
    }

    public void PrepareForExplicitExit()
    {
        _isExplicitExit = true;
    }

    public void RestoreFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }
        WindowState = _lastNonMinimizedState;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized)
        {
            if (_viewModel.MinimizeToTray && _canHideToTray())
            {
                Hide();
                if (_viewModel.TryMarkFirstTrayNotice())
                {
                    _showTrayNotice("Project Nexus", "Nexus was minimized to the system tray.");
                }
            }
        }
        else
        {
            _lastNonMinimizedState = WindowState;
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_isExplicitExit && _viewModel.CloseToTray && _canHideToTray())
        {
            e.Cancel = true;
            if (!_viewModel.HasSeenTrayNotice)
            {
                _viewModel.ShowCloseToTrayPrompt();
            }
            else
            {
                Hide();
            }
            return;
        }

        if (!_isExplicitExit)
        {
            e.Cancel = true;
            IsEnabled = false;
            _isExplicitExit = true;
            await _onFullExitRequested();
            Close();
        }

        base.OnClosing(e);
    }
}
