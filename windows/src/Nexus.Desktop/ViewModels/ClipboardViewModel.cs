using System.Collections.ObjectModel;
using System.IO;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Host.Clipboard;
using Nexus.Runtime;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Manages universal clipboard synchronization, encrypted clipboard history,
/// text/image/file dispatch, adapter callbacks, and clipboard sync preferences.
/// Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class ClipboardViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly Func<DeviceViewItem?> _getSelectedDevice;
    private readonly Func<IReadOnlyList<DeviceViewItem>> _getDevices;
    private readonly Action<string, bool>? _showHomeFeedback;

    private string _clipboardStatusText = "Clipboard sync is off for this device.";
    private bool _hasPendingReceivedClipboard;
    private Func<WindowsClipboardContent>? _readRichClipboardAction;
    private Func<string, uint?, string?, bool>? _writeLocalClipboardAction;
    private Func<IReadOnlyList<string>, bool>? _writeLocalClipboardFilesAction;
    private Action<bool>? _setClipboardMonitoring;
    private Action<bool>? _setIncludeClipboardHistory;
    private bool _disposed;

    public ClipboardViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        Func<DeviceViewItem?> getSelectedDevice,
        Func<IReadOnlyList<DeviceViewItem>> getDevices,
        Action<string, bool>? showHomeFeedback = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _getSelectedDevice = getSelectedDevice ?? throw new ArgumentNullException(nameof(getSelectedDevice));
        _getDevices = getDevices ?? throw new ArgumentNullException(nameof(getDevices));
        _showHomeFeedback = showHomeFeedback;

        SendClipboardCommand = new RelayCommand(SendCurrentClipboard, () => _getSelectedDevice() is { IsAuthenticatedOnline: true });
        CopyReceivedClipboardCommand = new RelayCommand(CopyReceivedClipboard, () => HasPendingReceivedClipboard);
        ToggleClipboardPauseCommand = new RelayCommand(() => IsClipboardSyncPaused = !IsClipboardSyncPaused);
        CopyHistoryEntryCommand = new RelayCommand<ClipboardHistoryEntry>(CopyHistoryEntry);
        DeleteHistoryEntryCommand = new RelayCommand<ClipboardHistoryEntry>(DeleteHistoryEntry);
        ClearClipboardHistoryCommand = new RelayCommand(ClearClipboardHistory);
        RunHistoryContextActionCommand = new RelayCommand<ClipboardHistoryEntry>(RunHistoryContextAction);

        _controller.ClipboardUpdated += OnClipboardUpdated;
        _controller.ApplyLocalClipboardRequested += OnApplyLocalClipboardRequested;
    }

    public ObservableCollection<ClipboardHistoryEntry> ClipboardHistoryEntries { get; } = [];

    public RelayCommand SendClipboardCommand { get; }
    public RelayCommand CopyReceivedClipboardCommand { get; }
    public RelayCommand ToggleClipboardPauseCommand { get; }
    public RelayCommand<ClipboardHistoryEntry> CopyHistoryEntryCommand { get; }
    public RelayCommand<ClipboardHistoryEntry> DeleteHistoryEntryCommand { get; }
    public RelayCommand ClearClipboardHistoryCommand { get; }
    public RelayCommand<ClipboardHistoryEntry> RunHistoryContextActionCommand { get; }

    public string ClipboardStatusText
    {
        get => _clipboardStatusText;
        internal set => SetProperty(ref _clipboardStatusText, value);
    }

    public bool HasPendingReceivedClipboard
    {
        get => _hasPendingReceivedClipboard;
        private set
        {
            if (SetProperty(ref _hasPendingReceivedClipboard, value))
            {
                CopyReceivedClipboardCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ClipboardHistoryCountText => ClipboardHistoryEntries.Count == 1
        ? "1 item stored"
        : $"{ClipboardHistoryEntries.Count} items stored";

    public string ClipboardAvailabilityText
    {
        get
        {
            var dev = _getSelectedDevice();
            if (dev is null) return "Availability: Select a paired device.";
            if (!dev.IsAuthenticatedOnline) return "Availability: Device offline (sync paused).";
            if (!SupportsClipboard(dev.DeviceId)) return "Availability: Peer does not support clipboard sync.";
            if (!ClipboardSyncForSelectedDevice) return "Availability: Opt-in disabled.";
            return "Availability: Ready over TLS WebSocket.";
        }
    }

    public bool ClipboardSyncForSelectedDevice
    {
        get
        {
            var dev = _getSelectedDevice();
            if (dev is null) return false;
            return _getSettings().ClipboardSyncDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _getSelectedDevice();
            if (dev is null) return;
            var current = _getSettings();
            var list = (current.ClipboardSyncDeviceIds ?? []).ToList();
            var sendList = (current.ClipboardAutoSendDeviceIds ?? current.ClipboardSyncDeviceIds ?? []).ToList();
            var receiveList = (current.ClipboardAutoReceiveDeviceIds ?? current.ClipboardSyncDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
                if (!sendList.Contains(dev.DeviceId, StringComparer.Ordinal)) sendList.Add(dev.DeviceId);
                if (!receiveList.Contains(dev.DeviceId, StringComparer.Ordinal)) receiveList.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
                sendList.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
                receiveList.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _updateSettings(current with
            {
                ClipboardSyncDeviceIds = list,
                ClipboardAutoSendDeviceIds = sendList,
                ClipboardAutoReceiveDeviceIds = receiveList
            });
            _controller.SetClipboardSyncForDevice(dev.DeviceId, value);
            _controller.SetClipboardAutoSendForDevice(dev.DeviceId, value);
            _controller.SetClipboardAutoReceiveForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            ClipboardStatusText = value
                ? $"Universal clipboard enabled for {dev.DeviceName}."
                : $"Universal clipboard disabled for {dev.DeviceName}.";
            OnPropertyChanged();
            OnPropertyChanged(nameof(ClipboardAvailabilityText));
            OnPropertyChanged(nameof(ClipboardAutoSendForSelectedDevice));
            OnPropertyChanged(nameof(ClipboardAutoReceiveForSelectedDevice));
        }
    }

    public bool ClipboardAutoSendForSelectedDevice
    {
        get
        {
            var dev = _getSelectedDevice();
            if (dev is null) return false;
            var current = _getSettings();
            if (current.ClipboardAutoSendDeviceIds is null) return ClipboardSyncForSelectedDevice;
            return current.ClipboardAutoSendDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
        }
        set
        {
            var dev = _getSelectedDevice();
            if (dev is null) return;
            var current = _getSettings();
            var list = (current.ClipboardAutoSendDeviceIds ?? current.ClipboardSyncDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _updateSettings(current with { ClipboardAutoSendDeviceIds = list });
            _controller.SetClipboardAutoSendForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            OnPropertyChanged();
        }
    }

    public bool ClipboardAutoReceiveForSelectedDevice
    {
        get
        {
            var dev = _getSelectedDevice();
            if (dev is null) return false;
            var current = _getSettings();
            if (current.ClipboardAutoReceiveDeviceIds is null) return ClipboardSyncForSelectedDevice;
            return current.ClipboardAutoReceiveDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
        }
        set
        {
            var dev = _getSelectedDevice();
            if (dev is null) return;
            var current = _getSettings();
            var list = (current.ClipboardAutoReceiveDeviceIds ?? current.ClipboardSyncDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _updateSettings(current with { ClipboardAutoReceiveDeviceIds = list });
            _controller.SetClipboardAutoReceiveForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            OnPropertyChanged();
        }
    }

    public bool IncludeReceivedClipsInHistory
    {
        get => _getSettings().IncludeReceivedClipsInHistory;
        set
        {
            var current = _getSettings();
            if (current.IncludeReceivedClipsInHistory == value) return;
            _updateSettings(current with { IncludeReceivedClipsInHistory = value });
            _setIncludeClipboardHistory?.Invoke(value);
            OnPropertyChanged();
        }
    }

    public bool IsClipboardSyncPaused
    {
        get => _controller.IsClipboardPaused;
        set
        {
            _controller.SetClipboardPaused(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ClipboardPauseButtonText));
            OnPropertyChanged(nameof(ClipboardAvailabilityText));
        }
    }

    public string ClipboardPauseButtonText => IsClipboardSyncPaused ? "Resume Sync" : "Pause Sync";

    public bool ClipboardHistoryEnabled
    {
        get => _getSettings().ClipboardHistoryEnabled;
        set
        {
            var current = _getSettings();
            if (current.ClipboardHistoryEnabled == value) return;
            _updateSettings(current with { ClipboardHistoryEnabled = value });
            _controller.SetClipboardHistoryEnabled(value);
            RefreshClipboardHistory();
            OnPropertyChanged();
        }
    }

    public bool CopyReceivedFilesToClipboard
    {
        get => _getSettings().CopyReceivedFilesToClipboard;
        set
        {
            var current = _getSettings();
            if (current.CopyReceivedFilesToClipboard == value) return;
            _updateSettings(current with { CopyReceivedFilesToClipboard = value });
            OnPropertyChanged();
        }
    }

    internal void SetClipboardHandlers(
        Func<WindowsClipboardContent> readClipboard,
        Func<string, uint?, string?, bool> writeClipboard,
        Func<IReadOnlyList<string>, bool> writeClipboardFiles,
        Action<bool> setMonitoring,
        Action<bool>? setIncludeInHistory = null)
    {
        _readRichClipboardAction = readClipboard;
        _writeLocalClipboardAction = writeClipboard;
        _writeLocalClipboardFilesAction = writeClipboardFiles;
        _setClipboardMonitoring = setMonitoring;
        _setIncludeClipboardHistory = setIncludeInHistory;
        var current = _getSettings();
        _setIncludeClipboardHistory?.Invoke(current.IncludeReceivedClipsInHistory);
        _controller.SetClipboardHistoryEnabled(current.ClipboardHistoryEnabled);
        RefreshClipboardHistory();
    }

    public bool TryWriteLocalClipboardFiles(IReadOnlyList<string> paths) =>
        _writeLocalClipboardFilesAction?.Invoke(paths) == true;

    public bool SupportsClipboard(string deviceId) => _controller.GetAuthenticatedSessions()
        .Where(s => s.DeviceId == deviceId)
        .OrderByDescending(s => s.ConnectedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)
        .FirstOrDefault()?.Capabilities?.Any(c => c is Capabilities.ClipboardSyncV1 or Capabilities.ClipboardV1) == true;

    public bool SupportsClipboardMedia(string deviceId) => _controller.GetAuthenticatedSessions()
        .Where(s => s.DeviceId == deviceId)
        .OrderByDescending(s => s.ConnectedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)
        .FirstOrDefault()?.Capabilities?.Contains(Capabilities.ClipboardMediaV1, StringComparer.Ordinal) == true;

    public void RefreshClipboardMonitoring()
    {
        _setClipboardMonitoring?.Invoke(_getDevices().Any(d => d.IsAuthenticatedOnline &&
            (_controller.IsClipboardAutoSendEnabledForDevice(d.DeviceId) ||
                _controller.IsClipboardAutoReceiveEnabledForDevice(d.DeviceId)) && SupportsClipboard(d.DeviceId)));
    }

    public void NotifyLocalClipboardChanged()
    {
        _controller.RecordLocalClipboardChange();
        var targets = _getDevices().Where(d => d.IsAuthenticatedOnline &&
            _controller.IsClipboardAutoSendEnabledForDevice(d.DeviceId) && SupportsClipboard(d.DeviceId)).ToList();
        if (targets.Count == 0 || _readRichClipboardAction is null) return;
        var content = _readRichClipboardAction();
        DispatchClipboardContent(targets, content, requireAutoSyncEnabled: true);
    }

    public void RefreshClipboardHistory()
    {
        ClipboardHistoryEntries.Clear();
        if (ClipboardHistoryEnabled)
        {
            foreach (var entry in _controller.GetClipboardHistory())
            {
                ClipboardHistoryEntries.Add(entry);
            }
        }
        OnPropertyChanged(nameof(ClipboardHistoryCountText));
    }

    private void CopyHistoryEntry(ClipboardHistoryEntry? entry)
    {
        if (entry is null) return;
        if (_writeLocalClipboardAction?.Invoke(entry.Text, null, entry.HtmlText) == true)
        {
            ClipboardStatusText = $"Copied {entry.Text.Length} chars from history.";
        }
    }

    private void DeleteHistoryEntry(ClipboardHistoryEntry? entry)
    {
        if (entry is null) return;
        if (_controller.DeleteClipboardHistoryEntry(entry.Id))
        {
            RefreshClipboardHistory();
        }
    }

    private void ClearClipboardHistory()
    {
        _controller.ClearClipboardHistory();
        RefreshClipboardHistory();
        ClipboardStatusText = "Encrypted clipboard history cleared.";
    }

    private void RunHistoryContextAction(ClipboardHistoryEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.DetectedValue)) return;
        try
        {
            var target = entry.DetectedKind switch
            {
                "url" => entry.DetectedValue,
                "email" => $"mailto:{entry.DetectedValue}",
                "phone" => $"tel:{entry.DetectedValue}",
                _ => null
            };
            if (target is not null)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void SendCurrentClipboard()
    {
        var dev = _getSelectedDevice();
        if (dev is null || !dev.IsAuthenticatedOnline || _readRichClipboardAction is null) return;
        if (!ClipboardSyncForSelectedDevice || !SupportsClipboard(dev.DeviceId))
        {
            ClipboardStatusText = ClipboardAvailabilityText;
            _showHomeFeedback?.Invoke(ClipboardAvailabilityText, true);
            return;
        }
        var content = _readRichClipboardAction();
        DispatchClipboardContent([dev], content, requireAutoSyncEnabled: false);
        if (!string.IsNullOrEmpty(ClipboardStatusText))
        {
            _showHomeFeedback?.Invoke(ClipboardStatusText, false);
        }
    }

    private void DispatchClipboardContent(IReadOnlyList<DeviceViewItem> targets, WindowsClipboardContent content, bool requireAutoSyncEnabled)
    {
        if (content.IsSensitive || !string.IsNullOrEmpty(content.Text))
        {
            foreach (var dev in targets)
            {
                var (sent, msg) = _controller.PublishClipboard(dev.DeviceId, content.Text, content.IsSensitive, requireAutoSyncEnabled, content.HtmlText);
                if (sent && msg is not null) ClipboardStatusText = msg;
                else if (!requireAutoSyncEnabled && msg is not null) ClipboardStatusText = msg;
            }
            return;
        }
        if (!string.IsNullOrEmpty(content.ImagePngPath))
        {
            var anyClaimed = false;
            foreach (var dev in targets)
            {
                if (!SupportsClipboardMedia(dev.DeviceId))
                {
                    if (!requireAutoSyncEnabled) ClipboardStatusText = $"{dev.DeviceName} does not support clipboard images.";
                    continue;
                }
                if (!_controller.TryClaimClipboardImageSend(dev.DeviceId, content.ImageSha256Hex, requireAutoSyncEnabled)) continue;
                if (_controller.EnqueueClipboardImage(dev.DeviceId, content.ImagePngPath))
                {
                    anyClaimed = true;
                    ClipboardStatusText = $"Sending clipboard image to {dev.DeviceName}…";
                }
                else if (!requireAutoSyncEnabled)
                {
                    ClipboardStatusText = "Could not send clipboard image.";
                }
            }
            if (!anyClaimed)
            {
                try { File.Delete(content.ImagePngPath); } catch { }
            }
            return;
        }
        if (content.FilePaths is { Count: > 0 })
        {
            // Never auto-transfer Windows Explorer files on Ctrl+C (would fill phone storage);
            // only transfer copied files when the user explicitly clicks "Send clipboard".
            if (requireAutoSyncEnabled) return;
            foreach (var dev in targets)
            {
                var (queued, _) = _controller.EnqueueFiles(dev.DeviceId, content.FilePaths);
                if (queued > 0) ClipboardStatusText = $"Queued {queued} clipboard file(s) for {dev.DeviceName}.";
            }
            return;
        }
        if (!requireAutoSyncEnabled)
        {
            ClipboardStatusText = "Clipboard is empty or unsupported.";
        }
    }

    private void CopyReceivedClipboard()
    {
        var (_, msg) = _controller.CopyPendingReceivedClipboard();
        ClipboardStatusText = msg;
    }

    private bool OnApplyLocalClipboardRequested(string text, uint? revision, string? htmlText) =>
        _writeLocalClipboardAction?.Invoke(text, revision, htmlText) == true;

    private void OnClipboardUpdated(ClipboardSyncSnapshot snap)
    {
        _dispatcher.Invoke(() =>
        {
            HasPendingReceivedClipboard = snap.HasPendingManualCopy;
            OnPropertyChanged(nameof(ClipboardAvailabilityText));
            if (!string.IsNullOrEmpty(snap.LastStatus))
            {
                ClipboardStatusText = snap.LastStatus!;
            }
            RefreshClipboardHistory();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.ClipboardUpdated -= OnClipboardUpdated;
        _controller.ApplyLocalClipboardRequested -= OnApplyLocalClipboardRequested;
    }
}
