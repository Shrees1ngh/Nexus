using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Host.Transfers;
using Nexus.Runtime;
using Nexus.Runtime.PhoneStorage;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Manages file/folder selection, bidirectional file transfers, transfer queue &amp; history,
/// Phone Storage browsing, Phone Gallery browsing &amp; previews, Folder Sync diffing/pairing,
/// drag-and-drop, and Explorer sharing coordination. Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class FilesViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly ClipboardViewModel _clipboard;
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly Func<DeviceViewItem?> _getSelectedDevice;
    private readonly Func<IReadOnlyList<DeviceViewItem>> _getDevices;
    private readonly Action<string, bool>? _showHomeFeedback;
    private readonly Action? _onAutoAcceptChanged;
    private readonly Action? _onFolderSyncChanged;
    private readonly Func<WindowsToastNotificationService?>? _getToastService;
    private readonly Func<MainViewModel>? _getViewerDataContext;
    private bool _disposed;

    private DeviceViewItem? SelectedDevice => _getSelectedDevice();
    private bool SelectedDeviceIsOnline => SelectedDevice is { IsAuthenticatedOnline: true };
    private static string FormatBytes(long bytes) => MainViewModel.FormatBytes(bytes);

    public FilesViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        ClipboardViewModel clipboard,
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        Func<DeviceViewItem?> getSelectedDevice,
        Func<IReadOnlyList<DeviceViewItem>> getDevices,
        Action<string, bool>? showHomeFeedback = null,
        Action? onAutoAcceptChanged = null,
        Action? onFolderSyncChanged = null,
        Func<WindowsToastNotificationService?>? getToastService = null,
        Func<MainViewModel>? getViewerDataContext = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _getSelectedDevice = getSelectedDevice ?? throw new ArgumentNullException(nameof(getSelectedDevice));
        _getDevices = getDevices ?? throw new ArgumentNullException(nameof(getDevices));
        _showHomeFeedback = showHomeFeedback;
        _onAutoAcceptChanged = onAutoAcceptChanged;
        _onFolderSyncChanged = onFolderSyncChanged;
        _getToastService = getToastService;
        _getViewerDataContext = getViewerDataContext;
        PickFileToSendCommand = new RelayCommand(PickFileToSend);
        PickFolderToSendCommand = new RelayCommand(PickFolderToSend);
        PhoneStorageBackCommand = new RelayCommand(NavigatePhoneStorageBack, () => CanPhoneStorageBack);
        PhoneStorageForwardCommand = new RelayCommand(NavigatePhoneStorageForward, () => CanPhoneStorageForward);
        PhoneStorageUpCommand = new RelayCommand(NavigatePhoneStorageUp, () => CanPhoneStorageUp);
        PhoneStorageRefreshCommand = new RelayCommand(RefreshPhoneStorage, () => SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneStorageCheckAccessCommand = new RelayCommand(CheckPhoneStorageAccess, () => SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneStorageNavigateBreadcrumbCommand = new RelayCommand<string>(path => NavigatePhoneStorageTo(path ?? string.Empty));
        PhoneStorageOpenItemCommand = new RelayCommand<PhoneStorageItemView>(OpenPhoneStorageItem);
        PhoneStorageDownloadSelectedCommand = new RelayCommand(DownloadSelectedPhoneStorageItems, () => HasPhoneStorageSelection && SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneStorageCopySelectedCommand = new RelayCommand(CopySelectedPhoneStorageItems, () => HasPhoneStorageSelection && SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneStorageClearSearchCommand = new RelayCommand(() => PhoneStorageSearchQuery = string.Empty, () => !string.IsNullOrEmpty(_phoneStorageSearchQuery));
        PickFolderSyncLocalPathCommand = new RelayCommand(PickFolderSyncLocalPath);
        UseCurrentPhoneFolderForSyncCommand = new RelayCommand(UseCurrentPhoneFolderForSync);
        AddFolderSyncPairCommand = new RelayCommand(AddFolderSyncPair);
        SyncFolderPairNowCommand = new RelayCommand<string>(id => _ = SyncFolderPairByIdAsync(id));
        SyncAllFolderPairsCommand = new RelayCommand(() => _ = SyncAllFolderPairsAsync(), () => FolderSyncPairs.Count > 0);
        RemoveFolderSyncPairCommand = new RelayCommand<string>(RemoveFolderSyncPair);
        OpenFolderSyncLocalPathCommand = new RelayCommand<string>(OpenFolderSyncLocalPath);
        ToggleFolderSyncAutoCommand = new RelayCommand<string>(ToggleFolderSyncAuto);
        PhoneGalleryRefreshCommand = new RelayCommand(RefreshPhoneGallery, () => SelectedDevice is { IsAuthenticatedOnline: true } && _phoneGallerySnapshot.IsSupported);
        PhoneGalleryCheckAccessCommand = new RelayCommand(CheckPhoneGalleryAccess, () => SelectedDevice is { IsAuthenticatedOnline: true } && _phoneGallerySnapshot.IsSupported);
        PhoneGalleryLoadMoreCommand = new RelayCommand(LoadMorePhoneGallery, () => SelectedDevice is { IsAuthenticatedOnline: true } && _phoneGallerySnapshot.HasMore && !_phoneGallerySnapshot.IsLoading);
        PhoneGallerySelectCollectionCommand = new RelayCommand<string>(SelectPhoneGalleryCollection);
        PhoneGalleryClearSelectionCommand = new RelayCommand(ClearPhoneGallerySelection, () => HasPhoneGallerySelection);
        PhoneGalleryDownloadSelectedCommand = new RelayCommand(DownloadSelectedPhoneGalleryMedia, () => HasPhoneGallerySelection && SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryShareSelectedCommand = new RelayCommand(ShareSelectedPhoneGalleryMedia, () => HasPhoneGallerySelection && SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryOpenViewerCommand = new RelayCommand<PhoneGalleryItemView>(OpenPhoneGalleryViewer, item => item is not null && SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryRequestThumbnailCommand = new RelayCommand<PhoneGalleryItemView>(RequestPhoneGalleryThumbnail, item => item is not null && SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryPreviousViewerItemCommand = new RelayCommand(() => MovePhoneGalleryViewer(-1), () => CanMovePhoneGalleryViewer(-1));
        PhoneGalleryNextViewerItemCommand = new RelayCommand(() => MovePhoneGalleryViewer(1), () => CanMovePhoneGalleryViewer(1));
        PhoneGalleryViewerDownloadCommand = new RelayCommand(DownloadPhoneGalleryViewerItem, () => _phoneGalleryViewerItemId is not null && SelectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryZoomInCommand = new RelayCommand(() => SetPhoneGalleryViewerZoom(_phoneGalleryViewerZoom + 0.25), () => _phoneGalleryViewerZoom < 4);
        PhoneGalleryZoomOutCommand = new RelayCommand(() => SetPhoneGalleryViewerZoom(_phoneGalleryViewerZoom - 0.25), () => _phoneGalleryViewerZoom > 0.5);
        PhoneGalleryResetZoomCommand = new RelayCommand(() => SetPhoneGalleryViewerZoom(1), () => Math.Abs(_phoneGalleryViewerZoom - 1) > 0.001);
        PhoneGalleryCloseViewerCommand = new RelayCommand(ClosePhoneGalleryPreview, () => _phoneGalleryViewerOpen || IsPhoneGalleryPreviewOpen);
        SendSelectedFileCommand = new RelayCommand(SendSelectedFile, () => SelectedDevice is { IsAuthenticatedOnline: true } && (SelectedFilesToSend.Count > 0 || !string.IsNullOrWhiteSpace(_selectedFileToSendPath)));
        ClearSelectedFilesCommand = new RelayCommand(ClearSelectedFiles, () => SelectedFilesToSend.Count > 0);
        RemoveSelectedFileCommand = new RelayCommand<string>(RemoveSelectedFile);
        PickReceiveFolderCommand = new RelayCommand(PickReceiveFolder);
        AcceptFileTransferCommand = new RelayCommand<string>(AcceptFileTransfer);
        RejectFileTransferCommand = new RelayCommand<string>(RejectFileTransfer);
        AcceptIncomingBatchCommand = new RelayCommand<string>(AcceptIncomingBatch);
        RejectIncomingBatchCommand = new RelayCommand<string>(RejectIncomingBatch);
        CancelFileTransferCommand = new RelayCommand<string>(CancelFileTransfer);
        CancelAllTransfersCommand = new RelayCommand(CancelAllTransfers, () => FileTransfers.Any(t => t.IsActive || t.IsQueued));
        ClearFinishedTransfersCommand = new RelayCommand(ClearFinishedTransfers, () => FileTransfers.Any(t => !t.IsActive && !t.IsQueued));
        RemoveQueuedTransferCommand = new RelayCommand<string>(RemoveQueuedTransfer);
        RetryTransferCommand = new RelayCommand<string>(RetryTransfer);
        PauseTransferCommand = new RelayCommand<string>(PauseTransfer);
        ResumeTransferCommand = new RelayCommand<string>(ResumeTransfer);
        OpenReceivedFileCommand = new RelayCommand<string>(OpenReceivedFile);
        OpenReceivedLocationCommand = new RelayCommand<string>(OpenReceivedLocation);
        ClearTransferHistoryCommand = new RelayCommand(ClearTransferHistory);
        _controller.FileTransferUpdated += OnFileTransferUpdated;
        _controller.TransferQueueChanged += OnTransferQueueChanged;
        _controller.PhoneStorageStateChanged += OnPhoneStorageStateChanged;
        _controller.PhoneStorageClipboardCopyReady += OnPhoneStorageClipboardCopyReady;
        _controller.PhoneGalleryStateChanged += OnPhoneGalleryStateChanged;
        _controller.PhoneGalleryPreviewReady += OnPhoneGalleryPreviewReady;
        _controller.PhoneGalleryShareReady += OnPhoneGalleryShareReady;
    }
    public ObservableCollection<SelectedFileItem> SelectedFilesToSend { get; } = [];
    public ObservableCollection<FileTransferViewItem> FileTransfers { get; } = [];
    public ObservableCollection<FileTransferViewItem> ActiveHomeTransfers { get; } = [];
    public ObservableCollection<TransferHistoryViewItem> TransferHistory { get; } = [];
    public ObservableCollection<TransferHistoryViewItem> RecentHomeTransfers { get; } = [];
    public ObservableCollection<FolderSyncPairView> FolderSyncPairs { get; } = [];
    public IReadOnlyList<FolderSyncDirectionOption> FolderSyncDirectionOptions { get; } =
    [
        new(FolderSyncDirection.TwoWay, "Two-way"),
        new(FolderSyncDirection.PcToPhone, "PC → Phone"),
        new(FolderSyncDirection.PhoneToPc, "Phone → PC")
    ];

    public RelayCommand PickFileToSendCommand { get; }
    public RelayCommand PickFolderToSendCommand { get; }
    public RelayCommand PhoneStorageBackCommand { get; }
    public RelayCommand PhoneStorageForwardCommand { get; }
    public RelayCommand PhoneStorageUpCommand { get; }
    public RelayCommand PhoneStorageRefreshCommand { get; }
    public RelayCommand PhoneStorageCheckAccessCommand { get; }
    public RelayCommand<string> PhoneStorageNavigateBreadcrumbCommand { get; }
    public RelayCommand<PhoneStorageItemView> PhoneStorageOpenItemCommand { get; }
    public RelayCommand PhoneStorageDownloadSelectedCommand { get; }
    public RelayCommand PhoneStorageCopySelectedCommand { get; }
    public RelayCommand PhoneStorageClearSearchCommand { get; }
    public RelayCommand PickFolderSyncLocalPathCommand { get; }
    public RelayCommand UseCurrentPhoneFolderForSyncCommand { get; }
    public RelayCommand AddFolderSyncPairCommand { get; }
    public RelayCommand<string> SyncFolderPairNowCommand { get; }
    public RelayCommand SyncAllFolderPairsCommand { get; }
    public RelayCommand<string> RemoveFolderSyncPairCommand { get; }
    public RelayCommand<string> OpenFolderSyncLocalPathCommand { get; }
    public RelayCommand<string> ToggleFolderSyncAutoCommand { get; }
    public RelayCommand PhoneGalleryRefreshCommand { get; }
    public RelayCommand PhoneGalleryCheckAccessCommand { get; }
    public RelayCommand PhoneGalleryLoadMoreCommand { get; }
    public RelayCommand<string> PhoneGallerySelectCollectionCommand { get; }
    public RelayCommand PhoneGalleryClearSelectionCommand { get; }
    public RelayCommand PhoneGalleryDownloadSelectedCommand { get; }
    public RelayCommand PhoneGalleryShareSelectedCommand { get; }
    public RelayCommand<PhoneGalleryItemView> PhoneGalleryOpenViewerCommand { get; }
    public RelayCommand<PhoneGalleryItemView> PhoneGalleryRequestThumbnailCommand { get; }
    public RelayCommand PhoneGalleryPreviousViewerItemCommand { get; }
    public RelayCommand PhoneGalleryNextViewerItemCommand { get; }
    public RelayCommand PhoneGalleryViewerDownloadCommand { get; }
    public RelayCommand PhoneGalleryZoomInCommand { get; }
    public RelayCommand PhoneGalleryZoomOutCommand { get; }
    public RelayCommand PhoneGalleryResetZoomCommand { get; }
    public RelayCommand PhoneGalleryCloseViewerCommand { get; }
    public RelayCommand SendSelectedFileCommand { get; }
    public RelayCommand ClearSelectedFilesCommand { get; }
    public RelayCommand<string> RemoveSelectedFileCommand { get; }
    public RelayCommand PickReceiveFolderCommand { get; }
    public RelayCommand<string> AcceptFileTransferCommand { get; }
    public RelayCommand<string> RejectFileTransferCommand { get; }
    public RelayCommand<string> AcceptIncomingBatchCommand { get; }
    public RelayCommand<string> RejectIncomingBatchCommand { get; }
    public RelayCommand<string> CancelFileTransferCommand { get; }
    public RelayCommand CancelAllTransfersCommand { get; }
    public RelayCommand ClearFinishedTransfersCommand { get; }
    public RelayCommand<string> RemoveQueuedTransferCommand { get; }
    public RelayCommand<string> RetryTransferCommand { get; }
    public RelayCommand<string> PauseTransferCommand { get; }
    public RelayCommand<string> ResumeTransferCommand { get; }
    public RelayCommand<string> OpenReceivedFileCommand { get; }
    public RelayCommand<string> OpenReceivedLocationCommand { get; }
    public RelayCommand ClearTransferHistoryCommand { get; }

    public bool HasActiveOrQueuedTransfers => FileTransfers.Any(t => t.IsActive || t.IsQueued);
    public bool HasFinishedTransfers => FileTransfers.Any(t => !t.IsActive && !t.IsQueued);
    public bool HasActiveHomeTransfers => ActiveHomeTransfers.Count > 0;
    public bool HasRecentHomeTransfers => RecentHomeTransfers.Count > 0;
    public bool HasNoRecentHomeTransfers => RecentHomeTransfers.Count == 0;
    public string TransferHistoryCountText => TransferHistory.Count == 1
        ? "1 entry recorded"
        : $"{TransferHistory.Count} entries recorded";

    public void SetTransferNoticeAction(Action<string, string> showNotice)
    {
        _showTransferNoticeAction = showNotice;
    }

    public bool HasPickFilesAction => _pickFilesAction is not null;
    public IReadOnlyList<string>? PickFilesFromShell() => _pickFilesAction?.Invoke();

    public void HandleSelectedDeviceChanged(DeviceViewItem? value, bool isGalleryTabSelected)
    {
        _phoneStorageBackStack.Clear();
        _phoneStorageForwardStack.Clear();
        _phoneStorageBannerNotice = null;
        EnsurePhoneStorageLoaded();
        _selectedGalleryMediaIds.Clear();
        _phoneGalleryBannerNotice = null;
        ApplyPhoneGallerySnapshot(_controller.GetPhoneGallerySnapshot(value?.DeviceId));
        if (isGalleryTabSelected) EnsurePhoneGalleryLoaded();
    }
    private string? _selectedFileToSendPath;
    private string _receiveDestinationDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "Nexus");
    private string? _fileTransferStatusText;
    private FileTransferViewItem? _pendingIncomingOffer;
    private double _batchProgressPercent;
    private string _batchProgressText = string.Empty;
    private bool _hasBatchProgress;
    private string? _pendingIncomingBatchId;
    private Func<IReadOnlyList<string>>? _pickFilesAction;
    private Func<string?>? _pickFolderAction;
    private Action<string, string>? _showTransferNoticeAction;

    public bool AutoAcceptTrustedFiles
    {
        get => _getSettings().AutoAcceptTrustedFiles;
        set
        {
            if (_getSettings().AutoAcceptTrustedFiles == value) return;
            _updateSettings(_getSettings() with { AutoAcceptTrustedFiles = value });
            OnPropertyChanged();
            _onAutoAcceptChanged?.Invoke();
        }
    }

    public bool AutoAcceptForSelectedDevice
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null) return false;
            return _getSettings().AutoAcceptDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = SelectedDevice;
            if (dev is null) return;
            var list = (_getSettings().AutoAcceptDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _updateSettings(_getSettings() with { AutoAcceptDeviceIds = list });
            _controller.SetAutoAcceptForDevice(dev.DeviceId, value);
            OnPropertyChanged();
        }
    }


    public string SelectedBatchSummaryText
    {
        get
        {
            if (SelectedFilesToSend.Count == 0) return "No files selected (drag & drop or browse)";
            var total = SelectedFilesToSend.Sum(f => f.SizeBytes);
            return $"{SelectedFilesToSend.Count} file(s) selected • Total {FormatBytes(total)}";
        }
    }

    public bool HasSelectedFiles => SelectedFilesToSend.Count > 0;
    public double BatchProgressPercent { get => _batchProgressPercent; private set => SetProperty(ref _batchProgressPercent, value); }
    public string BatchProgressText { get => _batchProgressText; private set => SetProperty(ref _batchProgressText, value); }
    public bool HasBatchProgress { get => _hasBatchProgress; private set => SetProperty(ref _hasBatchProgress, value); }
    public string? PendingIncomingBatchId { get => _pendingIncomingBatchId; private set { if (SetProperty(ref _pendingIncomingBatchId, value)) OnPropertyChanged(nameof(HasPendingIncomingBatch)); } }
    public bool HasPendingIncomingBatch => !string.IsNullOrEmpty(_pendingIncomingBatchId);

    public string? SelectedFileToSendPath
    {
        get => _selectedFileToSendPath;
        set
        {
            if (SetProperty(ref _selectedFileToSendPath, value))
            {
                SendSelectedFileCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ReceiveDestinationDirectory
    {
        get => _receiveDestinationDirectory;
        set => SetProperty(ref _receiveDestinationDirectory, value);
    }

    public string? FileTransferStatusText
    {
        get => _fileTransferStatusText;
        private set => SetProperty(ref _fileTransferStatusText, value);
    }

    public FileTransferViewItem? PendingIncomingOffer
    {
        get => _pendingIncomingOffer;
        private set
        {
            if (SetProperty(ref _pendingIncomingOffer, value))
            {
                OnPropertyChanged(nameof(HasPendingIncomingOffer));
            }
        }
    }

    public bool HasPendingIncomingOffer => _pendingIncomingOffer is not null;

    public void SetFilePickers(Func<string?> pickFile, Func<string?> pickFolder)
    {
        _pickFilesAction = () =>
        {
            var single = pickFile();
            return string.IsNullOrWhiteSpace(single) ? [] : [single];
        };
        _pickFolderAction = pickFolder;
    }

    public void SetMultiFilePickers(Func<IReadOnlyList<string>> pickFiles, Func<string?> pickFolder)
    {
        _pickFilesAction = pickFiles;
        _pickFolderAction = pickFolder;
    }

    public void AddFilesToSend(IEnumerable<string> paths)
    {
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (Directory.Exists(raw))
            {
                var dev = SelectedDevice;
                if (dev is { IsAuthenticatedOnline: true })
                {
                    var (queued, errs) = _controller.EnqueueFolder(dev.DeviceId, raw);
                    FileTransferStatusText = queued > 0
                        ? $"Queued {queued} item(s) from folder '{Path.GetFileName(raw)}' for {dev.DeviceName}."
                        : (errs.FirstOrDefault() ?? "No transferable items found in dropped folder.");
                }
                else
                {
                    FileTransferStatusText = "Connect to a paired Android device before dropping a folder.";
                }
                continue;
            }
            if (!File.Exists(raw)) continue;
            var full = Path.GetFullPath(raw);
            if (SelectedFilesToSend.Any(f => string.Equals(f.FullPath, full, StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                var fi = new FileInfo(full);
                SelectedFilesToSend.Add(new SelectedFileItem(full, fi.Name, fi.Length, FormatBytes(fi.Length)));
            }
            catch { }
        }
        SelectedFileToSendPath = SelectedFilesToSend.FirstOrDefault()?.FullPath;
        OnPropertyChanged(nameof(SelectedBatchSummaryText));
        OnPropertyChanged(nameof(HasSelectedFiles));
        SendSelectedFileCommand.RaiseCanExecuteChanged();
        ClearSelectedFilesCommand.RaiseCanExecuteChanged();
    }

    private void PickFileToSend()
    {
        var paths = _pickFilesAction?.Invoke();
        if (paths is { Count: > 0 })
        {
            AddFilesToSend(paths);
        }
    }

    private void PickFolderToSend()
    {
        var dev = SelectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline)
        {
            FileTransferStatusText = "Connect to a paired Android device before sending a folder.";
            return;
        }
        var folder = _pickFolderAction?.Invoke();
        if (string.IsNullOrWhiteSpace(folder)) return;
        var (queued, errs) = _controller.EnqueueFolder(dev.DeviceId, folder);
        FileTransferStatusText = queued > 0
            ? $"Queued {queued} item(s) from folder '{Path.GetFileName(folder)}' for {dev.DeviceName}."
            : (errs.FirstOrDefault() ?? "No transferable items found in selected folder.");
    }

    private void ClearSelectedFiles()
    {
        SelectedFilesToSend.Clear();
        SelectedFileToSendPath = null;
        OnPropertyChanged(nameof(SelectedBatchSummaryText));
        OnPropertyChanged(nameof(HasSelectedFiles));
        SendSelectedFileCommand.RaiseCanExecuteChanged();
        ClearSelectedFilesCommand.RaiseCanExecuteChanged();
    }

    private void RemoveSelectedFile(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        var item = SelectedFilesToSend.FirstOrDefault(f => string.Equals(f.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (item is not null) SelectedFilesToSend.Remove(item);
        SelectedFileToSendPath = SelectedFilesToSend.FirstOrDefault()?.FullPath;
        OnPropertyChanged(nameof(SelectedBatchSummaryText));
        OnPropertyChanged(nameof(HasSelectedFiles));
        SendSelectedFileCommand.RaiseCanExecuteChanged();
        ClearSelectedFilesCommand.RaiseCanExecuteChanged();
    }

    private void PickReceiveFolder()
    {
        var folder = _pickFolderAction?.Invoke();
        if (!string.IsNullOrWhiteSpace(folder))
        {
            ReceiveDestinationDirectory = folder;
        }
    }

    public (int Count, IReadOnlyList<string> Errors) QueueExplorerShare(string deviceId, ExplorerShare request)
    {
        if (!_controller.GetAuthenticatedSessions().Any(d => d.DeviceId == deviceId) ||
            !_controller.ListTrustedDevices().Any(d => d.DeviceId == deviceId && d.RevokedAtUtc == null))
            return (0, ["The device is offline or no longer trusted."]);
        return _controller.EnqueueFiles(deviceId, request.Validated().Paths);
    }

    private void SendSelectedFile()
    {
        var dev = SelectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline) return;
        var paths = SelectedFilesToSend.Count > 0
            ? SelectedFilesToSend.Select(f => f.FullPath).ToList()
            : (!string.IsNullOrWhiteSpace(_selectedFileToSendPath) ? [_selectedFileToSendPath] : new List<string>());
        if (paths.Count == 0) return;

        var (queued, errs) = _controller.EnqueueFiles(dev.DeviceId, paths);
        if (queued > 0)
        {
            FileTransferStatusText = $"Queued {queued} file(s) for {dev.DeviceName}.";
            ClearSelectedFiles();
        }
        else
        {
            FileTransferStatusText = errs.FirstOrDefault() ?? "Unable to queue selected files.";
        }
    }

    private void AcceptFileTransfer(string? transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        _controller.AcceptFileTransfer(transferId, ReceiveDestinationDirectory);
    }

    private void RejectFileTransfer(string? transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        _controller.RejectFileTransfer(transferId, "rejected_by_user");
    }

    private void AcceptIncomingBatch(string? batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return;
        _controller.AcceptIncomingBatch(batchId, ReceiveDestinationDirectory);
    }

    private void RejectIncomingBatch(string? batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return;
        _controller.RejectIncomingBatch(batchId);
    }

    private void CancelFileTransfer(string? transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        _controller.CancelFileTransfer(transferId, "cancelled_by_user");
    }

    private void CancelAllTransfers() => _controller.CancelAllTransfers();

    private void ClearFinishedTransfers() => _controller.ClearFinishedTransfers();

    private void RemoveQueuedTransfer(string? queueId)
    {
        if (string.IsNullOrWhiteSpace(queueId)) return;
        _controller.RemoveQueuedTransfer(queueId);
    }

    private void RetryTransfer(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (!_controller.RetryTransfer(id))
        {
            FileTransferStatusText = "Cannot retry: source file is no longer accessible or device is offline.";
        }
    }

    private void PauseTransfer(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        _controller.PauseTransfer(id);
    }

    private void ResumeTransfer(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (!_controller.ResumeTransfer(id))
        {
            FileTransferStatusText = "Cannot resume: source file is unavailable or transfer is not resumable.";
        }
    }

    private void ClearTransferHistory()
    {
        _historyDirty = true;
        _controller.ClearTransferHistory();
    }

    private static void OpenReceivedFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenReceivedLocation(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        try
        {
            Process.Start("explorer.exe", $"/select,\"{filePath}\"");
        }
        catch { }
    }

    private void OnTransferQueueChanged()
    {
        _dispatcher.Invoke(RefreshTransferQueueAndHistory);
    }

    private bool _historyDirty = true;

    public void RefreshTransferQueueAndHistory()
    {
        var queue = _controller.GetTransferQueue();
        FileTransfers.Clear();
        ActiveHomeTransfers.Clear();
        foreach (var q in queue.Take(50))
        {
            var vmItem = ToTransferViewItem(q);
            FileTransfers.Add(vmItem);
            if ((vmItem.IsActive || vmItem.IsQueued || vmItem.IsIncomingOffer) && ActiveHomeTransfers.Count < 4)
            {
                ActiveHomeTransfers.Add(vmItem);
            }
        }
        OnPropertyChanged(nameof(HasActiveHomeTransfers));

        var summary = _controller.GetTransferBatchSummary();
        HasBatchProgress = summary.TotalFiles > 0;
        BatchProgressPercent = summary.Percent;
        BatchProgressText = summary.TotalFiles > 0
            ? $"Batch: {summary.CompletedFiles}/{summary.TotalFiles} files • {FormatBytes(summary.BytesTransferred)} / {FormatBytes(summary.TotalBytes)} ({summary.Percent:F1}%)" +
              (summary.SmoothedSpeedBytesPerSec > 0 ? $" • {FormatBytes(summary.SmoothedSpeedBytesPerSec)}/s" : "") +
              (summary.EtaSeconds is > 0 ? $" • ETA {summary.EtaSeconds}s" : "")
            : string.Empty;

        PendingIncomingOffer = FileTransfers.FirstOrDefault(t => t.IsIncomingOffer);
        PendingIncomingBatchId = FileTransfers.Count(t => t.IsIncomingOffer && !string.IsNullOrEmpty(t.BatchId)) > 1
            ? PendingIncomingOffer?.BatchId
            : null;
        CancelAllTransfersCommand.RaiseCanExecuteChanged();
        ClearFinishedTransfersCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasActiveOrQueuedTransfers));
        OnPropertyChanged(nameof(HasFinishedTransfers));

        if (!_historyDirty) return;
        _historyDirty = false;

        TransferHistory.Clear();
        RecentHomeTransfers.Clear();
        var utcNow = DateTimeOffset.UtcNow;
        foreach (var h in _controller.GetTransferHistory().Take(50))
        {
            var exists = !string.IsNullOrEmpty(h.SavedFilePath) && File.Exists(h.SavedFilePath);
            var canRetry = h.Direction == FileTransferDirection.WindowsToAndroid &&
                h.FinalStatus is FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Interrupted &&
                !string.IsNullOrEmpty(h.SourceFilePath) && File.Exists(h.SourceFilePath);
            var histItem = new TransferHistoryViewItem(
                h.TransferId,
                h.FileName,
                FormatBytes(h.FileSizeBytes),
                h.Direction == FileTransferDirection.WindowsToAndroid ? "Sent" : "Received",
                h.PeerDeviceName,
                h.TimestampUtc.ToLocalTime().ToString("g"),
                h.FinalStatus.ToString(),
                CanOpenFile: exists,
                CanOpenFolder: exists,
                CanRetry: canRetry,
                h.SavedFilePath,
                h.ErrorMessage,
                RelativeTimestamp: FormatRelativeTimestamp(h.TimestampUtc, utcNow),
                FileGlyph: ResolveFileGlyph(h.FileName));
            TransferHistory.Add(histItem);
            if (RecentHomeTransfers.Count < 4)
            {
                RecentHomeTransfers.Add(histItem);
            }
        }
        OnPropertyChanged(nameof(HasRecentHomeTransfers));
        OnPropertyChanged(nameof(HasNoRecentHomeTransfers));
        OnPropertyChanged(nameof(TransferHistoryCountText));
    }

    private static string FormatRelativeTimestamp(DateTimeOffset timestampUtc, DateTimeOffset nowUtc)
    {
        var diff = nowUtc - timestampUtc;
        if (diff.TotalMinutes < 1) return "Just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        if (diff.TotalDays < 2) return "Yesterday";
        return timestampUtc.ToLocalTime().ToString("MMM d");
    }

    private static string ResolveFileGlyph(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" => "\uEB9F",
            ".pdf" or ".doc" or ".docx" or ".txt" or ".md" => "\uE8A5",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "\uE7B8",
            _ => "\uE7C3"
        };
    }

    private readonly Dictionary<string, FileTransferState> _lastTransferNotice = new();

    private void OnFileTransferUpdated(FileTransferSnapshot snap)
    {
        _dispatcher.Invoke(() =>
        {
            if (_lastTransferNotice.TryGetValue(snap.TransferId, out var previous) && previous == snap.State) return;
            if (_lastTransferNotice.Count >= 512) _lastTransferNotice.Remove(_lastTransferNotice.Keys.First());
            _lastTransferNotice[snap.TransferId] = snap.State;
            if (!string.IsNullOrEmpty(snap.ClipboardAction))
            {
                if (snap.State == FileTransferState.Completed)
                {
                    _clipboard.ClipboardStatusText = snap.Direction == FileTransferDirection.AndroidToWindows
                        ? "Clipboard image applied from peer."
                        : "Clipboard image sent to peer.";
                }
                else if (snap.State == FileTransferState.Failed)
                {
                    _clipboard.ClipboardStatusText = $"Clipboard transfer failed: {snap.ErrorMessage}";
                    ShowTransferToastOrNotice("Clipboard Transfer Failed", $"{snap.FileName}: {snap.ErrorMessage}", $"xfer|{snap.TransferId}");
                }
                return;
            }
            if (snap.State == FileTransferState.Offered && snap.Direction == FileTransferDirection.AndroidToWindows)
                ShowTransferToastOrNotice("Incoming file", $"{snap.FileName} · Open Nexus to accept or reject.", $"xfer|{snap.TransferId}");
            if (snap.State == FileTransferState.Transferring && (snap.BatchIndex ?? 1) <= 1)
                ShowTransferToastOrNotice("Transfer started", snap.FileName, $"xfer|{snap.TransferId}");
            if (snap.State == FileTransferState.Cancelled)
                ShowTransferToastOrNotice("Transfer cancelled", snap.FileName, $"xfer|{snap.TransferId}");
            if (snap.State is FileTransferState.Completed or FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Interrupted)
            {
                _historyDirty = true;
            }
            if (snap.State == FileTransferState.Completed)
            {
                if (snap.Direction == FileTransferDirection.AndroidToWindows &&
                    _clipboard.CopyReceivedFilesToClipboard &&
                    !string.IsNullOrEmpty(snap.FinalFilePath))
                {
                    _clipboard.TryWriteLocalClipboardFiles([snap.FinalFilePath]);
                }
                FileTransferStatusText = $"Completed: {snap.FileName}";
                var verb = snap.Direction == FileTransferDirection.AndroidToWindows ? "Received" : "Sent";
                _showHomeFeedback?.Invoke($"File {verb.ToLowerInvariant()}: {snap.FileName}", false);
                if (snap.BatchTotalFiles > 1)
                {
                    var entries = _controller.GetTransferQueue().Where(f => f.BatchId == snap.BatchId).ToList();
                    if (entries.Count == snap.BatchTotalFiles && entries.All(f => f.State is FileTransferState.Completed or FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Interrupted))
                        ShowTransferToastOrNotice("Batch finished", $"{entries.Count(f => f.State == FileTransferState.Completed)} of {entries.Count} files completed.", $"batch|{snap.BatchId}");
                }
                else
                {
                    ShowTransferToastOrNotice(
                        $"File {verb}",
                        $"{snap.FileName} ({FormatBytes(snap.TotalBytes)})",
                        $"xfer|{snap.TransferId}",
                        heroImagePath: snap.Direction == FileTransferDirection.AndroidToWindows ? snap.FinalFilePath : null);
                }
            }
            else if (snap.State == FileTransferState.Failed)
            {
                FileTransferStatusText = $"Failed ({snap.FileName}): {snap.ErrorMessage}";
                _showHomeFeedback?.Invoke($"Transfer failed: {snap.FileName} ({snap.ErrorMessage})", true);
                ShowTransferToastOrNotice("File Transfer Failed", $"{snap.FileName}: {snap.ErrorMessage}", $"xfer|{snap.TransferId}");
            }
            if (snap.State is FileTransferState.Completed or FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Interrupted)
            {
                RefreshTransferQueueAndHistory();
            }
        });
    }

    private void ShowTransferToastOrNotice(string title, string body, string tagKey, string? heroImagePath = null)
    {
        var toastService = _getToastService?.Invoke();
        if (toastService is not null)
        {
            toastService.ShowLocalNotice(title, body, tagKey: tagKey, heroImagePath: heroImagePath, openFilesOnClick: true);
        }
        else
        {
            _showTransferNoticeAction?.Invoke(title, body);
        }
    }

    private static FileTransferViewItem ToTransferViewItem(QueuedTransferView q)
    {
        var pct = q.TotalBytes > 0
            ? Math.Clamp(q.BytesTransferred * 100.0 / q.TotalBytes, 0.0, 100.0)
            : (q.State == FileTransferState.Completed ? 100.0 : 0.0);
        var dirLabel = q.Direction == FileTransferDirection.WindowsToAndroid ? "To" : "From";
        var ext = Path.GetExtension(q.FileName).TrimStart('.').ToUpperInvariant();
        var fileType = string.IsNullOrEmpty(ext) ? "FILE" : ext;
        var progressText = $"{FormatBytes(q.BytesTransferred)} / {FormatBytes(q.TotalBytes)} ({pct:F1}%)";
        var speedText = q.SmoothedSpeedBytesPerSec > 0
            ? $"{FormatBytes(q.SmoothedSpeedBytesPerSec)}/s" + (q.EtaSeconds is > 0 ? $" · ETA {q.EtaSeconds}s" : "")
            : string.Empty;
        var isIncomingOffer = q.Direction == FileTransferDirection.AndroidToWindows && q.State == FileTransferState.Offered;
        var isQueued = q.State == FileTransferState.Queued;
        var isActive = q.State is FileTransferState.Offered or FileTransferState.Accepted or FileTransferState.Transferring or FileTransferState.Verifying;
        var canPause = q.State is FileTransferState.Queued or FileTransferState.Offered or FileTransferState.Accepted or FileTransferState.Transferring;
        var canResume = q.Direction == FileTransferDirection.WindowsToAndroid &&
            q.State is FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering;
        var canRetry = q.Direction == FileTransferDirection.WindowsToAndroid &&
            q.State is FileTransferState.Failed or FileTransferState.Cancelled or FileTransferState.Rejected;
        var isCompleted = q.State == FileTransferState.Completed && !string.IsNullOrEmpty(q.FinalFilePath);
        var queueLabel = q.TotalInBatch > 1 ? $"#{q.QueuePosition}/{q.TotalInBatch}" : "#1";
        var displayName = string.IsNullOrEmpty(q.RelativePath) ? q.FileName : q.RelativePath;

        return new FileTransferViewItem(
            q.EngineTransferId ?? q.QueueId,
            displayName,
            fileType,
            q.PeerDeviceName,
            dirLabel,
            pct,
            progressText,
            speedText,
            q.State,
            q.State.ToString(),
            queueLabel,
            isIncomingOffer,
            isQueued,
            isActive,
            canPause,
            canResume,
            canRetry,
            isCompleted,
            q.BatchId,
            q.FinalFilePath,
            q.ErrorMessage);
    }

    private string _phoneStorageSearchQuery = string.Empty;
    private string? _phoneStorageBannerNotice;
    private readonly Stack<string> _phoneStorageBackStack = new();
    private readonly Stack<string> _phoneStorageForwardStack = new();
    private PhoneStorageDeviceSnapshot _phoneStorageSnapshot = new(
        string.Empty, false, false, null, "Select a connected Android phone.", string.Empty, null, [], false, null);
    private bool _isPhoneStorageGridView;
    private PhoneGalleryDeviceSnapshot _phoneGallerySnapshot = new(
        string.Empty, false, false, "none", "Select a connected Android phone.",
        "all", null, string.Empty, "date_desc", [], [], false, false, null);
    private string? _phoneGalleryBannerNotice;
    private string _phoneGalleryCollection = "all";
    private string? _selectedPhoneGalleryAlbumId = string.Empty;
    private static readonly PhoneGalleryAlbumPayload AllPhoneGalleryAlbumsOption =
        new(string.Empty, "All albums", 0, null, null);
    private const double PhoneGalleryMinCardWidth = 210;
    private const double PhoneGalleryMaxCardWidth = 260;
    private const double PhoneGalleryCardMargin = 6;
    private int _phoneGalleryColumnCount = 5;
    private double _phoneGalleryCardWidth = 220;
    private string _phoneGallerySortOrder = "date_desc";
    private string? _phoneGalleryPreviewPath;
    private BitmapImage? _phoneGalleryPreviewImage;
    private Uri? _phoneGalleryPreviewUri;
    private bool _phoneGalleryPreviewIsVideo;
    private string? _phoneGalleryViewerItemId;
    private bool _phoneGalleryViewerOpen;
    private bool _phoneGalleryViewerLoading;
    private string? _phoneGalleryViewerStatusText;
    private double _phoneGalleryViewerZoom = 1;
    private int _phoneGalleryViewerPendingNavigation;
    private System.Windows.Window? _phoneGalleryViewerWindow;
    private readonly HashSet<string> _selectedGalleryMediaIds = new(StringComparer.Ordinal);

    public ObservableCollection<PhoneStorageItemView> PhoneStorageItems { get; } = [];
    public ObservableCollection<PhoneStorageBreadcrumbView> PhoneStorageBreadcrumbs { get; } = [];
    public ObservableCollection<PhoneGalleryItemView> PhoneGalleryItems { get; } = [];
    public ObservableCollection<PhoneGalleryRowView> PhoneGalleryRows { get; } = [];
    public ObservableCollection<PhoneGalleryAlbumPayload> PhoneGalleryAlbums { get; } = [];
    public int PhoneGalleryColumnCount => _phoneGalleryColumnCount;
    public bool IsPhoneStorageGridView => _isPhoneStorageGridView;
    public bool IsPhoneStorageListView => !_isPhoneStorageGridView;
    public bool HasPhoneStorageGridView => HasPhoneStorageAccess && IsPhoneStorageGridView;
    public bool HasPhoneStorageListView => HasPhoneStorageAccess && IsPhoneStorageListView;

    public void SetPhoneStorageGridView(bool isGridView)
    {
        if (_isPhoneStorageGridView == isGridView) return;
        _isPhoneStorageGridView = isGridView;
        OnPropertyChanged(nameof(IsPhoneStorageGridView));
        OnPropertyChanged(nameof(IsPhoneStorageListView));
        OnPropertyChanged(nameof(HasPhoneStorageGridView));
        OnPropertyChanged(nameof(HasPhoneStorageListView));
    }

    public string PhoneStorageSearchQuery
    {
        get => _phoneStorageSearchQuery;
        set
        {
            if (SetProperty(ref _phoneStorageSearchQuery, value))
            {
                RebuildPhoneStorageItems();
                PhoneStorageClearSearchCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasPhoneStorageAccess => _phoneStorageSnapshot.AccessGranted;
    public bool NeedsPhoneStorageAccess => !_phoneStorageSnapshot.AccessGranted;
    public bool IsPhoneStorageLoading => _phoneStorageSnapshot.IsLoading;
    public bool HasPhoneStorageError => !string.IsNullOrWhiteSpace(_phoneStorageSnapshot.ErrorMessage);
    public string PhoneStorageErrorText => _phoneStorageSnapshot.ErrorMessage ?? string.Empty;
    public bool IsPhoneStorageEmpty => !IsPhoneStorageLoading && HasPhoneStorageAccess && PhoneStorageItems.Count == 0 && !HasPhoneStorageError;
    public bool CanPhoneStorageBack => _phoneStorageBackStack.Count > 0 && SelectedDevice is { IsAuthenticatedOnline: true };
    public bool CanPhoneStorageForward => _phoneStorageForwardStack.Count > 0 && SelectedDevice is { IsAuthenticatedOnline: true };
    public bool CanPhoneStorageUp => !string.IsNullOrEmpty(_phoneStorageSnapshot.CurrentPath) && SelectedDevice is { IsAuthenticatedOnline: true };
    public bool HasPhoneStorageSelection => PhoneStorageItems.Any(i => i.IsSelected);
    public string PhoneStorageStatusText => _phoneStorageBannerNotice
        ?? _phoneStorageSnapshot.StatusMessage
        ?? "Connect your phone to browse storage.";

    public string PhoneStorageSelectionSummaryText
    {
        get
        {
            var selected = PhoneStorageItems.Where(i => i.IsSelected).ToList();
            if (selected.Count == 0)
            {
                return $"{PhoneStorageItems.Count} item(s)";
            }
            var totalBytes = selected.Where(i => !i.IsDirectory).Sum(i => i.SizeBytes);
            return totalBytes > 0
                ? $"{selected.Count} selected ({FormatBytes(totalBytes)})"
                : $"{selected.Count} selected";
        }
    }

    public void UpdatePhoneStorageSelection(IEnumerable<PhoneStorageItemView> selectedItems)
    {
        var set = selectedItems.ToHashSet();
        foreach (var item in PhoneStorageItems)
        {
            item.IsSelected = set.Contains(item);
        }
        NotifyPhoneStorageSelectionChanged();
    }

    private void NotifyPhoneStorageSelectionChanged()
    {
        OnPropertyChanged(nameof(HasPhoneStorageSelection));
        OnPropertyChanged(nameof(PhoneStorageSelectionSummaryText));
        PhoneStorageDownloadSelectedCommand.RaiseCanExecuteChanged();
        PhoneStorageCopySelectedCommand.RaiseCanExecuteChanged();
    }

    public void EnsurePhoneStorageLoaded()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev)
        {
            ApplyPhoneStorageSnapshot(_controller.GetPhoneStorageSnapshot(SelectedDevice?.DeviceId));
            return;
        }
        var snap = _controller.GetPhoneStorageSnapshot(dev.DeviceId);
        ApplyPhoneStorageSnapshot(snap);
        if (!snap.AccessGranted)
        {
            _controller.RequestPhoneStorageAccessStatus(dev.DeviceId);
        }
        else if (!snap.HasLoadedListing && !snap.IsLoading)
        {
            _controller.ListPhoneStorageDirectory(dev.DeviceId, snap.CurrentPath);
        }
    }

    private void CheckPhoneStorageAccess()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _phoneStorageBannerNotice = null;
        _controller.RequestPhoneStorageAccessStatus(dev.DeviceId);
    }

    private void RefreshPhoneStorage()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _phoneStorageBannerNotice = null;
        if (!_phoneStorageSnapshot.AccessGranted)
        {
            _controller.RequestPhoneStorageAccessStatus(dev.DeviceId);
        }
        else
        {
            _controller.ListPhoneStorageDirectory(dev.DeviceId, _phoneStorageSnapshot.CurrentPath, forceRefresh: true);
        }
    }

    private void NavigatePhoneStorageTo(string targetPath, bool recordHistory = true)
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _phoneStorageBannerNotice = null;
        var current = _phoneStorageSnapshot.CurrentPath;
        if (recordHistory && !string.Equals(current, targetPath, StringComparison.Ordinal))
        {
            _phoneStorageBackStack.Push(current);
            _phoneStorageForwardStack.Clear();
        }
        _controller.ListPhoneStorageDirectory(dev.DeviceId, targetPath);
        RaisePhoneStorageNavCanExecute();
    }

    private void NavigatePhoneStorageBack()
    {
        if (_phoneStorageBackStack.Count == 0 || SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _phoneStorageForwardStack.Push(_phoneStorageSnapshot.CurrentPath);
        var prev = _phoneStorageBackStack.Pop();
        _controller.ListPhoneStorageDirectory(dev.DeviceId, prev);
        RaisePhoneStorageNavCanExecute();
    }

    private void NavigatePhoneStorageForward()
    {
        if (_phoneStorageForwardStack.Count == 0 || SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _phoneStorageBackStack.Push(_phoneStorageSnapshot.CurrentPath);
        var next = _phoneStorageForwardStack.Pop();
        _controller.ListPhoneStorageDirectory(dev.DeviceId, next);
        RaisePhoneStorageNavCanExecute();
    }

    private void NavigatePhoneStorageUp()
    {
        var current = _phoneStorageSnapshot.CurrentPath;
        if (string.IsNullOrEmpty(current)) return;
        var idx = current.LastIndexOf('/');
        var parent = idx > 0 ? current[..idx] : string.Empty;
        NavigatePhoneStorageTo(parent);
    }

    private void OpenPhoneStorageItem(PhoneStorageItemView? item)
    {
        if (item is null) return;
        if (item.IsDirectory)
        {
            NavigatePhoneStorageTo(item.Path);
            return;
        }
        UpdatePhoneStorageSelection([item]);
        DownloadSelectedPhoneStorageItems();
    }

    private void DownloadSelectedPhoneStorageItems()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var paths = PhoneStorageItems.Where(i => i.IsSelected).Select(i => i.Path).ToList();
        if (paths.Count == 0) return;

        var destDir = _pickFolderAction?.Invoke();
        if (string.IsNullOrWhiteSpace(destDir))
        {
            return;
        }

        var (sent, err) = _controller.DownloadFromPhoneStorage(dev.DeviceId, paths, destDir, isClipboardCopy: false);
        _phoneStorageBannerNotice = sent
            ? $"Downloading {paths.Count} item(s) to '{destDir}' (see Transfers tab for progress)."
            : (err ?? "Could not start download.");
        OnPropertyChanged(nameof(PhoneStorageStatusText));
    }

    private void CopySelectedPhoneStorageItems()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var paths = PhoneStorageItems.Where(i => i.IsSelected).Select(i => i.Path).ToList();
        if (paths.Count == 0) return;

        var stageDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nexus",
            "PhoneStorageClipboard",
            Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(stageDir);

        var (sent, err) = _controller.DownloadFromPhoneStorage(dev.DeviceId, paths, stageDir, isClipboardCopy: true);
        _phoneStorageBannerNotice = sent
            ? $"Preparing {paths.Count} item(s) for Windows clipboard..."
            : (err ?? "Could not prepare copy.");
        OnPropertyChanged(nameof(PhoneStorageStatusText));
    }

    private void OnPhoneStorageStateChanged(string deviceId)
    {
        _dispatcher.Invoke(() =>
        {
            var snap = _controller.GetPhoneStorageSnapshot(deviceId);
            NotifyFolderSyncWaiters(deviceId, snap);
            if (SelectedDevice?.DeviceId == deviceId || string.IsNullOrEmpty(deviceId))
            {
                ApplyPhoneStorageSnapshot(_controller.GetPhoneStorageSnapshot(SelectedDevice?.DeviceId));
            }
        });
    }

    // ---- Folder Sync (Real LAN Diffing via PhoneStorage + TransferQueue) ----
    private readonly Dictionary<string, TaskCompletionSource<PhoneStorageDeviceSnapshot>> _folderSyncWaiters = new(StringComparer.Ordinal);
    private readonly HashSet<string> _syncingPairIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _autoSyncedOnlineDeviceIds = new(StringComparer.Ordinal);
    private string _newSyncLocalPath = string.Empty;
    private string _newSyncRemotePath = "Download";
    private FolderSyncDirection _newSyncDirection = FolderSyncDirection.TwoWay;
    private bool _newSyncAutoSyncOnConnect;
    private string? _folderSyncStatusMessage;
    private bool _folderSyncStatusIsError;

    public string NewSyncLocalPath
    {
        get => _newSyncLocalPath;
        set => SetProperty(ref _newSyncLocalPath, value ?? string.Empty);
    }

    public string NewSyncRemotePath
    {
        get => _newSyncRemotePath;
        set => SetProperty(ref _newSyncRemotePath, value ?? string.Empty);
    }

    public FolderSyncDirection NewSyncDirection
    {
        get => _newSyncDirection;
        set => SetProperty(ref _newSyncDirection, value);
    }

    public bool NewSyncAutoSyncOnConnect
    {
        get => _newSyncAutoSyncOnConnect;
        set => SetProperty(ref _newSyncAutoSyncOnConnect, value);
    }

    public string? FolderSyncStatusMessage
    {
        get => _folderSyncStatusMessage;
        private set
        {
            if (SetProperty(ref _folderSyncStatusMessage, value))
            {
                OnPropertyChanged(nameof(HasFolderSyncStatus));
            }
        }
    }

    public bool FolderSyncStatusIsError
    {
        get => _folderSyncStatusIsError;
        private set => SetProperty(ref _folderSyncStatusIsError, value);
    }

    public bool HasFolderSyncStatus => !string.IsNullOrWhiteSpace(_folderSyncStatusMessage);
    public bool HasFolderSyncPairs => FolderSyncPairs.Count > 0;
    public bool HasNoFolderSyncPairs => FolderSyncPairs.Count == 0;

    private void PickFolderSyncLocalPath()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose PC folder to sync"
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            NewSyncLocalPath = dialog.FolderName;
        }
    }

    private void UseCurrentPhoneFolderForSync()
    {
        var path = _phoneStorageSnapshot.CurrentPath ?? string.Empty;
        NewSyncRemotePath = string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().TrimStart('/');
    }

    private void AddFolderSyncPair()
    {
        var dev = SelectedDevice;
        if (dev is null || dev.IsRevoked)
        {
            SetFolderSyncStatus("Select a paired Android phone first.", isError: true);
            return;
        }
        var local = _newSyncLocalPath.Trim();
        if (string.IsNullOrWhiteSpace(local) || !Directory.Exists(local))
        {
            SetFolderSyncStatus("Choose an existing folder on this PC.", isError: true);
            return;
        }
        var remote = NormalizeRemoteSyncPath(_newSyncRemotePath);
        var existing = (_getSettings().FolderSyncPairs ?? []).ToList();
        if (existing.Any(p =>
            string.Equals(p.DeviceId, dev.DeviceId, StringComparison.Ordinal) &&
            string.Equals(Path.GetFullPath(p.LocalPath), Path.GetFullPath(local), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.RemotePath, remote, StringComparison.OrdinalIgnoreCase)))
        {
            SetFolderSyncStatus("That folder pair is already configured.", isError: true);
            return;
        }

        existing.Add(new FolderSyncPairRecord(
            Id: Guid.NewGuid().ToString("N"),
            DeviceId: dev.DeviceId,
            LocalPath: Path.GetFullPath(local),
            RemotePath: remote,
            Direction: _newSyncDirection,
            AutoSyncOnConnect: _newSyncAutoSyncOnConnect,
            LastSyncedUtc: null,
            LastSummary: "Ready to sync"));

        _updateSettings(_getSettings() with { FolderSyncPairs = existing });
        NewSyncLocalPath = string.Empty;
        SetFolderSyncStatus($"Added folder pair for {dev.DeviceName}.", isError: false);
        RefreshFolderSyncPairs();
    }

    private void RemoveFolderSyncPair(string? pairId)
    {
        if (string.IsNullOrWhiteSpace(pairId)) return;
        var list = (_getSettings().FolderSyncPairs ?? []).Where(p => !string.Equals(p.Id, pairId, StringComparison.Ordinal)).ToList();
        _updateSettings(_getSettings() with { FolderSyncPairs = list });
        RefreshFolderSyncPairs();
    }

    private void ToggleFolderSyncAuto(string? pairId)
    {
        if (string.IsNullOrWhiteSpace(pairId)) return;
        var list = (_getSettings().FolderSyncPairs ?? []).Select(p =>
            string.Equals(p.Id, pairId, StringComparison.Ordinal)
                ? p with { AutoSyncOnConnect = !p.AutoSyncOnConnect }
                : p).ToList();
        _updateSettings(_getSettings() with { FolderSyncPairs = list });
        RefreshFolderSyncPairs();
    }

    private void OpenFolderSyncLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true }); } catch { }
    }

    public void RefreshFolderSyncPairs()
    {
        var pairs = _getSettings().FolderSyncPairs ?? [];
        var devMap = _getDevices().ToDictionary(d => d.DeviceId, d => d.DeviceName, StringComparer.Ordinal);

        FolderSyncPairs.Clear();
        foreach (var p in pairs)
        {
            var devName = devMap.TryGetValue(p.DeviceId, out var n) ? n : "Paired phone";
            var dirLabel = p.Direction switch
            {
                FolderSyncDirection.PcToPhone => "PC → Phone",
                FolderSyncDirection.PhoneToPc => "Phone → PC",
                _ => "Two-way"
            };
            var lastSyncDisplay = p.LastSyncedUtc.HasValue
                ? $"Last synced {p.LastSyncedUtc.Value.ToLocalTime():g}"
                : "Not synced yet";
            var isSyncing = _syncingPairIds.Contains(p.Id);
            FolderSyncPairs.Add(new FolderSyncPairView(
                p.Id,
                p.DeviceId,
                devName,
                p.LocalPath,
                p.RemotePath,
                string.IsNullOrWhiteSpace(p.RemotePath) ? "Internal storage (Root)" : p.RemotePath,
                p.Direction,
                dirLabel,
                p.AutoSyncOnConnect,
                lastSyncDisplay,
                p.LastSummary ?? "Ready",
                isSyncing,
                p.LastSummary?.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) == true));
        }

        OnPropertyChanged(nameof(HasFolderSyncPairs));
        OnPropertyChanged(nameof(HasNoFolderSyncPairs));
        SyncAllFolderPairsCommand.RaiseCanExecuteChanged();
    }

    private void SetFolderSyncStatus(string message, bool isError)
    {
        FolderSyncStatusIsError = isError;
        FolderSyncStatusMessage = message;
    }

    public void TriggerAutoSyncForNewlyConnectedDevices(HashSet<string> onlineIds)
    {
        _autoSyncedOnlineDeviceIds.RemoveWhere(id => !onlineIds.Contains(id));
        var pairs = _getSettings().FolderSyncPairs ?? [];
        foreach (var id in onlineIds)
        {
            if (!_autoSyncedOnlineDeviceIds.Add(id)) continue;
            var autoPairs = pairs.Where(p => p.AutoSyncOnConnect && string.Equals(p.DeviceId, id, StringComparison.Ordinal)).Select(p => p.Id).ToList();
            if (autoPairs.Count > 0)
            {
                _ = Task.Run(() =>
                {
                    foreach (var pid in autoPairs)
                    {
                        _dispatcher.Invoke(() => _ = SyncFolderPairByIdAsync(pid));
                    }
                });
            }
        }
    }

    internal async Task SyncAllFolderPairsAsync()
    {
        var pairs = (_getSettings().FolderSyncPairs ?? []).Select(p => p.Id).ToList();
        foreach (var id in pairs)
        {
            await SyncFolderPairByIdAsync(id);
        }
    }

    private async Task SyncFolderPairByIdAsync(string? pairId)
    {
        if (string.IsNullOrWhiteSpace(pairId)) return;
        var pair = (_getSettings().FolderSyncPairs ?? []).FirstOrDefault(p => string.Equals(p.Id, pairId, StringComparison.Ordinal));
        if (pair is null || !_syncingPairIds.Add(pair.Id)) return;

        RefreshFolderSyncPairs();
        try
        {
            var dev = _getDevices().FirstOrDefault(d => string.Equals(d.DeviceId, pair.DeviceId, StringComparison.Ordinal));
            if (dev is not { IsAuthenticatedOnline: true })
            {
                UpdatePairResult(pair.Id, null, "Error: Phone is offline.");
                SetFolderSyncStatus("Connect your paired phone on Wi-Fi to sync.", isError: true);
                return;
            }
            if (!Directory.Exists(pair.LocalPath))
            {
                UpdatePairResult(pair.Id, null, "Error: Local PC folder not found.");
                SetFolderSyncStatus($"Folder not found: {pair.LocalPath}", isError: true);
                return;
            }

            var currentSnap = _controller.GetPhoneStorageSnapshot(pair.DeviceId);
            if (!currentSnap.IsSupportedByPeer)
            {
                UpdatePairResult(pair.Id, null, "Error: Phone app does not support Phone storage.");
                SetFolderSyncStatus("Update the Nexus Android app on your phone so it supports phone.storage.v1.", isError: true);
                return;
            }
            if (!currentSnap.AccessGranted)
            {
                _controller.RequestPhoneStorageAccessStatus(pair.DeviceId);
                UpdatePairResult(pair.Id, null, "Error: Enable Phone storage access on Android.");
                SetFolderSyncStatus("Enable Phone storage access in Nexus Settings on your phone first.", isError: true);
                return;
            }

            SetFolderSyncStatus($"Scanning phone folder '{(string.IsNullOrWhiteSpace(pair.RemotePath) ? "Root" : pair.RemotePath)}'…", isError: false);
            var remoteSnap = await ListRemoteDirectoryWithTimeoutAsync(pair.DeviceId, pair.RemotePath, TimeSpan.FromSeconds(12));
            if (remoteSnap is null)
            {
                UpdatePairResult(pair.Id, null, "Error: Timed out reading phone folder.");
                SetFolderSyncStatus("Timed out reading folder on phone.", isError: true);
                return;
            }
            if (!remoteSnap.AccessGranted)
            {
                UpdatePairResult(pair.Id, null, "Error: Enable Phone storage access on Android.");
                SetFolderSyncStatus("Enable Phone storage access in Nexus on your phone first.", isError: true);
                return;
            }
            if (!string.IsNullOrWhiteSpace(remoteSnap.ErrorMessage))
            {
                UpdatePairResult(pair.Id, null, $"Error: {remoteSnap.ErrorMessage}");
                SetFolderSyncStatus(remoteSnap.ErrorMessage, isError: true);
                return;
            }

            var localFiles = Directory.EnumerateFiles(pair.LocalPath, "*", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .ToList();
            var (toUpload, toDownload) = ComputeFolderSyncDiff(localFiles, remoteSnap.Entries, pair.Direction);

            var upCount = 0;
            var downCount = 0;
            var errs = new List<string>();

            if (toUpload.Count > 0)
            {
                var (queued, uploadErrs) = _controller.EnqueueFiles(pair.DeviceId, toUpload);
                upCount = queued;
                errs.AddRange(uploadErrs);
            }
            if (toDownload.Count > 0)
            {
                var (sent, dlErr) = _controller.DownloadFromPhoneStorage(pair.DeviceId, toDownload, pair.LocalPath, isClipboardCopy: false);
                if (sent) downCount = toDownload.Count;
                else if (!string.IsNullOrWhiteSpace(dlErr)) errs.Add(dlErr);
            }

            var summary = errs.Count > 0
                ? $"Error: {errs[0]}"
                : (upCount == 0 && downCount == 0
                    ? $"Up to date ({localFiles.Count} local / {remoteSnap.Entries.Count(e => !e.IsDirectory)} phone files)"
                    : $"Queued {upCount} upload{(upCount == 1 ? "" : "s")}, {downCount} download{(downCount == 1 ? "" : "s")}");

            UpdatePairResult(pair.Id, errs.Count > 0 ? null : DateTimeOffset.UtcNow, summary);
            SetFolderSyncStatus(summary, isError: errs.Count > 0);
        }
        finally
        {
            _syncingPairIds.Remove(pair.Id);
            RefreshFolderSyncPairs();
        }
    }

    private async Task<PhoneStorageDeviceSnapshot?> ListRemoteDirectoryWithTimeoutAsync(string deviceId, string remotePath, TimeSpan timeout)
    {
        var key = $"{deviceId}|{NormalizeRemoteSyncPath(remotePath)}";
        var tcs = new TaskCompletionSource<PhoneStorageDeviceSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        _folderSyncWaiters[key] = tcs;
        try
        {
            if (!_controller.ListPhoneStorageDirectory(deviceId, NormalizeRemoteSyncPath(remotePath), forceRefresh: true))
            {
                return null;
            }
            using var cts = new CancellationTokenSource(timeout);
            using var reg = cts.Token.Register(() => tcs.TrySetCanceled());
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _folderSyncWaiters.Remove(key);
        }
    }

    private void NotifyFolderSyncWaiters(string deviceId, PhoneStorageDeviceSnapshot snap)
    {
        if (snap.IsLoading) return;
        if (!snap.HasLoadedListing && snap.AccessGranted && string.IsNullOrWhiteSpace(snap.ErrorMessage)) return;

        var normalized = NormalizeRemoteSyncPath(snap.CurrentPath);
        var exactKey = $"{deviceId}|{normalized}";
        if (_folderSyncWaiters.TryGetValue(exactKey, out var exact))
        {
            exact.TrySetResult(snap);
            return;
        }

        if (!snap.AccessGranted || !string.IsNullOrWhiteSpace(snap.ErrorMessage))
        {
            foreach (var kv in _folderSyncWaiters.Where(x => x.Key.StartsWith(deviceId + "|", StringComparison.Ordinal)).ToList())
            {
                kv.Value.TrySetResult(snap);
            }
        }
    }

    private void UpdatePairResult(string pairId, DateTimeOffset? lastSyncedUtc, string summary)
    {
        var list = (_getSettings().FolderSyncPairs ?? []).Select(p =>
            string.Equals(p.Id, pairId, StringComparison.Ordinal)
                ? p with { LastSyncedUtc = lastSyncedUtc ?? p.LastSyncedUtc, LastSummary = summary }
                : p).ToList();
        _updateSettings(_getSettings() with { FolderSyncPairs = list });
    }

    private static string NormalizeRemoteSyncPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Trim().Replace('\\', '/').Trim('/');
    }

    public static (List<string> ToUpload, List<string> ToDownload) ComputeFolderSyncDiff(
        IReadOnlyList<FileInfo> localFiles,
        IReadOnlyList<PhoneStorageEntryPayload> remoteEntries,
        FolderSyncDirection direction)
    {
        var remoteFiles = remoteEntries
            .Where(e => !e.IsDirectory && !string.IsNullOrWhiteSpace(e.Name))
            .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var localMap = localFiles
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var toUpload = new List<string>();
        var toDownload = new List<string>();

        if (direction is FolderSyncDirection.PcToPhone or FolderSyncDirection.TwoWay)
        {
            foreach (var local in localFiles)
            {
                if (!remoteFiles.TryGetValue(local.Name, out var remote))
                {
                    toUpload.Add(local.FullName);
                }
                else if (local.Length != remote.SizeBytes)
                {
                    var remoteMod = remote.LastModified > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(remote.LastModified)
                        : DateTimeOffset.MinValue;
                    if (direction == FolderSyncDirection.PcToPhone || local.LastWriteTimeUtc > remoteMod.AddSeconds(2))
                    {
                        toUpload.Add(local.FullName);
                    }
                }
            }
        }

        if (direction is FolderSyncDirection.PhoneToPc or FolderSyncDirection.TwoWay)
        {
            foreach (var remote in remoteFiles.Values)
            {
                if (!localMap.TryGetValue(remote.Name, out var local))
                {
                    toDownload.Add(remote.Path);
                }
                else if (remote.SizeBytes != local.Length)
                {
                    var remoteMod = remote.LastModified > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(remote.LastModified)
                        : DateTimeOffset.MinValue;
                    if (direction == FolderSyncDirection.PhoneToPc || remoteMod > local.LastWriteTimeUtc.AddSeconds(2))
                    {
                        toDownload.Add(remote.Path);
                    }
                }
            }
        }

        return (toUpload, toDownload);
    }

    private void OnPhoneStorageClipboardCopyReady(ClipboardCopyReadyEvent evt)
    {
        _dispatcher.Invoke(() =>
        {
            try
            {
                var list = new System.Collections.Specialized.StringCollection();
                foreach (var path in evt.LocalPaths)
                {
                    if (File.Exists(path) || Directory.Exists(path))
                    {
                        list.Add(path);
                    }
                }
                if (list.Count > 0)
                {
                    System.Windows.Clipboard.SetFileDropList(list);
                    _phoneStorageBannerNotice = evt.SummaryMessage;
                }
                else
                {
                    _phoneStorageBannerNotice = "Copy failed: no local files were available.";
                }
            }
            catch (Exception ex)
            {
                _phoneStorageBannerNotice = $"Could not copy to Windows clipboard: {ex.Message}";
            }
            OnPropertyChanged(nameof(PhoneStorageStatusText));
        });
    }

    private void ApplyPhoneStorageSnapshot(PhoneStorageDeviceSnapshot snap)
    {
        _phoneStorageSnapshot = snap;
        RebuildPhoneStorageItems();
        RebuildPhoneStorageBreadcrumbs();
        OnPropertyChanged(nameof(HasPhoneStorageAccess));
        OnPropertyChanged(nameof(NeedsPhoneStorageAccess));
        OnPropertyChanged(nameof(HasPhoneStorageGridView));
        OnPropertyChanged(nameof(HasPhoneStorageListView));
        OnPropertyChanged(nameof(IsPhoneStorageLoading));
        OnPropertyChanged(nameof(HasPhoneStorageError));
        OnPropertyChanged(nameof(PhoneStorageErrorText));
        OnPropertyChanged(nameof(IsPhoneStorageEmpty));
        OnPropertyChanged(nameof(PhoneStorageStatusText));
        RaisePhoneStorageNavCanExecute();
        NotifyPhoneStorageSelectionChanged();
    }

    private void RebuildPhoneStorageItems()
    {
        PhoneStorageItems.Clear();
        var query = _phoneStorageSearchQuery.Trim();
        foreach (var entry in _phoneStorageSnapshot.Entries)
        {
            if (!string.IsNullOrEmpty(query) &&
                !entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var sizeDisplay = entry.IsDirectory ? "—" : FormatBytes(entry.SizeBytes);
            var modifiedDisplay = entry.LastModified > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(entry.LastModified).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "—";
            var typeDisplay = entry.IsDirectory
                ? "Folder"
                : (string.IsNullOrWhiteSpace(entry.MimeType) ? "File" : entry.MimeType);
            PhoneStorageItems.Add(new PhoneStorageItemView(
                entry.Name,
                entry.Path,
                entry.IsDirectory,
                entry.SizeBytes,
                sizeDisplay,
                modifiedDisplay,
                typeDisplay));
        }
        OnPropertyChanged(nameof(IsPhoneStorageEmpty));
    }

    private void RebuildPhoneStorageBreadcrumbs()
    {
        PhoneStorageBreadcrumbs.Clear();
        var rootLabel = string.IsNullOrWhiteSpace(_phoneStorageSnapshot.RootName)
            ? "Phone storage"
            : _phoneStorageSnapshot.RootName!;
        PhoneStorageBreadcrumbs.Add(new PhoneStorageBreadcrumbView(rootLabel, string.Empty));
        if (string.IsNullOrWhiteSpace(_phoneStorageSnapshot.CurrentPath)) return;

        var parts = _phoneStorageSnapshot.CurrentPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var acc = string.Empty;
        foreach (var part in parts)
        {
            acc = string.IsNullOrEmpty(acc) ? part : $"{acc}/{part}";
            PhoneStorageBreadcrumbs.Add(new PhoneStorageBreadcrumbView(part, acc));
        }
    }

    private void RaisePhoneStorageNavCanExecute()
    {
        OnPropertyChanged(nameof(CanPhoneStorageBack));
        OnPropertyChanged(nameof(CanPhoneStorageForward));
        OnPropertyChanged(nameof(CanPhoneStorageUp));
        PhoneStorageBackCommand.RaiseCanExecuteChanged();
        PhoneStorageForwardCommand.RaiseCanExecuteChanged();
        PhoneStorageUpCommand.RaiseCanExecuteChanged();
        PhoneStorageRefreshCommand.RaiseCanExecuteChanged();
        PhoneStorageCheckAccessCommand.RaiseCanExecuteChanged();
    }

    public bool IsPhoneGallerySupported => _phoneGallerySnapshot.IsSupported;
    public bool HasPhoneGalleryAccess => _phoneGallerySnapshot.AccessGranted;
    public bool NeedsPhoneGalleryAccess => IsPhoneGallerySupported && !HasPhoneGalleryAccess;
    public bool NeedsPhoneGalleryUnsupported => !IsPhoneGallerySupported;
    public string PhoneGalleryUnsupportedTitle => SelectedDeviceIsOnline
        ? "Update Nexus on your phone to use Gallery"
        : "Connect your phone to browse Gallery";
    public string PhoneGalleryUnsupportedDescription => SelectedDeviceIsOnline
        ? "The connected Android app does not advertise phone.gallery.v1 yet. Rebuild and install the latest Nexus APK on your phone, then click Refresh."
        : "Pair or connect your Android phone on the same Wi-Fi network to view photos and videos.";
    public bool IsPhoneGalleryLoading => _phoneGallerySnapshot.IsLoading;
    public bool HasPhoneGalleryError => !string.IsNullOrWhiteSpace(_phoneGallerySnapshot.ErrorMessage);
    public string PhoneGalleryErrorText => _phoneGallerySnapshot.ErrorMessage ?? string.Empty;
    public bool HasPhoneGalleryItems => PhoneGalleryItems.Count > 0;
    public bool IsPhoneGalleryEmpty =>
        !IsPhoneGalleryLoading && HasPhoneGalleryAccess && PhoneGalleryItems.Count == 0 && !HasPhoneGalleryError;
    public bool PhoneGalleryHasMore => _phoneGallerySnapshot.HasMore;
    public bool HasPhoneGallerySelection => _selectedGalleryMediaIds.Count > 0;
    public bool HasPhoneGalleryNotice =>
        !string.IsNullOrWhiteSpace(_phoneGalleryBannerNotice) ||
        IsPhoneGalleryActivityStatus(_phoneGallerySnapshot.StatusMessage);
    public string PhoneGalleryStatusText => _phoneGalleryBannerNotice
        ?? (IsPhoneGalleryActivityStatus(_phoneGallerySnapshot.StatusMessage)
            ? _phoneGallerySnapshot.StatusMessage!
            : string.Empty);
    public string PhoneGallerySelectionSummaryText => HasPhoneGallerySelection
        ? $"{_selectedGalleryMediaIds.Count} selected"
        : string.Empty;
    public bool IsPhoneGalleryPreviewOpen => !string.IsNullOrWhiteSpace(_phoneGalleryPreviewPath);
    public bool PhoneGalleryPreviewIsVideo => IsPhoneGalleryPreviewOpen && _phoneGalleryPreviewIsVideo;
    public bool IsPhoneGalleryPreviewImage => IsPhoneGalleryPreviewOpen && !_phoneGalleryPreviewIsVideo;
    public BitmapImage? PhoneGalleryPreviewImage => _phoneGalleryPreviewImage;
    public Uri? PhoneGalleryPreviewUri => _phoneGalleryPreviewUri;
    public string? PhoneGalleryPreviewPath => _phoneGalleryPreviewPath;
    public bool IsPhoneGalleryViewerOpen => _phoneGalleryViewerOpen;
    public bool IsPhoneGalleryViewerLoading => _phoneGalleryViewerLoading;
    public bool HasPhoneGalleryViewerError =>
        !_phoneGalleryViewerLoading && !string.IsNullOrWhiteSpace(_phoneGalleryViewerStatusText);
    public string PhoneGalleryViewerStatusText => _phoneGalleryViewerStatusText ?? string.Empty;
    public double PhoneGalleryViewerZoom => _phoneGalleryViewerZoom;
    public string PhoneGalleryViewerZoomText => $"{_phoneGalleryViewerZoom:P0}";
    public string PhoneGalleryViewerPositionText
    {
        get
        {
            for (var index = 0; index < PhoneGalleryItems.Count; index++)
            {
                if (PhoneGalleryItems[index].ItemId == _phoneGalleryViewerItemId)
                {
                    return $"{index + 1} / {PhoneGalleryItems.Count}";
                }
            }
            return string.Empty;
        }
    }

    private static bool IsPhoneGalleryActivityStatus(string? status) =>
        status is not null &&
        (status.StartsWith("Downloading ", StringComparison.Ordinal) ||
         status.StartsWith("Loading original:", StringComparison.Ordinal) ||
         status.StartsWith("Preparing selected media:", StringComparison.Ordinal) ||
         status.StartsWith("Downloaded ", StringComparison.Ordinal) ||
         status.StartsWith("Loaded ", StringComparison.Ordinal) ||
         status.StartsWith("Received ", StringComparison.Ordinal));

    public string PhoneGallerySortOrder
    {
        get => _phoneGallerySortOrder;
        set
        {
            if (value is not ("date_desc" or "date_asc") || !SetProperty(ref _phoneGallerySortOrder, value)) return;
            RefreshPhoneGallery();
        }
    }

    public string PhoneGalleryCollection
    {
        get => _phoneGalleryCollection;
        private set
        {
            if (!SetProperty(ref _phoneGalleryCollection, value)) return;
            OnPropertyChanged(nameof(IsPhoneGalleryAllMediaSelected));
            OnPropertyChanged(nameof(IsPhoneGalleryPhotosSelected));
            OnPropertyChanged(nameof(IsPhoneGalleryVideosSelected));
            OnPropertyChanged(nameof(IsPhoneGalleryCameraSelected));
            OnPropertyChanged(nameof(IsPhoneGalleryScreenshotsSelected));
        }
    }

    public bool IsPhoneGalleryAllMediaSelected => _phoneGalleryCollection == "all";
    public bool IsPhoneGalleryPhotosSelected => _phoneGalleryCollection == "images";
    public bool IsPhoneGalleryVideosSelected => _phoneGalleryCollection == "videos";
    public bool IsPhoneGalleryCameraSelected => _phoneGalleryCollection == "camera";
    public bool IsPhoneGalleryScreenshotsSelected => _phoneGalleryCollection == "screenshots";

    public string? SelectedPhoneGalleryAlbumId
    {
        get => _selectedPhoneGalleryAlbumId;
        set
        {
            if (value is null || !SetProperty(ref _selectedPhoneGalleryAlbumId, value)) return;
            if (value.Length == 0)
            {
                if (_phoneGalleryCollection != "album") return;
                PhoneGalleryCollection = "all";
                RequestPhoneGalleryMedia("all", null);
                return;
            }
            PhoneGalleryCollection = "album";
            RequestPhoneGalleryMedia("album", value);
        }
    }

    public void UpdatePhoneGallerySelection(IEnumerable<PhoneGalleryItemView> selectedItems)
    {
        var selected = selectedItems.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
        foreach (var item in PhoneGalleryItems)
        {
            item.IsSelected = selected.Contains(item.ItemId);
        }
        NotifyPhoneGallerySelectionChanged();
    }

    private void ClearPhoneGallerySelection()
    {
        _selectedGalleryMediaIds.Clear();
        foreach (var item in PhoneGalleryItems)
        {
            item.IsSelected = false;
        }
        NotifyPhoneGallerySelectionChanged();
    }

    public void RequestPhoneGalleryThumbnail(PhoneGalleryItemView? item)
    {
        if (item is null || SelectedDevice is not { IsAuthenticatedOnline: true } device)
        {
            return;
        }
        item.MarkThumbnailVisible(_dispatcher);
        if (item.HasThumbnailBytes) return;
        var cached = _controller.GetPhoneGalleryThumbnail(device.DeviceId, item.ItemId);
        if (cached is not null)
        {
            item.UpdateThumbnail(cached, _dispatcher);
            return;
        }
        _controller.RequestPhoneGalleryThumbnail(device.DeviceId, item.ItemId, item.MediaType);
    }

    public void ReleasePhoneGalleryThumbnail(PhoneGalleryItemView? item) => item?.ReleaseThumbnail();

    public void UpdatePhoneGalleryLayout(double availableWidth)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0) return;

        var columns = Math.Min(5, Math.Max(1, (int)Math.Floor(availableWidth / (PhoneGalleryMinCardWidth + PhoneGalleryCardMargin * 2))));
        var cardWidth = Math.Min(
            PhoneGalleryMaxCardWidth,
            Math.Max(PhoneGalleryMinCardWidth, availableWidth / columns - PhoneGalleryCardMargin * 2));
        if (columns == _phoneGalleryColumnCount && Math.Abs(cardWidth - _phoneGalleryCardWidth) < 0.5) return;

        var columnsChanged = columns != _phoneGalleryColumnCount;
        _phoneGalleryColumnCount = columns;
        _phoneGalleryCardWidth = cardWidth;
        OnPropertyChanged(nameof(PhoneGalleryColumnCount));
        if (columnsChanged)
        {
            RebuildPhoneGalleryRows();
        }
        else
        {
            foreach (var row in PhoneGalleryRows)
            {
                row.CardWidth = cardWidth;
            }
        }
    }

    private void RebuildPhoneGalleryRows()
    {
        PhoneGalleryRows.Clear();
        for (var index = 0; index < PhoneGalleryItems.Count; index += _phoneGalleryColumnCount)
        {
            var items = PhoneGalleryItems
                .Skip(index)
                .Take(_phoneGalleryColumnCount)
                .ToArray();
            PhoneGalleryRows.Add(new PhoneGalleryRowView(items, _phoneGalleryCardWidth));
        }
    }

    private void AppendPhoneGalleryRows(int previousItemCount)
    {
        var firstRowToRebuild = previousItemCount / _phoneGalleryColumnCount;
        while (PhoneGalleryRows.Count > firstRowToRebuild)
        {
            PhoneGalleryRows.RemoveAt(PhoneGalleryRows.Count - 1);
        }

        for (var index = firstRowToRebuild * _phoneGalleryColumnCount;
             index < PhoneGalleryItems.Count;
             index += _phoneGalleryColumnCount)
        {
            var items = PhoneGalleryItems
                .Skip(index)
                .Take(_phoneGalleryColumnCount)
                .ToArray();
            PhoneGalleryRows.Add(new PhoneGalleryRowView(items, _phoneGalleryCardWidth));
        }
    }

    private void NotifyPhoneGallerySelectionChanged()
    {
        OnPropertyChanged(nameof(HasPhoneGallerySelection));
        OnPropertyChanged(nameof(PhoneGallerySelectionSummaryText));
        PhoneGalleryClearSelectionCommand.RaiseCanExecuteChanged();
        PhoneGalleryDownloadSelectedCommand.RaiseCanExecuteChanged();
        PhoneGalleryShareSelectedCommand.RaiseCanExecuteChanged();
    }

    public void OpenPhoneGallery()
    {
        _selectedPhoneGalleryAlbumId = string.Empty;
        OnPropertyChanged(nameof(SelectedPhoneGalleryAlbumId));
        PhoneGalleryCollection = "all";
        if (_phoneGallerySortOrder != "date_desc")
        {
            _phoneGallerySortOrder = "date_desc";
            OnPropertyChanged(nameof(PhoneGallerySortOrder));
        }
        EnsurePhoneGalleryLoaded(resetToAll: true);
    }

    public void EnsurePhoneGalleryLoaded(bool resetToAll = false)
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } device)
        {
            ApplyPhoneGallerySnapshot(_controller.GetPhoneGallerySnapshot(SelectedDevice?.DeviceId));
            return;
        }
        var snapshot = _controller.GetPhoneGallerySnapshot(device.DeviceId);
        ApplyPhoneGallerySnapshot(snapshot);
        if (!snapshot.IsSupported) return;
        if (!snapshot.AccessGranted)
        {
            _controller.RequestPhoneGalleryAccessStatus(device.DeviceId);
        }
        else if (resetToAll)
        {
            var filterChanged =
                snapshot.Collection != "all" ||
                snapshot.AlbumId is not null ||
                snapshot.SortOrder != "date_desc";
            if (filterChanged)
            {
                PhoneGalleryCollection = "all";
                _selectedPhoneGalleryAlbumId = string.Empty;
                OnPropertyChanged(nameof(SelectedPhoneGalleryAlbumId));
                _phoneGallerySortOrder = "date_desc";
                OnPropertyChanged(nameof(PhoneGallerySortOrder));
            }
            if (filterChanged || !snapshot.IsLoading)
            {
                RequestPhoneGalleryMedia("all", null);
            }
        }
        else if (snapshot.Items.Count == 0 && !snapshot.IsLoading)
        {
            if (snapshot.Albums.Count == 0) _controller.RequestPhoneGalleryAlbums(device.DeviceId);
            RequestPhoneGalleryMedia(_phoneGalleryCollection, _selectedPhoneGalleryAlbumId);
        }
    }

    private void CheckPhoneGalleryAccess()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } device) return;
        _phoneGalleryBannerNotice = null;
        _controller.RequestPhoneGalleryAccessStatus(device.DeviceId);
        OnPropertyChanged(nameof(PhoneGalleryStatusText));
        OnPropertyChanged(nameof(HasPhoneGalleryNotice));
    }

    private void RefreshPhoneGallery()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } device) return;
        _phoneGalleryBannerNotice = null;
        if (!_phoneGallerySnapshot.AccessGranted)
        {
            _controller.RequestPhoneGalleryAccessStatus(device.DeviceId);
        }
        else
        {
            if (_phoneGallerySnapshot.Albums.Count == 0)
            {
                _controller.RequestPhoneGalleryAlbums(device.DeviceId);
            }
            RequestPhoneGalleryMedia(_phoneGalleryCollection, _selectedPhoneGalleryAlbumId);
        }
        OnPropertyChanged(nameof(PhoneGalleryStatusText));
        OnPropertyChanged(nameof(HasPhoneGalleryNotice));
    }

    private void SelectPhoneGalleryCollection(string? collection)
    {
        if (collection is not ("all" or "images" or "videos" or "camera" or "screenshots")) return;
        _selectedPhoneGalleryAlbumId = string.Empty;
        OnPropertyChanged(nameof(SelectedPhoneGalleryAlbumId));
        PhoneGalleryCollection = collection;
        RequestPhoneGalleryMedia(collection, null);
    }

    private void RequestPhoneGalleryMedia(string collection, string? albumId)
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } device) return;
        _phoneGalleryBannerNotice = null;
        var normalizedAlbumId = string.IsNullOrWhiteSpace(albumId) ? null : albumId;
        _controller.ListPhoneGalleryMedia(
            device.DeviceId,
            collection,
            normalizedAlbumId,
            null,
            _phoneGallerySortOrder);
        OnPropertyChanged(nameof(PhoneGalleryStatusText));
        OnPropertyChanged(nameof(HasPhoneGalleryNotice));
    }

    private void LoadMorePhoneGallery()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } device) return;
        _controller.LoadNextPhoneGalleryPage(device.DeviceId);
    }

    private void DownloadSelectedPhoneGalleryMedia()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } device) return;
        var selectedIds = _selectedGalleryMediaIds.ToList();
        if (selectedIds.Count == 0) return;
        var destination = _pickFolderAction?.Invoke();
        if (string.IsNullOrWhiteSpace(destination)) return;
        var requested = 0;
        foreach (var batch in selectedIds.Chunk(20))
        {
            var (sent, error) = _controller.DownloadPhoneGalleryMedia(device.DeviceId, batch, destination);
            if (!sent)
            {
                _phoneGalleryBannerNotice = requested == 0
                    ? error ?? "Could not start the gallery download."
                    : $"Requested {requested} item(s), but another batch could not start: {error ?? "unknown error"}";
                OnPropertyChanged(nameof(PhoneGalleryStatusText));
                OnPropertyChanged(nameof(HasPhoneGalleryNotice));
                return;
            }
            requested += batch.Length;
        }
        _phoneGalleryBannerNotice = $"Requested {requested} item(s) from Android. Active downloads appear in Transfers; completed downloads appear in Transfer history.";
        OnPropertyChanged(nameof(PhoneGalleryStatusText));
        OnPropertyChanged(nameof(HasPhoneGalleryNotice));
    }

    private void ShareSelectedPhoneGalleryMedia()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } device) return;
        var selectedIds = _selectedGalleryMediaIds.ToList();
        if (selectedIds.Count == 0) return;
        if (selectedIds.Count > 20)
        {
            _phoneGalleryBannerNotice = "Share supports up to 20 selected items at a time.";
            OnPropertyChanged(nameof(PhoneGalleryStatusText));
            OnPropertyChanged(nameof(HasPhoneGalleryNotice));
            return;
        }
        var (sent, error) = _controller.SharePhoneGalleryMedia(device.DeviceId, selectedIds);
        _phoneGalleryBannerNotice = sent
            ? "Preparing selected media for the Windows clipboard."
            : error ?? "Could not share the selected media.";
        OnPropertyChanged(nameof(PhoneGalleryStatusText));
        OnPropertyChanged(nameof(HasPhoneGalleryNotice));
    }

    private void OpenPhoneGalleryViewer(PhoneGalleryItemView? item)
    {
        if (item is null || SelectedDevice is not { IsAuthenticatedOnline: true } device) return;
        _phoneGalleryViewerOpen = true;
        _phoneGalleryViewerItemId = item.ItemId;
        _phoneGalleryViewerZoom = 1;
        _phoneGalleryViewerLoading = true;
        _phoneGalleryViewerStatusText = "Loading the original media...";
        NotifyPhoneGalleryViewerChanged();

        if (_phoneGalleryViewerWindow is null)
        {
            if (_getViewerDataContext is null) return;
            _phoneGalleryViewerWindow = new Nexus.Desktop.Views.PhoneGalleryViewerWindow(_getViewerDataContext())
            {
                Owner = System.Windows.Application.Current?.MainWindow
            };
            _phoneGalleryViewerWindow.Show();
        }
        else
        {
            _phoneGalleryViewerWindow.Activate();
        }

        RequestPhoneGalleryPreview(device.DeviceId, item);
    }

    private void RequestPhoneGalleryPreview(string deviceId, PhoneGalleryItemView item)
    {
        var previousPath = _phoneGalleryPreviewPath;
        _phoneGalleryPreviewPath = null;
        _phoneGalleryPreviewImage = null;
        _phoneGalleryPreviewUri = null;
        _phoneGalleryPreviewIsVideo = item.IsVideo;
        if (previousPath is not null) DeletePhoneGalleryPreviewLater(previousPath);
        NotifyPhoneGalleryViewerChanged();

        var (sent, error) = _controller.PreviewPhoneGalleryMedia(deviceId, item.ItemId);
        if (sent) return;

        _phoneGalleryViewerLoading = false;
        _phoneGalleryViewerStatusText = error ?? "Could not load the original media.";
        NotifyPhoneGalleryViewerChanged();
    }

    private bool CanMovePhoneGalleryViewer(int direction)
    {
        if (_phoneGalleryViewerPendingNavigation != 0) return false;
        var index = FindPhoneGalleryItemIndex(_phoneGalleryViewerItemId);
        if (index < 0) return false;
        if (direction < 0) return index > 0;
        return index + 1 < PhoneGalleryItems.Count ||
               (_phoneGallerySnapshot.HasMore && !_phoneGallerySnapshot.IsLoading);
    }

    private void MovePhoneGalleryViewer(int direction)
    {
        var index = FindPhoneGalleryItemIndex(_phoneGalleryViewerItemId);
        var nextIndex = index + direction;
        if (index < 0) return;
        if (nextIndex >= 0 && nextIndex < PhoneGalleryItems.Count)
        {
            OpenPhoneGalleryViewer(PhoneGalleryItems[nextIndex]);
            return;
        }
        if (direction > 0 && _phoneGallerySnapshot.HasMore && !_phoneGallerySnapshot.IsLoading)
        {
            _phoneGalleryViewerPendingNavigation = direction;
            if (SelectedDevice is not { IsAuthenticatedOnline: true } device ||
                !_controller.LoadNextPhoneGalleryPage(device.DeviceId))
            {
                _phoneGalleryViewerPendingNavigation = 0;
                _phoneGalleryViewerStatusText = "Could not load the next media page.";
                OnPropertyChanged(nameof(PhoneGalleryViewerStatusText));
                OnPropertyChanged(nameof(HasPhoneGalleryViewerError));
            }
            NotifyPhoneGalleryViewerNavigationChanged();
        }
    }

    private int FindPhoneGalleryItemIndex(string? itemId)
    {
        if (itemId is null) return -1;
        for (var index = 0; index < PhoneGalleryItems.Count; index++)
        {
            if (PhoneGalleryItems[index].ItemId == itemId) return index;
        }
        return -1;
    }

    private void DownloadPhoneGalleryViewerItem()
    {
        if (_phoneGalleryViewerItemId is null ||
            SelectedDevice is not { IsAuthenticatedOnline: true } device)
        {
            return;
        }
        var destination = _pickFolderAction?.Invoke();
        if (string.IsNullOrWhiteSpace(destination)) return;
        var (sent, error) = _controller.DownloadPhoneGalleryMedia(
            device.DeviceId,
            [_phoneGalleryViewerItemId],
            destination);
        _phoneGalleryBannerNotice = sent
            ? $"Downloading the original media to '{destination}'. Progress is shown in Transfers."
            : error ?? "Could not start the media download.";
        OnPropertyChanged(nameof(PhoneGalleryStatusText));
        OnPropertyChanged(nameof(HasPhoneGalleryNotice));
    }

    private void SetPhoneGalleryViewerZoom(double zoom)
    {
        var next = Math.Clamp(zoom, 0.5, 4);
        if (Math.Abs(_phoneGalleryViewerZoom - next) < 0.001) return;
        _phoneGalleryViewerZoom = next;
        OnPropertyChanged(nameof(PhoneGalleryViewerZoom));
        OnPropertyChanged(nameof(PhoneGalleryViewerZoomText));
        PhoneGalleryZoomInCommand.RaiseCanExecuteChanged();
        PhoneGalleryZoomOutCommand.RaiseCanExecuteChanged();
        PhoneGalleryResetZoomCommand.RaiseCanExecuteChanged();
    }

    private void NotifyPhoneGalleryViewerNavigationChanged()
    {
        OnPropertyChanged(nameof(PhoneGalleryViewerPositionText));
        PhoneGalleryPreviousViewerItemCommand.RaiseCanExecuteChanged();
        PhoneGalleryNextViewerItemCommand.RaiseCanExecuteChanged();
    }

    private void NotifyPhoneGalleryViewerChanged()
    {
        OnPropertyChanged(nameof(IsPhoneGalleryViewerOpen));
        OnPropertyChanged(nameof(IsPhoneGalleryViewerLoading));
        OnPropertyChanged(nameof(HasPhoneGalleryViewerError));
        OnPropertyChanged(nameof(PhoneGalleryViewerStatusText));
        OnPropertyChanged(nameof(IsPhoneGalleryPreviewOpen));
        OnPropertyChanged(nameof(IsPhoneGalleryPreviewImage));
        OnPropertyChanged(nameof(PhoneGalleryPreviewPath));
        OnPropertyChanged(nameof(PhoneGalleryPreviewImage));
        OnPropertyChanged(nameof(PhoneGalleryPreviewUri));
        OnPropertyChanged(nameof(PhoneGalleryPreviewIsVideo));
        OnPropertyChanged(nameof(PhoneGalleryViewerZoom));
        OnPropertyChanged(nameof(PhoneGalleryViewerZoomText));
        NotifyPhoneGalleryViewerNavigationChanged();
        PhoneGalleryViewerDownloadCommand.RaiseCanExecuteChanged();
        PhoneGalleryCloseViewerCommand.RaiseCanExecuteChanged();
    }

    private void ClosePhoneGalleryPreview() => ClosePhoneGalleryPreview(deferCleanup: true);

    public void ClosePhoneGalleryPreview(bool deferCleanup, bool closeWindow = true)
    {
        var previousPath = _phoneGalleryPreviewPath;
        var window = _phoneGalleryViewerWindow;
        _phoneGalleryViewerWindow = null;
        _phoneGalleryViewerOpen = false;
        _phoneGalleryViewerLoading = false;
        _phoneGalleryViewerItemId = null;
        _phoneGalleryViewerPendingNavigation = 0;
        _phoneGalleryViewerStatusText = null;
        _phoneGalleryPreviewPath = null;
        _phoneGalleryPreviewImage = null;
        _phoneGalleryPreviewUri = null;
        _phoneGalleryPreviewIsVideo = false;
        NotifyPhoneGalleryViewerChanged();
        if (closeWindow && window?.IsVisible == true) window.Close();
        if (previousPath is null) return;
        if (!deferCleanup)
        {
            _controller.DeletePhoneGalleryPreview(previousPath);
            return;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            _controller.DeletePhoneGalleryPreview(previousPath);
        });
    }

    private void DeletePhoneGalleryPreviewLater(string path)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            _controller.DeletePhoneGalleryPreview(path);
        });
    }

    public void OnPhoneGalleryViewerWindowClosed()
    {
        _phoneGalleryViewerWindow = null;
        if (_phoneGalleryViewerOpen)
        {
            ClosePhoneGalleryPreview(deferCleanup: true, closeWindow: false);
        }
    }

    private void OnPhoneGalleryStateChanged(string deviceId)
    {
        _dispatcher.Invoke(() =>
        {
            if (SelectedDevice?.DeviceId == deviceId || string.IsNullOrEmpty(deviceId))
            {
                ApplyPhoneGallerySnapshot(_controller.GetPhoneGallerySnapshot(SelectedDevice?.DeviceId));
            }
        });
    }

    private void OnPhoneGalleryPreviewReady(PhoneGalleryPreviewReadyEvent evt)
    {
        _dispatcher.Invoke(() =>
        {
            if (SelectedDevice?.DeviceId != evt.DeviceId ||
                !_phoneGalleryViewerOpen ||
                _phoneGalleryViewerItemId != evt.ItemId)
            {
                _controller.DeletePhoneGalleryPreview(evt.LocalPath);
                return;
            }
            _phoneGalleryPreviewPath = evt.LocalPath;
            _phoneGalleryPreviewIsVideo = evt.MediaType == "video";
            _phoneGalleryPreviewImage = null;
            _phoneGalleryPreviewUri = null;
            if (_phoneGalleryPreviewIsVideo)
            {
                _phoneGalleryPreviewUri = new Uri(Path.GetFullPath(evt.LocalPath));
                _phoneGalleryViewerLoading = false;
                _phoneGalleryViewerStatusText = null;
                NotifyPhoneGalleryViewerChanged();
            }
            else
            {
                _phoneGalleryViewerLoading = true;
                _phoneGalleryViewerStatusText = "Opening the original photo...";
                NotifyPhoneGalleryViewerChanged();
                _ = LoadPhoneGalleryPreviewImageAsync(evt);
            }
        });
    }

    private async Task LoadPhoneGalleryPreviewImageAsync(PhoneGalleryPreviewReadyEvent evt)
    {
        try
        {
            var image = await Task.Run(() => DecodeOriginalPhoneGalleryImage(evt.LocalPath)).ConfigureAwait(false);
            _dispatcher.Invoke(() =>
            {
                if (!_phoneGalleryViewerOpen ||
                    _phoneGalleryViewerItemId != evt.ItemId ||
                    _phoneGalleryPreviewPath != evt.LocalPath)
                {
                    _controller.DeletePhoneGalleryPreview(evt.LocalPath);
                    return;
                }
                _phoneGalleryPreviewImage = image;
                _phoneGalleryViewerLoading = false;
                _phoneGalleryViewerStatusText = null;
                NotifyPhoneGalleryViewerChanged();
            });
        }
        catch (IOException)
        {
            SetPhoneGalleryPreviewError(evt, "The original photo could not be opened.");
        }
        catch (System.IO.FileFormatException)
        {
            SetPhoneGalleryPreviewError(evt, "The original photo format is not supported.");
        }
        catch (NotSupportedException)
        {
            SetPhoneGalleryPreviewError(evt, "The original photo format is not supported.");
        }
        catch (ArgumentException)
        {
            SetPhoneGalleryPreviewError(evt, "The original photo could not be opened.");
        }
    }

    private static BitmapImage DecodeOriginalPhoneGalleryImage(string path)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 2400;
        image.UriSource = new Uri(Path.GetFullPath(path));
        image.EndInit();
        image.Freeze();
        return image;
    }

    private void SetPhoneGalleryPreviewError(PhoneGalleryPreviewReadyEvent evt, string message)
    {
        _dispatcher.Invoke(() =>
        {
            if (_phoneGalleryViewerItemId != evt.ItemId ||
                _phoneGalleryPreviewPath != evt.LocalPath)
            {
                _controller.DeletePhoneGalleryPreview(evt.LocalPath);
                return;
            }
            _phoneGalleryViewerLoading = false;
            _phoneGalleryViewerStatusText = message;
            NotifyPhoneGalleryViewerChanged();
        });
    }

    private void OnPhoneGalleryShareReady(PhoneGalleryShareReadyEvent evt)
    {
        _dispatcher.Invoke(() =>
        {
            var files = new System.Collections.Specialized.StringCollection();
            foreach (var path in evt.LocalPaths)
            {
                if (File.Exists(path)) files.Add(path);
            }
            if (files.Count == 0)
            {
                _phoneGalleryBannerNotice = "Could not share media because no files were received.";
            }
            else
            {
                try
                {
                    System.Windows.Clipboard.SetFileDropList(files);
                    _phoneGalleryBannerNotice = $"Copied {files.Count} media item(s) to the Windows clipboard.";
                }
                catch (System.Runtime.InteropServices.ExternalException ex)
                {
                    _phoneGalleryBannerNotice = $"Windows clipboard is unavailable: {ex.Message}";
                }
                catch (InvalidOperationException ex)
                {
                    _phoneGalleryBannerNotice = $"Windows clipboard is unavailable: {ex.Message}";
                }
            }
            OnPropertyChanged(nameof(PhoneGalleryStatusText));
            OnPropertyChanged(nameof(HasPhoneGalleryNotice));
        });
    }

    public void ApplyPhoneGallerySnapshot(PhoneGalleryDeviceSnapshot snapshot)
    {
        var deviceChanged = _phoneGallerySnapshot.DeviceId != snapshot.DeviceId;
        var previousStatus = _phoneGallerySnapshot.StatusMessage;
        var previousItemCount = PhoneGalleryItems.Count;
        var previousItemIds = PhoneGalleryItems.Select(item => item.ItemId).ToArray();
        var nextItemIds = snapshot.Items.Select(item => item.Media.ItemId).ToArray();
        var isAppendingItems =
            nextItemIds.Length > previousItemIds.Length &&
            nextItemIds.Take(previousItemIds.Length).SequenceEqual(previousItemIds, StringComparer.Ordinal);
        _phoneGallerySnapshot = snapshot;
        PhoneGalleryCollection = snapshot.Collection;
        _phoneGallerySortOrder = snapshot.SortOrder;
        OnPropertyChanged(nameof(PhoneGallerySortOrder));
        if (!string.Equals(previousStatus, snapshot.StatusMessage, StringComparison.Ordinal) &&
            IsPhoneGalleryActivityStatus(snapshot.StatusMessage))
        {
            _phoneGalleryBannerNotice = null;
        }
        if (deviceChanged)
        {
            _selectedGalleryMediaIds.Clear();
            _selectedPhoneGalleryAlbumId = snapshot.Collection == "album"
                ? snapshot.AlbumId ?? string.Empty
                : string.Empty;
            OnPropertyChanged(nameof(SelectedPhoneGalleryAlbumId));
        }
        if (_phoneGalleryViewerOpen &&
            _phoneGalleryViewerLoading &&
            !string.IsNullOrWhiteSpace(snapshot.ErrorMessage))
        {
            _phoneGalleryViewerLoading = false;
            _phoneGalleryViewerStatusText = snapshot.ErrorMessage;
            NotifyPhoneGalleryViewerChanged();
        }
        var albums = new List<PhoneGalleryAlbumPayload>(snapshot.Albums.Count + 1)
        {
            AllPhoneGalleryAlbumsOption
        };
        albums.AddRange(snapshot.Albums);
        if (!PhoneGalleryAlbums.SequenceEqual(albums))
        {
            PhoneGalleryAlbums.Clear();
            foreach (var album in albums) PhoneGalleryAlbums.Add(album);
        }
        if (SyncPhoneGalleryItems(snapshot.Items))
        {
            if (isAppendingItems)
            {
                AppendPhoneGalleryRows(previousItemIds.Length);
            }
            else
            {
                RebuildPhoneGalleryRows();
            }
        }
        if (_phoneGalleryViewerPendingNavigation > 0)
        {
            if (PhoneGalleryItems.Count > previousItemCount)
            {
                var currentIndex = FindPhoneGalleryItemIndex(_phoneGalleryViewerItemId);
                _phoneGalleryViewerPendingNavigation = 0;
                if (currentIndex >= 0 && currentIndex + 1 < PhoneGalleryItems.Count)
                {
                    OpenPhoneGalleryViewer(PhoneGalleryItems[currentIndex + 1]);
                }
            }
            else if (!snapshot.IsLoading)
            {
                _phoneGalleryViewerPendingNavigation = 0;
                NotifyPhoneGalleryViewerNavigationChanged();
            }
        }
        if (_phoneGalleryViewerOpen &&
            (!snapshot.AccessGranted ||
             (!snapshot.IsLoading && _phoneGalleryViewerItemId is not null &&
              FindPhoneGalleryItemIndex(_phoneGalleryViewerItemId) < 0)))
        {
            ClosePhoneGalleryPreview();
        }
        OnPropertyChanged(nameof(IsPhoneGallerySupported));
        OnPropertyChanged(nameof(HasPhoneGalleryAccess));
        OnPropertyChanged(nameof(NeedsPhoneGalleryAccess));
        OnPropertyChanged(nameof(NeedsPhoneGalleryUnsupported));
        OnPropertyChanged(nameof(PhoneGalleryUnsupportedTitle));
        OnPropertyChanged(nameof(PhoneGalleryUnsupportedDescription));
        OnPropertyChanged(nameof(IsPhoneGalleryLoading));
        OnPropertyChanged(nameof(HasPhoneGalleryError));
        OnPropertyChanged(nameof(PhoneGalleryErrorText));
        OnPropertyChanged(nameof(IsPhoneGalleryEmpty));
        OnPropertyChanged(nameof(HasPhoneGalleryItems));
        OnPropertyChanged(nameof(PhoneGalleryHasMore));
        OnPropertyChanged(nameof(PhoneGalleryStatusText));
        OnPropertyChanged(nameof(HasPhoneGalleryNotice));
        OnPropertyChanged(nameof(PhoneGallerySelectionSummaryText));
        PhoneGalleryRefreshCommand.RaiseCanExecuteChanged();
        PhoneGalleryCheckAccessCommand.RaiseCanExecuteChanged();
        PhoneGalleryLoadMoreCommand.RaiseCanExecuteChanged();
        NotifyPhoneGalleryViewerNavigationChanged();
        NotifyPhoneGallerySelectionChanged();
    }

    private bool SyncPhoneGalleryItems(IReadOnlyList<PhoneGalleryMediaSnapshot> snapshots)
    {
        var previousIds = PhoneGalleryItems.Select(item => item.ItemId).ToArray();
        var nextIds = snapshots.Select(item => item.Media.ItemId).ToArray();
        var orderChanged = !previousIds.SequenceEqual(nextIds, StringComparer.Ordinal);
        var existing = PhoneGalleryItems.ToDictionary(item => item.ItemId, StringComparer.Ordinal);

        for (var index = 0; index < snapshots.Count; index++)
        {
            var snapshot = snapshots[index];
            var id = snapshot.Media.ItemId;
            if (!existing.TryGetValue(id, out var view))
            {
                view = new PhoneGalleryItemView(snapshot);
                view.SelectionChanged += () =>
                {
                    if (view.IsSelected) _selectedGalleryMediaIds.Add(view.ItemId);
                    else _selectedGalleryMediaIds.Remove(view.ItemId);
                    NotifyPhoneGallerySelectionChanged();
                };
                existing.Add(id, view);
            }

            view.UpdateThumbnail(snapshot.ThumbnailBytes, _dispatcher);
            view.IsSelected = _selectedGalleryMediaIds.Contains(id);

            if (index < PhoneGalleryItems.Count && ReferenceEquals(PhoneGalleryItems[index], view))
            {
                continue;
            }
            var currentIndex = PhoneGalleryItems.IndexOf(view);
            if (currentIndex < 0)
            {
                PhoneGalleryItems.Insert(index, view);
            }
            else
            {
                PhoneGalleryItems.Move(currentIndex, index);
            }
        }
        while (PhoneGalleryItems.Count > snapshots.Count)
        {
            PhoneGalleryItems.RemoveAt(PhoneGalleryItems.Count - 1);
        }
        return orderChanged;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClosePhoneGalleryPreview(deferCleanup: false);
        _controller.FileTransferUpdated -= OnFileTransferUpdated;
        _controller.TransferQueueChanged -= OnTransferQueueChanged;
        _controller.PhoneStorageStateChanged -= OnPhoneStorageStateChanged;
        _controller.PhoneStorageClipboardCopyReady -= OnPhoneStorageClipboardCopyReady;
        _controller.PhoneGalleryStateChanged -= OnPhoneGalleryStateChanged;
        _controller.PhoneGalleryPreviewReady -= OnPhoneGalleryPreviewReady;
        _controller.PhoneGalleryShareReady -= OnPhoneGalleryShareReady;
    }
}