using System.ComponentModel;
using System.Runtime.InteropServices;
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

    private const int WmClipboardUpdate = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private WindowState _lastNonMinimizedState = WindowState.Normal;
    private bool _isExplicitExit;
    private HwndSource? _hwndSource;
    private bool _clipboardListenerAttached;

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
        _viewModel.SetClipboardHandlers(ReadLocalClipboardSafe, WriteLocalClipboardSafe);
        SourceInitialized += OnMainWindowSourceInitialized;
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

    private void OnPageVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not FrameworkElement page)
            return;

        PageScroll.ScrollToTop();
        if (SystemParameters.ClientAreaAnimation)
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

    private void OnMainWindowSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(WndProc);
        _clipboardListenerAttached = AddClipboardFormatListener(handle);
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        if (_hwndSource is not null)
        {
            if (_clipboardListenerAttached && _hwndSource.Handle != IntPtr.Zero)
            {
                RemoveClipboardFormatListener(_hwndSource.Handle);
                _clipboardListenerAttached = false;
            }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate)
        {
            var (text, isSensitive) = ReadLocalClipboardSafe();
            _viewModel.NotifyLocalClipboardChanged(text, isSensitive);
        }
        return IntPtr.Zero;
    }

    private static (string? Text, bool IsSensitive) ReadLocalClipboardSafe()
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                var data = System.Windows.Clipboard.GetDataObject();
                if (data is null) return (null, false);
                if (data.GetDataPresent("Clipboard Viewer Ignore") ||
                    data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing"))
                {
                    return (null, true);
                }
                if (data.GetDataPresent("CanIncludeInClipboardHistory") &&
                    data.GetData("CanIncludeInClipboardHistory") is int canInclude && canInclude == 0)
                {
                    return (null, true);
                }
                if (System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.UnicodeText))
                {
                    return (System.Windows.Clipboard.GetText(System.Windows.TextDataFormat.UnicodeText), false);
                }
                return (null, false);
            }
            catch (System.Runtime.InteropServices.ExternalException) when (attempt < 3)
            {
                System.Threading.Thread.Sleep(20);
            }
            catch
            {
                return (null, false);
            }
        }
        return (null, false);
    }

    private static bool WriteLocalClipboardSafe(string text)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                var data = new System.Windows.DataObject();
                data.SetText(text, System.Windows.TextDataFormat.UnicodeText);
                data.SetData("CanUploadToCloudClipboard", 0);
                System.Windows.Clipboard.SetDataObject(data, copy: true);
                return true;
            }
            catch (System.Runtime.InteropServices.ExternalException) when (attempt < 3)
            {
                System.Threading.Thread.Sleep(20);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }
}
