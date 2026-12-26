using System.Windows;
using System.Windows.Threading;
using Nexus.Desktop.Services;
using Nexus.Desktop.ViewModels;
using Nexus.Runtime;

namespace Nexus.Desktop;

public partial class App : System.Windows.Application
{
    private DesktopSingleInstance? _singleInstance;
    private MainViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private TrayIconService? _trayIconService;
    private WindowsToastNotificationService? _toastService;
    private ShutdownCoordinator? _shutdownCoordinator;
    private ThemeManager? _themeManager;

    protected override void OnStartup(StartupEventArgs e)
    {
        WindowsToastNotificationService.TrySetProcessAppUserModelId();
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        ExplorerShare? share;
        try { share = ExplorerShare.Parse(e.Args); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Send with Nexus");
            Shutdown(1);
            return;
        }

        if (!DesktopSingleInstance.TryAcquire("NexusDesktop", out _singleInstance, out _))
        {
            if (share != null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                try { Task.Run(() => share.ForwardAsync(DesktopSingleInstance.SharePipeName("NexusDesktop"), timeout.Token)).GetAwaiter().GetResult(); }
                catch (Exception) { System.Windows.MessageBox.Show("The running copy of Nexus could not receive these files. Exit it from the tray and reopen this version.", "Send with Nexus"); }
            }
            Shutdown(0);
            return;
        }

        var startMinimizedArg = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        var controller = new NexusHostRuntime(
            runClipboardOperation: operation =>
            {
                if (Dispatcher.HasShutdownStarted) return;
                Dispatcher.Invoke(operation, DispatcherPriority.Background);
            },
            clipboardRevision: () => WindowsClipboardAdapter.Revision);
        var dispatcher = new WpfUiDispatcher(Dispatcher);
        var settingsStore = new DesktopSettingsStore(controller.CurrentStatus.DataDir);
        var startupService = new WindowsStartupService();
        _themeManager = new ThemeManager(this);

        _mainViewModel = new MainViewModel(
            controller,
            dispatcher,
            confirmRevoke: deviceName => System.Windows.MessageBox.Show(
                $"Remove '{deviceName}'?\n\nThis will immediately disconnect the device and block future connections until re-paired via QR.",
                "Confirm Device Removal",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) == MessageBoxResult.Yes,
            settingsStore: settingsStore,
            startupService: startupService,
            requestExit: () => _ = PerformFullExitAsync(),
            themeManager: _themeManager);

        _themeManager.Initialize(_mainViewModel.ThemePreference);

        _trayIconService = new TrayIconService(
            Dispatcher,
            onOpen: RestoreMainWindow,
            onToggleHost: () =>
            {
                if (_mainViewModel is null) return;
                if (_mainViewModel.LifecycleState is HostLifecycleState.Running or HostLifecycleState.PausedNoLan)
                {
                    if (_mainViewModel.StopHostCommand.CanExecute(null))
                        _mainViewModel.StopHostCommand.Execute(null);
                }
                else
                {
                    if (_mainViewModel.StartHostCommand.CanExecute(null))
                        _mainViewModel.StartHostCommand.Execute(null);
                }
            },
            onPairDevice: () =>
            {
                RestoreMainWindow();
                if (_mainViewModel is null) return;
                _mainViewModel.SelectedSection = NavSection.Home;
                if (_mainViewModel.StartPairingCommand.CanExecute(null))
                {
                    _mainViewModel.StartPairingCommand.Execute(null);
                }
            },
            onOpenSettings: () =>
            {
                RestoreMainWindow();
                if (_mainViewModel is not null)
                {
                    _mainViewModel.SelectedSection = NavSection.Settings;
                }
            },
            onExit: () => _ = PerformFullExitAsync());

        _shutdownCoordinator = new ShutdownCoordinator(
            shutdownRuntimeAsync: async () =>
            {
                if (_mainViewModel is not null)
                {
                    await _mainViewModel.DisposeAsync();
                }
            },
            disposeUiAndOwnership: () =>
            {
                _themeManager?.Dispose();
                _themeManager = null;
                _toastService?.Dispose();
                _toastService = null;
                _trayIconService?.Dispose();
                _trayIconService = null;
                _singleInstance?.Dispose();
                _singleInstance = null;
            });

        _mainViewModel.TrayStateUpdated += (state, transitioning) =>
        {
            _trayIconService?.UpdateStatus(state, transitioning);
        };
        _trayIconService.UpdateStatus(_mainViewModel.LifecycleState, _mainViewModel.IsTransitioning);

        _mainWindow = new MainWindow(
            _mainViewModel,
            canHideToTray: () => _trayIconService?.IsAvailable == true,
            showTrayNotice: (title, msg) =>
            {
                if (_toastService is not null) _toastService.ShowLocalNotice(title, msg);
                else _trayIconService?.ShowTrayBalloon(title, msg);
            },
            onFullExitRequested: PerformFullExitAsync);
        _toastService = new WindowsToastNotificationService(
            Dispatcher,
            onOpenNotifications: () =>
            {
                RestoreMainWindow();
                if (_mainViewModel is not null)
                {
                    _mainViewModel.SelectedSection = NavSection.Messages;
                }
            },
            onDismissNotification: id => _mainViewModel?.DismissNotificationCommand.Execute(id),
            fallbackShowNotice: (title, msg) => _trayIconService?.ShowTrayBalloon(title, msg),
            onReplyNotification: (id, text) => _mainViewModel?.ReplyToNotificationFromToast(id, text),
            onOpenFiles: () =>
            {
                RestoreMainWindow();
                if (_mainViewModel is not null)
                {
                    _mainViewModel.SelectedSection = NavSection.Files;
                }
            });
        _toastService.Initialize();
        _mainViewModel.SetNotificationNoticeAction((title, msg) => _trayIconService?.ShowTrayBalloon(title, msg));
        _mainViewModel.SetWindowsToastService(_toastService);
        MainWindow = _mainWindow;

        _mainWindow.SourceInitialized += (_, _) =>
        {
            _trayIconService?.AttachExplorerRestartHook(_mainWindow);
            _themeManager?.ApplyWindowChromeAttributes(_mainWindow);
        };
        _singleInstance?.StartActivationListener(() => dispatcher.Invoke(RestoreMainWindow));

        _singleInstance?.StartShareListener("NexusDesktop", request => dispatcher.Invoke(() => ShowShare(request)));

        SessionEnding += (_, _) => _shutdownCoordinator?.ExecuteForSessionEnding();

        var hideOnLaunch = (startMinimizedArg || _mainViewModel.StartMinimized) && _trayIconService.IsAvailable;
        var playColdIntro = share == null && !hideOnLaunch;
        var hostStartScheduled = false;

        void ScheduleAutoStartHost()
        {
            if (hostStartScheduled) return;
            hostStartScheduled = true;
            if (_mainViewModel.AutoStartHostOnLaunch && _mainViewModel.StartHostCommand.CanExecute(null))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (_shutdownCoordinator?.IsShuttingDown == true) return;
                    if (_mainViewModel.AutoStartHostOnLaunch && _mainViewModel.StartHostCommand.CanExecute(null))
                    {
                        _mainViewModel.StartHostCommand.Execute(null);
                    }
                });
            }
        }

        if (playColdIntro)
        {
            // Prepare the opaque overlay BEFORE Show() so Home can never flash.
            _mainWindow.PrepareSignatureStartupAnimation();
            _mainWindow.SignatureStartupFirstFrameRendered += (_, _) => ScheduleAutoStartHost();
            _mainWindow.SignatureStartupFinished += (_, _) => ScheduleAutoStartHost();
        }

        if (share != null || !hideOnLaunch)
        {
            _mainWindow.Show();
            if (playColdIntro)
            {
                _mainWindow.StartSignatureStartupAnimation();
            }
        }
        else if (_mainViewModel.TryMarkFirstTrayNotice())
        {
            _toastService.ShowLocalNotice("Nexus", "Nexus started in the system tray.", tagKey: "tray_startup");
        }

        if (share != null) ShowShare(share);

        if (!playColdIntro)
        {
            ScheduleAutoStartHost();
        }
    }

    private void ShowShare(ExplorerShare request)
    {
        if (_mainWindow == null || _mainViewModel == null) return;
        RestoreMainWindow();
        var pending = Windows.OfType<ShareWindow>().ToList();
        var existing = pending.FirstOrDefault(w => w.Request.Paths.SequenceEqual(request.Paths, StringComparer.OrdinalIgnoreCase));
        if (existing != null) { existing.Activate(); return; }
        var recent = pending.LastOrDefault(w => DateTime.UtcNow - w.OpenedUtc < TimeSpan.FromSeconds(2));
        if (recent != null)
        {
            recent.AddPaths(request.Paths);
            recent.Activate();
            return;
        }
        if (pending.Count >= 8) { System.Windows.MessageBox.Show("Finish an open share before adding more files.", "Send with Nexus"); return; }
        new ShareWindow(_mainViewModel, request) { Owner = _mainWindow }.Show();
    }

    private void RestoreMainWindow()
    {
        if (_shutdownCoordinator?.IsShuttingDown == true) return;
        _mainWindow?.RestoreFromTray();
    }

    private async Task PerformFullExitAsync()
    {
        if (_shutdownCoordinator is null)
        {
            Shutdown(0);
            return;
        }
        _mainWindow?.PrepareForExplicitExit();
        await _shutdownCoordinator.ExecuteAsync();
        Shutdown(0);
    }

    private sealed class WpfUiDispatcher : IUiDispatcher
    {
        private readonly Dispatcher _dispatcher;

        public WpfUiDispatcher(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
        }

        public void Post(Action action) => _dispatcher.BeginInvoke(action);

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
