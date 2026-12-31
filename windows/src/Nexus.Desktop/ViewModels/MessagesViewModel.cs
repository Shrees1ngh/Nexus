using System.Collections.ObjectModel;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Host.Notifications;
using Nexus.Runtime;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Single source of truth for mirrored notifications, unified Messages hub tree,
/// app/channel grouping, search &amp; filtering, direct replies &amp; drafts,
/// dismissal, and Windows toast coordination. Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class MessagesViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly DevicesViewModel _devices;
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly Action<string, bool>? _showHomeFeedback;
    private readonly Func<CapabilityDescriptor> _getNotificationsCapability;
    private bool _disposed;

    private DeviceViewItem? SelectedDevice => _devices.SelectedDevice;

    public MessagesViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        DevicesViewModel devices,
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        Func<CapabilityDescriptor> getNotificationsCapability,
        Action<string, bool>? showHomeFeedback = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _getNotificationsCapability = getNotificationsCapability ?? throw new ArgumentNullException(nameof(getNotificationsCapability));
        _showHomeFeedback = showHomeFeedback;
        ToggleNotificationsPauseCommand = new RelayCommand(() => IsNotificationsPaused = !IsNotificationsPaused);
        ToggleDesktopAlertsCommand = new RelayCommand(() => ShowDesktopNotificationAlerts = !ShowDesktopNotificationAlerts);
        ExecuteNotificationSetupCommand = new RelayCommand(ExecuteNotificationSetup);
        CopyNotificationTextCommand = new RelayCommand<string>(CopyNotificationText);
        ToggleNotificationGroupCommand = new RelayCommand<NotificationAppGroupView>(g => { if (g is not null) g.IsExpanded = !g.IsExpanded; });
        MarkNotificationReadCommand = new RelayCommand<string>(MarkNotificationRead);
        OpenNotificationDetailCommand = new RelayCommand<string>(OpenNotificationDetail);
        CloseNotificationDetailCommand = new RelayCommand(CloseNotificationDetail);
        ToggleExpandNotificationCommand = new RelayCommand<string>(ToggleExpandNotification);
        ToggleNotificationReplyCommand = new RelayCommand<string>(ToggleNotificationReply);
        SendNotificationReplyCommand = new RelayCommand<string>(SendNotificationReply);
        CancelNotificationReplyCommand = new RelayCommand<string>(CancelNotificationReply);
        DismissNotificationCommand = new RelayCommand<string>(DismissNotification);
        DismissAllNotificationsCommand = new RelayCommand(DismissAllNotifications, () => SelectedDevice is not null && Notifications.Any(n => n.DeviceId == SelectedDevice.DeviceId && n.CanDismiss && !n.IsDismissPending));
        ClearNotificationFeedCommand = new RelayCommand(ClearNotificationFeed, () => Notifications.Count > 0);
        RefreshNotificationsSnapshotCommand = new RelayCommand(RefreshNotificationsSnapshot, () => SelectedDevice is { IsAuthenticatedOnline: true } && NotificationMirrorForSelectedDevice && !IsNotificationsPaused);
        ClearNotificationSearchCommand = new RelayCommand(() => NotificationSearchQuery = string.Empty, () => !string.IsNullOrEmpty(_notificationSearchQuery));
        SelectMessageTreeNodeCommand = new RelayCommand<string>(SelectMessageTreeNode);
        ToggleMessageTreeExpandCommand = new RelayCommand<string>(ToggleMessageTreeExpand);

        _controller.NotificationsUpdated += OnNotificationsUpdated;
        _controller.NotificationAlertRequested += OnNotificationAlertRequested;
        ApplyNotificationFeedSnapshot(_controller.GetNotificationFeed());
    }

    public ObservableCollection<NotificationItemView> Notifications { get; } = [];
    public ObservableCollection<NotificationAppGroupView> NotificationGroups { get; } = [];
    public ObservableCollection<NotificationAppGroupView> FilteredNotificationGroups { get; } = [];
    public ObservableCollection<MessageTreeNodeView> MessageTreeRoots { get; } = [];
    public ObservableCollection<MessageTreeNodeView> MessageTreeNodes { get; } = [];

    public RelayCommand ToggleNotificationsPauseCommand { get; }
    public RelayCommand ToggleDesktopAlertsCommand { get; }
    public RelayCommand ExecuteNotificationSetupCommand { get; }
    public RelayCommand<string> CopyNotificationTextCommand { get; }
    public RelayCommand<NotificationAppGroupView> ToggleNotificationGroupCommand { get; }
    public RelayCommand<string> MarkNotificationReadCommand { get; }
    public RelayCommand<string> OpenNotificationDetailCommand { get; }
    public RelayCommand CloseNotificationDetailCommand { get; }
    public RelayCommand<string> ToggleExpandNotificationCommand { get; }
    public RelayCommand<string> ToggleNotificationReplyCommand { get; }
    public RelayCommand<string> SendNotificationReplyCommand { get; }
    public RelayCommand<string> CancelNotificationReplyCommand { get; }
    public RelayCommand<string> DismissNotificationCommand { get; }
    public RelayCommand DismissAllNotificationsCommand { get; }
    public RelayCommand ClearNotificationFeedCommand { get; }
    public RelayCommand RefreshNotificationsSnapshotCommand { get; }
    public RelayCommand ClearNotificationSearchCommand { get; }
    public RelayCommand<string> SelectMessageTreeNodeCommand { get; }
    public RelayCommand<string> ToggleMessageTreeExpandCommand { get; }

    public WindowsToastNotificationService? ToastService => _toastService;
    public CapabilityDescriptor NotificationsCapability => _getNotificationsCapability();
    private NotificationFeedSnapshot _latestNotificationFeed = new([], new Dictionary<string, NotificationDeviceStatus>(), false, null);
    private string _notificationStatusBannerText = "Select a paired device to view phone notifications.";
    private string _notificationActionStatusText = string.Empty;
    private bool _hasNotificationTruncatedNotice;
    private Action<string, string>? _showNotificationNoticeAction;
    private WindowsToastNotificationService? _toastService;
    private string _notificationSearchQuery = string.Empty;
    private readonly Dictionary<string, bool> _groupExpandedState = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _treeNodeExpandedState = new(StringComparer.Ordinal)
    {
        ["root"] = true
    };
    private string _selectedMessageTreeNodeId = "root";
    private string _selectedMessageBranchTitle = "Messages";
    private int _selectedMessageBranchCount;
    private readonly HashSet<string> _activeToastIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedNotificationIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeReplyNotificationIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _replyDraftsByNotificationId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pendingReplyTextsByNotificationId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<SentNotificationReplyView>> _sentRepliesByNotificationId = new(StringComparer.Ordinal);
    private string? _selectedNotificationDetailId;

    public void SetNotificationNoticeAction(Action<string, string> showNotice)
    {
        _showNotificationNoticeAction = showNotice;
    }

    public void SetWindowsToastService(WindowsToastNotificationService toastService)
    {
        _toastService = toastService;
    }

    public bool NotificationMirrorForSelectedDevice
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null) return false;
            return _getSettings().NotificationMirrorDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = SelectedDevice;
            if (dev is null) return;
            var list = (_getSettings().NotificationMirrorDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _updateSettings(_getSettings() with { NotificationMirrorDeviceIds = list });
            _controller.SetNotificationMirrorForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NotificationsEmptyMessage));
            RefreshNotificationStatusPresentation();
            RefreshNotificationsSnapshotCommand.RaiseCanExecuteChanged();
        }
    }

    public bool ShowDesktopNotificationAlerts
    {
        get => _getSettings().ShowDesktopNotificationAlerts;
        set
        {
            if (_getSettings().ShowDesktopNotificationAlerts == value) return;
            _updateSettings(_getSettings() with { ShowDesktopNotificationAlerts = value });
            OnPropertyChanged();
            OnPropertyChanged(nameof(DesktopAlertsPauseButtonText));
        }
    }

    public string DesktopAlertsPauseButtonText => ShowDesktopNotificationAlerts ? "Pause pop-ups" : "Resume pop-ups";

    public bool HideNotificationContent
    {
        get => _getSettings().HideNotificationContent;
        set
        {
            if (_getSettings().HideNotificationContent == value) return;
            _updateSettings(_getSettings() with { HideNotificationContent = value });
            OnPropertyChanged();
            if (value)
            {
                _toastService?.ClearAllNotifications();
                _activeToastIds.Clear();
            }
            ApplyNotificationFeedSnapshot(_latestNotificationFeed);
        }
    }

    public string NotificationSearchQuery
    {
        get => _notificationSearchQuery;
        set
        {
            if (SetProperty(ref _notificationSearchQuery, value ?? string.Empty))
            {
                ClearNotificationSearchCommand.RaiseCanExecuteChanged();
                RebuildNotificationGroups();
            }
        }
    }

    public string NotificationsCountDisplay => Notifications.Count switch
    {
        0 => "0 notifications",
        1 => "1 notification",
        _ => $"{Notifications.Count} notifications"
    };

    public bool IsNotificationsPaused
    {
        get => _controller.IsNotificationsPaused;
        set
        {
            _controller.SetNotificationsPaused(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NotificationsPauseButtonText));
            RefreshNotificationsSnapshotCommand.RaiseCanExecuteChanged();
            RefreshNotificationStatusPresentation();
        }
    }

    public string NotificationsPauseButtonText => IsNotificationsPaused ? "Resume Mirroring" : "Pause Mirroring";
    public string NotificationStatusBannerText { get => _notificationStatusBannerText; private set => SetProperty(ref _notificationStatusBannerText, value); }
    public string NotificationActionStatusText { get => _notificationActionStatusText; private set => SetProperty(ref _notificationActionStatusText, value); }
    public bool HasNotificationTruncatedNotice { get => _hasNotificationTruncatedNotice; private set => SetProperty(ref _hasNotificationTruncatedNotice, value); }
    public bool HasNotifications => Notifications.Count > 0;
    public bool HasNotificationGroups => NotificationGroups.Count > 0;
    public bool HasFilteredNotificationGroups => FilteredNotificationGroups.Count > 0;
    public bool ShowNoNotificationSearchMatches => HasNotifications && !HasNotificationGroups && !string.IsNullOrWhiteSpace(_notificationSearchQuery);
    public NotificationItemView? SelectedNotificationDetail =>
        _selectedNotificationDetailId is null
            ? null
            : Notifications.FirstOrDefault(n => string.Equals(n.Id, _selectedNotificationDetailId, StringComparison.Ordinal));
    public bool IsNotificationDetailOpen => SelectedNotificationDetail is not null;
    public bool ShowNotificationListPane => !IsNotificationDetailOpen;
    public string SelectedMessageTreeNodeId => _selectedMessageTreeNodeId;
    public string SelectedMessageBranchTitle { get => _selectedMessageBranchTitle; private set => SetProperty(ref _selectedMessageBranchTitle, value); }
    public int SelectedMessageBranchCount { get => _selectedMessageBranchCount; private set => SetProperty(ref _selectedMessageBranchCount, value); }
    public bool ShowBranchGroupHeaders => FilteredNotificationGroups.Count > 1 || FilteredNotificationGroups.Any(g => g.IsMultiple);
    public bool CanDismissAllNotifications => DismissAllNotificationsCommand.CanExecute(null);
    public bool ShowInlineNotificationRecoveryBanner => HasNotifications && !IsNotificationSyncActive && HasNotificationSetupAction;
    public bool IsNotificationSyncActive
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null || !dev.IsAuthenticatedOnline || !NotificationMirrorForSelectedDevice || IsNotificationsPaused) return false;
            return _latestNotificationFeed.DeviceStatuses.TryGetValue(dev.DeviceId, out var status) &&
                   string.Equals(status.Status, NotificationMirrorStatuses.Connected, StringComparison.Ordinal);
        }
    }

    public bool ShowNotificationSetupCard => !HasNotifications && !IsNotificationSyncActive;

    public string NotificationSetupTitle
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null) return "Select a paired phone";
            if (!dev.IsAuthenticatedOnline) return $"{dev.DeviceName} is offline";
            if (!NotificationMirrorForSelectedDevice) return "Notifications are off on this PC";
            if (IsNotificationsPaused) return "Notification mirroring is paused";
            if (!_latestNotificationFeed.DeviceStatuses.TryGetValue(dev.DeviceId, out var status))
                return "Connecting notification sync...";
            return status.Status switch
            {
                NotificationMirrorStatuses.PermissionDenied => $"Notification Access needed on {dev.DeviceName}",
                NotificationMirrorStatuses.Disabled => $"Approve notifications on {dev.DeviceName}",
                NotificationMirrorStatuses.ListenerDisconnected => $"Reconnecting listener on {dev.DeviceName}",
                NotificationMirrorStatuses.Paused => $"Paused on {dev.DeviceName}",
                _ => "Notification sync unavailable"
            };
        }
    }

    public string NotificationSetupDetail
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null) return "Pair or select your Android phone to mirror its notifications here.";
            if (!dev.IsAuthenticatedOnline) return "Connect your phone on the same Wi-Fi network to view live notifications.";
            if (!NotificationMirrorForSelectedDevice) return "Enable notification mirroring for this PC to receive live phone alerts.";
            if (IsNotificationsPaused) return "Resume mirroring in Settings or the toolbar to receive new notifications.";
            if (!_latestNotificationFeed.DeviceStatuses.TryGetValue(dev.DeviceId, out var status))
                return "Waiting for your phone to report notification readiness.";
            return status.Status switch
            {
                NotificationMirrorStatuses.PermissionDenied => "Open Nexus on your phone > Settings > Permissions & Notifications and grant Notification Access.",
                NotificationMirrorStatuses.Disabled => "Open Nexus on your phone > Settings > Permissions & Notifications and enable Mirror notifications to PC, or send a prompt.",
                NotificationMirrorStatuses.ListenerDisconnected => "Android is rebinding the notification listener. You can also open Notification Access on your phone if this persists.",
                NotificationMirrorStatuses.Paused => "Notification sharing is paused on your phone. Resume it in Nexus Android Settings.",
                _ => NotificationStatusBannerText
            };
        }
    }

    public string? NotificationSetupActionText
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null || !dev.IsAuthenticatedOnline) return null;
            if (!NotificationMirrorForSelectedDevice) return "Enable on this PC";
            if (IsNotificationsPaused) return "Resume mirroring";
            if (!_latestNotificationFeed.DeviceStatuses.TryGetValue(dev.DeviceId, out var status)) return null;
            return status.Status switch
            {
                NotificationMirrorStatuses.Disabled or NotificationMirrorStatuses.PermissionDenied => $"Prompt {dev.DeviceName}",
                NotificationMirrorStatuses.ListenerDisconnected => "Retry sync",
                _ => null
            };
        }
    }

    public bool HasNotificationSetupAction => !string.IsNullOrEmpty(NotificationSetupActionText);

    public string NotificationsEmptyMessage => NotificationMirrorForSelectedDevice
        ? "You're all caught up. No new notifications."
        : "Enable notification mirroring for your phone to view live notifications here.";

    private void ExecuteNotificationSetup()
    {
        var dev = SelectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline) return;
        if (!NotificationMirrorForSelectedDevice)
        {
            NotificationMirrorForSelectedDevice = true;
            return;
        }
        if (IsNotificationsPaused)
        {
            IsNotificationsPaused = false;
            return;
        }
        if (_latestNotificationFeed.DeviceStatuses.TryGetValue(dev.DeviceId, out var status) &&
            status.Status is NotificationMirrorStatuses.Disabled or NotificationMirrorStatuses.PermissionDenied)
        {
            var sent = _controller.RequestNotificationEnable(dev.DeviceId);
            NotificationActionStatusText = sent
                ? $"Sent notification setup prompt to {dev.DeviceName}."
                : $"Could not reach {dev.DeviceName} right now.";
            return;
        }
        RefreshNotificationsSnapshot();
    }

    private void CopyNotificationText(string? notificationId)
    {
        var item = Notifications.FirstOrDefault(n => string.Equals(n.Id, notificationId, StringComparison.Ordinal));
        if (item is null) return;
        var text = string.Join("\n", new[] { item.TitleDisplay, item.TextDisplay }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            System.Windows.Clipboard.SetText(text);
            NotificationActionStatusText = "Copied notification text.";
        }
        catch
        {
            NotificationActionStatusText = "Could not copy notification text.";
        }
    }

    private void DismissNotification(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        var (_, err) = _controller.DismissNotification(notificationId);
        NotificationActionStatusText = err ?? "Dismissal sent to phone...";
    }

    private void MarkNotificationRead(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        var (_, err) = _controller.MarkNotificationAsRead(notificationId);
        NotificationActionStatusText = err ?? "Marking notification as read on phone...";
    }

    private void OpenNotificationDetail(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        if (!Notifications.Any(n => string.Equals(n.Id, notificationId, StringComparison.Ordinal))) return;
        _selectedNotificationDetailId = notificationId;
        RaiseNotificationDetailChanged();
    }

    private void CloseNotificationDetail()
    {
        if (_selectedNotificationDetailId is null) return;
        _selectedNotificationDetailId = null;
        RaiseNotificationDetailChanged();
    }

    private void RaiseNotificationDetailChanged()
    {
        OnPropertyChanged(nameof(SelectedNotificationDetail));
        OnPropertyChanged(nameof(IsNotificationDetailOpen));
        OnPropertyChanged(nameof(ShowNotificationListPane));
    }

    private void ToggleExpandNotification(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        var item = Notifications.FirstOrDefault(n => string.Equals(n.Id, notificationId, StringComparison.Ordinal));
        if (item is null) return;
        item.IsExpanded = !item.IsExpanded;
    }

    private void ToggleNotificationReply(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        var item = Notifications.FirstOrDefault(n => string.Equals(n.Id, notificationId, StringComparison.Ordinal));
        if (item is null || !item.CanReply) return;
        item.IsReplyComposerOpen = !item.IsReplyComposerOpen;
    }

    private void CancelNotificationReply(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        _activeReplyNotificationIds.Remove(notificationId);
        var item = Notifications.FirstOrDefault(n => string.Equals(n.Id, notificationId, StringComparison.Ordinal));
        if (item is not null)
        {
            item.IsReplyComposerOpen = false;
        }
    }

    private void SendNotificationReply(string? notificationId)
    {
        if (string.IsNullOrWhiteSpace(notificationId)) return;
        var item = Notifications.FirstOrDefault(n => string.Equals(n.Id, notificationId, StringComparison.Ordinal));
        if (item is null) return;
        var draft = item.ReplyDraftText;
        if (string.IsNullOrWhiteSpace(draft))
        {
            NotificationActionStatusText = "Write a reply message first.";
            return;
        }
        var trimmed = draft.Trim();
        _pendingReplyTextsByNotificationId[notificationId] = trimmed;
        var (sent, err) = _controller.ReplyToNotification(notificationId, trimmed);
        if (!sent)
        {
            _pendingReplyTextsByNotificationId.Remove(notificationId);
        }
        if (err is not null)
        {
            NotificationActionStatusText = err;
        }
        else if (NotificationActionStatusText == "Write a reply message first.")
        {
            NotificationActionStatusText = string.Empty;
        }
    }

    public void ReplyToNotificationFromToast(string notificationId, string replyText)
    {
        if (string.IsNullOrWhiteSpace(notificationId) || string.IsNullOrWhiteSpace(replyText)) return;
        var trimmed = replyText.Trim();
        _pendingReplyTextsByNotificationId[notificationId] = trimmed;
        var (sent, err) = _controller.ReplyToNotification(notificationId, trimmed);
        if (!sent)
        {
            _pendingReplyTextsByNotificationId.Remove(notificationId);
        }
        if (err is not null)
        {
            NotificationActionStatusText = err;
        }
    }

    private void OnNotificationExpandedChanged(string id, bool expanded)
    {
        if (expanded) _expandedNotificationIds.Add(id);
        else _expandedNotificationIds.Remove(id);
    }

    private void OnNotificationReplyComposerChanged(string id, bool isOpen)
    {
        if (isOpen) _activeReplyNotificationIds.Add(id);
        else _activeReplyNotificationIds.Remove(id);
    }

    private void OnNotificationReplyDraftChanged(string id, string draft)
    {
        if (string.IsNullOrEmpty(draft)) _replyDraftsByNotificationId.Remove(id);
        else _replyDraftsByNotificationId[id] = draft;
    }

    private void DismissAllNotifications()
    {
        var dev = SelectedDevice;
        if (dev is null) return;
        var (queued, chunks, err) = _controller.DismissAllNotifications(dev.DeviceId);
        NotificationActionStatusText = err ?? (queued > 0 ? $"Sent dismiss all for {queued} notification(s) ({chunks} chunk(s))." : "No dismissible notifications to clear.");
    }

    private void ClearNotificationFeed()
    {
        _controller.ClearNotificationFeed(null);
        _toastService?.ClearAllNotifications();
        _activeToastIds.Clear();
        _expandedNotificationIds.Clear();
        _activeReplyNotificationIds.Clear();
        _replyDraftsByNotificationId.Clear();
        _pendingReplyTextsByNotificationId.Clear();
        _sentRepliesByNotificationId.Clear();
        _selectedNotificationDetailId = null;
        RaiseNotificationDetailChanged();
        NotificationActionStatusText = string.Empty;
    }

    private void RefreshNotificationsSnapshot()
    {
        var dev = SelectedDevice;
        if (dev is null) return;
        NotificationActionStatusText = _controller.RequestNotificationSnapshot(dev.DeviceId)
            ? string.Empty
            : "Snapshot request unavailable right now (check connection and phone permission).";
    }

    private void OnNotificationsUpdated(NotificationFeedSnapshot feed)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() => { if (!_disposed) ApplyNotificationFeedSnapshot(feed); });
    }

    private void OnNotificationAlertRequested(NotificationAlertEvent alert)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
        {
            if (!_getSettings().ShowDesktopNotificationAlerts || IsNotificationsPaused) return;

            var devName = _devices.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, alert.DeviceId, StringComparison.Ordinal))?.DeviceName ?? "Phone";
            var hideContent = _getSettings().HideNotificationContent ||
                              (string.IsNullOrWhiteSpace(alert.Title) && string.IsNullOrWhiteSpace(alert.Text));

            var notifId = string.IsNullOrWhiteSpace(alert.NotificationId)
                ? $"{alert.DeviceId}:{alert.NotificationKey}"
                : alert.NotificationId;

            if (hideContent)
            {
                _activeToastIds.Add(notifId);
                if (_toastService is not null)
                {
                    _toastService.ShowOrUpdateNotification(
                        notifId,
                        alert.DeviceId,
                        devName,
                        alert.AppName,
                        alert.AppName,
                        "New phone notification (content hidden)",
                        canDismiss: false,
                        isUpdate: alert.IsUpdate,
                        canReply: false,
                        replyPlaceholder: null,
                        hideContent: true);
                }
                else
                {
                    _showNotificationNoticeAction?.Invoke(alert.AppName, "New phone notification (content hidden)");
                }
            }
            else
            {
                var normalizedText = alert.Text?
                    .Replace("\r\n", "\n", StringComparison.Ordinal) ?? string.Empty;
                var title = !string.IsNullOrWhiteSpace(alert.Title) ? alert.Title! : alert.AppName;
                var toastBody = normalizedText.Trim();
                if (toastBody.Length > 220) toastBody = toastBody[..217] + "...";

                _activeToastIds.Add(notifId);
                if (_toastService is not null)
                {
                    _toastService.ShowOrUpdateNotification(
                        notifId,
                        alert.DeviceId,
                        devName,
                        alert.AppName,
                        title,
                        toastBody,
                        canDismiss: alert.CanDismiss,
                        isUpdate: alert.IsUpdate,
                        canReply: alert.CanReply,
                        replyPlaceholder: alert.ReplyActionLabel,
                        hideContent: false,
                        packageName: alert.PackageName,
                        appIconBase64: alert.AppIconBase64);
                }
                else
                {
                    var singleLineBody = normalizedText.Replace("\n", " • ", StringComparison.Ordinal).Trim();
                    if (singleLineBody.Length > 200) singleLineBody = singleLineBody[..197] + "...";
                    _showNotificationNoticeAction?.Invoke(alert.AppName, string.IsNullOrWhiteSpace(singleLineBody) ? title : $"{title} — {singleLineBody}");
                }
            }
            }
        });
    }

    private void ApplyNotificationFeedSnapshot(NotificationFeedSnapshot feed)
    {
        _latestNotificationFeed = feed;
        var deviceNames = _devices.Devices.ToDictionary(d => d.DeviceId, d => d.DeviceName, StringComparer.Ordinal);
        var hideLocal = _getSettings().HideNotificationContent;

        var activeItemIds = new HashSet<string>(feed.Items.Select(i => i.Id), StringComparer.Ordinal);
        _expandedNotificationIds.RemoveWhere(id => !activeItemIds.Contains(id));
        _activeReplyNotificationIds.RemoveWhere(id => !activeItemIds.Contains(id));
        foreach (var staleDraftId in _replyDraftsByNotificationId.Keys.Where(id => !activeItemIds.Contains(id)).ToList())
        {
            _replyDraftsByNotificationId.Remove(staleDraftId);
        }
        foreach (var stalePendingId in _pendingReplyTextsByNotificationId.Keys.Where(id => !activeItemIds.Contains(id)).ToList())
        {
            _pendingReplyTextsByNotificationId.Remove(stalePendingId);
        }
        foreach (var staleHistoryId in _sentRepliesByNotificationId.Keys.Where(id => !activeItemIds.Contains(id)).ToList())
        {
            _sentRepliesByNotificationId.Remove(staleHistoryId);
        }
        if (_selectedNotificationDetailId is not null && !activeItemIds.Contains(_selectedNotificationDetailId))
        {
            _selectedNotificationDetailId = null;
        }

        Notifications.Clear();
        foreach (var item in feed.Items)
        {
            var devName = deviceNames.TryGetValue(item.DeviceId, out var name) ? name : item.DeviceId[..Math.Min(12, item.DeviceId.Length)];
            var hideOnPhone = feed.DeviceStatuses.TryGetValue(item.DeviceId, out var devStatus) && devStatus.HideContentOnAndroid;
            var redacted = hideLocal || (hideOnPhone && string.IsNullOrEmpty(item.Title) && string.IsNullOrEmpty(item.Text));
            var titleDisplay = redacted
                ? "Notification content hidden"
                : (!string.IsNullOrWhiteSpace(item.Title) ? item.Title! : item.AppName);
            var textDisplay = redacted
                ? "Enable content visibility on both devices to preview message text."
                : (!string.IsNullOrWhiteSpace(item.Text) ? item.Text! : (!string.IsNullOrWhiteSpace(item.SubText) ? item.SubText! : "Notification received"));
            var subTextDisplay = redacted ? null : item.SubText;
            var isPending = item.DismissState is NotificationDismissState.PendingAck or NotificationDismissState.AwaitingRemoval;
            var isFailed = item.DismissState == NotificationDismissState.Failed;
            var stateText = item.DismissState switch
            {
                NotificationDismissState.PendingAck => string.Equals(item.PendingAction, "mark_read", StringComparison.Ordinal)
                    ? "Marking as read..."
                    : "Waiting for phone...",
                NotificationDismissState.AwaitingRemoval => string.Equals(item.PendingAction, "mark_read", StringComparison.Ordinal)
                    ? "Marking as read..."
                    : "Dismissing on phone...",
                NotificationDismissState.Failed => item.DismissFailureReason ?? "Action failed on phone.",
                _ => null
            };

            var canReply = !redacted && item.CanReply;
            if (!canReply || (!item.IsReplyPending && !item.IsReplyFailed && string.Equals(item.ReplyStatusText, "Reply sent", StringComparison.Ordinal)))
            {
                if (!item.IsReplyPending && !item.IsReplyFailed &&
                    string.Equals(item.ReplyStatusText, "Reply sent", StringComparison.Ordinal) &&
                    _pendingReplyTextsByNotificationId.Remove(item.Id, out var confirmedReply))
                {
                    if (!_sentRepliesByNotificationId.TryGetValue(item.Id, out var list))
                    {
                        list = [];
                        _sentRepliesByNotificationId[item.Id] = list;
                    }
                    list.Add(new SentNotificationReplyView(confirmedReply, DateTimeOffset.Now.ToString("t")));
                }
                _activeReplyNotificationIds.Remove(item.Id);
                _replyDraftsByNotificationId.Remove(item.Id);
            }
            else if (item.IsReplyFailed)
            {
                _pendingReplyTextsByNotificationId.Remove(item.Id);
            }

            IReadOnlyList<SentNotificationReplyView>? sentReplies = null;
            if (!redacted && _sentRepliesByNotificationId.TryGetValue(item.Id, out var history))
            {
                sentReplies = history.ToList();
            }

            var channel = MessageChannelClassifier.Classify(item.PackageName, item.AppName);
            Notifications.Add(new NotificationItemView(
                Id: item.Id,
                DeviceId: item.DeviceId,
                NotificationKey: item.NotificationKey,
                DeviceName: devName,
                AppName: item.AppName,
                TitleDisplay: titleDisplay,
                TextDisplay: textDisplay,
                SubTextDisplay: subTextDisplay,
                TimestampDisplay: item.PostedAtUtc.ToLocalTime().ToString("g"),
                CanDismiss: item.CanDismiss,
                IsDismissPending: isPending,
                IsDismissFailed: isFailed,
                DismissStateText: stateText,
                DismissState: item.DismissState,
                PackageName: item.PackageName,
                ChannelKey: channel.ChannelKey,
                ChannelDisplay: channel.DisplayName,
                ChannelBadgeGlyph: channel.BadgeGlyph,
                ChannelSortOrder: channel.SortOrder,
                IsOtherChannel: channel.IsOtherBucket,
                CanReply: canReply,
                ReplyActionLabel: item.ReplyActionLabel,
                IsReplyPending: item.IsReplyPending,
                IsReplyFailed: item.IsReplyFailed,
                ReplyStatusText: redacted ? null : item.ReplyStatusText,
                IsExpanded: _expandedNotificationIds.Contains(item.Id),
                IsReplyComposerOpen: canReply && _activeReplyNotificationIds.Contains(item.Id),
                ReplyDraftText: canReply && _replyDraftsByNotificationId.TryGetValue(item.Id, out var savedDraft) ? savedDraft : string.Empty,
                SentReplies: sentReplies,
                onExpandedChanged: OnNotificationExpandedChanged,
                onReplyComposerChanged: OnNotificationReplyComposerChanged,
                onReplyDraftChanged: OnNotificationReplyDraftChanged));
        }

        var currentIds = new HashSet<string>(feed.Items.Select(i => i.Id), StringComparer.Ordinal);
        if (_toastService is not null && _activeToastIds.Count > 0)
        {
            var removedIds = _activeToastIds.Where(id => !currentIds.Contains(id)).ToList();
            foreach (var removedId in removedIds)
            {
                var sep = removedId.IndexOf("::", StringComparison.Ordinal);
                var devId = sep > 0 ? removedId[..sep] : string.Empty;
                if (!string.IsNullOrEmpty(devId))
                {
                    _toastService.RemoveNotification(devId, removedId);
                }
                _activeToastIds.Remove(removedId);
            }
        }

        if (!Notifications.Any(n => n.IsDismissPending))
        {
            var firstFailed = Notifications.FirstOrDefault(n => n.IsDismissFailed && !string.IsNullOrWhiteSpace(n.DismissStateText));
            if (firstFailed is not null)
            {
                NotificationActionStatusText = firstFailed.DismissStateText!;
            }
            else if (NotificationActionStatusText is "Marking notification as read on phone..." or "Dismissal sent to phone...")
            {
                NotificationActionStatusText = string.Empty;
            }
        }

        RebuildNotificationGroups();
        RaiseNotificationDetailChanged();
        OnPropertyChanged(nameof(HasNotifications));
        OnPropertyChanged(nameof(NotificationsCountDisplay));
        OnPropertyChanged(nameof(NotificationsEmptyMessage));
        OnPropertyChanged(nameof(IsNotificationsPaused));
        OnPropertyChanged(nameof(NotificationsPauseButtonText));
        OnPropertyChanged(nameof(DesktopAlertsPauseButtonText));
        RefreshNotificationStatusPresentation();
        DismissAllNotificationsCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanDismissAllNotifications));
        ClearNotificationFeedCommand.RaiseCanExecuteChanged();
        RefreshNotificationsSnapshotCommand.RaiseCanExecuteChanged();
    }

    private void SelectMessageTreeNode(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;
        if (!MessageTreeNodes.Any(n => string.Equals(n.NodeId, nodeId, StringComparison.Ordinal))) return;
        if (_selectedNotificationDetailId is not null)
        {
            _selectedNotificationDetailId = null;
            RaiseNotificationDetailChanged();
        }
        if (string.Equals(_selectedMessageTreeNodeId, nodeId, StringComparison.Ordinal)) return;
        _selectedMessageTreeNodeId = nodeId;
        OnPropertyChanged(nameof(SelectedMessageTreeNodeId));
        ApplyTreeSelectionFilter();
    }

    private void ToggleMessageTreeExpand(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return;
        var current = _treeNodeExpandedState.TryGetValue(nodeId, out var exp)
            ? exp
            : string.Equals(nodeId, "root", StringComparison.Ordinal);
        _treeNodeExpandedState[nodeId] = !current;
        RebuildNotificationGroups();
    }

    private void OnTreeNodeExpandedChanged(string nodeId, bool isExpanded)
    {
        _treeNodeExpandedState[nodeId] = isExpanded;
    }

    private void RebuildNotificationGroups()
    {
        foreach (var g in NotificationGroups)
        {
            _groupExpandedState[g.GroupKey] = g.IsExpanded;
        }
        foreach (var g in FilteredNotificationGroups)
        {
            _groupExpandedState[g.GroupKey] = g.IsExpanded;
        }

        var query = _notificationSearchQuery.Trim();
        var filtered = string.IsNullOrEmpty(query)
            ? Notifications.ToList()
            : Notifications.Where(n =>
                n.AppName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                n.ChannelDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                n.TitleDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                n.TextDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(n.SubTextDisplay) && n.SubTextDisplay.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                n.DeviceName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        NotificationGroups.Clear();
        foreach (var grp in filtered.GroupBy(n => $"{n.DeviceId}|{n.AppName}", StringComparer.Ordinal))
        {
            var first = grp.First();
            var view = new NotificationAppGroupView(
                grp.Key,
                first.DeviceId,
                first.DeviceName,
                first.AppName,
                grp.ToList());
            if (_groupExpandedState.TryGetValue(grp.Key, out var expanded))
            {
                view.IsExpanded = expanded;
            }
            NotificationGroups.Add(view);
        }

        RebuildMessageTree(filtered);
        ApplyTreeSelectionFilter(filtered);

        OnPropertyChanged(nameof(HasNotificationGroups));
        OnPropertyChanged(nameof(HasFilteredNotificationGroups));
        OnPropertyChanged(nameof(ShowNoNotificationSearchMatches));
    }

    private void RebuildMessageTree(IReadOnlyList<NotificationItemView> filtered)
    {
        var channelGroups = filtered
            .GroupBy(n => n.ChannelKey, StringComparer.Ordinal)
            .OrderBy(g => g.First().ChannelSortOrder)
            .ThenBy(g => g.First().ChannelDisplay, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var validNodeIds = new HashSet<string>(StringComparer.Ordinal) { "root" };
        foreach (var ch in channelGroups)
        {
            var channelNodeId = $"channel:{ch.Key}";
            validNodeIds.Add(channelNodeId);
            foreach (var leaf in ch.GroupBy(n => n.SenderBranchLabel, StringComparer.OrdinalIgnoreCase))
            {
                validNodeIds.Add($"leaf:{ch.Key}|{leaf.Key}");
            }
        }

        if (!validNodeIds.Contains(_selectedMessageTreeNodeId))
        {
            _selectedMessageTreeNodeId = "root";
            OnPropertyChanged(nameof(SelectedMessageTreeNodeId));
        }

        var rootExpanded = _treeNodeExpandedState.TryGetValue("root", out var re) ? re : true;
        var rootNode = new MessageTreeNodeView(
            nodeId: "root",
            label: "Messages",
            depth: 0,
            hasParent: false,
            isLastChild: true,
            count: filtered.Count,
            channelKey: null,
            leafKey: null,
            isExpanded: rootExpanded,
            isSelected: string.Equals(_selectedMessageTreeNodeId, "root", StringComparison.Ordinal),
            onExpandedChanged: OnTreeNodeExpandedChanged);

        for (var ci = 0; ci < channelGroups.Count; ci++)
        {
            var ch = channelGroups[ci];
            var firstCh = ch.First();
            var channelNodeId = $"channel:{ch.Key}";
            var isLastChannel = ci == channelGroups.Count - 1;
            var leafGroups = ch
                .GroupBy(n => n.SenderBranchLabel, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var channelExpanded = _treeNodeExpandedState.TryGetValue(channelNodeId, out var ce) && ce;

            var channelNode = new MessageTreeNodeView(
                nodeId: channelNodeId,
                label: firstCh.ChannelDisplay,
                depth: 1,
                hasParent: true,
                isLastChild: isLastChannel,
                count: ch.Count(),
                channelKey: ch.Key,
                leafKey: null,
                isExpanded: channelExpanded,
                isSelected: string.Equals(_selectedMessageTreeNodeId, channelNodeId, StringComparison.Ordinal),
                onExpandedChanged: OnTreeNodeExpandedChanged);

            for (var li = 0; li < leafGroups.Count; li++)
            {
                var leaf = leafGroups[li];
                var leafLabel = leaf.First().SenderBranchLabel;
                var leafNodeId = $"leaf:{ch.Key}|{leaf.Key}";
                var isLastLeaf = li == leafGroups.Count - 1;

                channelNode.Children.Add(new MessageTreeNodeView(
                    nodeId: leafNodeId,
                    label: leafLabel,
                    depth: 2,
                    hasParent: true,
                    isLastChild: isLastLeaf,
                    count: leaf.Count(),
                    channelKey: ch.Key,
                    leafKey: leaf.Key,
                    isExpanded: false,
                    isSelected: string.Equals(_selectedMessageTreeNodeId, leafNodeId, StringComparison.Ordinal)));
            }

            rootNode.Children.Add(channelNode);
        }

        MessageTreeRoots.Clear();
        MessageTreeRoots.Add(rootNode);

        MessageTreeNodes.Clear();
        MessageTreeNodes.Add(rootNode);
        if (rootExpanded)
        {
            foreach (var chNode in rootNode.Children)
            {
                MessageTreeNodes.Add(chNode);
                if (chNode.IsExpanded)
                {
                    foreach (var leafNode in chNode.Children)
                    {
                        MessageTreeNodes.Add(leafNode);
                    }
                }
            }
        }
    }

    private void ApplyTreeSelectionFilter(IReadOnlyList<NotificationItemView>? cachedFiltered = null)
    {
        var query = _notificationSearchQuery.Trim();
        var searchMatches = cachedFiltered ?? (string.IsNullOrEmpty(query)
            ? Notifications.ToList()
            : Notifications.Where(n =>
                n.AppName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                n.ChannelDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                n.TitleDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                n.TextDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(n.SubTextDisplay) && n.SubTextDisplay.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                n.DeviceName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList());

        foreach (var root in MessageTreeRoots)
        {
            root.IsSelected = string.Equals(root.NodeId, _selectedMessageTreeNodeId, StringComparison.Ordinal);
            foreach (var ch in root.Children)
            {
                ch.IsSelected = string.Equals(ch.NodeId, _selectedMessageTreeNodeId, StringComparison.Ordinal);
                foreach (var leaf in ch.Children)
                {
                    leaf.IsSelected = string.Equals(leaf.NodeId, _selectedMessageTreeNodeId, StringComparison.Ordinal);
                }
            }
        }

        IEnumerable<NotificationItemView> branchMatches = searchMatches;
        var title = "Messages";
        if (_selectedMessageTreeNodeId.StartsWith("channel:", StringComparison.Ordinal))
        {
            var chKey = _selectedMessageTreeNodeId["channel:".Length..];
            branchMatches = searchMatches.Where(n => string.Equals(n.ChannelKey, chKey, StringComparison.Ordinal));
            title = branchMatches.FirstOrDefault()?.ChannelDisplay ?? chKey;
        }
        else if (_selectedMessageTreeNodeId.StartsWith("leaf:", StringComparison.Ordinal))
        {
            var rest = _selectedMessageTreeNodeId["leaf:".Length..];
            var sep = rest.IndexOf('|');
            if (sep > 0)
            {
                var chKey = rest[..sep];
                var leafKey = rest[(sep + 1)..];
                branchMatches = searchMatches.Where(n =>
                    string.Equals(n.ChannelKey, chKey, StringComparison.Ordinal) &&
                    string.Equals(n.SenderBranchLabel, leafKey, StringComparison.OrdinalIgnoreCase));
                var sample = branchMatches.FirstOrDefault();
                title = sample is not null ? $"{sample.ChannelDisplay} / {sample.SenderBranchLabel}" : leafKey;
            }
        }

        var branchList = branchMatches.ToList();
        FilteredNotificationGroups.Clear();
        foreach (var grp in branchList
            .GroupBy(n => $"{n.DeviceId}|{n.ChannelKey}|{n.AppName}", StringComparer.Ordinal)
            .OrderBy(g => g.First().ChannelSortOrder))
        {
            var first = grp.First();
            var groupLabel = string.Equals(first.ChannelDisplay, first.AppName, StringComparison.OrdinalIgnoreCase)
                ? first.ChannelDisplay
                : (first.IsOtherChannel ? first.AppName : $"{first.ChannelDisplay} · {first.AppName}");
            var view = new NotificationAppGroupView(
                grp.Key,
                first.DeviceId,
                first.DeviceName,
                groupLabel,
                grp.ToList());
            if (_groupExpandedState.TryGetValue(grp.Key, out var expanded))
            {
                view.IsExpanded = expanded;
            }
            FilteredNotificationGroups.Add(view);
        }

        SelectedMessageBranchTitle = title;
        SelectedMessageBranchCount = branchList.Count;
        OnPropertyChanged(nameof(HasFilteredNotificationGroups));
        OnPropertyChanged(nameof(ShowBranchGroupHeaders));
    }

    public void RefreshNotificationStatusPresentation()
    {
        OnPropertyChanged(nameof(IsNotificationSyncActive));
        OnPropertyChanged(nameof(ShowNotificationSetupCard));
        OnPropertyChanged(nameof(NotificationSetupTitle));
        OnPropertyChanged(nameof(NotificationSetupDetail));
        OnPropertyChanged(nameof(NotificationSetupActionText));
        OnPropertyChanged(nameof(HasNotificationSetupAction));
        OnPropertyChanged(nameof(ShowInlineNotificationRecoveryBanner));

        var dev = SelectedDevice;
        if (dev is null)
        {
            NotificationStatusBannerText = "Select a paired Android device to manage notification mirroring.";
            HasNotificationTruncatedNotice = false;
            return;
        }

        if (!NotificationMirrorForSelectedDevice)
        {
            NotificationStatusBannerText = $"Notification mirroring is turned off on this PC for {dev.DeviceName}.";
            HasNotificationTruncatedNotice = false;
            return;
        }

        if (IsNotificationsPaused)
        {
            NotificationStatusBannerText = "Notification mirroring is paused on Windows (removals still sync).";
            HasNotificationTruncatedNotice = false;
            return;
        }

        if (!_latestNotificationFeed.DeviceStatuses.TryGetValue(dev.DeviceId, out var status))
        {
            NotificationStatusBannerText = dev.IsAuthenticatedOnline
                ? $"Connected to {dev.DeviceName} — waiting for notification status..."
                : $"{dev.DeviceName} is offline. Notifications stay available briefly before expiring.";
            HasNotificationTruncatedNotice = false;
            return;
        }

        HasNotificationTruncatedNotice = status.TruncatedBeyondCap;
        NotificationStatusBannerText = status.Status switch
        {
            NotificationMirrorStatuses.Connected => $"Live notification sync active with {dev.DeviceName}" + (status.HideContentOnAndroid ? " (phone redacting content)." : "."),
            NotificationMirrorStatuses.Paused => $"Paused on {dev.DeviceName} (new notifications held; removals continue).",
            NotificationMirrorStatuses.PermissionDenied => $"Grant Notification Access on {dev.DeviceName} in Nexus Android Settings to mirror notifications.",
            NotificationMirrorStatuses.ListenerDisconnected => $"Notification listener temporarily unbound on {dev.DeviceName}; attempting recovery.",
            NotificationMirrorStatuses.Disabled => $"Notification mirroring is turned off on {dev.DeviceName}.",
            "unsupported" => $"{dev.DeviceName} does not advertise notifications.v1 support.",
            "disconnected" => $"{dev.DeviceName} is offline — dismiss disabled; cached feed expires after 15 minutes.",
            _ => $"Status for {dev.DeviceName}: {status.Status}"
        };
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.NotificationsUpdated -= OnNotificationsUpdated;
        _controller.NotificationAlertRequested -= OnNotificationAlertRequested;
    }
}