using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Host.Clipboard;
using Nexus.Host.Notifications;
using Nexus.Host.Pairing;
using Nexus.Host.Telemetry;
using Nexus.Host.Transfers;
using Nexus.Runtime;
using Nexus.Runtime.Controls;
using Nexus.Runtime.CrossControl;
using Nexus.Runtime.FindPhone;
using Nexus.Runtime.Media;
using Nexus.Runtime.PcDisplay;
using Nexus.Runtime.PhoneStorage;
using Nexus.Runtime.Remote;
using Nexus.Runtime.ScreenMirror;

namespace Nexus.Desktop.ViewModels;

public sealed partial class MainViewModel : BaseViewModel, IAsyncDisposable
{
    public const int MaxDiagnosticLogs = 250;

    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly DesktopSettingsStore _settingsStore;
    private readonly FeatureCapabilityRegistry _capabilityRegistry = new();
    private ToolsWorkspaceKind _activeToolsWorkspace = ToolsWorkspaceKind.None;
    private readonly Action? _requestExit;
    private WindowsToastNotificationService? _toastService;
    private readonly System.Threading.Timer _countdownTimer;
    private DesktopSettings _desktopSettings;

    private NavSection _selectedSection = NavSection.Home;
    private FilesTab _selectedFilesTab = FilesTab.Transfers;
    private WorkspaceSection _selectedWorkspaceSection = WorkspaceSection.Continuity;
    private HostLifecycleState _lifecycleState = HostLifecycleState.Stopped;
    private bool _isTransitioning;
    private string _hostDeviceId = string.Empty;
    private string _hostName = Environment.MachineName;
    private string _tlsFingerprint = string.Empty;
    private string _dataDir = string.Empty;
    private int _port = 5443;
    private string _portInput = "5443";
    private string _boundEndpointsText = "(Stopped)";
    private string _discoveryStatusText = "Inactive";
    private string _securityStatusText = "Inactive (Host Stopped)";
    private string? _lastError;
    private bool _disposed;

    public MainViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        Func<string, bool>? confirmRevoke = null,
        Func<string, BitmapImage?>? qrRenderer = null,
        DesktopSettingsStore? settingsStore = null,
        IStartupRegistrationService? startupService = null,
        Action? requestExit = null,
        ThemeManager? themeManager = null,
        VirtualCameraService? virtualCameraService = null)
    {
        _controller = controller;
        _dispatcher = dispatcher;
        _settingsStore = settingsStore ?? new DesktopSettingsStore(controller.CurrentStatus.DataDir);
        _requestExit = requestExit;

        var (loadedSettings, settingsWarning) = _settingsStore.Load();
        _desktopSettings = loadedSettings;

        Settings = new SettingsViewModel(
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            startupService: startupService,
            themeManager: themeManager,
            initialNotice: settingsWarning,
            onReducedMotionChanged: SyncMediaProgressTimer);
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        Settings.TroubleshootingRequested += OnSettingsTroubleshootingRequested;

        DevicesVm = new DevicesViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            capabilityRegistry: _capabilityRegistry,
            confirmRevoke: confirmRevoke ?? (_ => true),
            qrRenderer: qrRenderer ?? (json => QrBitmapRenderer.RenderInMemory(json)),
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            getLifecycleState: () => _lifecycleState,
            getIsTransitioning: () => _isTransitioning,
            startHostAsync: StartHostAsync,
            navigateToSection: section => SelectedSection = section,
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError),
            raiseCommandStates: RaiseCommandStates,
            refreshAudioBridgeCanExecute: RefreshAudioBridgeCanExecute,
            setIsTransitioning: v => _isTransitioning = v);
        DevicesVm.PropertyChanged += OnDevicesPropertyChanged;
        DevicesVm.SelectedDeviceChanged += OnDevicesSelectedDeviceChanged;
        DevicesVm.DevicesRefreshed += OnDevicesRefreshed;
        DevicesVm.TelemetryChanged += OnDevicesTelemetryChanged;
        DevicesVm.DeviceRevoked += OnDeviceRevoked;

        ScreenShareVm = new ScreenShareViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            devices: DevicesVm,
            onOpenWorkspace: () =>
            {
                SelectedSection = NavSection.Tools;
                _activeToolsWorkspace = ToolsWorkspaceKind.ScreenMirror;
                RaiseWebcamNavigationChanged();
            },
            onOpenFullscreen: () =>
            {
                var win = new Nexus.Desktop.Views.ScreenMirrorFullscreenWindow(this)
                {
                    Owner = System.Windows.Application.Current?.MainWindow
                };
                win.Show();
            },
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError));
        ScreenShareVm.PropertyChanged += OnScreenSharePropertyChanged;

        PcDisplayVm = new PcDisplayViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            devices: DevicesVm,
            onOpenWorkspace: () =>
            {
                SelectedSection = NavSection.Tools;
                _activeToolsWorkspace = ToolsWorkspaceKind.PcDisplay;
                RaiseWebcamNavigationChanged();
            },
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError));
        PcDisplayVm.PropertyChanged += OnPcDisplayPropertyChanged;

        PcRemoteVm = new PcRemoteViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            devices: DevicesVm,
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            onOpenWorkspace: () =>
            {
                SelectedSection = NavSection.Tools;
                _activeToolsWorkspace = ToolsWorkspaceKind.PcRemote;
                RaiseWebcamNavigationChanged();
            });
        PcRemoteVm.PropertyChanged += OnPcRemotePropertyChanged;
        PcRemoteVm.PcFindAttentionRequested += OnPcFindAttentionRequested;

        AudioBridgeVm = new AudioBridgeViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            devices: DevicesVm);
        AudioBridgeVm.PropertyChanged += OnAudioBridgePropertyChanged;

        WebcamVm = new WebcamViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            devices: DevicesVm,
            virtualCameraService: virtualCameraService,
            onOpenWorkspace: () =>
            {
                SelectedSection = NavSection.Tools;
                _activeToolsWorkspace = ToolsWorkspaceKind.Webcam;
                RaiseWebcamNavigationChanged();
            },
            onCloseWorkspace: () =>
            {
                _activeToolsWorkspace = ToolsWorkspaceKind.None;
                RaiseWebcamNavigationChanged();
            },
            onOpenFullscreen: () =>
            {
                var win = new Nexus.Desktop.Views.WebcamFullscreenWindow(this)
                {
                    Owner = System.Windows.Application.Current?.MainWindow
                };
                win.Show();
            },
            onOpenManager: () =>
            {
                var win = new Nexus.Desktop.Views.WebcamWindow(this)
                {
                    Owner = System.Windows.Application.Current?.MainWindow
                };
                win.Show();
            },
            onOpenTroubleshooting: () =>
            {
                IsTroubleshootingExpanded = true;
                var win = new Nexus.Desktop.Views.TroubleshootingWindow(this)
                {
                    Owner = System.Windows.Application.Current?.MainWindow
                };
                win.Show();
            },
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError),
            isWebcamWorkspaceActive: () => _activeToolsWorkspace == ToolsWorkspaceKind.Webcam,
            getLifecycleState: () => _lifecycleState);
        WebcamVm.PropertyChanged += OnWebcamPropertyChanged;

        Media = new MediaViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            settings: Settings,
            capabilityRegistry: _capabilityRegistry,
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            getSelectedDevice: () => DevicesVm.SelectedDevice,
            getHasPairedDevices: () => DevicesVm.HasPairedDevices,
            getIsHomeSelected: () => IsHomeSelected,
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError));
        Media.PropertyChanged += OnMediaPropertyChanged;

        Calls = new CallsViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            getSelectedDevice: () => DevicesVm.SelectedDevice,
            getCallsCapability: () => _capabilityRegistry.Resolve(FeatureCapabilityId.PhoneCalls, DevicesVm.HasPairedDevices, DevicesVm.SelectedDeviceIsOnline));
        Calls.PropertyChanged += OnCallsPropertyChanged;
        Calls.CallsPopupStateChanged += OnCallsPopupStateChanged;

        Clipboard = new ClipboardViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            getSelectedDevice: () => DevicesVm.SelectedDevice,
            getDevices: () => DevicesVm.Devices,
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError));
        Clipboard.PropertyChanged += OnClipboardPropertyChanged;

        MessagesVm = new MessagesViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            devices: DevicesVm,
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            getNotificationsCapability: () => _capabilityRegistry.Resolve(FeatureCapabilityId.NotificationMirroring, DevicesVm.HasPairedDevices, DevicesVm.SelectedDeviceIsOnline),
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError));
        MessagesVm.PropertyChanged += OnMessagesPropertyChanged;

        Files = new FilesViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            clipboard: Clipboard,
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            getSelectedDevice: () => DevicesVm.SelectedDevice,
            getDevices: () => DevicesVm.Devices,
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError),
            onAutoAcceptChanged: SyncAutoAcceptToController,
            getToastService: () => _toastService,
            getViewerDataContext: () => this);
        Files.PropertyChanged += OnFilesPropertyChanged;

        WorkspaceVm = new WorkspaceViewModel(
            controller: _controller,
            devices: DevicesVm,
            clipboard: Clipboard,
            files: Files,
            messages: MessagesVm,
            media: Media,
            getSettings: () => _desktopSettings,
            updateSettings: updated =>
            {
                _desktopSettings = updated;
                _settingsStore.Save(_desktopSettings);
            },
            navigateToSection: section => SelectedSection = section,
            selectFilesTab: tab => SelectedFilesTab = tab,
            showHomeFeedback: (msg, isError) => ShowHomeFeedback(msg, isError));
        WorkspaceVm.PropertyChanged += OnWorkspacePropertyChanged;

        CrossControlVm = new CrossControlViewModel(
            controller: _controller,
            dispatcher: _dispatcher,
            devices: DevicesVm,
            onOpenSettings: () => SelectedSection = NavSection.Tools,
            onStateRefreshed: RefreshMirrorControl);
        CrossControlVm.PropertyChanged += OnCrossControlPropertyChanged;

        StartHostCommand = new AsyncRelayCommand(StartHostAsync, () => !_isTransitioning && _lifecycleState is HostLifecycleState.Stopped or HostLifecycleState.BindFailed);
        StopHostCommand = new AsyncRelayCommand(StopHostAsync, () => !_isTransitioning && _lifecycleState is not HostLifecycleState.Stopped);
        ExitNexusCommand = new RelayCommand(() => _requestExit?.Invoke());
        OpenDevicesCommand = new RelayCommand(() =>
        {
            SelectedSettingsCategory = SettingsCategory.Devices;
            SelectedSection = NavSection.Settings;
        });
        OpenSettingsCommand = new RelayCommand(() => SelectedSection = NavSection.Settings);
        OpenFilesCommand = new RelayCommand(() => SelectedSection = NavSection.Files);
        OpenClipboardCommand = new RelayCommand(() => SelectedSection = NavSection.Clipboard);
        OpenNotificationsCommand = new RelayCommand(() => SelectedSection = NavSection.Messages);
        OpenMessagesCommand = new RelayCommand(() => SelectedSection = NavSection.Messages);
        OpenCallsCommand = new RelayCommand(() => SelectedSection = NavSection.Calls);
        OpenToolsCommand = new RelayCommand(() => SelectedSection = NavSection.Tools);
        OpenWorkspaceCommand = new RelayCommand(() => SelectedSection = NavSection.Workspace);
        OpenDiagnosticsCommand = new RelayCommand(() =>
        {
            SelectedSettingsCategory = SettingsCategory.AboutNexus;
            IsTroubleshootingExpanded = true;
            TroubleshootingRequested?.Invoke();
            SelectedSection = NavSection.Settings;
        });
        OpenPhoneStorageFromHealthCommand = new RelayCommand(() =>
        {
            SelectedSection = NavSection.Files;
            SelectedFilesTab = FilesTab.PhoneStorage;
        });
        QuickSendFilesHomeCommand = new RelayCommand(QuickSendFilesHome, () => _selectedDevice is { IsAuthenticatedOnline: true });
        DismissHomeFeedbackCommand = new RelayCommand(() => { HomeFeedbackMessage = null; HomeFeedbackIsError = false; });
        OpenTroubleshootingCommand = new RelayCommand(() =>
        {
            IsTroubleshootingExpanded = false;
            TroubleshootingRequested?.Invoke();
        });
        TroubleshootDeviceCommand = new RelayCommand<DeviceViewItem>(d =>
        {
            if (d is not null) SelectedDevice = d;
            IsTroubleshootingExpanded = false;
            TroubleshootingRequested?.Invoke();
        });
        CopyDiagnosticReportCommand = new RelayCommand(() =>
        {
            var report = BuildSanitizedDiagnosticReport();
            try
            {
                System.Windows.Clipboard.SetText(report);
                DiagnosticReportNotice = "Diagnostic report copied to clipboard.";
            }
            catch
            {
                DiagnosticReportNotice = "Could not access clipboard. Try again.";
            }
        });
        CloseToolsWorkspaceCommand = new RelayCommand(() =>
        {
            StopMirrorControl();
            if (_activeToolsWorkspace == ToolsWorkspaceKind.Webcam)
            {
                SetWebcamPreviewActive(false);
            }
            _activeToolsWorkspace = ToolsWorkspaceKind.None;
            RaiseWebcamNavigationChanged();
        });
        ManageDeviceCommand = new RelayCommand<DeviceViewItem>(d =>
        {
            if (d is not null) SelectedDevice = d;
            IsDevicePreferencesExpanded = true;
        });
        CopyTextCommand = new RelayCommand<string>(text =>
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            try { System.Windows.Clipboard.SetText(text); } catch { /* clipboard busy */ }
        });

        _controller.StatusChanged += OnStatusChanged;
        _controller.LogEmitted += OnLogEmitted;

        _countdownTimer = new System.Threading.Timer(_ => UpdateCountdownTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        ApplyStatus(_controller.CurrentStatus);
        RefreshDevices();
        RefreshDeviceTelemetryPresentation();
        RefreshMediaPresentation();
        RefreshDeviceControlsPresentation();
        RefreshFindPhonePresentation();
        RefreshCallsPresentation();
        RefreshPcRemotePresentation();
        RefreshCrossControlPresentation();
        RefreshTransferQueueAndHistory();
        RefreshFolderSyncPairs();
        RefreshWorkspaceAll();
        LoadStorageAccess();
    }

    public DevicesViewModel DevicesVm { get; }
    public ObservableCollection<DeviceViewItem> Devices => DevicesVm.Devices;
    public ObservableCollection<DeviceViewItem> ActiveDevices => DevicesVm.ActiveDevices;
    public ObservableCollection<string> DiagnosticLogs { get; } = [];
    public FilesViewModel Files { get; }
    public ObservableCollection<FileTransferViewItem> ActiveHomeTransfers => Files.ActiveHomeTransfers;
    public ObservableCollection<TransferHistoryViewItem> TransferHistory => Files.TransferHistory;
    public ObservableCollection<TransferHistoryViewItem> RecentHomeTransfers => Files.RecentHomeTransfers;
    public MessagesViewModel MessagesVm { get; }
    public ObservableCollection<NotificationItemView> Notifications => MessagesVm.Notifications;
    public ObservableCollection<NotificationAppGroupView> NotificationGroups => MessagesVm.NotificationGroups;
    public ObservableCollection<NotificationAppGroupView> FilteredNotificationGroups => MessagesVm.FilteredNotificationGroups;
    public ObservableCollection<MessageTreeNodeView> MessageTreeRoots => MessagesVm.MessageTreeRoots;
    public ObservableCollection<MessageTreeNodeView> MessageTreeNodes => MessagesVm.MessageTreeNodes;
    public MediaViewModel Media { get; }
    public ObservableCollection<MediaSessionChoiceView> ActiveMediaSessions => Media.ActiveMediaSessions;
    public SettingsViewModel Settings { get; }
    public ObservableCollection<SettingsSearchItem> SettingsSearchResults => Settings.SettingsSearchResults;
    public ObservableCollection<FolderSyncPairView> FolderSyncPairs => Files.FolderSyncPairs;
    public WorkspaceViewModel WorkspaceVm { get; }
    public ObservableCollection<SharedWorkspaceItemView> SharedWorkspaceItems => WorkspaceVm.SharedWorkspaceItems;
    public ObservableCollection<AutomationRuleView> AutomationRules => WorkspaceVm.AutomationRules;

    public AsyncRelayCommand StartHostCommand { get; }
    public AsyncRelayCommand StopHostCommand { get; }
    public RelayCommand StartPairingCommand => DevicesVm.StartPairingCommand;
    public RelayCommand CancelPairingCommand => DevicesVm.CancelPairingCommand;
    public RelayCommand<DeviceViewItem> RevokeDeviceCommand => DevicesVm.RevokeDeviceCommand;
    public RelayCommand SendPingCommand => DevicesVm.SendPingCommand;
    public RelayCommand OpenPhoneControlsCommand => DevicesVm.OpenPhoneControlsCommand;
    public RelayCommand TogglePhoneTorchCommand => DevicesVm.TogglePhoneTorchCommand;
    public RelayCommand CyclePhoneRingModeCommand => DevicesVm.CyclePhoneRingModeCommand;
    public AudioBridgeViewModel AudioBridgeVm { get; }
    public event Action? PcFindAttentionRequested;
    public ClipboardViewModel Clipboard { get; }
    public RelayCommand SendClipboardCommand => Clipboard.SendClipboardCommand;
    public RelayCommand<string> MarkNotificationReadCommand => MessagesVm.MarkNotificationReadCommand;
    public RelayCommand<string> OpenNotificationDetailCommand => MessagesVm.OpenNotificationDetailCommand;
    public RelayCommand CloseNotificationDetailCommand => MessagesVm.CloseNotificationDetailCommand;
    public RelayCommand<string> ToggleExpandNotificationCommand => MessagesVm.ToggleExpandNotificationCommand;
    public RelayCommand<string> ToggleNotificationReplyCommand => MessagesVm.ToggleNotificationReplyCommand;
    public RelayCommand<string> SendNotificationReplyCommand => MessagesVm.SendNotificationReplyCommand;
    public RelayCommand<string> CancelNotificationReplyCommand => MessagesVm.CancelNotificationReplyCommand;
    public RelayCommand<string> DismissNotificationCommand => MessagesVm.DismissNotificationCommand;
    public RelayCommand DismissAllNotificationsCommand => MessagesVm.DismissAllNotificationsCommand;
    public RelayCommand RefreshNotificationsSnapshotCommand => MessagesVm.RefreshNotificationsSnapshotCommand;
    public RelayCommand ClearNotificationSearchCommand => MessagesVm.ClearNotificationSearchCommand;
    public RelayCommand<string> SelectMessageTreeNodeCommand => MessagesVm.SelectMessageTreeNodeCommand;
    public RelayCommand<string> ToggleMessageTreeExpandCommand => MessagesVm.ToggleMessageTreeExpandCommand;
    public RelayCommand ClearClipboardHistoryCommand => Clipboard.ClearClipboardHistoryCommand;
    public RelayCommand PhoneStorageUpCommand => Files.PhoneStorageUpCommand;
    public RelayCommand<PhoneStorageItemView> PhoneStorageOpenItemCommand => Files.PhoneStorageOpenItemCommand;
    public RelayCommand PhoneStorageCopySelectedCommand => Files.PhoneStorageCopySelectedCommand;
    public RelayCommand PhoneGalleryLoadMoreCommand => Files.PhoneGalleryLoadMoreCommand;
    public RelayCommand<string> PhoneGallerySelectCollectionCommand => Files.PhoneGallerySelectCollectionCommand;
    public RelayCommand PhoneGalleryClearSelectionCommand => Files.PhoneGalleryClearSelectionCommand;
    public RelayCommand<PhoneGalleryItemView> PhoneGalleryOpenViewerCommand => Files.PhoneGalleryOpenViewerCommand;
    public RelayCommand<PhoneGalleryItemView> PhoneGalleryRequestThumbnailCommand => Files.PhoneGalleryRequestThumbnailCommand;
    public RelayCommand PhoneGalleryPreviousViewerItemCommand => Files.PhoneGalleryPreviousViewerItemCommand;
    public RelayCommand PhoneGalleryNextViewerItemCommand => Files.PhoneGalleryNextViewerItemCommand;
    public RelayCommand PhoneGalleryCloseViewerCommand => Files.PhoneGalleryCloseViewerCommand;
    public RelayCommand SendSelectedFileCommand => Files.SendSelectedFileCommand;

    public RelayCommand ClearTransferHistoryCommand => Files.ClearTransferHistoryCommand;
    public RelayCommand ExitNexusCommand { get; }
    public RelayCommand ConfirmCloseToTrayPromptCommand => Settings.ConfirmCloseToTrayPromptCommand;
    public RelayCommand OpenDevicesCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenFilesCommand { get; }
    public RelayCommand OpenClipboardCommand { get; }
    public RelayCommand OpenNotificationsCommand { get; }
    public RelayCommand OpenMessagesCommand { get; }
    public RelayCommand OpenCallsCommand { get; }
    public RelayCommand OpenToolsCommand { get; }
    public RelayCommand OpenWorkspaceCommand { get; }
    public RelayCommand OpenDiagnosticsCommand { get; }
    public RelayCommand OpenPhoneStorageFromHealthCommand { get; }
    public CallsViewModel Calls { get; }
    public RelayCommand QuickSendFilesHomeCommand { get; }
    public RelayCommand DismissHomeFeedbackCommand { get; }
    public RelayCommand<SettingsSearchItem> SelectSettingsSearchItemCommand => Settings.SelectSettingsSearchItemCommand;
    public RelayCommand OpenTroubleshootingCommand { get; }
    public RelayCommand<DeviceViewItem> TroubleshootDeviceCommand { get; }
    public RelayCommand CopyDiagnosticReportCommand { get; }
    public WebcamViewModel WebcamVm { get; }
    public CrossControlViewModel CrossControlVm { get; }

    private void OnCrossControlPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    // ---- Temporary forwarding properties for CrossControlViewModel (Phase 12B) ----
    private void RefreshCrossControlPresentation() => CrossControlVm.RefreshCrossControlPresentation();
    public RelayCommand CloseToolsWorkspaceCommand { get; }
    public ScreenShareViewModel ScreenShareVm { get; }
    public RelayCommand OpenScreenMirrorWorkspaceCommand => ScreenShareVm.OpenScreenMirrorWorkspaceCommand;
    public PcDisplayViewModel PcDisplayVm { get; }
    public RelayCommand OpenPcDisplayWorkspaceCommand => PcDisplayVm.OpenPcDisplayWorkspaceCommand;
    public PcRemoteViewModel PcRemoteVm { get; }
    public RelayCommand OpenPcRemoteWorkspaceCommand => PcRemoteVm.OpenPcRemoteWorkspaceCommand;

    public bool ShowToolsList => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.None;
    public bool ShowWebcamWorkspace => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.Webcam;
    public bool ShowScreenMirrorWorkspace => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.ScreenMirror;
    public bool ShowPcDisplayWorkspace => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.PcDisplay;
    public bool ShowPcRemoteWorkspace => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.PcRemote;

    private void OnScreenSharePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    // ---- Temporary forwarding properties for ScreenShareViewModel (Phase 8) ----
    public WriteableBitmap? ScreenMirrorPreviewImage => ScreenShareVm.ScreenMirrorPreviewImage;
    public string? MirrorControlId => ScreenShareVm.MirrorControlId;
    public bool IsMirrorControlled => ScreenShareVm.IsMirrorControlled;
    private void RefreshMirrorControl() => ScreenShareVm.RefreshMirrorControl();
    public void ToggleMirrorControl() => ScreenShareVm.ToggleMirrorControl();
    public void StopMirrorControl() => ScreenShareVm.StopMirrorControl();
    public bool SendMirrorInput(MirrorInput input) => ScreenShareVm.SendMirrorInput(input);

    private void OnPcDisplayPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    // ---- Temporary forwarding properties for PcDisplayViewModel (Phase 10A) ----

    private void OnPcRemotePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    private void OnPcFindAttentionRequested() => PcFindAttentionRequested?.Invoke();

    // ---- Temporary forwarding properties for PcRemoteViewModel (Phase 10B) ----
    public bool PcRemoteEnabledForSelectedDevice { get => PcRemoteVm.PcRemoteEnabledForSelectedDevice; set => PcRemoteVm.PcRemoteEnabledForSelectedDevice = value; }
    public bool PcRemotePowerActionsEnabledForSelectedDevice { get => PcRemoteVm.PcRemotePowerActionsEnabledForSelectedDevice; set => PcRemoteVm.PcRemotePowerActionsEnabledForSelectedDevice = value; }
    private void RefreshPcRemotePresentation() => PcRemoteVm.RefreshPcRemotePresentation();

    private void OnWebcamPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    // ---- Temporary forwarding properties for WebcamViewModel (Phase 9) ----
    public bool CanStartWebcamFromWindows => WebcamVm.CanStartWebcamFromWindows;
    public void SetWebcamPreviewActive(bool active) => WebcamVm.SetWebcamPreviewActive(active);
    public bool HasWebcamError => WebcamVm.HasWebcamError;
    public string WebcamActiveErrorText => WebcamVm.WebcamActiveErrorText;
    public bool HasVirtualCameraSetupNotice => WebcamVm.HasVirtualCameraSetupNotice;
    public bool IsVirtualCameraComponentMissing => WebcamVm.IsVirtualCameraComponentMissing;
    public string WebcamTileStateLabel => WebcamVm.WebcamTileStateLabel;

    private void RaiseWebcamNavigationChanged()
    {
        OnPropertyChanged(nameof(ShowToolsList));
        OnPropertyChanged(nameof(ShowWebcamWorkspace));
        OnPropertyChanged(nameof(ShowScreenMirrorWorkspace));
        OnPropertyChanged(nameof(ShowPcDisplayWorkspace));
        OnPropertyChanged(nameof(ShowPcRemoteWorkspace));
    }


    public RelayCommand<DeviceViewItem> ManageDeviceCommand { get; }
    public RelayCommand<string> CopyTextCommand { get; }

    public event Action<HostLifecycleState, bool>? TrayStateUpdated;
    public event Action? TroubleshootingRequested;

    public bool IsTransitioning => _isTransitioning;

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    private void OnSettingsTroubleshootingRequested() => TroubleshootingRequested?.Invoke();

    // ---- Temporary forwarding properties for SettingsViewModel (Phase 2) ----
    public bool StartWithWindows { get => Settings.StartWithWindows; set => Settings.StartWithWindows = value; }
    public bool StartMinimized { get => Settings.StartMinimized; set => Settings.StartMinimized = value; }
    public bool AutoStartHostOnLaunch { get => Settings.AutoStartHostOnLaunch; set => Settings.AutoStartHostOnLaunch = value; }
    public bool MinimizeToTray { get => Settings.MinimizeToTray; set => Settings.MinimizeToTray = value; }
    public bool CloseToTray { get => Settings.CloseToTray; set => Settings.CloseToTray = value; }
    public bool HasSeenTrayNotice => Settings.HasSeenTrayNotice;
    public bool IsCloseToTrayPromptVisible => Settings.IsCloseToTrayPromptVisible;
    public bool DontShowCloseToTrayPromptAgain { get => Settings.DontShowCloseToTrayPromptAgain; set => Settings.DontShowCloseToTrayPromptAgain = value; }
    public void SetHideToTrayAction(Action hideToTrayAction) => Settings.SetHideToTrayAction(hideToTrayAction);
    public void ShowCloseToTrayPrompt() => Settings.ShowCloseToTrayPrompt();
    public bool TryMarkFirstTrayNotice() => Settings.TryMarkFirstTrayNotice();

    public NavSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                OnPropertyChanged(nameof(CurrentPageTitle));
                OnPropertyChanged(nameof(IsHomeSelected));
                OnPropertyChanged(nameof(IsMessagesSelected));
                OnPropertyChanged(nameof(IsCallsSelected));
                OnPropertyChanged(nameof(IsFilesSelected));
                OnPropertyChanged(nameof(IsClipboardSelected));
                OnPropertyChanged(nameof(IsToolsSelected));
                if (_selectedSection != NavSection.Tools && _activeToolsWorkspace != ToolsWorkspaceKind.None)
                {
                    if (_activeToolsWorkspace == ToolsWorkspaceKind.Webcam)
                    {
                        SetWebcamPreviewActive(false);
                    }
                    _activeToolsWorkspace = ToolsWorkspaceKind.None;
                }
                OnPropertyChanged(nameof(ShowToolsList));
                OnPropertyChanged(nameof(ShowWebcamWorkspace));
                OnPropertyChanged(nameof(ShowScreenMirrorWorkspace));
                OnPropertyChanged(nameof(ShowPcDisplayWorkspace));
                OnPropertyChanged(nameof(ShowPcRemoteWorkspace));
                OnPropertyChanged(nameof(IsWorkspaceSelected));
                OnPropertyChanged(nameof(IsSettingsSelected));
                SyncMediaProgressTimer();
            }
        }
    }

    public string CurrentPageTitle => _selectedSection switch
    {
        NavSection.Home => "Home",
        NavSection.Messages => "Messages",
        NavSection.Calls => "Calls",
        NavSection.Files => "Files",
        NavSection.Clipboard => "Clipboard",
        NavSection.Tools => "Tools",
        NavSection.Workspace => "Workspace",
        NavSection.Settings => "Settings",
        _ => "Home"
    };

    public bool IsHomeSelected { get => _selectedSection == NavSection.Home; set { if (value) SelectedSection = NavSection.Home; } }
    public bool IsMessagesSelected { get => _selectedSection == NavSection.Messages; set { if (value) SelectedSection = NavSection.Messages; } }
    public bool IsCallsSelected { get => _selectedSection == NavSection.Calls; set { if (value) SelectedSection = NavSection.Calls; } }
    public bool IsFilesSelected { get => _selectedSection == NavSection.Files; set { if (value) SelectedSection = NavSection.Files; } }
    public bool IsClipboardSelected { get => _selectedSection == NavSection.Clipboard; set { if (value) SelectedSection = NavSection.Clipboard; } }
    public bool IsToolsSelected { get => _selectedSection == NavSection.Tools; set { if (value) SelectedSection = NavSection.Tools; } }
    public bool IsWorkspaceSelected { get => _selectedSection == NavSection.Workspace; set { if (value) SelectedSection = NavSection.Workspace; } }
    public bool IsSettingsSelected { get => _selectedSection == NavSection.Settings; set { if (value) SelectedSection = NavSection.Settings; } }

    public SettingsCategory SelectedSettingsCategory { get => Settings.SelectedSettingsCategory; set => Settings.SelectedSettingsCategory = value; }
    public bool IsSettingsDevicesSelected { get => Settings.IsSettingsDevicesSelected; set => Settings.IsSettingsDevicesSelected = value; }
    public bool IsSettingsAboutSelected { get => Settings.IsSettingsAboutSelected; set => Settings.IsSettingsAboutSelected = value; }
    public string? DiagnosticReportNotice { get => Settings.DiagnosticReportNotice; private set => Settings.DiagnosticReportNotice = value; }
    public bool IsTroubleshootingExpanded { get => Settings.IsTroubleshootingExpanded; set => Settings.IsTroubleshootingExpanded = value; }

    public string BuildSanitizedDiagnosticReport()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("Nexus Diagnostic Report");
        sb.AppendLine($"Version: {AppVersionDisplay}");
        sb.AppendLine($"Generated (UTC): {DateTime.UtcNow:O}");
        sb.AppendLine($"Connection availability: {HostStatusDisplay} ({LifecycleState})");
        sb.AppendLine($"Selected device: {SelectedDeviceDisplayName}");
        sb.AppendLine($"Selected device status: {(SelectedDevice is null ? "None" : SelectedDevice.FriendlyStatus)}");
        sb.AppendLine($"Listener port: {PortInput}");
        sb.AppendLine($"Local discovery: {DiscoveryStatusText}");
        sb.AppendLine($"Network endpoints: {BoundEndpointsText}");
        sb.AppendLine($"TLS security: {SecurityStatusText}");
        sb.AppendLine($"Certificate SHA-256 pin: {TlsFingerprint}");
        sb.AppendLine($"Host device ID: {HostDeviceId}");
        sb.AppendLine($"Data directory: {DataDir}");
        if (!string.IsNullOrWhiteSpace(LastError))
        {
            sb.AppendLine($"Last error: {LastError}");
        }
        sb.AppendLine("Recent diagnostic logs:");
        foreach (var line in DiagnosticLogs.TakeLast(50))
        {
            sb.AppendLine($"  {line}");
        }
        return sb.ToString();
    }

    public string SettingsSearchQuery { get => Settings.SettingsSearchQuery; set => Settings.SettingsSearchQuery = value; }
    public bool HasSettingsSearchQuery => Settings.HasSettingsSearchQuery;
    public bool HasSettingsSearchResults => Settings.HasSettingsSearchResults;


    public string TransferHistoryCountText => TransferHistory.Count == 1
        ? "1 entry recorded"
        : $"{TransferHistory.Count} entries recorded";

    public FilesTab SelectedFilesTab
    {
        get => _selectedFilesTab;
        set
        {
            if (SetProperty(ref _selectedFilesTab, value))
            {
                OnPropertyChanged(nameof(IsFilesTransfersSelected));
                OnPropertyChanged(nameof(IsFilesPhoneStorageSelected));
                OnPropertyChanged(nameof(IsFilesGallerySelected));
                OnPropertyChanged(nameof(IsFilesFolderSyncSelected));
                if (value == FilesTab.PhoneStorage)
                {
                    EnsurePhoneStorageLoaded();
                }
                else if (value == FilesTab.Gallery)
                {
                    OpenPhoneGallery();
                }
            }
        }
    }

    public bool IsFilesTransfersSelected { get => _selectedFilesTab == FilesTab.Transfers; set { if (value) SelectedFilesTab = FilesTab.Transfers; } }
    public bool IsFilesPhoneStorageSelected { get => _selectedFilesTab == FilesTab.PhoneStorage; set { if (value) SelectedFilesTab = FilesTab.PhoneStorage; } }
    public bool IsFilesGallerySelected { get => _selectedFilesTab == FilesTab.Gallery; set { if (value) SelectedFilesTab = FilesTab.Gallery; } }
    public bool IsFilesFolderSyncSelected { get => _selectedFilesTab == FilesTab.FolderSync; set { if (value) SelectedFilesTab = FilesTab.FolderSync; } }

    public WorkspaceSection SelectedWorkspaceSection
    {
        get => _selectedWorkspaceSection;
        set
        {
            if (SetProperty(ref _selectedWorkspaceSection, value))
            {
                OnPropertyChanged(nameof(IsWorkspaceContinuitySelected));
                OnPropertyChanged(nameof(IsWorkspaceSharedSelected));
                OnPropertyChanged(nameof(IsWorkspaceSearchSelected));
                OnPropertyChanged(nameof(IsWorkspaceAutomationSelected));
                OnPropertyChanged(nameof(IsWorkspaceHealthSelected));
                RefreshWorkspaceAll();
            }
        }
    }

    public bool IsWorkspaceContinuitySelected { get => _selectedWorkspaceSection == WorkspaceSection.Continuity; set { if (value) SelectedWorkspaceSection = WorkspaceSection.Continuity; } }
    public bool IsWorkspaceSharedSelected { get => _selectedWorkspaceSection == WorkspaceSection.SharedWorkspace; set { if (value) SelectedWorkspaceSection = WorkspaceSection.SharedWorkspace; } }
    public bool IsWorkspaceSearchSelected { get => _selectedWorkspaceSection == WorkspaceSection.CrossDeviceSearch; set { if (value) SelectedWorkspaceSection = WorkspaceSection.CrossDeviceSearch; } }
    public bool IsWorkspaceAutomationSelected { get => _selectedWorkspaceSection == WorkspaceSection.Automation; set { if (value) SelectedWorkspaceSection = WorkspaceSection.Automation; } }
    public bool IsWorkspaceHealthSelected { get => _selectedWorkspaceSection == WorkspaceSection.DeviceHealth; set { if (value) SelectedWorkspaceSection = WorkspaceSection.DeviceHealth; } }

    public event Action<bool, bool>? CallsPopupStateChanged; // (showIncoming, showActive)

    private void OnCallsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    private void OnCallsPopupStateChanged(bool showIncoming, bool showActive) =>
        CallsPopupStateChanged?.Invoke(showIncoming, showActive);

    // ---- Temporary forwarding properties for CallsViewModel (Phase 5) ----
    public bool CallsEnabledForSelectedDevice { get => Calls.CallsEnabledForSelectedDevice; set => Calls.CallsEnabledForSelectedDevice = value; }
    private void RefreshCallsPresentation() => Calls.RefreshCallsPresentation();

    public bool BackgroundPatternEnabled { get => Settings.BackgroundPatternEnabled; set => Settings.BackgroundPatternEnabled = value; }
    public bool InteractiveDoodleIllumination { get => Settings.InteractiveDoodleIllumination; set => Settings.InteractiveDoodleIllumination = value; }
    public bool ReducedMotion { get => Settings.ReducedMotion; set => Settings.ReducedMotion = value; }

    public CapabilityDescriptor NotificationsCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.NotificationMirroring, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor MessagesCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.SmsMessages, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor CallsCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.PhoneCalls, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor FilesCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.FileSharing, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor PhoneStorageCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.RemoteFileExplorer, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor GalleryCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.PhoneGallery, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor FolderSyncCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.FolderSync, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor ClipboardCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.SmartClipboard, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor ToolsCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.ScreenMirroring, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor WorkspaceContinuityCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.WorkspaceContinuity, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor CrossDeviceSearchCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.CrossDeviceSearch, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor AutomationCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.SmartAutomation, HasPairedDevices, SelectedDeviceIsOnline);
    public CapabilityDescriptor DeviceHealthCapability => ResolveTelemetryCapability(FeatureCapabilityId.DeviceHealth);
    public CapabilityDescriptor DeviceTelemetryCapability => ResolveTelemetryCapability(FeatureCapabilityId.DeviceTelemetry);
    public CapabilityDescriptor MediaControlsCapability => Media.MediaControlsCapability;
    public CapabilityDescriptor MultiDeviceCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.MultiDeviceConnections, HasPairedDevices, SelectedDeviceIsOnline);

    public AppThemePreference ThemePreference { get => Settings.ThemePreference; set => Settings.ThemePreference = value; }
    public bool IsLightThemeSelected { get => Settings.IsLightThemeSelected; set => Settings.IsLightThemeSelected = value; }
    public bool IsDarkThemeSelected { get => Settings.IsDarkThemeSelected; set => Settings.IsDarkThemeSelected = value; }

    public HostLifecycleState LifecycleState { get => _lifecycleState; private set => SetProperty(ref _lifecycleState, value); }
    public string HostStatusDisplay => _lifecycleState switch
    {
        HostLifecycleState.Stopped => "Stopped",
        HostLifecycleState.Starting => "Starting...",
        HostLifecycleState.Running => "Ready to connect",
        HostLifecycleState.PausedNoLan => "Waiting for Wi-Fi",
        HostLifecycleState.BindFailed => "Startup failed",
        _ => _lifecycleState.ToString()
    };

    public bool CanEditSettings => _lifecycleState == HostLifecycleState.Stopped && !_isTransitioning;
    public string AppVersionDisplay { get; } = ResolveAppVersionDisplay();

    private static string ResolveAppVersionDisplay()
    {
        var attr = typeof(MainViewModel).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(attr) ? "Nexus Desktop" : $"v{attr.Split('+')[0]}";
    }
    public string HostDeviceId { get => _hostDeviceId; private set => SetProperty(ref _hostDeviceId, value); }
    public string HostName { get => _hostName; private set => SetProperty(ref _hostName, value); }
    public string TlsFingerprint { get => _tlsFingerprint; private set => SetProperty(ref _tlsFingerprint, value); }
    public string DataDir { get => _dataDir; private set => SetProperty(ref _dataDir, value); }
    public string PortInput { get => _portInput; set => SetProperty(ref _portInput, value); }
    public string BoundEndpointsText { get => _boundEndpointsText; private set => SetProperty(ref _boundEndpointsText, value); }
    public string DiscoveryStatusText { get => _discoveryStatusText; private set => SetProperty(ref _discoveryStatusText, value); }
    public string SecurityStatusText { get => _securityStatusText; private set => SetProperty(ref _securityStatusText, value); }
    public string? LastError { get => _lastError; private set => SetProperty(ref _lastError, value); }
    private void OnDevicesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    private void OnDevicesSelectedDeviceChanged(DeviceViewItem? value)
    {
        SendClipboardCommand.RaiseCanExecuteChanged();
        SendSelectedFileCommand.RaiseCanExecuteChanged();
        QuickSendFilesHomeCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(AutoAcceptForSelectedDevice));
        OnPropertyChanged(nameof(ClipboardSyncForSelectedDevice));
        OnPropertyChanged(nameof(ClipboardAutoSendForSelectedDevice));
        OnPropertyChanged(nameof(ClipboardAutoReceiveForSelectedDevice));
        OnPropertyChanged(nameof(ClipboardAvailabilityText));
        OnPropertyChanged(nameof(NotificationMirrorForSelectedDevice));
        RefreshNotificationStatusPresentation();
        DismissAllNotificationsCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanDismissAllNotifications));
        RefreshNotificationsSnapshotCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HomeClipboardSummary));
        OnPropertyChanged(nameof(CanToggleClipboardPauseOnHome));
        OnPropertyChanged(nameof(MediaControlForSelectedDevice));
        RefreshMediaPresentation();
        RefreshCallsPresentation();
        RefreshPcRemotePresentation();
        RefreshCrossControlPresentation();
        OnPropertyChanged(nameof(NotificationsCapability));
        OnPropertyChanged(nameof(FilesCapability));
        OnPropertyChanged(nameof(PhoneStorageCapability));
        OnPropertyChanged(nameof(GalleryCapability));
        OnPropertyChanged(nameof(ClipboardCapability));
        LoadStorageAccess();
        Files.HandleSelectedDeviceChanged(value, _selectedFilesTab == FilesTab.Gallery);
    }

    private void OnDevicesRefreshed(HashSet<string> onlineIds)
    {
        OnPropertyChanged(nameof(FilesCapability));
        OnPropertyChanged(nameof(ClipboardCapability));
        SyncAutoAcceptToController();
        RefreshClipboardMonitoring();
        RefreshFolderSyncPairs();
        TriggerAutoSyncForNewlyConnectedDevices(onlineIds);
        EvaluateAutomationForConnectivity(onlineIds);
        if (_selectedSection == NavSection.Workspace)
        {
            RefreshWorkspaceAll();
        }
    }

    public string HomeClipboardSummary
    {
        get
        {
            if (!HasPairedDevices) return "Pair a phone to sync your clipboard.";
            if (!SelectedDeviceIsOnline)
                return ClipboardSyncForSelectedDevice
                    ? "Sync paused while your phone is offline."
                    : "Automatic sync is off.";
            if (IsClipboardSyncPaused) return "Clipboard sync is paused.";
            if (!ClipboardSyncForSelectedDevice) return "Automatic sync is off.";
            return SupportsClipboard(_selectedDevice!.DeviceId)
                ? $"Ready to sync with {SelectedDeviceDisplayName}."
                : "Clipboard sync is unavailable for this connection.";
        }
    }

    public string LastPingStatus => DevicesVm.LastPingStatus;

    private void QuickSendFilesHome()
    {
        SelectedSection = NavSection.Files;
        var paths = Files.PickFilesFromShell();
        if (paths is { Count: > 0 })
        {
            AddFilesToSend(paths);
        }
    }

    private void OnStatusChanged(HostStatusSnapshot snapshot) =>
        _dispatcher.Invoke(() => ApplyStatus(snapshot));

    private void OnLogEmitted(string message) =>
        _dispatcher.Invoke(() =>
        {
            var clean = ProtocolValidator.SanitizeForLog(message, 256);
            AddBounded(DiagnosticLogs, $"[{DateTime.Now:HH:mm:ss}] {clean}", MaxDiagnosticLogs);
        });

    private DeviceTelemetryState? SelectedTelemetrySnapshot => DevicesVm.SelectedTelemetrySnapshot;

    private void OnDeviceRevoked(string _)
    {
        RefreshMediaPresentation();
        RefreshCallsPresentation();
    }

    private void OnDevicesTelemetryChanged()
    {
        EvaluateAutomationForTelemetry();
        if (_selectedSection == NavSection.Workspace)
        {
            RefreshWorkspaceHealthExtras();
        }
    }

    private void OnAudioBridgePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    private void RefreshAudioBridgeCanExecute() => AudioBridgeVm?.RefreshCanExecute();

    // ---- Temporary forwarding properties for DevicesViewModel (Phase 7) ----
    public int TrustedCount => DevicesVm.TrustedCount;
    public int AuthenticatedCount => DevicesVm.AuthenticatedCount;
    public DeviceViewItem? SelectedDevice { get => DevicesVm.SelectedDevice; set => DevicesVm.SelectedDevice = value; }
    private DeviceViewItem? _selectedDevice => DevicesVm.SelectedDevice;
    public string SelectedDeviceDisplayName => DevicesVm.SelectedDeviceDisplayName;
    public bool SelectedDeviceIsOnline => DevicesVm.SelectedDeviceIsOnline;
    public bool HasPairedDevices => DevicesVm.HasPairedDevices;
    public bool HasNoPairedDevices => DevicesVm.HasNoPairedDevices;
    public string DropZoneSubtitle => DevicesVm.DropZoneSubtitle;
    public string HealthDeviceIdentityValueText => DevicesVm.HealthDeviceIdentityValueText;
    public bool DeviceTelemetryForSelectedDevice { get => DevicesVm.DeviceTelemetryForSelectedDevice; set => DevicesVm.DeviceTelemetryForSelectedDevice = value; }
    public string HeroBatteryLabel => DevicesVm.HeroBatteryLabel;
    public string HeroChargingLabel => DevicesVm.HeroChargingLabel;
    public string HeroDeviceContextLabel => DevicesVm.HeroDeviceContextLabel;
    public int? HeroBatteryPercent => DevicesVm.HeroBatteryPercent;
    public bool HasHeroBatteryLevel => DevicesVm.HasHeroBatteryLevel;
    public bool IsHeroBatteryCharging => DevicesVm.IsHeroBatteryCharging;
    public bool IsHeroBatteryStale => DevicesVm.IsHeroBatteryStale;
    public void CancelPairing() => DevicesVm.CancelPairing();
    public string HealthBatteryValueText => DevicesVm.HealthBatteryValueText;
    public string HealthBatterySubtext => DevicesVm.HealthBatterySubtext;
    public bool DeviceControlsForSelectedDevice { get => DevicesVm.DeviceControlsForSelectedDevice; set => DevicesVm.DeviceControlsForSelectedDevice = value; }
    public bool CanAdjustPhoneVolume => DevicesVm.CanAdjustPhoneVolume;
    public bool CanAdjustPhoneBrightness => DevicesVm.CanAdjustPhoneBrightness;
    public bool CanTogglePhoneAudioRoute => DevicesVm.CanTogglePhoneAudioRoute;
    public double HomeMediaVolumePercent { get => DevicesVm.HomeMediaVolumePercent; set => DevicesVm.HomeMediaVolumePercent = value; }
    public double HomeBrightnessPercent { get => DevicesVm.HomeBrightnessPercent; set => DevicesVm.HomeBrightnessPercent = value; }
    public string HomeMediaVolumeLabel => DevicesVm.HomeMediaVolumeLabel;
    public string HomeAudioRouteLabel => DevicesVm.HomeAudioRouteLabel;
    public bool HomeTorchEnabled => DevicesVm.HomeTorchEnabled;
    public string HomeTorchLabel => DevicesVm.HomeTorchLabel;
    public string HomeRingModeLabel => DevicesVm.HomeRingModeLabel;
    public void SetVolumeDragging(bool dragging) => DevicesVm.SetVolumeDragging(dragging);
    public void SetBrightnessDragging(bool dragging) => DevicesVm.SetBrightnessDragging(dragging);
    public bool IsPairingVisible => DevicesVm.IsPairingVisible;
    public bool IsDevicePreferencesExpanded { get => DevicesVm.IsDevicePreferencesExpanded; set => DevicesVm.IsDevicePreferencesExpanded = value; }
    private CapabilityDescriptor ResolveTelemetryCapability(FeatureCapabilityId id) => DevicesVm.ResolveTelemetryCapability(id);
    private void RefreshDeviceTelemetryPresentation() => DevicesVm.RefreshDeviceTelemetryPresentation();
    private void RefreshDeviceControlsPresentation() => DevicesVm.RefreshDeviceControlsPresentation();
    private void RefreshFindPhonePresentation() => DevicesVm.RefreshFindPhonePresentation();
    private void RefreshDevices() => DevicesVm.RefreshDevices();
    private void ClearPairingUi(string? statusMessage = null) => DevicesVm.ClearPairingUi(statusMessage);
    private void UpdateCountdownTick() => DevicesVm.UpdateCountdownTick();
    private string BuildHealthBatteryValueText() => DevicesVm.BuildHealthBatteryValueText();
    private string BuildHealthBatterySubtext() => DevicesVm.BuildHealthBatterySubtext();
    private string BuildHealthDeviceIdentityValueText() => DevicesVm.BuildHealthDeviceIdentityValueText();
    private string BuildHealthDeviceIdentitySubtext() => DevicesVm.BuildHealthDeviceIdentitySubtext();

    // ---- Temporary forwarding properties for AudioBridgeViewModel (Phase 10C) ----


    private void OnMediaPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    // ---- Temporary forwarding properties for MediaViewModel (Phase 4) ----
    public bool MediaControlForSelectedDevice { get => Media.MediaControlForSelectedDevice; set => Media.MediaControlForSelectedDevice = value; }
    public bool IsMediaDisplayPausedLocally { get => Media.IsMediaDisplayPausedLocally; set => Media.IsMediaDisplayPausedLocally = value; }
    public bool HideMediaMetadata { get => Media.HideMediaMetadata; set => Media.HideMediaMetadata = value; }
    public void SetWindowVisibleForMedia(bool isVisible) => Media.SetWindowVisibleForMedia(isVisible);
    public bool MediaHasActiveSession => Media.MediaHasActiveSession;
    public bool MediaShowSessionPicker => Media.MediaShowSessionPicker;
    public bool CanOfferQuickEnableMedia => Media.CanOfferQuickEnableMedia;
    public string MediaTitleText => Media.MediaTitleText;
    public string MediaSubtitleText => Media.MediaSubtitleText;
    public BitmapSource? MediaArtworkImage => Media.MediaArtworkImage;
    public bool HasMediaArtwork => Media.HasMediaArtwork;
    public bool CanMediaPlayPause => Media.CanMediaPlayPause;
    public bool CanMediaSeekBackward => Media.CanMediaSeekBackward;
    public bool CanMediaSeekForward => Media.CanMediaSeekForward;
    public static bool ShouldRunMediaProgressTimer(
        bool isHomeSelected,
        bool isWindowVisible,
        bool isMediaPlaying,
        long? durationMs,
        bool reducedMotion) =>
        MediaViewModel.ShouldRunMediaProgressTimer(isHomeSelected, isWindowVisible, isMediaPlaying, durationMs, reducedMotion);
    public static long? ComputeInterpolatedMediaPositionMs(MediaSessionItem? item, DateTimeOffset nowUtc) =>
        MediaViewModel.ComputeInterpolatedMediaPositionMs(item, nowUtc);
    public static BitmapSource? TryDecodeVerifiedArtwork(CachedMediaArtwork artwork) =>
        MediaViewModel.TryDecodeVerifiedArtwork(artwork);
    private void RefreshMediaPresentation() => Media.RefreshMediaPresentation();
    private void SyncMediaProgressTimer() => Media?.SyncMediaProgressTimer();



    public bool CanToggleClipboardPauseOnHome =>
        HasPairedDevices && SelectedDeviceIsOnline && ClipboardSyncForSelectedDevice;

    private string? _homeFeedbackMessage;
    private bool _homeFeedbackIsError;
    public string? HomeFeedbackMessage
    {
        get => _homeFeedbackMessage;
        private set
        {
            if (SetProperty(ref _homeFeedbackMessage, value))
            {
                OnPropertyChanged(nameof(HasHomeFeedback));
            }
        }
    }
    public bool HasHomeFeedback => !string.IsNullOrEmpty(_homeFeedbackMessage);
    public bool HomeFeedbackIsError { get => _homeFeedbackIsError; private set => SetProperty(ref _homeFeedbackIsError, value); }
    public bool HasActiveHomeTransfers => ActiveHomeTransfers.Count > 0;
    public bool HasRecentHomeTransfers => RecentHomeTransfers.Count > 0;
    public bool HasNoRecentHomeTransfers => RecentHomeTransfers.Count == 0;

    public void ShowHomeFeedback(string message, bool isError = false)
    {
        HomeFeedbackIsError = isError;
        HomeFeedbackMessage = message;
    }


    public async Task StartHostAsync()
    {
        if (!int.TryParse(_portInput, out var parsedPort) || parsedPort is < 1 or > 65535)
        {
            LastError = "Port must be between 1 and 65535.";
            return;
        }

        _port = parsedPort;
        _isTransitioning = true;
        LastError = null;
        RaiseCommandStates();
        try
        {
            await _controller.StartAsync(_port);
        }
        finally
        {
            _isTransitioning = false;
            RaiseCommandStates();
        }
    }

    public async Task StopHostAsync()
    {
        _isTransitioning = true;
        RaiseCommandStates();
        try
        {
            ClearPairingUi();
            await _controller.StopAsync();
        }
        finally
        {
            _isTransitioning = false;
            RaiseCommandStates();
        }
    }

    private void ApplyStatus(HostStatusSnapshot s)
    {
        LifecycleState = s.LifecycleState;
        OnPropertyChanged(nameof(HostStatusDisplay));
        OnPropertyChanged(nameof(CanEditSettings));

        HostDeviceId = string.IsNullOrEmpty(s.HostDeviceId) ? "(Not loaded â€” start host)" : s.HostDeviceId;
        HostName = s.HostName;
        TlsFingerprint = string.IsNullOrEmpty(s.TlsCertSha256) ? "(Not loaded â€” start host)" : s.TlsCertSha256;
        DataDir = s.DataDir;
        LastError = s.LastError;

        BoundEndpointsText = s.BoundEndpoints.Count > 0
            ? string.Join(", ", s.BoundEndpoints.Select(u => $"{u.TrimEnd('/')}/ws"))
            : "(None)";

        DiscoveryStatusText = s.IsMdnsAdvertising && s.AdvertisedEndpoints.Count > 0
            ? $"Advertising _nexus._tcp.local. ({string.Join(", ", s.AdvertisedEndpoints)})"
            : "Inactive";

        SecurityStatusText = s.LifecycleState == HostLifecycleState.Running
            ? "Active â€” TLS 1.2/1.3 + Exact Leaf Pinning + Session-Bound ECDSA P-256"
            : "Inactive (Host not running)";

        if (s.LifecycleState != HostLifecycleState.Running && IsPairingVisible)
        {
            ClearPairingUi("Pairing cleared because host stopped or rebound.");
        }

        if (s.LifecycleState == HostLifecycleState.Running)
        {
            SyncAutoAcceptToController();
        }

        RaiseCommandStates();
    }


    private void RaiseCommandStates()
    {
        StartHostCommand.RaiseCanExecuteChanged();
        StopHostCommand.RaiseCanExecuteChanged();
        StartPairingCommand.RaiseCanExecuteChanged();
        CancelPairingCommand.RaiseCanExecuteChanged();
        RevokeDeviceCommand.RaiseCanExecuteChanged();
        SendPingCommand.RaiseCanExecuteChanged();
        TrayStateUpdated?.Invoke(_lifecycleState, _isTransitioning);
    }

    private static void AddBounded(ObservableCollection<string> target, string item, int max)
    {
        target.Insert(0, item);
        while (target.Count > max)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        ClosePhoneGalleryPreview();
        await _countdownTimer.DisposeAsync();

        _controller.StatusChanged -= OnStatusChanged;
        _controller.LogEmitted -= OnLogEmitted;

        // Dispose in strict reverse initialization order so dependents are torn down before their dependencies.
        CrossControlVm.PropertyChanged -= OnCrossControlPropertyChanged;
        CrossControlVm.Dispose();
        WorkspaceVm.PropertyChanged -= OnWorkspacePropertyChanged;
        Files.PropertyChanged -= OnFilesPropertyChanged;
        Files.Dispose();
        MessagesVm.PropertyChanged -= OnMessagesPropertyChanged;
        MessagesVm.Dispose();
        Clipboard.PropertyChanged -= OnClipboardPropertyChanged;
        Clipboard.Dispose();
        Calls.PropertyChanged -= OnCallsPropertyChanged;
        Calls.CallsPopupStateChanged -= OnCallsPopupStateChanged;
        Calls.Dispose();
        Media.PropertyChanged -= OnMediaPropertyChanged;
        Media.Dispose();
        WebcamVm.PropertyChanged -= OnWebcamPropertyChanged;
        WebcamVm.Dispose();
        AudioBridgeVm.PropertyChanged -= OnAudioBridgePropertyChanged;
        AudioBridgeVm.Dispose();
        PcRemoteVm.PropertyChanged -= OnPcRemotePropertyChanged;
        PcRemoteVm.PcFindAttentionRequested -= OnPcFindAttentionRequested;
        PcRemoteVm.Dispose();
        PcDisplayVm.PropertyChanged -= OnPcDisplayPropertyChanged;
        PcDisplayVm.Dispose();
        ScreenShareVm.PropertyChanged -= OnScreenSharePropertyChanged;
        ScreenShareVm.Dispose();
        DevicesVm.PropertyChanged -= OnDevicesPropertyChanged;
        DevicesVm.SelectedDeviceChanged -= OnDevicesSelectedDeviceChanged;
        DevicesVm.DevicesRefreshed -= OnDevicesRefreshed;
        DevicesVm.TelemetryChanged -= OnDevicesTelemetryChanged;
        DevicesVm.DeviceRevoked -= OnDeviceRevoked;
        DevicesVm.Dispose();
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Settings.TroubleshootingRequested -= OnSettingsTroubleshootingRequested;

        await _controller.DisposeAsync();
    }

    private void SyncAutoAcceptToController()
    {
        foreach (var dev in Devices)
        {
            var enabled = AutoAcceptTrustedFiles ||
                _desktopSettings.AutoAcceptDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetAutoAcceptForDevice(dev.DeviceId, enabled);

            var clipEnabled = _desktopSettings.ClipboardSyncDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            var autoSendEnabled = _desktopSettings.ClipboardAutoSendDeviceIds is null
                ? clipEnabled
                : _desktopSettings.ClipboardAutoSendDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
            var autoReceiveEnabled = _desktopSettings.ClipboardAutoReceiveDeviceIds is null
                ? clipEnabled
                : _desktopSettings.ClipboardAutoReceiveDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
            _controller.SetClipboardSyncForDevice(dev.DeviceId, clipEnabled);
            _controller.SetClipboardAutoSendForDevice(dev.DeviceId, autoSendEnabled);
            _controller.SetClipboardAutoReceiveForDevice(dev.DeviceId, autoReceiveEnabled);

            var notifEnabled = _desktopSettings.NotificationMirrorDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetNotificationMirrorForDevice(dev.DeviceId, notifEnabled);

            var telemetryDisabled = _desktopSettings.DisabledDeviceTelemetryIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetDeviceTelemetryEnabledForDevice(dev.DeviceId, !telemetryDisabled);

            var mediaEnabled = _desktopSettings.MediaControlDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetMediaControlsEnabledForDevice(dev.DeviceId, mediaEnabled);

            var controlsEnabled = _desktopSettings.DeviceControlsDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetDeviceControlsEnabledForDevice(dev.DeviceId, controlsEnabled);
            var pcRemoteEnabled = _desktopSettings.PcRemoteDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetPcRemoteEnabledForDevice(dev.DeviceId, pcRemoteEnabled);
            var pcPowerEnabled = _desktopSettings.PcRemotePowerDisabledDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) != true;
            _controller.SetPcRemotePowerActionsEnabledForDevice(dev.DeviceId, pcPowerEnabled);

            var callsEnabled = _desktopSettings.CallsDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
            _controller.SetCallsEnabledForDevice(dev.DeviceId, callsEnabled);
        }
        _controller.SetMediaDisplayPausedLocally(_desktopSettings.IsMediaDisplayPausedLocally);
        _controller.SetHideMediaMetadata(_desktopSettings.HideMediaMetadata);
        _controller.SetPreferredCallAudioDevices(
            _desktopSettings.PreferredCallSpeakerEndpointId,
            _desktopSettings.PreferredCallMicrophoneEndpointId);
        RefreshNotificationStatusPresentation();
        RefreshDeviceTelemetryPresentation();
        RefreshMediaPresentation();
        RefreshDeviceControlsPresentation();
        RefreshFindPhonePresentation();
        RefreshCallsPresentation();
        RefreshPcRemotePresentation();
        RefreshCrossControlPresentation();
    }

    private void OnClipboardPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)) return;
        OnPropertyChanged(e.PropertyName);
        if (e.PropertyName is nameof(ClipboardViewModel.ClipboardSyncForSelectedDevice)
            or nameof(ClipboardViewModel.IsClipboardSyncPaused))
        {
            OnPropertyChanged(nameof(HomeClipboardSummary));
            OnPropertyChanged(nameof(CanToggleClipboardPauseOnHome));
        }
    }

    // ---- Temporary forwarding properties for ClipboardViewModel (Phase 3) ----
    public string ClipboardAvailabilityText => Clipboard.ClipboardAvailabilityText;
    public bool ClipboardSyncForSelectedDevice { get => Clipboard.ClipboardSyncForSelectedDevice; set => Clipboard.ClipboardSyncForSelectedDevice = value; }
    public bool ClipboardAutoSendForSelectedDevice { get => Clipboard.ClipboardAutoSendForSelectedDevice; set => Clipboard.ClipboardAutoSendForSelectedDevice = value; }
    public bool ClipboardAutoReceiveForSelectedDevice { get => Clipboard.ClipboardAutoReceiveForSelectedDevice; set => Clipboard.ClipboardAutoReceiveForSelectedDevice = value; }
    public bool IncludeReceivedClipsInHistory { get => Clipboard.IncludeReceivedClipsInHistory; set => Clipboard.IncludeReceivedClipsInHistory = value; }
    public bool IsClipboardSyncPaused { get => Clipboard.IsClipboardSyncPaused; set => Clipboard.IsClipboardSyncPaused = value; }
    public bool ClipboardHistoryEnabled { get => Clipboard.ClipboardHistoryEnabled; set => Clipboard.ClipboardHistoryEnabled = value; }
    public bool CopyReceivedFilesToClipboard { get => Clipboard.CopyReceivedFilesToClipboard; set => Clipboard.CopyReceivedFilesToClipboard = value; }
    internal void SetClipboardHandlers(
        Func<WindowsClipboardContent> readClipboard,
        Func<string, uint?, string?, bool> writeClipboard,
        Func<IReadOnlyList<string>, bool> writeClipboardFiles,
        Action<bool> setMonitoring,
        Action<bool>? setIncludeInHistory = null) =>
        Clipboard.SetClipboardHandlers(readClipboard, writeClipboard, writeClipboardFiles, setMonitoring, setIncludeInHistory);
    private bool SupportsClipboard(string id) => Clipboard.SupportsClipboard(id);
    public void RefreshClipboardMonitoring() => Clipboard.RefreshClipboardMonitoring();
    public void NotifyLocalClipboardChanged() => Clipboard.NotifyLocalClipboardChanged();

    private void OnMessagesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    // ---- Temporary forwarding properties for MessagesViewModel (Phase 11) ----
    public void SetNotificationNoticeAction(Action<string, string> showNotice) => MessagesVm.SetNotificationNoticeAction(showNotice);
    public void SetWindowsToastService(WindowsToastNotificationService toastService)
    {
        _toastService = toastService;
        MessagesVm.SetWindowsToastService(toastService);
    }
    public bool NotificationMirrorForSelectedDevice { get => MessagesVm.NotificationMirrorForSelectedDevice; set => MessagesVm.NotificationMirrorForSelectedDevice = value; }
    public bool ShowDesktopNotificationAlerts { get => MessagesVm.ShowDesktopNotificationAlerts; set => MessagesVm.ShowDesktopNotificationAlerts = value; }
    public bool HideNotificationContent { get => MessagesVm.HideNotificationContent; set => MessagesVm.HideNotificationContent = value; }
    public string NotificationSearchQuery { get => MessagesVm.NotificationSearchQuery; set => MessagesVm.NotificationSearchQuery = value; }
    public bool IsNotificationsPaused { get => MessagesVm.IsNotificationsPaused; set => MessagesVm.IsNotificationsPaused = value; }
    public string NotificationActionStatusText => MessagesVm.NotificationActionStatusText;
    public bool HasNotificationGroups => MessagesVm.HasNotificationGroups;
    public bool ShowNoNotificationSearchMatches => MessagesVm.ShowNoNotificationSearchMatches;
    public NotificationItemView? SelectedNotificationDetail => MessagesVm.SelectedNotificationDetail;
    public bool IsNotificationDetailOpen => MessagesVm.IsNotificationDetailOpen;
    public bool ShowNotificationListPane => MessagesVm.ShowNotificationListPane;
    public string SelectedMessageTreeNodeId => MessagesVm.SelectedMessageTreeNodeId;
    public string SelectedMessageBranchTitle => MessagesVm.SelectedMessageBranchTitle;
    public int SelectedMessageBranchCount => MessagesVm.SelectedMessageBranchCount;
    public bool CanDismissAllNotifications => MessagesVm.CanDismissAllNotifications;
    public bool ShowInlineNotificationRecoveryBanner => MessagesVm.ShowInlineNotificationRecoveryBanner;
    public void ReplyToNotificationFromToast(string notificationId, string replyText) => MessagesVm.ReplyToNotificationFromToast(notificationId, replyText);
    private void RefreshNotificationStatusPresentation() => MessagesVm.RefreshNotificationStatusPresentation();

    private void OnFilesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    // ---- Temporary forwarding properties for FilesViewModel (Phase 6) ----
    public bool AutoAcceptTrustedFiles { get => Files.AutoAcceptTrustedFiles; set => Files.AutoAcceptTrustedFiles = value; }
    public bool AutoAcceptForSelectedDevice { get => Files.AutoAcceptForSelectedDevice; set => Files.AutoAcceptForSelectedDevice = value; }
    public void SetTransferNoticeAction(Action<string, string> showNotice) => Files.SetTransferNoticeAction(showNotice);
    public void SetFilePickers(Func<string?> pickFile, Func<string?> pickFolder) => Files.SetFilePickers(pickFile, pickFolder);
    public void SetMultiFilePickers(Func<IReadOnlyList<string>> pickFiles, Func<string?> pickFolder) => Files.SetMultiFilePickers(pickFiles, pickFolder);
    public void AddFilesToSend(IEnumerable<string> paths) => Files.AddFilesToSend(paths);
    private void RefreshTransferQueueAndHistory() => Files.RefreshTransferQueueAndHistory();
    public ObservableCollection<PhoneGalleryItemView> PhoneGalleryItems => Files.PhoneGalleryItems;
    public ObservableCollection<PhoneGalleryRowView> PhoneGalleryRows => Files.PhoneGalleryRows;
    public ObservableCollection<PhoneGalleryAlbumPayload> PhoneGalleryAlbums => Files.PhoneGalleryAlbums;
    public int PhoneGalleryColumnCount => Files.PhoneGalleryColumnCount;
    public bool IsPhoneStorageGridView => Files.IsPhoneStorageGridView;
    public void SetPhoneStorageGridView(bool isGridView) => Files.SetPhoneStorageGridView(isGridView);
    public void UpdatePhoneStorageSelection(IEnumerable<PhoneStorageItemView> selectedItems) => Files.UpdatePhoneStorageSelection(selectedItems);
    private void EnsurePhoneStorageLoaded() => Files.EnsurePhoneStorageLoaded();
    private void RefreshFolderSyncPairs() => Files.RefreshFolderSyncPairs();
    private void TriggerAutoSyncForNewlyConnectedDevices(HashSet<string> onlineIds) => Files.TriggerAutoSyncForNewlyConnectedDevices(onlineIds);
    public (int Count, IReadOnlyList<string> Errors) QueueExplorerShare(string deviceId, ExplorerShare request) =>
        Files.QueueExplorerShare(deviceId, request);
    public static (List<string> ToUpload, List<string> ToDownload) ComputeFolderSyncDiff(
        IReadOnlyList<FileInfo> localFiles,
        IReadOnlyList<PhoneStorageEntryPayload> remoteEntries,
        FolderSyncDirection direction) =>
        FilesViewModel.ComputeFolderSyncDiff(localFiles, remoteEntries, direction);
    public bool HasPhoneGallerySelection => Files.HasPhoneGallerySelection;
    public string PhoneGallerySortOrder { get => Files.PhoneGallerySortOrder; set => Files.PhoneGallerySortOrder = value; }
    public string PhoneGalleryCollection => Files.PhoneGalleryCollection;
    public bool IsPhoneGalleryAllMediaSelected => Files.IsPhoneGalleryAllMediaSelected;
    public bool IsPhoneGalleryPhotosSelected => Files.IsPhoneGalleryPhotosSelected;
    public string? SelectedPhoneGalleryAlbumId { get => Files.SelectedPhoneGalleryAlbumId; set => Files.SelectedPhoneGalleryAlbumId = value; }
    public void UpdatePhoneGallerySelection(IEnumerable<PhoneGalleryItemView> selectedItems) => Files.UpdatePhoneGallerySelection(selectedItems);
    public void RequestPhoneGalleryThumbnail(PhoneGalleryItemView? item) => Files.RequestPhoneGalleryThumbnail(item);
    public void ReleasePhoneGalleryThumbnail(PhoneGalleryItemView? item) => Files.ReleasePhoneGalleryThumbnail(item);
    public void UpdatePhoneGalleryLayout(double availableWidth) => Files.UpdatePhoneGalleryLayout(availableWidth);
    private void OpenPhoneGallery() => Files.OpenPhoneGallery();
    private void EnsurePhoneGalleryLoaded(bool resetToAll = false) => Files.EnsurePhoneGalleryLoaded(resetToAll);
    public void ToggleGalleryVideo() => Files.ToggleGalleryVideo();
    private void ClosePhoneGalleryPreview() => Files.ClosePhoneGalleryPreview(closeWindow: true);
    private void ClosePhoneGalleryPreview(bool deferCleanup, bool closeWindow = true) => Files.ClosePhoneGalleryPreview(closeWindow);
    public void OnPhoneGalleryViewerWindowClosed() => Files.OnPhoneGalleryViewerWindowClosed();
    private void ApplyPhoneGallerySnapshot(PhoneGalleryDeviceSnapshot snapshot) => Files.ApplyPhoneGallerySnapshot(snapshot);

    private void OnWorkspacePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    // ---- Temporary forwarding properties for WorkspaceViewModel (Phase 12A) ----
    public void RefreshWorkspaceAll() => WorkspaceVm.RefreshWorkspaceAll();
    public void RefreshWorkspaceHealthExtras() => WorkspaceVm.RefreshWorkspaceHealthExtras();
    public static bool MatchesCrossDeviceQuery(string? query, params string?[] fields) => WorkspaceViewModel.MatchesCrossDeviceQuery(query, fields);
    public void EvaluateAutomationForConnectivity(HashSet<string> onlineIds) => WorkspaceVm.EvaluateAutomationForConnectivity(onlineIds);
    public void EvaluateAutomationForTelemetry() => WorkspaceVm.EvaluateAutomationForTelemetry();

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}

public sealed record CallHistoryGroupView(
    string Title,
    ObservableCollection<CallRecentViewItem> Items);

public sealed record CallProviderOption(
    string Key,
    string Provider,
    string? SimId,
    string Label,
    bool IsSelected);

public sealed record CallRecentViewItem(
    string Id,
    string DisplayName,
    string Number,
    string NumberDisplay,
    string SubtitleText,
    string DirectionSymbol,
    string Initials,
    string AvatarBackgroundHex,
    string AvatarForegroundHex,
    bool IsOutgoing,
    bool IsMissed,
    bool HasCallableNumber);

public sealed record FolderSyncDirectionOption(
    FolderSyncDirection Value,
    string Label)
{
    public override string ToString() => Label;
}

public sealed record FolderSyncPairView(
    string Id,
    string DeviceId,
    string DeviceName,
    string LocalPath,
    string RemotePath,
    string RemoteDisplayPath,
    FolderSyncDirection Direction,
    string DirectionLabel,
    bool AutoSyncOnConnect,
    string LastSyncedDisplay,
    string LastSummary,
    bool IsSyncing,
    bool HasError)
{
    public bool CanSyncNow => !IsSyncing;
    public string SyncButtonLabel => IsSyncing ? "Syncingâ€¦" : "Sync now";
}

public sealed record CallContactViewItem(
    string Id,
    string DisplayName,
    string Number,
    string NumberType,
    string Initials,
    string AvatarBackgroundHex,
    string AvatarForegroundHex,
    bool HasCallableNumber);

public sealed record ContinuityActivityItem(
    string Category,
    string Title,
    string Subtitle,
    string TimeDisplay,
    string TargetSection);

public sealed record SharedWorkspaceItemView(
    string Id,
    string Title,
    string Content,
    bool IsLink,
    string KindLabel,
    string CreatedDisplay);

public sealed record CrossDeviceSearchResultView(
    string Category,
    string CategoryKey,
    string Title,
    string Subtitle,
    string ActionLabel,
    string Payload,
    string TargetKey);

public sealed record AutomationOption<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record AutomationRuleView(
    string Id,
    string Name,
    AutomationTriggerKind Trigger,
    string TriggerLabel,
    AutomationActionKind Action,
    string ActionLabel,
    bool IsEnabled,
    string LastRunDisplay,
    string StatusText);
