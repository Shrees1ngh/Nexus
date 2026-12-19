using System.ComponentModel;
using Nexus.Desktop.Services;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Nexus.Desktop.ViewModels;

namespace Nexus.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly Func<bool> _canHideToTray;
    private readonly Action<string, string> _showTrayNotice;
    private readonly Func<Task> _onFullExitRequested;

    private readonly WindowsClipboardAdapter _clipboard;
    private Views.TroubleshootingWindow? _troubleshootingWindow;
    private Views.IncomingCallWindow? _incomingCallWindow;
    private Views.ActiveCallWindow? _activeCallWindow;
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
        _viewModel.TroubleshootingRequested += OnTroubleshootingRequested;
        _viewModel.CallsPopupStateChanged += OnCallsPopupStateChanged;
        _viewModel.PcFindAttentionRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
        WindowsClipboardAdapter.CleanupTempClipboardCache();
        _clipboard = new WindowsClipboardAdapter(() => _viewModel.NotifyLocalClipboardChanged());
        _viewModel.SetClipboardHandlers(_clipboard.ReadRich, _clipboard.Write, _clipboard.WriteFiles, _clipboard.SetMonitoring, v => _clipboard.IncludeReceivedInHistory = v);
        SourceInitialized += OnMainWindowSourceInitialized;
        IsVisibleChanged += (_, _) => _viewModel.SetWindowVisibleForMedia(IsVisible && WindowState != WindowState.Minimized);
        Closed += OnMainWindowClosed;
        _viewModel.SetMultiFilePickers(
            pickFiles: () =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Select Files to Send to Android",
                    Multiselect = true
                };
                return dlg.ShowDialog(this) == true ? dlg.FileNames : Array.Empty<string>();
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

    private bool _hasStartedSignatureIntro;

    public event EventHandler? SignatureStartupFirstFrameRendered
    {
        add => SignatureStartupOverlayControl.FirstFrameRendered += value;
        remove => SignatureStartupOverlayControl.FirstFrameRendered -= value;
    }

    public event EventHandler? SignatureStartupFinished
    {
        add => SignatureStartupOverlayControl.Finished += value;
        remove => SignatureStartupOverlayControl.Finished -= value;
    }

    public void PrepareSignatureStartupAnimation()
    {
        if (_hasStartedSignatureIntro) return;
        var reducedMotion = !SystemParameters.ClientAreaAnimation || _viewModel.ReducedMotion;
        SignatureStartupOverlayControl.Prepare(reducedMotion);
    }

    public void StartSignatureStartupAnimation()
    {
        if (_hasStartedSignatureIntro) return;
        _hasStartedSignatureIntro = true;
        var reducedMotion = !SystemParameters.ClientAreaAnimation || _viewModel.ReducedMotion;
        SignatureStartupOverlayControl.Start(reducedMotion);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        PageScroll.Padding = e.NewSize.Width >= 1600
            ? new Thickness(36, 18, 36, 28)
            : (e.NewSize.Width >= 1200 ? new Thickness(28, 16, 28, 24) : new Thickness(20, 12, 20, 20));
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnDeviceSelectorSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DeviceSelectorToggle.IsChecked == true && e.AddedItems.Count > 0)
        {
            DeviceSelectorToggle.IsChecked = false;
        }
    }

    private void OnDeviceFlyoutActionClick(object sender, RoutedEventArgs e)
    {
        DeviceSelectorToggle.IsChecked = false;
    }

    private void OnPageVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not FrameworkElement page)
            return;

        PageScroll.ScrollToTop();
        if (SystemParameters.ClientAreaAnimation && !_viewModel.ReducedMotion)
        {
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0.4, 1, TimeSpan.FromMilliseconds(160))
            {
                FillBehavior = FillBehavior.Stop
            });
        }
    }

    private void OnFilesDragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnFilesDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            && e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
        {
            _viewModel.AddFilesToSend(files);
        }
        e.Handled = true;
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
        _viewModel.SetWindowVisibleForMedia(IsVisible && WindowState != WindowState.Minimized);
        RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        MaximizeRestoreBtn.Tag = FindResource(WindowState == WindowState.Maximized ? "IconRestore" : "IconMaximize");
        MaximizeRestoreBtn.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
        if (WindowState == WindowState.Minimized)
        {
            if (_viewModel.MinimizeToTray && _canHideToTray())
            {
                Hide();
                if (_viewModel.TryMarkFirstTrayNotice())
                {
                    _showTrayNotice("Nexus", "Nexus was minimized to the system tray.");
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
            _ = Dispatcher.BeginInvoke(Close);
        }

        base.OnClosing(e);
    }

    private void OnMainWindowSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        _clipboard.Attach(HwndSource.FromHwnd(handle));
        _viewModel.RefreshClipboardMonitoring();
    }

    private void OnTroubleshootingRequested()
    {
        if (_troubleshootingWindow is not null && _troubleshootingWindow.IsLoaded)
        {
            if (_troubleshootingWindow.WindowState == WindowState.Minimized)
                _troubleshootingWindow.WindowState = WindowState.Normal;
            _troubleshootingWindow.Activate();
            return;
        }

        _troubleshootingWindow = new Views.TroubleshootingWindow(_viewModel)
        {
            Owner = this
        };
        _troubleshootingWindow.Closed += (_, _) => _troubleshootingWindow = null;
        _troubleshootingWindow.Show();
    }

    private void OnCallsPopupStateChanged(bool showIncoming, bool showActive)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (showIncoming)
            {
                if (_incomingCallWindow is null)
                {
                    _incomingCallWindow = new Views.IncomingCallWindow { DataContext = _viewModel };
                    _incomingCallWindow.Closed += (_, _) => _incomingCallWindow = null;
                }
                if (!_incomingCallWindow.IsVisible)
                {
                    _incomingCallWindow.Show();
                    _incomingCallWindow.PositionBottomRight();
                }
            }
            else if (_incomingCallWindow is not null)
            {
                _incomingCallWindow.Hide();
            }

            if (showActive)
            {
                if (_activeCallWindow is null)
                {
                    _activeCallWindow = new Views.ActiveCallWindow { DataContext = _viewModel };
                    _activeCallWindow.Closed += (_, _) => _activeCallWindow = null;
                }
                if (!_activeCallWindow.IsVisible)
                {
                    _activeCallWindow.Show();
                    _activeCallWindow.PositionTopRight();
                }
            }
            else if (_activeCallWindow is not null)
            {
                _activeCallWindow.Hide();
            }
        });
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        _viewModel.TroubleshootingRequested -= OnTroubleshootingRequested;
        _viewModel.CallsPopupStateChanged -= OnCallsPopupStateChanged;
        _incomingCallWindow?.Close();
        _activeCallWindow?.Close();
        _troubleshootingWindow?.Close();
        _clipboard.Dispose();
    }
}
