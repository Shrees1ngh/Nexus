using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Threading;
using Nexus.Runtime;

namespace Nexus.Desktop.Services;

/// <summary>
/// Manages the Windows system tray NotifyIcon and context menu for Nexus.Desktop.
/// Handles Explorer taskbar restarts and safe marshaling onto the WPF Dispatcher.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    private readonly Dispatcher _dispatcher;
    private readonly Action _onOpen;
    private readonly Action _onToggleHost;
    private readonly Action _onPairDevice;
    private readonly Action _onOpenSettings;
    private readonly Action _onExit;

    private NotifyIcon? _notifyIcon;
    private ContextMenuStrip? _menu;
    private ToolStripMenuItem? _statusItem;
    private ToolStripMenuItem? _toggleHostItem;
    private ToolStripMenuItem? _pairItem;
    private Icon? _icon;
    private HwndSource? _hwndSource;
    private uint _taskbarCreatedMsg;
    private bool _disposed;

    public TrayIconService(
        Dispatcher dispatcher,
        Action onOpen,
        Action onToggleHost,
        Action onPairDevice,
        Action onOpenSettings,
        Action onExit)
    {
        _dispatcher = dispatcher;
        _onOpen = onOpen;
        _onToggleHost = onToggleHost;
        _onPairDevice = onPairDevice;
        _onOpenSettings = onOpenSettings;
        _onExit = onExit;

        TryInitialize();
    }

    public bool IsAvailable { get; private set; }

    private void TryInitialize()
    {
        try
        {
            _icon = LoadAppIcon();
            _statusItem = new ToolStripMenuItem("Nexus — Stopped") { Enabled = false };
            _toggleHostItem = new ToolStripMenuItem("Start Host", null, (_, _) => InvokeOnDispatcher(_onToggleHost));
            _pairItem = new ToolStripMenuItem("Pair New Device", null, (_, _) => InvokeOnDispatcher(_onPairDevice)) { Enabled = false };

            _menu = new ContextMenuStrip();
            _menu.Items.Add(_statusItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Open Nexus", null, (_, _) => InvokeOnDispatcher(_onOpen)));
            _menu.Items.Add(_toggleHostItem);
            _menu.Items.Add(_pairItem);
            _menu.Items.Add(new ToolStripMenuItem("Settings", null, (_, _) => InvokeOnDispatcher(_onOpenSettings)));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(new ToolStripMenuItem("Exit Nexus", null, (_, _) => InvokeOnDispatcher(_onExit)));

            _notifyIcon = new NotifyIcon
            {
                Icon = _icon,
                Text = "Project Nexus — Stopped",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _notifyIcon.BalloonTipClicked += (_, _) => InvokeOnDispatcher(_onOpen);
            _notifyIcon.DoubleClick += (_, _) => InvokeOnDispatcher(_onOpen);
            IsAvailable = true;
        }
        catch
        {
            IsAvailable = false;
            Dispose();
        }
    }

    public void AttachExplorerRestartHook(Window window)
    {
        if (!IsAvailable || _disposed) return;
        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero) return;

        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        _hwndSource = HwndSource.FromHwnd(helper.Handle);
        _hwndSource?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg && _notifyIcon is not null && !_disposed)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Visible = true;
        }
        return IntPtr.Zero;
    }

    public void UpdateStatus(HostLifecycleState state, bool isTransitioning)
    {
        if (!IsAvailable || _disposed || _notifyIcon is null) return;

        var label = state switch
        {
            HostLifecycleState.Stopped => "Stopped",
            HostLifecycleState.Starting => "Starting...",
            HostLifecycleState.Running => "Running (LAN Active)",
            HostLifecycleState.PausedNoLan => "Paused — Waiting for LAN",
            HostLifecycleState.BindFailed => "Bind Failed",
            _ => state.ToString()
        };

        var tooltip = $"Project Nexus — {label}";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;

        if (_statusItem is not null) _statusItem.Text = $"Nexus — {label}";
        if (_toggleHostItem is not null)
        {
            var isRunning = state is HostLifecycleState.Running or HostLifecycleState.PausedNoLan;
            _toggleHostItem.Text = isRunning ? "Stop Host" : "Start Host";
            _toggleHostItem.Enabled = !isTransitioning && state != HostLifecycleState.Starting;
        }
        if (_pairItem is not null)
        {
            _pairItem.Enabled = state == HostLifecycleState.Running && !isTransitioning;
        }
    }

    public void ShowTrayBalloon(string title, string message)
    {
        if (!IsAvailable || _disposed || _notifyIcon is null) return;
        try
        {
            var safeTitle = string.IsNullOrWhiteSpace(title) ? "Project Nexus" : title;
            var safeMessage = string.IsNullOrWhiteSpace(message) ? "New notification" : message;
            _notifyIcon.ShowBalloonTip(3500, safeTitle, safeMessage, ToolTipIcon.Info);
        }
        catch { }
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/nexus.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using (streamInfo.Stream)
                {
                    return new Icon(streamInfo.Stream);
                }
            }
        }
        catch { }

        return SystemIcons.Application;
    }

    private void InvokeOnDispatcher(Action action)
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.BeginInvoke(action);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsAvailable = false;

        try { _hwndSource?.RemoveHook(WndProc); } catch { }
        _hwndSource = null;

        if (_notifyIcon is not null)
        {
            try { _notifyIcon.Visible = false; } catch { }
            try { _notifyIcon.Dispose(); } catch { }
            _notifyIcon = null;
        }

        try { _menu?.Dispose(); } catch { }
        _menu = null;
        try { _icon?.Dispose(); } catch { }
        _icon = null;
    }
}
