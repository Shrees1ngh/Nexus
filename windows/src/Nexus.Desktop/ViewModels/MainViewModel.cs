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

public enum ToolsWorkspaceKind
{
    None,
    Webcam,
    ScreenMirror,
    PcDisplay,
    PcRemote
}

public sealed record MediaSessionChoiceView(
    string SessionKey,
    string AppName,
    string DisplayLabel,
    bool IsSelected);

public enum NavSection
{
    Home,
    Messages,
    Calls,
    Files,
    Clipboard,
    Tools,
    Workspace,
    Settings
}

public sealed record SentNotificationReplyView(
    string Text,
    string SentAtDisplay);

public sealed class NotificationItemView : BaseViewModel
{
    private bool _isExpanded;
    private bool _isReplyComposerOpen;
    private string _replyDraftText;
    private readonly Action<string, bool>? _onExpandedChanged;
    private readonly Action<string, bool>? _onReplyComposerChanged;
    private readonly Action<string, string>? _onReplyDraftChanged;

    public NotificationItemView(
        string Id,
        string DeviceId,
        string NotificationKey,
        string DeviceName,
        string AppName,
        string TitleDisplay,
        string TextDisplay,
        string? SubTextDisplay,
        string TimestampDisplay,
        bool CanDismiss,
        bool IsDismissPending,
        bool IsDismissFailed,
        string? DismissStateText,
        NotificationDismissState DismissState,
        string PackageName = "",
        string ChannelKey = "other",
        string ChannelDisplay = "Other alerts",
        string ChannelBadgeGlyph = "A",
        int ChannelSortOrder = 100,
        bool IsOtherChannel = true,
        bool CanReply = false,
        string? ReplyActionLabel = null,
        bool IsReplyPending = false,
        bool IsReplyFailed = false,
        string? ReplyStatusText = null,
        bool IsExpanded = false,
        bool IsReplyComposerOpen = false,
        string ReplyDraftText = "",
        IReadOnlyList<SentNotificationReplyView>? SentReplies = null,
        Action<string, bool>? onExpandedChanged = null,
        Action<string, bool>? onReplyComposerChanged = null,
        Action<string, string>? onReplyDraftChanged = null)
    {
        this.Id = Id;
        this.DeviceId = DeviceId;
        this.NotificationKey = NotificationKey;
        this.DeviceName = DeviceName;
        this.AppName = AppName;
        this.TitleDisplay = TitleDisplay;
        this.TextDisplay = TextDisplay;
        this.SubTextDisplay = SubTextDisplay;
        this.TimestampDisplay = TimestampDisplay;
        this.CanDismiss = CanDismiss;
        this.IsDismissPending = IsDismissPending;
        this.IsDismissFailed = IsDismissFailed;
        this.DismissStateText = DismissStateText;
        this.DismissState = DismissState;
        this.PackageName = PackageName;
        this.ChannelKey = ChannelKey;
        this.ChannelDisplay = ChannelDisplay;
        this.ChannelBadgeGlyph = ChannelBadgeGlyph;
        this.ChannelSortOrder = ChannelSortOrder;
        this.IsOtherChannel = IsOtherChannel;
        this.CanReply = CanReply;
        this.ReplyActionLabel = ReplyActionLabel;
        this.IsReplyPending = IsReplyPending;
        this.IsReplyFailed = IsReplyFailed;
        this.ReplyStatusText = ReplyStatusText;
        this.SentReplies = SentReplies ?? [];
        _isExpanded = IsExpanded;
        _isReplyComposerOpen = IsReplyComposerOpen;
        _replyDraftText = ReplyDraftText ?? string.Empty;
        _onExpandedChanged = onExpandedChanged;
        _onReplyComposerChanged = onReplyComposerChanged;
        _onReplyDraftChanged = onReplyDraftChanged;
    }

    public string Id { get; }
    public string DeviceId { get; }
    public string NotificationKey { get; }
    public string DeviceName { get; }
    public string AppName { get; }
    public string TitleDisplay { get; }
    public string TextDisplay { get; }
    public string? SubTextDisplay { get; }
    public string TimestampDisplay { get; }
    public bool CanDismiss { get; }
    public bool IsDismissPending { get; }
    public bool IsDismissFailed { get; }
    public string? DismissStateText { get; }
    public NotificationDismissState DismissState { get; }
    public string PackageName { get; }
    public string ChannelKey { get; }
    public string ChannelDisplay { get; }
    public string ChannelBadgeGlyph { get; }
    public int ChannelSortOrder { get; }
    public bool IsOtherChannel { get; }
    public bool CanReply { get; }
    public string? ReplyActionLabel { get; }
    public bool IsReplyPending { get; }
    public bool IsReplyFailed { get; }
    public string? ReplyStatusText { get; }
    public IReadOnlyList<SentNotificationReplyView> SentReplies { get; }
    public bool HasSentReplies => SentReplies.Count > 0;
    public bool CannotReply => !CanReply;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                _onExpandedChanged?.Invoke(Id, value);
                OnPropertyChanged(nameof(VisibleBodyText));
                OnPropertyChanged(nameof(ExpandToggleLabel));
            }
        }
    }

    public bool IsReplyComposerOpen
    {
        get => _isReplyComposerOpen;
        set
        {
            if (SetProperty(ref _isReplyComposerOpen, value))
            {
                _onReplyComposerChanged?.Invoke(Id, value);
            }
        }
    }

    public string ReplyDraftText
    {
        get => _replyDraftText;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _replyDraftText, next))
            {
                _onReplyDraftChanged?.Invoke(Id, next);
                OnPropertyChanged(nameof(CanSendReply));
            }
        }
    }

    public bool CanClickDismiss => CanDismiss && !IsDismissPending;
    public bool CanClickMarkRead => !IsDismissPending;
    public bool CanClickReply => CanReply && !IsReplyPending && !IsDismissPending;
    public bool CanSendReply => CanClickReply && !string.IsNullOrWhiteSpace(_replyDraftText);
    public bool HasSubText => !string.IsNullOrWhiteSpace(SubTextDisplay);
    public bool HasReplyStatus => !string.IsNullOrWhiteSpace(ReplyStatusText);
    public bool HasLongText => ComputeHasLongText(TextDisplay);
    public string VisibleBodyText => (!HasLongText || _isExpanded) ? TextDisplay : BuildCollapsedPreview(TextDisplay);
    public string ListPreviewText => BuildListPreview(TextDisplay);
    public string ExpandToggleLabel => _isExpanded ? "Show less" : "Show more";
    public string ReplyButtonLabel => string.IsNullOrWhiteSpace(ReplyActionLabel) ? "Reply" : ReplyActionLabel!;
    public string AvatarGlyph => ResolveAvatarGlyph();
    public string ChannelTone => ResolveChannelTone();

    public string SenderBranchLabel => IsOtherChannel
        ? (string.IsNullOrWhiteSpace(AppName) ? "App" : AppName.Trim())
        : (string.IsNullOrWhiteSpace(TitleDisplay) ? AppName : TitleDisplay.Trim());

    private string ResolveAvatarGlyph()
    {
        if (!IsOtherChannel && !string.IsNullOrWhiteSpace(ChannelBadgeGlyph))
        {
            return ChannelBadgeGlyph;
        }
        var label = string.IsNullOrWhiteSpace(AppName) ? TitleDisplay : AppName;
        var clean = label?.Trim();
        return string.IsNullOrEmpty(clean) ? "A" : clean[..1].ToUpperInvariant();
    }

    private string ResolveChannelTone()
    {
        if (!IsOtherChannel)
        {
            return ChannelKey;
        }
        if (PackageName.Contains("gm", StringComparison.OrdinalIgnoreCase) ||
            PackageName.Contains("mail", StringComparison.OrdinalIgnoreCase) ||
            PackageName.Contains("outlook", StringComparison.OrdinalIgnoreCase) ||
            AppName.Contains("gmail", StringComparison.OrdinalIgnoreCase) ||
            AppName.Contains("mail", StringComparison.OrdinalIgnoreCase))
        {
            return "mail";
        }
        if (PackageName.StartsWith("com.android.systemui", StringComparison.OrdinalIgnoreCase) ||
            PackageName.Equals("android", StringComparison.OrdinalIgnoreCase) ||
            AppName.Contains("system", StringComparison.OrdinalIgnoreCase))
        {
            return "system";
        }
        return "other";
    }

    private static bool ComputeHasLongText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Length > 210) return true;
        var newlines = 0;
        foreach (var ch in text)
        {
            if (ch == '\n' && ++newlines >= 4) return true;
        }
        return false;
    }

    private static string BuildCollapsedPreview(string text)
    {
        var lines = text.Split('\n');
        var sb = new System.Text.StringBuilder();
        var maxLines = Math.Min(4, lines.Length);
        for (var i = 0; i < maxLines; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(lines[i]);
            if (sb.Length >= 210) break;
        }
        var slice = sb.ToString();
        if (slice.Length > 210)
        {
            var cutoff = slice.LastIndexOf(' ', 210);
            slice = (cutoff > 140 ? slice[..cutoff] : slice[..210]).TrimEnd();
        }
        else if (lines.Length > maxLines)
        {
            slice = slice.TrimEnd();
        }
        return slice + "…";
    }

    private static string BuildListPreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var compact = string.Join(" · ",
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0));
        if (compact.Length <= 150) return compact;
        var cutoff = compact.LastIndexOf(' ', 150);
        return (cutoff > 90 ? compact[..cutoff] : compact[..150]).TrimEnd() + "…";
    }
}

public sealed class MessageTreeNodeView : BaseViewModel
{
    private bool _isExpanded;
    private bool _isSelected;
    private readonly Action<string, bool>? _onExpandedChanged;

    public MessageTreeNodeView(
        string nodeId,
        string label,
        int depth,
        bool hasParent,
        bool isLastChild,
        int count,
        string? channelKey,
        string? leafKey,
        bool isExpanded,
        bool isSelected,
        Action<string, bool>? onExpandedChanged = null)
    {
        NodeId = nodeId;
        Label = label;
        Depth = depth;
        HasParent = hasParent;
        IsLastChild = isLastChild;
        Count = count;
        ChannelKey = channelKey;
        LeafKey = leafKey;
        _isExpanded = isExpanded;
        _isSelected = isSelected;
        _onExpandedChanged = onExpandedChanged;
    }

    public string NodeId { get; }
    public string Label { get; }
    public int Depth { get; }
    public bool HasParent { get; }
    public bool IsLastChild { get; }
    public bool ShowParentContinuation => HasParent && !IsLastChild;
    public bool IsRoot => Depth == 0;
    public int Count { get; }
    public string CountDisplay => Count.ToString();
    public string? ChannelKey { get; }
    public string? LeafKey { get; }
    public ObservableCollection<MessageTreeNodeView> Children { get; } = [];
    public bool HasChildren => Children.Count > 0;
    public bool IsLeaf => Children.Count == 0;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                _onExpandedChanged?.Invoke(NodeId, value);
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class NotificationAppGroupView : BaseViewModel
{
    private bool _isExpanded = true;

    public NotificationAppGroupView(
        string groupKey,
        string deviceId,
        string deviceName,
        string appName,
        IReadOnlyList<NotificationItemView> items)
    {
        GroupKey = groupKey;
        DeviceId = deviceId;
        DeviceName = deviceName;
        AppName = appName;
        AppInitial = string.IsNullOrWhiteSpace(appName) ? "N" : appName.Trim()[..1].ToUpperInvariant();
        Items = items;
    }

    public string GroupKey { get; }
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string AppName { get; }
    public string AppInitial { get; }
    public IReadOnlyList<NotificationItemView> Items { get; }
    public int Count => Items.Count;
    public string CountLabel => Items.Count == 1 ? "1 notification" : $"{Items.Count} notifications";
    public bool IsMultiple => Items.Count > 1;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }
}

public enum SettingsCategory
{
    Appearance,
    General,
    Devices,
    Notifications,
    FilesAndSync,
    StorageAndPrivacy,
    AboutNexus
}

public sealed record SettingsSearchItem(
    string Title,
    string Description,
    SettingsCategory Category,
    string CategoryLabel,
    string Keywords,
    bool ExpandTroubleshooting = false);

public enum FilesTab
{
    Transfers,
    PhoneStorage,
    Gallery,
    FolderSync
}

public enum WorkspaceSection
{
    Continuity,
    SharedWorkspace,
    CrossDeviceSearch,
    Automation,
    DeviceHealth
}

public enum CallsTab
{
    Recents,
    Contacts
}

public sealed class PhoneStorageItemView : BaseViewModel
{
    private bool _isSelected;

    public PhoneStorageItemView(
        string name,
        string path,
        bool isDirectory,
        long sizeBytes,
        string sizeDisplay,
        string modifiedDisplay,
        string typeDisplay)
    {
        Name = name;
        Path = path;
        IsDirectory = isDirectory;
        SizeBytes = sizeBytes;
        SizeDisplay = sizeDisplay;
        ModifiedDisplay = modifiedDisplay;
        TypeDisplay = typeDisplay;
    }

    public string Name { get; }
    public string Path { get; }
    public bool IsDirectory { get; }
    public bool IsFile => !IsDirectory;
    public long SizeBytes { get; }
    public string SizeDisplay { get; }
    public string ModifiedDisplay { get; }
    public string TypeDisplay { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed record PhoneStorageBreadcrumbView(string Label, string Path);

public sealed class PhoneGalleryItemView : BaseViewModel
{
    private bool _isSelected;
    private BitmapImage? _thumbnail;
    private byte[]? _thumbnailBytes;
    private int _thumbnailVersion;
    private int _decodingVersion = -1;
    private bool _isInViewport;

    public PhoneGalleryItemView(PhoneGalleryMediaSnapshot snapshot)
    {
        var media = snapshot.Media;
        ItemId = media.ItemId;
        DisplayName = media.DisplayName;
        MediaType = media.MediaType;
        IsVideo = media.MediaType == "video";
        VideoMime = media.MimeType ?? "video/mp4";
    }

    public string ItemId { get; }
    public string DisplayName { get; }
    public string MediaType { get; }
    public bool IsVideo { get; }
    public string VideoMime { get; }
    public bool InViewport => _isInViewport;
    public bool HasThumbnailBytes => _thumbnailBytes is { Length: > 0 };
    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        private set => SetProperty(ref _thumbnail, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value)) SelectionChanged?.Invoke();
        }
    }

    public event Action? SelectionChanged;

    public void UpdateThumbnail(byte[]? bytes, IUiDispatcher dispatcher)
    {
        if (ReferenceEquals(_thumbnailBytes, bytes) ||
            (_thumbnailBytes is not null && bytes is not null && _thumbnailBytes.AsSpan().SequenceEqual(bytes)))
        {
            if (bytes is not null && _isInViewport && Thumbnail is null)
            {
                StartThumbnailDecode(bytes, dispatcher);
            }
            return;
        }

        _thumbnailBytes = bytes;
        _thumbnailVersion++;
        Thumbnail = null;
        if (bytes is not null && _isInViewport)
        {
            StartThumbnailDecode(bytes, dispatcher);
        }
    }

    public void MarkThumbnailVisible(IUiDispatcher dispatcher)
    {
        _isInViewport = true;
        if (_thumbnailBytes is not null && Thumbnail is null)
        {
            StartThumbnailDecode(_thumbnailBytes, dispatcher);
        }
    }

    public void ReleaseThumbnail()
    {
        _isInViewport = false;
        _thumbnailVersion++;
        _thumbnailBytes = null;
        Thumbnail = null;
    }

    private static bool ValidJpegDimensions(ReadOnlySpan<byte> data, int limit)
    {
        if (data.Length < 4 || data[0] != 255 || data[1] != 216) return false;
        for (var offset = 2; offset + 9 < data.Length;)
        {
            if (data[offset++] != 255) return false;
            while (offset < data.Length && data[offset] == 255) offset++;
            if (offset + 8 >= data.Length) return false;
            var marker = data[offset++];
            var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
            if (length < 2 || offset + length > data.Length) return false;
            if (marker is 0xc0 or 0xc2)
            {
                var height = data[offset + 3] * 256 + data[offset + 4];
                var width = data[offset + 5] * 256 + data[offset + 6];
                return length >= 8 && width > 0 && height > 0 && Math.Max(width, height) <= limit;
            }
            // Huffman and arithmetic coding tables can precede the frame header.
            if (marker is >= 0xc0 and <= 0xcf && marker is not (0xc4 or 0xcc) || marker == 0xda) return false;
            offset += length;
        }
        return false;
    }

    private void StartThumbnailDecode(byte[] bytes, IUiDispatcher dispatcher)
    {
        if (_decodingVersion == _thumbnailVersion) return;
        _decodingVersion = _thumbnailVersion;
        _ = DecodeThumbnailAsync(bytes, _thumbnailVersion, dispatcher);
    }

    private async Task DecodeThumbnailAsync(
        byte[] bytes,
        int version,
        IUiDispatcher dispatcher)
    {
        var image = await Task.Run(() => DecodeThumbnail(bytes)).ConfigureAwait(false);
        if (image is null) return;
        dispatcher.Invoke(() =>
        {
            if (version == _thumbnailVersion && ReferenceEquals(_thumbnailBytes, bytes))
            {
                Thumbnail = image;
            }
        });
    }

    internal static BitmapImage? DecodeThumbnail(byte[]? bytes, int maxEdge = 512)
    {
        if (bytes is null || !ValidJpegDimensions(bytes, maxEdge)) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (IOException)
        {
            return null;
        }
        catch (System.IO.FileFormatException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

public sealed class PhoneGalleryRowView : BaseViewModel
{
    private double _cardWidth;

    public PhoneGalleryRowView(IReadOnlyList<PhoneGalleryItemView> items, double cardWidth)
    {
        Items = items;
        _cardWidth = cardWidth;
    }

    public IReadOnlyList<PhoneGalleryItemView> Items { get; }
    public double CardWidth
    {
        get => _cardWidth;
        set
        {
            if (SetProperty(ref _cardWidth, value))
            {
                OnPropertyChanged(nameof(ThumbnailHeight));
            }
        }
    }

    public double ThumbnailHeight => CardWidth * 0.66;
}

public sealed record DeviceViewItem(
    string DeviceId,
    string DeviceName,
    string DeviceKind,
    string ConnectionStatus, // "Authenticated (Online)", "Trusted (Offline)", "Revoked"
    bool IsAuthenticatedOnline,
    bool IsRevoked,
    string LastSeenDisplay,
    string? TelemetrySummary = null)
{
    public string FriendlyStatus => IsRevoked ? "Removed" : (IsAuthenticatedOnline ? "Connected" : "Offline");
    public string DeviceCardSubtitle => string.IsNullOrWhiteSpace(TelemetrySummary)
        ? $"{DeviceKind} · Last connected: {LastSeenDisplay}"
        : $"{DeviceKind} · {TelemetrySummary} · Last connected: {LastSeenDisplay}";
}

public sealed record SelectedFileItem(
    string FullPath,
    string FileName,
    long SizeBytes,
    string SizeDisplay);

public sealed record TransferHistoryViewItem(
    string TransferId,
    string FileName,
    string SizeDisplay,
    string DirectionLabel,
    string PeerDeviceName,
    string TimestampDisplay,
    string FinalStatusLabel,
    bool CanOpenFile,
    bool CanOpenFolder,
    bool CanRetry,
    string? SavedFilePath,
    string? ErrorMessage,
    string RelativeTimestamp = "",
    string FileGlyph = "\uE7C3")
{
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
}

public sealed record FileTransferViewItem(
    string TransferId,
    string FileName,
    string FileTypeLabel,
    string PeerDeviceName,
    string DirectionLabel,
    double ProgressPercent,
    string ProgressText,
    string SpeedAndEtaText,
    FileTransferState State,
    string StateLabel,
    string QueuePositionLabel,
    bool IsIncomingOffer,
    bool IsQueued,
    bool IsActive,
    bool CanPause,
    bool CanResume,
    bool CanRetry,
    bool IsCompleted,
    string? BatchId,
    string? FinalFilePath,
    string? ErrorMessage)
{
    public bool CanOpenFile => IsCompleted && !string.IsNullOrEmpty(FinalFilePath);
    public bool HasSpeedAndEta => !string.IsNullOrWhiteSpace(SpeedAndEtaText);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool CanCancel => IsActive || State is FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering;
    public bool IsWarningState => State is FileTransferState.Paused or FileTransferState.Disconnected or FileTransferState.Interrupted or FileTransferState.Recovering;
    public bool IsErrorState => State is FileTransferState.Failed or FileTransferState.Rejected;
}

public sealed partial class MainViewModel : BaseViewModel, IAsyncDisposable
{
    public const int MaxDiagnosticLogs = 250;

    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<string, bool> _confirmRevoke;
    private readonly Func<string, BitmapImage?> _qrRenderer;
    private readonly DesktopSettingsStore _settingsStore;
    private readonly IStartupRegistrationService? _startupService;
    private readonly ThemeManager? _themeManager;
    private readonly FeatureCapabilityRegistry _capabilityRegistry = new();
    private readonly VirtualCameraService _virtualCameraService;
    private VirtualCameraSnapshot _virtualCameraSnapshot;
    private Nexus.Runtime.Webcam.WebcamStatusSnapshot _webcamStatus = new(
        Nexus.Runtime.Webcam.WebcamSessionState.Standby, null, null, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);
    private WebcamRemoteState _webcamRemoteState = new();
    private ToolsWorkspaceKind _activeToolsWorkspace = ToolsWorkspaceKind.None;
    private ScreenMirrorStatusSnapshot _screenMirrorStatus = new(ScreenMirrorState.Standby, null, null, 0, 0, 0, 0, "Ready");
    private bool _isScreenMirrorAudioMuted;
    private WriteableBitmap? _screenMirrorPreviewBitmap;
    private int _screenMirrorPreviewPending;
    private byte[]? _screenMirrorPreviewCopy;
    private int _screenMirrorPreviewW;
    private int _screenMirrorPreviewH;
    private bool _hasScreenMirrorFrame;
    private PcDisplayStatusSnapshot _pcDisplayStatus = new(false, null, null, 0, 0, 0, false, [], "Standby");
    private PcDisplayMonitorDescriptor? _selectedPcDisplayMonitor;
    private bool _hasWebcamPreviewFrame;
    private System.Windows.Media.Imaging.WriteableBitmap? _webcamPreviewBitmap;
    private int _webcamPreviewPending;
    private byte[]? _webcamPreviewCopy;
    private int _webcamPreviewW;
    private int _webcamPreviewH;
    private bool _webcamAutoOrientation = true;
    private bool _webcamFillFrameMode = true;
    private int _webcamManualRotationOffset;
    private bool _webcamMirrorLocalPreview = true;
    private bool _webcamMirrorOutput;
    private readonly Dictionary<ulong, string> _webcamGenerationFacing = new();
    private ulong _webcamPreviewGeneration;
    private string _webcamActivePreviewFacing = "back";
    private double _webcamZoomValue = 1.0;
    private DateTimeOffset _lastZoomSentUtc = DateTimeOffset.MinValue;
    private string _virtualCameraNotice = string.Empty;
    private readonly Action? _requestExit;
    private readonly System.Threading.Timer _countdownTimer;
    private DesktopSettings _desktopSettings;
    private string? _startupStatusText;
    private string? _settingsNotice;
    private bool _isCloseToTrayPromptVisible;
    private bool _dontShowCloseToTrayPromptAgain;
    private Action? _hideToTrayAction;

    private NavSection _selectedSection = NavSection.Home;
    private SettingsCategory _selectedSettingsCategory = SettingsCategory.Appearance;
    private string _settingsSearchQuery = string.Empty;
    private bool _isTroubleshootingExpanded;
    private bool _isDevicePreferencesExpanded = true;
    private FilesTab _selectedFilesTab = FilesTab.Transfers;
    private WorkspaceSection _selectedWorkspaceSection = WorkspaceSection.Continuity;
    private CallsTab _selectedCallsTab = CallsTab.Recents;
    private string _dialPadInput = string.Empty;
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
    private int _trustedCount;
    private int _authenticatedCount;

    private DeviceViewItem? _selectedDevice;
    private bool _suppressNullSelectedDevice;
    private string _lastPingStatus = "No ping sent yet";

    private bool _isPairingVisible;
    private BitmapImage? _pairingQrImage;
    private string _activePairingId = string.Empty;
    private DateTimeOffset? _pairingExpiresAtUtc;
    private string _pairingCountdownText = string.Empty;
    private string _pairingStatusText = string.Empty;
    private PendingApprovalRequest? _pendingApproval;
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
        _confirmRevoke = confirmRevoke ?? (_ => true);
        _qrRenderer = qrRenderer ?? (json => QrBitmapRenderer.RenderInMemory(json));
        _settingsStore = settingsStore ?? new DesktopSettingsStore(controller.CurrentStatus.DataDir);
        _startupService = startupService;
        _themeManager = themeManager;
        _virtualCameraService = virtualCameraService ?? new VirtualCameraService();
        _requestExit = requestExit;

        var (loadedSettings, settingsWarning) = _settingsStore.Load();
        _desktopSettings = loadedSettings;
        _settingsNotice = settingsWarning;

        StartHostCommand = new AsyncRelayCommand(StartHostAsync, () => !_isTransitioning && _lifecycleState is HostLifecycleState.Stopped or HostLifecycleState.BindFailed);
        StopHostCommand = new AsyncRelayCommand(StopHostAsync, () => !_isTransitioning && _lifecycleState is not HostLifecycleState.Stopped);
        StartPairingCommand = new RelayCommand(StartPairing, () => _lifecycleState == HostLifecycleState.Running);
        CancelPairingCommand = new RelayCommand(CancelPairing, () => _isPairingVisible);
        ApprovePairingCommand = new RelayCommand(ApprovePendingPairing, () => _pendingApproval is not null);
        RejectPairingCommand = new RelayCommand(RejectPendingPairing, () => _pendingApproval is not null);
        DisconnectDeviceCommand = new AsyncRelayCommand(DisconnectSelectedDeviceAsync, () => !_isTransitioning && _selectedDevice is { IsAuthenticatedOnline: true });
        RevokeDeviceCommand = new RelayCommand<DeviceViewItem>(RevokeDevice, d => d is not null && !d.IsRevoked);
        SendPingCommand = new RelayCommand(SendPing, () => _selectedDevice is { IsAuthenticatedOnline: true });
        RefreshDeviceTelemetryCommand = new RelayCommand(RefreshDeviceTelemetry, CanRefreshDeviceTelemetry);
        MediaPreviousCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.Previous), () => CanMediaPrevious);
        MediaPlayPauseCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.TogglePlayPause), () => CanMediaPlayPause);
        MediaNextCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.Next), () => CanMediaNext);
        MediaStopCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.Stop), () => CanMediaStop);
        MediaSeekBackwardCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.SeekBackward, deltaMs: MediaControlsProtocolBounds.DefaultSeekDeltaMs), () => CanMediaSeekBackward);
        MediaSeekForwardCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.SeekForward, deltaMs: MediaControlsProtocolBounds.DefaultSeekDeltaMs), () => CanMediaSeekForward);
        SelectMediaSessionCommand = new RelayCommand<string>(SelectMediaSession);
        EnableMediaControlsCommand = new RelayCommand(EnableMediaControlsQuick, () => CanOfferQuickEnableMedia);
        RefreshMediaCommand = new RelayCommand(RefreshMediaState, () => _selectedDevice is { IsAuthenticatedOnline: true } && MediaControlForSelectedDevice && !IsMediaDisplayPausedLocally);
        EnablePhoneControlsCommand = new RelayCommand(EnableDeviceControlsQuick, () => CanOfferQuickEnableDeviceControls);
        RefreshPhoneControlsCommand = new RelayCommand(RefreshPhoneControlsState, () => CanRefreshPhoneControls);
        TogglePhoneAudioRouteCommand = new RelayCommand(() => DispatchDeviceControlCommand(DeviceControlTargets.AudioRoute, DeviceControlActions.Toggle), () => CanTogglePhoneAudioRoute);
        TogglePhoneDndCommand = new RelayCommand(() => DispatchDeviceControlCommand(DeviceControlTargets.Dnd, DeviceControlActions.Toggle), () => CanOperatePhoneControls);
        TogglePhoneTorchCommand = new RelayCommand(() => DispatchDeviceControlCommand(DeviceControlTargets.Torch, DeviceControlActions.Toggle), () => CanTogglePhoneTorch);
        CyclePhoneRingModeCommand = new RelayCommand(() => DispatchDeviceControlCommand(DeviceControlTargets.RingMode, DeviceControlActions.CycleRing), () => CanOperatePhoneControls);
        SetPhoneRingModeCommand = new RelayCommand<string>(mode =>
        {
            if (!string.IsNullOrWhiteSpace(mode))
                DispatchDeviceControlCommand(DeviceControlTargets.RingMode, DeviceControlActions.SetMode, modeValue: mode);
        }, mode => CanOperatePhoneControls);
        TogglePhoneAsSpeakerCommand = new RelayCommand(() => ToggleAudioBridgeMode(AudioBridgeProtocolConstants.ModePcToPhone), () => CanToggleAudioBridge);
        TogglePhoneSoundOnPcCommand = new RelayCommand(() => ToggleAudioBridgeMode(AudioBridgeProtocolConstants.ModePhoneToPc), () => CanToggleAudioBridge);
        TogglePhoneMicOnPcCommand = new RelayCommand(() => ToggleAudioBridgeMode(AudioBridgeProtocolConstants.ModeMicToPc), () => CanToggleAudioBridge);
        StopAudioBridgeCommand = new RelayCommand(() => _controller.StopAudioBridgeSession(), () => AudioBridgeActive);
        StopPcRingCommand = new RelayCommand(() => _controller.StopPcRing(), () => PcIsRinging);
        DismissFindPcAlertCommand = new RelayCommand(() => _controller.DismissFindPcAlert(), () => HasFindPcBanner);
        SendClipboardCommand = new RelayCommand(SendCurrentClipboard, () => _selectedDevice is { IsAuthenticatedOnline: true });
        CopyReceivedClipboardCommand = new RelayCommand(CopyReceivedClipboard, () => HasPendingReceivedClipboard);
        ToggleClipboardPauseCommand = new RelayCommand(() => IsClipboardSyncPaused = !IsClipboardSyncPaused);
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
        DismissAllNotificationsCommand = new RelayCommand(DismissAllNotifications, () => _selectedDevice is not null && Notifications.Any(n => n.DeviceId == _selectedDevice.DeviceId && n.CanDismiss && !n.IsDismissPending));
        ClearNotificationFeedCommand = new RelayCommand(ClearNotificationFeed, () => Notifications.Count > 0);
        RefreshNotificationsSnapshotCommand = new RelayCommand(RefreshNotificationsSnapshot, () => _selectedDevice is { IsAuthenticatedOnline: true } && NotificationMirrorForSelectedDevice && !IsNotificationsPaused);
        ClearNotificationSearchCommand = new RelayCommand(() => NotificationSearchQuery = string.Empty, () => !string.IsNullOrEmpty(_notificationSearchQuery));
        CopyHistoryEntryCommand = new RelayCommand<ClipboardHistoryEntry>(CopyHistoryEntry);
        DeleteHistoryEntryCommand = new RelayCommand<ClipboardHistoryEntry>(DeleteHistoryEntry);
        ClearClipboardHistoryCommand = new RelayCommand(ClearClipboardHistory);
        RunHistoryContextActionCommand = new RelayCommand<ClipboardHistoryEntry>(RunHistoryContextAction);
        PickFileToSendCommand = new RelayCommand(PickFileToSend);
        PickFolderToSendCommand = new RelayCommand(PickFolderToSend);
        PhoneStorageBackCommand = new RelayCommand(NavigatePhoneStorageBack, () => CanPhoneStorageBack);
        PhoneStorageForwardCommand = new RelayCommand(NavigatePhoneStorageForward, () => CanPhoneStorageForward);
        PhoneStorageUpCommand = new RelayCommand(NavigatePhoneStorageUp, () => CanPhoneStorageUp);
        PhoneStorageRefreshCommand = new RelayCommand(RefreshPhoneStorage, () => _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneStorageCheckAccessCommand = new RelayCommand(CheckPhoneStorageAccess, () => _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneStorageNavigateBreadcrumbCommand = new RelayCommand<string>(path => NavigatePhoneStorageTo(path ?? string.Empty));
        PhoneStorageOpenItemCommand = new RelayCommand<PhoneStorageItemView>(OpenPhoneStorageItem);
        PhoneStorageDownloadSelectedCommand = new RelayCommand(DownloadSelectedPhoneStorageItems, () => HasPhoneStorageSelection && _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneStorageCopySelectedCommand = new RelayCommand(CopySelectedPhoneStorageItems, () => HasPhoneStorageSelection && _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneStorageClearSearchCommand = new RelayCommand(() => PhoneStorageSearchQuery = string.Empty, () => !string.IsNullOrEmpty(_phoneStorageSearchQuery));
        PickFolderSyncLocalPathCommand = new RelayCommand(PickFolderSyncLocalPath);
        UseCurrentPhoneFolderForSyncCommand = new RelayCommand(UseCurrentPhoneFolderForSync);
        AddFolderSyncPairCommand = new RelayCommand(AddFolderSyncPair);
        SyncFolderPairNowCommand = new RelayCommand<string>(id => _ = SyncFolderPairByIdAsync(id));
        SyncAllFolderPairsCommand = new RelayCommand(() => _ = SyncAllFolderPairsAsync(), () => FolderSyncPairs.Count > 0);
        RemoveFolderSyncPairCommand = new RelayCommand<string>(RemoveFolderSyncPair);
        OpenFolderSyncLocalPathCommand = new RelayCommand<string>(OpenFolderSyncLocalPath);
        ToggleFolderSyncAutoCommand = new RelayCommand<string>(ToggleFolderSyncAuto);
        PhoneGalleryRefreshCommand = new RelayCommand(RefreshPhoneGallery, () => _selectedDevice is { IsAuthenticatedOnline: true } && _phoneGallerySnapshot.IsSupported);
        PhoneGalleryCheckAccessCommand = new RelayCommand(CheckPhoneGalleryAccess, () => _selectedDevice is { IsAuthenticatedOnline: true } && _phoneGallerySnapshot.IsSupported);
        PhoneGalleryLoadMoreCommand = new RelayCommand(LoadMorePhoneGallery, () => _selectedDevice is { IsAuthenticatedOnline: true } && _phoneGallerySnapshot.HasMore && !_phoneGallerySnapshot.IsLoading);
        PhoneGallerySelectCollectionCommand = new RelayCommand<string>(SelectPhoneGalleryCollection);
        PhoneGalleryClearSelectionCommand = new RelayCommand(ClearPhoneGallerySelection, () => HasPhoneGallerySelection);
        PhoneGalleryDownloadSelectedCommand = new RelayCommand(DownloadSelectedPhoneGalleryMedia, () => HasPhoneGallerySelection && _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryShareSelectedCommand = new RelayCommand(ShareSelectedPhoneGalleryMedia, () => HasPhoneGallerySelection && _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryOpenViewerCommand = new RelayCommand<PhoneGalleryItemView>(OpenPhoneGalleryViewer, item => item is not null && _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryRequestThumbnailCommand = new RelayCommand<PhoneGalleryItemView>(RequestPhoneGalleryThumbnail, item => item is not null && _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryPreviousViewerItemCommand = new RelayCommand(() => MovePhoneGalleryViewer(-1), () => CanMovePhoneGalleryViewer(-1));
        PhoneGalleryNextViewerItemCommand = new RelayCommand(() => MovePhoneGalleryViewer(1), () => CanMovePhoneGalleryViewer(1));
        PhoneGalleryViewerDownloadCommand = new RelayCommand(DownloadPhoneGalleryViewerItem, () => _phoneGalleryViewerItemId is not null && _selectedDevice is { IsAuthenticatedOnline: true });
        PhoneGalleryZoomInCommand = new RelayCommand(() => SetPhoneGalleryViewerZoom(_phoneGalleryViewerZoom + 0.25), () => _phoneGalleryViewerZoom < 4);
        PhoneGalleryZoomOutCommand = new RelayCommand(() => SetPhoneGalleryViewerZoom(_phoneGalleryViewerZoom - 0.25), () => _phoneGalleryViewerZoom > 0.5);
        PhoneGalleryResetZoomCommand = new RelayCommand(() => SetPhoneGalleryViewerZoom(1), () => Math.Abs(_phoneGalleryViewerZoom - 1) > 0.001);
        PhoneGalleryCloseViewerCommand = new RelayCommand(ClosePhoneGalleryPreview, () => _phoneGalleryViewerOpen || IsPhoneGalleryPreviewOpen);
        SendSelectedFileCommand = new RelayCommand(SendSelectedFile, () => _selectedDevice is { IsAuthenticatedOnline: true } && (SelectedFilesToSend.Count > 0 || !string.IsNullOrWhiteSpace(_selectedFileToSendPath)));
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
        ExitNexusCommand = new RelayCommand(() => _requestExit?.Invoke());
        ConfirmCloseToTrayPromptCommand = new RelayCommand(ConfirmCloseToTrayPrompt);
        DismissCloseToTrayPromptCommand = new RelayCommand(() => IsCloseToTrayPromptVisible = false);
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
        SelectMessageTreeNodeCommand = new RelayCommand<string>(SelectMessageTreeNode);
        ToggleMessageTreeExpandCommand = new RelayCommand<string>(ToggleMessageTreeExpand);
        OpenCallsCommand = new RelayCommand(() => SelectedSection = NavSection.Calls);
        OpenToolsCommand = new RelayCommand(() => SelectedSection = NavSection.Tools);
        OpenWorkspaceCommand = new RelayCommand(() => SelectedSection = NavSection.Workspace);
        SendContinuityTextCommand = new RelayCommand(SendContinuityText);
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
        AddSharedWorkspaceItemCommand = new RelayCommand(AddSharedWorkspaceItem);
        CopySharedWorkspaceItemCommand = new RelayCommand<string>(CopySharedWorkspaceItem);
        OpenSharedWorkspaceItemCommand = new RelayCommand<string>(OpenSharedWorkspaceItem);
        SendSharedWorkspaceItemToPhoneCommand = new RelayCommand<string>(SendSharedWorkspaceItemToPhone);
        DeleteSharedWorkspaceItemCommand = new RelayCommand<string>(DeleteSharedWorkspaceItem);
        SelectCrossDeviceSearchFilterCommand = new RelayCommand<string>(SelectCrossDeviceSearchFilter);
        ClearCrossDeviceSearchCommand = new RelayCommand(() => CrossDeviceSearchQuery = string.Empty);
        OpenCrossDeviceSearchResultCommand = new RelayCommand<CrossDeviceSearchResultView>(OpenCrossDeviceSearchResult);
        AddAutomationRuleCommand = new RelayCommand(AddAutomationRule);
        ToggleAutomationRuleCommand = new RelayCommand<string>(ToggleAutomationRule);
        RunAutomationRuleNowCommand = new RelayCommand<string>(RunAutomationRuleNow);
        RemoveAutomationRuleCommand = new RelayCommand<string>(RemoveAutomationRule);
        OpenPhoneControlsCommand = new RelayCommand(OpenPhoneControls);
        TriggerFindPhoneCommand = new RelayCommand(TriggerFindPhone, () => CanTriggerFindPhone);
        DialDigitCommand = new RelayCommand<string>(d => { if (!string.IsNullOrEmpty(d)) DialPadInput += d; });
        AppendPlusCommand = new RelayCommand(() => { DialPadInput += "+"; });
        DialBackspaceCommand = new RelayCommand(() => { if (DialPadInput.Length > 0) DialPadInput = DialPadInput[..^1]; }, () => HasDialPadInput);
        ClearDialPadCommand = new RelayCommand(() => DialPadInput = string.Empty, () => HasDialPadInput);
        DialNumberCommand = new RelayCommand(() => DialPhoneNumberInternal(DialPadInput), () => CanDialNow);
        TextNumberCommand = new RelayCommand(() => OpenSmsForNumberInternal(DialPadInput, SelectedCallWithProvider), () => CanDialNow);
        DialEntryCommand = new RelayCommand<string>(num =>
        {
            if (string.IsNullOrWhiteSpace(num)) return;
            DialPadInput = num;
            DialPhoneNumberInternal(num);
        });
        TextEntryCommand = new RelayCommand<string>(num =>
        {
            if (string.IsNullOrWhiteSpace(num)) return;
            OpenSmsForNumberInternal(num, CallsProviders.Sim);
        });
        SelectCallWithOptionCommand = new RelayCommand<CallProviderOption>(SelectCallWithOption);
        SelectCallNumberCommand = new RelayCommand<string>(num =>
        {
            if (!string.IsNullOrWhiteSpace(num)) DialPadInput = num;
        });
        AnswerCallCommand = new AsyncRelayCommand(AnswerLiveCallAsync, () => CanAnswerLiveCall);
        SwitchCallAudioCommand = new RelayCommand(() =>
        {
            if (CanSwitchCallAudio && _selectedDevice is { IsAuthenticatedOnline: true } dev)
                _controller.RequestCallAudio(dev.DeviceId, _callsAudioState!.CanRequestPhoneAudio
                    ? Nexus.Runtime.Calls.CallAudioTarget.Phone : Nexus.Runtime.Calls.CallAudioTarget.Pc);
        });
        EndCallCommand = new RelayCommand(EndLiveCall, () => CanEndLiveCall);
        ToggleCallMuteCommand = new RelayCommand(ToggleCallMute, () => CanMuteCallMicrophone);
        RefreshCallsCommand = new RelayCommand(RefreshCalls, () => CanOperateCalls);
        ClearCallsSearchCommand = new RelayCommand(() => CallsSearchQuery = string.Empty, () => HasCallsSearchQuery);
        OpenBluetoothSettingsCommand = new RelayCommand(OpenWindowsBluetoothSettings);
        OpenPhoneLinkCommand = new RelayCommand(OpenWindowsPhoneLink);
        PairPhoneCommand = new AsyncRelayCommand(PairPhoneAsync);
        QuickSendFilesHomeCommand = new RelayCommand(QuickSendFilesHome, () => _selectedDevice is { IsAuthenticatedOnline: true });
        DismissHomeFeedbackCommand = new RelayCommand(() => { HomeFeedbackMessage = null; HomeFeedbackIsError = false; });
        PairFromSelectorCommand = new RelayCommand(() => _ = PairPhoneAsync());
        SelectSettingsSearchItemCommand = new RelayCommand<SettingsSearchItem>(SelectSettingsSearchItem);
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
        _virtualCameraSnapshot = _virtualCameraService.CurrentSnapshot;
        _webcamStatus = _controller.GetWebcamStatus();
        _webcamRemoteState = _controller.GetWebcamRemoteState();
        _controller.WebcamStatusChanged += snap => _dispatcher.Invoke(() => ApplyWebcamStatus(snap));
        _controller.WebcamRemoteStateChanged += rs => _dispatcher.Invoke(() => ApplyWebcamRemoteState(rs));
        _controller.WebcamPreviewCleared += () => _dispatcher.Invoke(ClearWebcamPreview);
        _controller.WebcamPreviewFrameReady += OnWebcamPreviewFrameReady;
        _controller.WebcamPhoneSessionStarted += devName => _dispatcher.Invoke(() =>
        {
            VirtualCameraNotice = $"Wireless webcam is active: {devName} is streaming its camera to this PC.";
        });
        OpenWebcamWorkspaceCommand = new RelayCommand(() =>
        {
            SelectedSection = NavSection.Tools;
            _activeToolsWorkspace = ToolsWorkspaceKind.Webcam;
            RaiseWebcamNavigationChanged();
            ApplyVirtualCameraSnapshot(_virtualCameraService.RefreshStatus(), string.Empty);
            ApplyWebcamStatus(_controller.GetWebcamStatus());
            ApplyWebcamRemoteState(_controller.GetWebcamRemoteState());
        });
        CloseWebcamWorkspaceCommand = new RelayCommand(() =>
        {
            _activeToolsWorkspace = ToolsWorkspaceKind.None;
            SetWebcamPreviewActive(false);
            RaiseWebcamNavigationChanged();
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
        OpenScreenMirrorWorkspaceCommand = new RelayCommand(() =>
        {
            SelectedSection = NavSection.Tools;
            _activeToolsWorkspace = ToolsWorkspaceKind.ScreenMirror;
            RaiseWebcamNavigationChanged();
            ApplyScreenMirrorStatus(_controller.GetScreenMirrorStatus());
        });
        StartScreenMirrorCommand = new RelayCommand(() =>
        {
            var dev = _selectedDevice?.IsAuthenticatedOnline == true
                ? _selectedDevice
                : Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
            if (dev is null)
            {
                ShowHomeFeedback("Connect your Android phone first to mirror its screen.", isError: true);
                return;
            }
            _controller.RequestStartScreenMirror(dev.DeviceId);
        });
        StopScreenMirrorCommand = new RelayCommand(() => _controller.StopScreenMirrorSession("Stopped from Nexus Desktop."));
        ToggleScreenMirrorMuteCommand = new RelayCommand(() =>
        {
            var nextMuted = !_isScreenMirrorAudioMuted;
            _isScreenMirrorAudioMuted = nextMuted;
            _screenMirrorStatus = _screenMirrorStatus with { IsAudioMuted = nextMuted };
            _controller.SetScreenMirrorAudioMuted(nextMuted);
            OnPropertyChanged(nameof(IsScreenMirrorAudioMuted));
            OnPropertyChanged(nameof(ScreenMirrorAudioButtonText));
            OnPropertyChanged(nameof(ScreenMirrorAudioStatusText));
        });
        OpenScreenMirrorFullscreenCommand = new RelayCommand(() =>
        {
            if (HasScreenMirrorFrame)
            {
                var win = new Nexus.Desktop.Views.ScreenMirrorFullscreenWindow(this)
                {
                    Owner = System.Windows.Application.Current?.MainWindow
                };
                win.Show();
            }
        });
        OpenPcDisplayWorkspaceCommand = new RelayCommand(() =>
        {
            SelectedSection = NavSection.Tools;
            _activeToolsWorkspace = ToolsWorkspaceKind.PcDisplay;
            RaiseWebcamNavigationChanged();
            ApplyPcDisplayStatus(_controller.GetPcDisplayStatus());
        });
        StartPcDisplayCastCommand = new RelayCommand(() =>
        {
            var dev = _selectedDevice?.IsAuthenticatedOnline == true
                ? _selectedDevice
                : Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
            if (dev is null)
            {
                ShowHomeFeedback("Connect your Android phone first to cast a PC display.", isError: true);
                return;
            }
            var (started, msg) = _controller.StartPcDisplayCast(dev.DeviceId, _selectedPcDisplayMonitor?.DisplayId);
            ShowHomeFeedback(msg, isError: !started);
            ApplyPcDisplayStatus(_controller.GetPcDisplayStatus());
        });
        StopPcDisplayCastCommand = new RelayCommand(() =>
        {
            _controller.StopPcDisplayCast("Stopped from Nexus Desktop.");
            ApplyPcDisplayStatus(_controller.GetPcDisplayStatus());
        });
        OpenPcRemoteWorkspaceCommand = new RelayCommand(() =>
        {
            SelectedSection = NavSection.Tools;
            _activeToolsWorkspace = ToolsWorkspaceKind.PcRemote;
            RaiseWebcamNavigationChanged();
            RefreshPcRemotePresentation();
        });
        SetCrossControlEdgeCommand = new RelayCommand<string>(edge =>
        {
            if (edge is "left" or "right")
            {
                _crossControlEdge = edge;
                OnPropertyChanged(nameof(CrossControlEdge));
                OnPropertyChanged(nameof(IsCrossControlLeftEdge));
                OnPropertyChanged(nameof(IsCrossControlRightEdge));
                ApplyCrossControlConfig();
            }
        });
        StopCrossControlCommand = new RelayCommand(() => _controller.StopCrossControl("manual_stop"));
        ToggleCrossControlCommand = new RelayCommand(() => CrossControlEnabled = !CrossControlEnabled);
        OpenCrossControlSettingsCommand = new RelayCommand(() => SelectedSection = NavSection.Tools);
        ToggleCrossControlAdvancedCommand = new RelayCommand(() =>
        {
            _showCrossControlAdvanced = !_showCrossControlAdvanced;
            OnPropertyChanged(nameof(ShowCrossControlAdvanced));
        });
        StartWebcamFromWindowsCommand = new RelayCommand(() =>
        {
            var dev = _selectedDevice?.IsAuthenticatedOnline == true
                ? _selectedDevice
                : Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
            if (dev is not null)
            {
                _controller.SendWebcamStartRequest(dev.DeviceId, _webcamRemoteState.Preset, _webcamRemoteState.Facing);
            }
        });
        ToggleWebcamPauseCommand = new RelayCommand(() =>
        {
            var cmd = _webcamRemoteState.Paused
                ? WebcamProtocolConstants.CmdResume
                : WebcamProtocolConstants.CmdPause;
            _controller.SendWebcamRemoteCommand(cmd);
        });
        SwitchWebcamCameraCommand = new RelayCommand(() =>
            _controller.SendWebcamRemoteCommand(WebcamProtocolConstants.CmdSwitchCamera));
        SetWebcamQualityCommand = new RelayCommand<string>(preset =>
        {
            if (string.IsNullOrWhiteSpace(preset)) return;
            _webcamRemoteState = _webcamRemoteState with { Preset = preset };
            OnPropertyChanged(nameof(IsWebcamQuality480p));
            OnPropertyChanged(nameof(IsWebcamQuality720p));
            OnPropertyChanged(nameof(IsWebcamQuality1080p));
            if (CanControlActiveWebcam)
            {
                _controller.SendWebcamRemoteCommand(WebcamProtocolConstants.CmdSetQuality, preset);
            }
        });
        ResetWebcamZoomCommand = new RelayCommand(() =>
        {
            _webcamZoomValue = Math.Max(1.0, _webcamRemoteState.MinZoom);
            OnPropertyChanged(nameof(WebcamZoomValue));
            OnPropertyChanged(nameof(WebcamZoomLabel));
            _controller.SendWebcamRemoteCommand(WebcamProtocolConstants.CmdSetZoom, _webcamZoomValue.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        });
        ToggleWebcamFlashCommand = new RelayCommand(() =>
            _controller.SendWebcamRemoteCommand(
                WebcamProtocolConstants.CmdSetFlashlight,
                _webcamRemoteState.FlashEnabled ? "off" : "on"));
        TriggerWebcamFocusCommand = new RelayCommand(() =>
            _controller.SendWebcamRemoteCommand(WebcamProtocolConstants.CmdTriggerFocus));
        RotateWebcam90Command = new RelayCommand(() =>
        {
            _webcamManualRotationOffset = (_webcamManualRotationOffset + 90) % 360;
            _controller.SetWebcamOrientationOptions(_webcamAutoOrientation, _webcamManualRotationOffset, _webcamMirrorOutput);
        });
        ResetWebcamOrientationCommand = new RelayCommand(() =>
        {
            _webcamAutoOrientation = true;
            _webcamManualRotationOffset = 0;
            _webcamMirrorOutput = false;
            OnPropertyChanged(nameof(WebcamAutoOrientation));
            OnPropertyChanged(nameof(WebcamMirrorOutput));
            _controller.SetWebcamOrientationOptions(true, 0, false);
        });
        OpenWebcamFullscreenCommand = new RelayCommand(() =>
        {
            if (_hasWebcamPreviewFrame)
            {
                var win = new Nexus.Desktop.Views.WebcamFullscreenWindow(this)
                {
                    Owner = System.Windows.Application.Current?.MainWindow
                };
                win.Show();
            }
        });
        StopWebcamSessionCommand = new RelayCommand(() => _controller.StopWebcamSession("Stopped from Nexus Desktop."));
        OpenWebcamManagerCommand = new RelayCommand(() =>
        {
            var win = new Nexus.Desktop.Views.WebcamWindow(this)
            {
                Owner = System.Windows.Application.Current?.MainWindow
            };
            win.Show();
        });
        OpenWindowsCameraCommand = new RelayCommand(() =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("microsoft.windows.camera:")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                VirtualCameraNotice = $"Could not open Windows Camera: {ex.Message}";
            }
        });
        OpenWebcamTroubleshootingCommand = new RelayCommand(() =>
        {
            IsTroubleshootingExpanded = true;
            var win = new Nexus.Desktop.Views.TroubleshootingWindow(this)
            {
                Owner = System.Windows.Application.Current?.MainWindow
            };
            win.Show();
        });
        RefreshVirtualCameraStatusCommand = new RelayCommand(() =>
        {
            ApplyVirtualCameraSnapshot(_virtualCameraService.RefreshStatus(), string.Empty);
            ApplyWebcamStatus(_controller.GetWebcamStatus());
        });
        EnableVirtualCameraDiagnosticCommand = new RelayCommand(() =>
        {
            var result = _virtualCameraService.SetDiagnosticMode(true);
            ApplyVirtualCameraSnapshot(_virtualCameraService.CurrentSnapshot, result.Message);
        });
        DisableVirtualCameraDiagnosticCommand = new RelayCommand(() =>
        {
            var result = _virtualCameraService.SetDiagnosticMode(false);
            ApplyVirtualCameraSnapshot(_virtualCameraService.CurrentSnapshot, result.Message);
        });
        RepairVirtualCameraCommand = new AsyncRelayCommand(async () =>
        {
            var result = await _virtualCameraService.RepairRegistrationAsync();
            _dispatcher.Invoke(() => ApplyVirtualCameraSnapshot(_virtualCameraService.CurrentSnapshot, result.Message));
        });
        SetupVirtualCameraCommand = new AsyncRelayCommand(async () =>
        {
            var snap = _virtualCameraService.CurrentSnapshot;
            var result = snap.Availability is VirtualCameraAvailability.IncompatibleScope or VirtualCameraAvailability.Error
                ? await _virtualCameraService.RepairRegistrationAsync()
                : await _virtualCameraService.RegisterAsync();
            _dispatcher.Invoke(() => ApplyVirtualCameraSnapshot(_virtualCameraService.CurrentSnapshot, result.Message));
        });
        CopyVirtualCameraBuildCommand = new RelayCommand(() =>
        {
            const string cmd = @".\scripts\build-virtual-camera.ps1 -Configuration Release";
            try
            {
                System.Windows.Clipboard.SetText(cmd);
                ApplyVirtualCameraSnapshot(_virtualCameraService.CurrentSnapshot, "Copied build command to clipboard. Run it in PowerShell with MSVC + Windows 11 SDK installed.");
            }
            catch
            {
                ApplyVirtualCameraSnapshot(_virtualCameraService.CurrentSnapshot, @"Run in PowerShell: .\scripts\build-virtual-camera.ps1 -Configuration Release");
            }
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

        ReconcileStartupStatus();

        _controller.StatusChanged += OnStatusChanged;
        _controller.DevicesChanged += OnDevicesChanged;
        _controller.PairingApprovalRequested += OnPairingApprovalRequested;
        _controller.PairingStateChanged += OnPairingStateChanged;
        _controller.PongReceived += OnPongReceived;
        _controller.LogEmitted += OnLogEmitted;
        _controller.FileTransferUpdated += OnFileTransferUpdated;
        _controller.TransferQueueChanged += OnTransferQueueChanged;
        _controller.ClipboardUpdated += OnClipboardUpdated;
        _controller.ApplyLocalClipboardRequested += OnApplyLocalClipboardRequested;
        _controller.NotificationsUpdated += OnNotificationsUpdated;
        _controller.NotificationAlertRequested += OnNotificationAlertRequested;
        _controller.DeviceTelemetryChanged += OnDeviceTelemetryChanged;
        _controller.MediaStateChanged += OnMediaStateChanged;
        _controller.DeviceControlsChanged += OnDeviceControlsChanged;
        _controller.FindPhoneStateChanged += OnFindPhoneStateChanged;
        _controller.CallsChanged += OnCallsChanged;
        _controller.PcRemoteChanged += OnPcRemoteChanged;
        _controller.PcFindRequested += OnPcFindRequested;
        _controller.CrossControlStateChanged += OnCrossControlStateChanged;
        _controller.ScreenMirrorStatusChanged += OnScreenMirrorStatusChanged;
        _controller.ScreenMirrorPreviewFrameReady += OnScreenMirrorPreviewFrameReady;
        _controller.ScreenMirrorPreviewCleared += OnScreenMirrorPreviewCleared;
        _controller.PcDisplayStatusChanged += OnPcDisplayStatusChanged;
        _controller.AudioBridgeStatusChanged += OnAudioBridgeStatusChanged;
        _controller.PhoneStorageStateChanged += OnPhoneStorageStateChanged;
        _controller.PhoneStorageClipboardCopyReady += OnPhoneStorageClipboardCopyReady;
        _controller.GalleryThumbnailChanged += OnGalleryThumbnail;
        _controller.PhoneGalleryStateChanged += OnPhoneGalleryStateChanged;
        _controller.PhoneGalleryPreviewReady += OnPhoneGalleryPreviewReady;
        _controller.PhoneGalleryShareReady += OnPhoneGalleryShareReady;

        if (System.Windows.Application.Current?.Dispatcher is { } appDispatcher)
        {
            _mediaProgressTimer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromSeconds(1),
                System.Windows.Threading.DispatcherPriority.Background,
                (_, _) => TickMediaProgressInterpolation(),
                appDispatcher);
        }

        _countdownTimer = new System.Threading.Timer(_ => UpdateCountdownTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        ApplyStatus(_controller.CurrentStatus);
        RefreshDevices();
        ApplyNotificationFeedSnapshot(_controller.GetNotificationFeed());
        RefreshDeviceTelemetryPresentation();
        RefreshMediaPresentation();
        RefreshDeviceControlsPresentation();
        RefreshFindPhonePresentation();
        RefreshCallsPresentation();
        RefreshPcRemotePresentation();
        RefreshCrossControlPresentation();
        ApplyScreenMirrorStatus(_controller.GetScreenMirrorStatus());
        ApplyPcDisplayStatus(_controller.GetPcDisplayStatus());
        RefreshTransferQueueAndHistory();
        RefreshFolderSyncPairs();
        RefreshWorkspaceAll();
    }

    public ObservableCollection<DeviceViewItem> Devices { get; } = [];
    public ObservableCollection<DeviceViewItem> ActiveDevices { get; } = [];
    public ObservableCollection<string> DiagnosticLogs { get; } = [];
    public ObservableCollection<SelectedFileItem> SelectedFilesToSend { get; } = [];
    public ObservableCollection<FileTransferViewItem> FileTransfers { get; } = [];
    public ObservableCollection<FileTransferViewItem> ActiveHomeTransfers { get; } = [];
    public ObservableCollection<TransferHistoryViewItem> TransferHistory { get; } = [];
    public ObservableCollection<TransferHistoryViewItem> RecentHomeTransfers { get; } = [];
    public ObservableCollection<NotificationItemView> Notifications { get; } = [];
    public ObservableCollection<NotificationAppGroupView> NotificationGroups { get; } = [];
    public ObservableCollection<NotificationAppGroupView> FilteredNotificationGroups { get; } = [];
    public ObservableCollection<MessageTreeNodeView> MessageTreeRoots { get; } = [];
    public ObservableCollection<MessageTreeNodeView> MessageTreeNodes { get; } = [];
    public ObservableCollection<MediaSessionChoiceView> ActiveMediaSessions { get; } = [];
    public ObservableCollection<SettingsSearchItem> SettingsSearchResults { get; } = [];
    public ObservableCollection<FolderSyncPairView> FolderSyncPairs { get; } = [];
    public ObservableCollection<ContinuityActivityItem> ContinuityActivityItems { get; } = [];
    public ObservableCollection<SharedWorkspaceItemView> SharedWorkspaceItems { get; } = [];
    public ObservableCollection<CrossDeviceSearchResultView> CrossDeviceSearchResults { get; } = [];
    public ObservableCollection<AutomationRuleView> AutomationRules { get; } = [];
    public IReadOnlyList<FolderSyncDirectionOption> FolderSyncDirectionOptions { get; } =
    [
        new(FolderSyncDirection.TwoWay, "Two-way"),
        new(FolderSyncDirection.PcToPhone, "PC → Phone"),
        new(FolderSyncDirection.PhoneToPc, "Phone → PC")
    ];

    public AsyncRelayCommand StartHostCommand { get; }
    public AsyncRelayCommand StopHostCommand { get; }
    public RelayCommand StartPairingCommand { get; }
    public RelayCommand CancelPairingCommand { get; }
    public RelayCommand ApprovePairingCommand { get; }
    public RelayCommand RejectPairingCommand { get; }
    public AsyncRelayCommand DisconnectDeviceCommand { get; }
    public RelayCommand<DeviceViewItem> RevokeDeviceCommand { get; }
    public RelayCommand SendPingCommand { get; }
    public RelayCommand RefreshDeviceTelemetryCommand { get; }
    public RelayCommand MediaPreviousCommand { get; }
    public RelayCommand MediaPlayPauseCommand { get; }
    public RelayCommand MediaNextCommand { get; }
    public RelayCommand MediaStopCommand { get; }
    public RelayCommand MediaSeekBackwardCommand { get; }
    public RelayCommand MediaSeekForwardCommand { get; }
    public RelayCommand<string> SelectMediaSessionCommand { get; }
    public RelayCommand EnableMediaControlsCommand { get; }
    public RelayCommand RefreshMediaCommand { get; }
    public RelayCommand EnablePhoneControlsCommand { get; }
    public RelayCommand RefreshPhoneControlsCommand { get; }
    public RelayCommand OpenPhoneControlsCommand { get; }
    public RelayCommand TriggerFindPhoneCommand { get; }
    public RelayCommand TogglePhoneAudioRouteCommand { get; }
    public RelayCommand TogglePhoneDndCommand { get; }
    public RelayCommand TogglePhoneTorchCommand { get; }
    public RelayCommand CyclePhoneRingModeCommand { get; }
    public RelayCommand<string> SetPhoneRingModeCommand { get; }
    public RelayCommand TogglePhoneAsSpeakerCommand { get; }
    public RelayCommand TogglePhoneSoundOnPcCommand { get; }
    public RelayCommand TogglePhoneMicOnPcCommand { get; }
    public RelayCommand StopAudioBridgeCommand { get; }
    public RelayCommand StopPcRingCommand { get; }
    public RelayCommand DismissFindPcAlertCommand { get; }
    public event Action? PcFindAttentionRequested;
    public RelayCommand SendClipboardCommand { get; }
    public RelayCommand CopyReceivedClipboardCommand { get; }
    public RelayCommand ToggleClipboardPauseCommand { get; }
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
    public RelayCommand<ClipboardHistoryEntry> CopyHistoryEntryCommand { get; }
    public RelayCommand<ClipboardHistoryEntry> DeleteHistoryEntryCommand { get; }
    public RelayCommand ClearClipboardHistoryCommand { get; }
    public RelayCommand<ClipboardHistoryEntry> RunHistoryContextActionCommand { get; }
    public ObservableCollection<ClipboardHistoryEntry> ClipboardHistoryEntries { get; } = [];
    public RelayCommand PickFileToSendCommand { get; }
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
    public RelayCommand PickFolderToSendCommand { get; }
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

    public bool HasActiveOrQueuedTransfers => FileTransfers.Any(t => t.IsActive || t.IsQueued);
    public bool HasFinishedTransfers => FileTransfers.Any(t => !t.IsActive && !t.IsQueued);
    public RelayCommand<string> RemoveQueuedTransferCommand { get; }
    public RelayCommand<string> RetryTransferCommand { get; }
    public RelayCommand<string> PauseTransferCommand { get; }
    public RelayCommand<string> ResumeTransferCommand { get; }
    public RelayCommand<string> OpenReceivedFileCommand { get; }
    public RelayCommand<string> OpenReceivedLocationCommand { get; }
    public RelayCommand ClearTransferHistoryCommand { get; }
    public RelayCommand ExitNexusCommand { get; }
    public RelayCommand ConfirmCloseToTrayPromptCommand { get; }
    public RelayCommand DismissCloseToTrayPromptCommand { get; }
    public RelayCommand OpenDevicesCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenFilesCommand { get; }
    public RelayCommand OpenClipboardCommand { get; }
    public RelayCommand OpenNotificationsCommand { get; }
    public RelayCommand OpenMessagesCommand { get; }
    public RelayCommand OpenCallsCommand { get; }
    public RelayCommand OpenToolsCommand { get; }
    public RelayCommand OpenWorkspaceCommand { get; }
    public RelayCommand SendContinuityTextCommand { get; }
    public RelayCommand OpenDiagnosticsCommand { get; }
    public RelayCommand OpenPhoneStorageFromHealthCommand { get; }
    public RelayCommand AddSharedWorkspaceItemCommand { get; }
    public RelayCommand<string> CopySharedWorkspaceItemCommand { get; }
    public RelayCommand<string> OpenSharedWorkspaceItemCommand { get; }
    public RelayCommand<string> SendSharedWorkspaceItemToPhoneCommand { get; }
    public RelayCommand<string> DeleteSharedWorkspaceItemCommand { get; }
    public RelayCommand<string> SelectCrossDeviceSearchFilterCommand { get; }
    public RelayCommand ClearCrossDeviceSearchCommand { get; }
    public RelayCommand<CrossDeviceSearchResultView> OpenCrossDeviceSearchResultCommand { get; }
    public RelayCommand AddAutomationRuleCommand { get; }
    public RelayCommand<string> ToggleAutomationRuleCommand { get; }
    public RelayCommand<string> RunAutomationRuleNowCommand { get; }
    public RelayCommand<string> RemoveAutomationRuleCommand { get; }
    public RelayCommand<string> DialDigitCommand { get; }
    public RelayCommand AppendPlusCommand { get; }
    public RelayCommand DialBackspaceCommand { get; }
    public RelayCommand ClearDialPadCommand { get; }
    public RelayCommand DialNumberCommand { get; }
    public RelayCommand TextNumberCommand { get; }
    public RelayCommand<string> DialEntryCommand { get; }
    public RelayCommand<string> TextEntryCommand { get; }
    public RelayCommand<CallProviderOption> SelectCallWithOptionCommand { get; }
    public RelayCommand<string> SelectCallNumberCommand { get; }
    public AsyncRelayCommand AnswerCallCommand { get; }
    public RelayCommand SwitchCallAudioCommand { get; }
    public RelayCommand EndCallCommand { get; }
    public RelayCommand ToggleCallMuteCommand { get; }
    public RelayCommand RefreshCallsCommand { get; }
    public RelayCommand ClearCallsSearchCommand { get; }
    public RelayCommand OpenBluetoothSettingsCommand { get; }
    public RelayCommand OpenPhoneLinkCommand { get; }
    public AsyncRelayCommand PairPhoneCommand { get; }
    public RelayCommand QuickSendFilesHomeCommand { get; }
    public RelayCommand DismissHomeFeedbackCommand { get; }
    public RelayCommand PairFromSelectorCommand { get; }
    public RelayCommand<SettingsSearchItem> SelectSettingsSearchItemCommand { get; }
    public RelayCommand OpenTroubleshootingCommand { get; }
    public RelayCommand<DeviceViewItem> TroubleshootDeviceCommand { get; }
    public RelayCommand CopyDiagnosticReportCommand { get; }
    public RelayCommand RefreshVirtualCameraStatusCommand { get; }
    public RelayCommand StopWebcamSessionCommand { get; }
    public RelayCommand OpenWebcamManagerCommand { get; }
    public RelayCommand<string> SetCrossControlEdgeCommand { get; }
    public RelayCommand StopCrossControlCommand { get; }
    public RelayCommand ToggleCrossControlCommand { get; }
    public RelayCommand OpenCrossControlSettingsCommand { get; }
    public RelayCommand ToggleCrossControlAdvancedCommand { get; }

    private bool _crossControlEnabled;
    private string _crossControlEdge = "right";
    private double _crossControlSensitivity = 1.8;
    private double _crossControlScrollSensitivity = 1.0;
    private bool _crossControlNaturalScrolling = true;
    private bool _crossControlRightClickGoesBack;
    private bool _showCrossControlAdvanced;

    public bool CrossControlEnabled
    {
        get => _crossControlEnabled;
        set
        {
            if (_crossControlEnabled == value) return;
            _crossControlEnabled = value;
            OnPropertyChanged();
            ApplyCrossControlConfig();
        }
    }

    public string CrossControlEdge => _crossControlEdge;
    public bool IsCrossControlLeftEdge => _crossControlEdge == "left";
    public bool IsCrossControlRightEdge => _crossControlEdge == "right";

    public double CrossControlSensitivity
    {
        get => _crossControlSensitivity;
        set
        {
            var clamped = Math.Clamp(Math.Round(value, 1), 0.5, 4.0);
            if (Math.Abs(_crossControlSensitivity - clamped) < 0.01) return;
            _crossControlSensitivity = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CrossControlSensitivityLabel));
            ApplyCrossControlConfig();
        }
    }

    public string CrossControlSensitivityLabel => $"{_crossControlSensitivity:0.0}x";

    public double CrossControlScrollSensitivity
    {
        get => _crossControlScrollSensitivity;
        set
        {
            var clamped = Math.Clamp(Math.Round(value, 1), 0.5, 4.0);
            if (Math.Abs(_crossControlScrollSensitivity - clamped) < 0.01) return;
            _crossControlScrollSensitivity = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CrossControlScrollSensitivityLabel));
            ApplyCrossControlConfig();
        }
    }

    public string CrossControlScrollSensitivityLabel => $"{_crossControlScrollSensitivity:0.0}x";

    public bool CrossControlNaturalScrolling
    {
        get => _crossControlNaturalScrolling;
        set
        {
            if (_crossControlNaturalScrolling == value) return;
            _crossControlNaturalScrolling = value;
            OnPropertyChanged();
            ApplyCrossControlConfig();
        }
    }

    public bool CrossControlRightClickGoesBack
    {
        get => _crossControlRightClickGoesBack;
        set
        {
            if (_crossControlRightClickGoesBack == value) return;
            _crossControlRightClickGoesBack = value;
            OnPropertyChanged();
            ApplyCrossControlConfig();
        }
    }

    public string CrossControlToggleLabel => _crossControlEnabled ? "Disable" : "Enable";

    public bool ShowCrossControlAdvanced => _showCrossControlAdvanced;

    public string CrossControlTargetName
    {
        get
        {
            var dev = _selectedDevice?.IsAuthenticatedOnline == true
                ? _selectedDevice
                : Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
            return dev is null ? "No connected phone" : dev.DeviceName;
        }
    }

    public string CrossControlStatusText => _controller.GetCrossControlState().StatusMessage;

    public bool IsCrossControlControlling =>
        _controller.GetCrossControlState().Ownership != CrossControlOwnership.LocalWindows;

    public string CrossControlHomeStateLabel
    {
        get
        {
            var dev = _selectedDevice?.IsAuthenticatedOnline == true
                ? _selectedDevice
                : Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
            if (dev is null) return "Disconnected";
            var st = _controller.GetCrossControlState();
            if (!st.Enabled) return "Disabled";
            if (st.Ownership == CrossControlOwnership.ControllingAndroid) return "Controlling phone";
            if (!st.PhoneServiceAvailable || !st.PhoneAuthorized) return "Permission required";
            if (!st.PhoneUnlocked || !st.PhoneReady) return "Phone locked";
            return "Ready";
        }
    }

    public string CrossControlDiagnosticsText
    {
        get
        {
            var dev = _selectedDevice?.IsAuthenticatedOnline == true
                ? _selectedDevice
                : Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
            if (dev is null) return "No connected phone.";
            var d = _controller.GetCrossControlDiagnostics(dev.DeviceId);
            var st = _controller.GetCrossControlState();
            return $"Rate: {st.MeasuredHz:0.0} Hz | Win Gen: {d.GeneratedCount} · Sent: {d.SentCount} · TxFail: {d.TransportFailures} ({d.LastTransportError}) | " +
                   $"Phone Svc: {d.PhoneServiceAvailable} · Armed: {d.PhoneArmed} · Rx: {d.PhoneReceivedCount} · Acc: {d.PhoneAcceptedCount} · Rej: {d.PhoneRejectedCount} · Last: {d.PhoneLastRejection} · Gesture: {d.PhoneLastGestureResult}";
        }
    }

    private void ApplyCrossControlConfig()
    {
        var dev = _selectedDevice?.IsAuthenticatedOnline == true
            ? _selectedDevice
            : Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
        _controller.UpdateCrossControlConfig(new CrossControlConfig(
            Enabled: _crossControlEnabled,
            TargetDeviceId: dev?.DeviceId,
            Edge: _crossControlEdge,
            Sensitivity: _crossControlSensitivity,
            ScrollSensitivity: _crossControlScrollSensitivity,
            NaturalScrolling: _crossControlNaturalScrolling,
            RightClickGoesBack: _crossControlRightClickGoesBack));
        RefreshCrossControlPresentation();
    }

    private void OnCrossControlStateChanged() =>
        _dispatcher.Invoke(RefreshCrossControlPresentation);

    private void RefreshCrossControlPresentation()
    {
        RefreshMirrorControl();
        OnPropertyChanged(nameof(CrossControlEnabled));
        OnPropertyChanged(nameof(CrossControlToggleLabel));
        OnPropertyChanged(nameof(CrossControlTargetName));
        OnPropertyChanged(nameof(CrossControlStatusText));
        OnPropertyChanged(nameof(IsCrossControlControlling));
        OnPropertyChanged(nameof(CrossControlHomeStateLabel));
        OnPropertyChanged(nameof(CrossControlDiagnosticsText));
    }
    public RelayCommand OpenWebcamWorkspaceCommand { get; }
    public RelayCommand CloseWebcamWorkspaceCommand { get; }
    public RelayCommand CloseToolsWorkspaceCommand { get; }
    public RelayCommand OpenScreenMirrorWorkspaceCommand { get; }
    public RelayCommand StartScreenMirrorCommand { get; }
    public RelayCommand StopScreenMirrorCommand { get; }
    public RelayCommand ToggleScreenMirrorMuteCommand { get; }
    public RelayCommand OpenScreenMirrorFullscreenCommand { get; }
    public RelayCommand OpenPcDisplayWorkspaceCommand { get; }
    public RelayCommand StartPcDisplayCastCommand { get; }
    public RelayCommand StopPcDisplayCastCommand { get; }
    public RelayCommand OpenPcRemoteWorkspaceCommand { get; }
    public RelayCommand StartWebcamFromWindowsCommand { get; }
    public RelayCommand ToggleWebcamPauseCommand { get; }
    public RelayCommand SwitchWebcamCameraCommand { get; }
    public RelayCommand<string> SetWebcamQualityCommand { get; }
    public RelayCommand ResetWebcamZoomCommand { get; }
    public RelayCommand ToggleWebcamFlashCommand { get; }
    public RelayCommand TriggerWebcamFocusCommand { get; }
    public RelayCommand RotateWebcam90Command { get; }
    public RelayCommand ResetWebcamOrientationCommand { get; }
    public RelayCommand OpenWebcamFullscreenCommand { get; }
    public RelayCommand OpenWindowsCameraCommand { get; }
    public RelayCommand OpenWebcamTroubleshootingCommand { get; }
    public RelayCommand EnableVirtualCameraDiagnosticCommand { get; }

    public bool ShowToolsList => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.None;
    public bool ShowWebcamWorkspace => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.Webcam;
    public bool ShowScreenMirrorWorkspace => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.ScreenMirror;
    public bool ShowPcDisplayWorkspace => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.PcDisplay;
    public bool ShowPcRemoteWorkspace => IsToolsSelected && _activeToolsWorkspace == ToolsWorkspaceKind.PcRemote;

    public WriteableBitmap? ScreenMirrorPreviewImage => _screenMirrorPreviewBitmap;
    public bool HasScreenMirrorFrame => _hasScreenMirrorFrame && _screenMirrorPreviewBitmap is not null;
    public bool IsScreenMirrorIdle => !HasScreenMirrorFrame;
    public string ScreenMirrorStatusText => _screenMirrorStatus.StatusMessage ?? "Ready to mirror phone screen";

    public bool IsScreenMirrorStreaming => _screenMirrorStatus.State == ScreenMirrorState.Streaming;

    private string? _mirrorControlError;
    public string? MirrorControlId => _screenMirrorStatus.SessionId;
    public bool IsMirrorControlled => IsScreenMirrorStreaming && HasScreenMirrorFrame &&
        _controller.GetCrossControlState() is { Ownership: CrossControlOwnership.MirrorActive, MirrorId: var id } &&
        id != null && id == MirrorControlId;
    public string MirrorControlLabel => IsMirrorControlled ? "Stop control" :
        _controller.GetCrossControlState().Ownership == CrossControlOwnership.MirrorPending ? "Cancel" : "Control phone";
    public string MirrorControlHint => IsMirrorControlled
        ? "Click to tap · Drag to swipe · Right-click to go back · Type in a text field"
        : _mirrorControlError ?? _controller.GetCrossControlState().MirrorNotice ??
          "Enable Cross Control on your phone and choose Allow control when starting the mirror.";

    private void RefreshMirrorControl()
    {
        OnPropertyChanged(nameof(IsMirrorControlled));
        OnPropertyChanged(nameof(MirrorControlLabel));
        OnPropertyChanged(nameof(MirrorControlHint));
    }

    public void ToggleMirrorControl()
    {
        if (!HasScreenMirrorFrame || !IsScreenMirrorStreaming || MirrorControlId is not { } id) return;
        _mirrorControlError = null;
        if (_controller.GetCrossControlState().MirrorId == id) StopMirrorControl();
        else if (!_controller.StartMirrorControl(id))
            _mirrorControlError = "Stop edge sharing or reconnect the phone and try again.";
        RefreshMirrorControl();
    }

    public void StopMirrorControl()
    {
        if (MirrorControlId is { } id) _controller.StopMirrorControl(id);
    }

    public bool SendMirrorInput(MirrorInput input) =>
        IsMirrorControlled && MirrorControlId is { } id && _controller.SendMirrorInput(id, input);

    public bool IsScreenMirrorActive =>
        _screenMirrorStatus.State is ScreenMirrorState.Streaming or ScreenMirrorState.WaitingForApproval;

    public bool CanStartScreenMirror => !IsScreenMirrorActive;

    public bool IsScreenMirrorAudioStreaming => _screenMirrorStatus.IsAudioStreaming;
    public bool IsScreenMirrorAudioMuted => _isScreenMirrorAudioMuted;
    public string ScreenMirrorAudioButtonText => IsScreenMirrorAudioMuted ? "Muted" : "Sound on";
    public string ScreenMirrorAudioStatusText => IsScreenMirrorAudioMuted
        ? "Muted"
        : (_screenMirrorStatus.IsAudioStreaming ? "Phone audio active" : "Audio ready");

    public string ScreenMirrorStatusPillText => _screenMirrorStatus.State switch
    {
        ScreenMirrorState.Streaming => "Live",
        ScreenMirrorState.WaitingForApproval => "Waiting",
        ScreenMirrorState.Error => "Error",
        _ => "Standby"
    };

    public string ScreenMirrorResolutionText =>
        _screenMirrorStatus.Width > 0 && _screenMirrorStatus.Height > 0
            ? $"{_screenMirrorStatus.Width} × {_screenMirrorStatus.Height}"
            : "—";

    public string ScreenMirrorFpsText =>
        _screenMirrorStatus.DecodedFps >= 0.5
            ? $"{_screenMirrorStatus.DecodedFps:F0} fps"
            : "—";

    public string ScreenMirrorBitrateText => _screenMirrorStatus.BitrateKbps switch
    {
        >= 1000.0 => $"{_screenMirrorStatus.BitrateKbps / 1000.0:F1} Mbps",
        >= 1.0 => $"{_screenMirrorStatus.BitrateKbps:F0} kbps",
        _ => "—"
    };

    public ObservableCollection<PcDisplayMonitorDescriptor> PcDisplayMonitors { get; } = [];
    public PcDisplayMonitorDescriptor? SelectedPcDisplayMonitor
    {
        get => _selectedPcDisplayMonitor;
        set
        {
            if (SetProperty(ref _selectedPcDisplayMonitor, value))
            {
                OnPropertyChanged(nameof(PcDisplaySelectedLabel));
            }
        }
    }
    public string PcDisplayStatusText => _pcDisplayStatus.StatusMessage;

    public bool PcDisplayIsStreaming => _pcDisplayStatus.IsStreaming;

    public string PcDisplayStatusPillText => _pcDisplayStatus.IsStreaming ? "Casting live" : "Standby";

    public string PcDisplayResolutionText =>
        _pcDisplayStatus.IsStreaming && _pcDisplayStatus.StreamWidth > 0 && _pcDisplayStatus.StreamHeight > 0
            ? $"{_pcDisplayStatus.StreamWidth} × {_pcDisplayStatus.StreamHeight}"
            : "—";

    public string PcDisplayFpsText =>
        _pcDisplayStatus.IsStreaming && _pcDisplayStatus.StreamFps > 0
            ? $"{_pcDisplayStatus.StreamFps:F0} fps"
            : "Standby";

    public string PcDisplaySelectedLabel =>
        _selectedPcDisplayMonitor?.Label ?? "Primary display";

    private void OnScreenMirrorStatusChanged(ScreenMirrorStatusSnapshot snap) =>
        _dispatcher.Invoke(() => ApplyScreenMirrorStatus(snap));

    private void ApplyScreenMirrorStatus(ScreenMirrorStatusSnapshot snap)
    {
        if (snap.SessionId != MirrorControlId) _mirrorControlError = null;
        _screenMirrorStatus = snap;
        RefreshMirrorControl();
        _isScreenMirrorAudioMuted = snap.IsAudioMuted;
        OnPropertyChanged(nameof(ScreenMirrorStatusText));
        OnPropertyChanged(nameof(IsScreenMirrorStreaming));
        OnPropertyChanged(nameof(IsScreenMirrorActive));
        OnPropertyChanged(nameof(CanStartScreenMirror));
        OnPropertyChanged(nameof(ScreenMirrorStatusPillText));
        OnPropertyChanged(nameof(ScreenMirrorResolutionText));
        OnPropertyChanged(nameof(ScreenMirrorFpsText));
        OnPropertyChanged(nameof(ScreenMirrorBitrateText));
        OnPropertyChanged(nameof(IsScreenMirrorAudioStreaming));
        OnPropertyChanged(nameof(IsScreenMirrorAudioMuted));
        OnPropertyChanged(nameof(ScreenMirrorAudioButtonText));
        OnPropertyChanged(nameof(ScreenMirrorAudioStatusText));
    }

    private void OnScreenMirrorPreviewCleared() =>
        _dispatcher.Invoke(() =>
        {
            _hasScreenMirrorFrame = false;
            StopMirrorControl();
            RefreshMirrorControl();
            OnPropertyChanged(nameof(HasScreenMirrorFrame));
            OnPropertyChanged(nameof(IsScreenMirrorIdle));
        });

    private void OnScreenMirrorPreviewFrameReady(byte[] bgraBuffer, int width, int height, ulong generation)
    {
        if (Interlocked.CompareExchange(ref _screenMirrorPreviewPending, 1, 0) != 0) return;
        var needed = width * height * 4;
        if (_screenMirrorPreviewCopy is null || _screenMirrorPreviewCopy.Length < needed)
        {
            _screenMirrorPreviewCopy = new byte[needed];
        }
        Buffer.BlockCopy(bgraBuffer, 0, _screenMirrorPreviewCopy, 0, needed);
        _screenMirrorPreviewW = width;
        _screenMirrorPreviewH = height;

        _dispatcher.Invoke(() =>
        {
            try
            {
                if (_screenMirrorPreviewCopy is null) return;
                var w = _screenMirrorPreviewW;
                var h = _screenMirrorPreviewH;
                if (_screenMirrorPreviewBitmap is null || _screenMirrorPreviewBitmap.PixelWidth != w || _screenMirrorPreviewBitmap.PixelHeight != h)
                {
                    _screenMirrorPreviewBitmap = new WriteableBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
                    OnPropertyChanged(nameof(ScreenMirrorPreviewImage));
                }
                _screenMirrorPreviewBitmap.WritePixels(new System.Windows.Int32Rect(0, 0, w, h), _screenMirrorPreviewCopy, w * 4, 0);
                if (!_hasScreenMirrorFrame)
                {
                    _hasScreenMirrorFrame = true;
                    RefreshMirrorControl();
                    OnPropertyChanged(nameof(HasScreenMirrorFrame));
                    OnPropertyChanged(nameof(IsScreenMirrorIdle));
                }
            }
            finally
            {
                Interlocked.Exchange(ref _screenMirrorPreviewPending, 0);
            }
        });
    }

    private void OnPcDisplayStatusChanged(PcDisplayStatusSnapshot snap) =>
        _dispatcher.Invoke(() => ApplyPcDisplayStatus(snap));

    private void ApplyPcDisplayStatus(PcDisplayStatusSnapshot snap)
    {
        _pcDisplayStatus = snap;
        OnPropertyChanged(nameof(PcDisplayStatusText));
        OnPropertyChanged(nameof(PcDisplayIsStreaming));
        OnPropertyChanged(nameof(PcDisplayStatusPillText));
        OnPropertyChanged(nameof(PcDisplayResolutionText));
        OnPropertyChanged(nameof(PcDisplayFpsText));
        OnPropertyChanged(nameof(PcDisplaySelectedLabel));
        if (PcDisplayMonitors.Count != snap.Monitors.Count ||
            !PcDisplayMonitors.Select(m => m.DisplayId).SequenceEqual(snap.Monitors.Select(m => m.DisplayId)))
        {
            var prevId = _selectedPcDisplayMonitor?.DisplayId;
            PcDisplayMonitors.Clear();
            foreach (var m in snap.Monitors) PcDisplayMonitors.Add(m);
            SelectedPcDisplayMonitor = snap.Monitors.FirstOrDefault(m => m.DisplayId == prevId)
                ?? snap.Monitors.FirstOrDefault(m => m.IsPrimary)
                ?? snap.Monitors.FirstOrDefault();
        }
    }

    public bool PcRemoteEnabledForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.PcRemoteDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.PcRemoteDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { PcRemoteDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetPcRemoteEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshPcRemotePresentation();
        }
    }

    public string PcRemoteStatusText =>
        _selectedDevice is not { IsAuthenticatedOnline: true }
            ? "Connect your phone first to allow PC remote access."
            : _controller.GetPcRemoteSnapshot(_selectedDevice.DeviceId).StatusMessage;

    public bool PcRemotePowerActionsEnabledForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return true;
            return _desktopSettings.PcRemotePowerDisabledDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) != true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.PcRemotePowerDisabledDeviceIds ?? []).ToList();
            if (value)
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            else if (!list.Contains(dev.DeviceId, StringComparer.Ordinal))
            {
                list.Add(dev.DeviceId);
            }
            _desktopSettings = _desktopSettings with { PcRemotePowerDisabledDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetPcRemotePowerActionsEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshPcRemotePresentation();
        }
    }

    public bool PcIsRinging
    {
        get
        {
            var devId = _selectedDevice?.DeviceId ?? string.Empty;
            return _controller.GetPcRemoteSnapshot(devId).IsRinging;
        }
    }

    public bool HasFindPcBanner
    {
        get
        {
            var snap = _controller.GetPcRemoteSnapshot(_selectedDevice?.DeviceId ?? string.Empty);
            return snap.IsRinging || snap.IsFindAlertActive;
        }
    }

    public string FindPcBannerTitle => PcIsRinging
        ? "Your phone is ringing this PC"
        : "Your phone located this PC";

    public string FindPcBannerSubtitle
    {
        get
        {
            var snap = _controller.GetPcRemoteSnapshot(_selectedDevice?.DeviceId ?? string.Empty);
            var devName = Devices.FirstOrDefault(d => string.Equals(d.DeviceId, snap.FindAlertDeviceName, StringComparison.Ordinal))?.DeviceName
                ?? _selectedDevice?.DeviceName
                ?? "Paired phone";
            return PcIsRinging
                ? $"Triggered by {devName}. Click Stop ringing once you found your PC."
                : $"Location ping requested by {devName}.";
        }
    }

    public string PcRemotePowerSupportText
    {
        get
        {
            var snap = _controller.GetPcRemoteSnapshot(_selectedDevice?.DeviceId ?? string.Empty);
            return snap.CanHibernate
                ? "Lock, Sleep, Hibernate, Restart & Shut down available"
                : "Lock, Sleep, Restart & Shut down available (Hibernate off in Windows)";
        }
    }

    public string PcRemoteSelectedDeviceName =>
        _selectedDevice?.DeviceName ?? "No phone selected";

    public bool PcRemoteIsReady
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return false;
            var snap = _controller.GetPcRemoteSnapshot(dev.DeviceId);
            return snap.IsSupported && snap.EnabledForDevice;
        }
    }

    public string PcRemoteStatusPillText
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return "Offline";
            var snap = _controller.GetPcRemoteSnapshot(dev.DeviceId);
            if (!snap.IsSupported) return "Update phone app";
            return snap.EnabledForDevice ? "Active" : "Access off";
        }
    }

    public string PcRemoteHeroStatusText
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev)
            {
                return "Connect your paired phone on the same Wi-Fi network to use remote mouse, keyboard, and presentation controls.";
            }

            var snap = _controller.GetPcRemoteSnapshot(dev.DeviceId);
            if (!snap.IsSupported) return "Update Nexus on your phone to unlock PC remote controls.";
            if (!snap.EnabledForDevice) return $"Disabled for {dev.DeviceName}. Turn this on to accept remote input from your phone.";

            return FormatPcRemoteActivity(snap.StatusMessage);
        }
    }

    public string PcRemoteCapabilityText
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return "Offline";
            var snap = _controller.GetPcRemoteSnapshot(dev.DeviceId);
            if (!snap.IsSupported) return "Update phone app";
            if (!snap.EnabledForDevice) return "Disabled";
            return FormatPcRemoteActivity(snap.StatusMessage);
        }
    }

    public int PcRemoteVolumePercent
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return 0;
            return Math.Clamp(_controller.GetPcRemoteSnapshot(dev.DeviceId).VolumePercent, 0, 100);
        }
    }

    public string PcRemoteVolumeText =>
        _selectedDevice is { IsAuthenticatedOnline: true } dev
            ? $"{Math.Clamp(_controller.GetPcRemoteSnapshot(dev.DeviceId).VolumePercent, 0, 100)}%"
            : "—";

    public bool PcRemoteIsMuted =>
        _selectedDevice is { IsAuthenticatedOnline: true } dev &&
        _controller.GetPcRemoteSnapshot(dev.DeviceId).IsMuted;

    public string PcRemoteVolumeStateText
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return "Offline";
            return _controller.GetPcRemoteSnapshot(dev.DeviceId).IsMuted ? "Muted" : "Audio active";
        }
    }

    public string PcRemoteVolumeSummary
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return "PC Master Volume: —";
            var snap = _controller.GetPcRemoteSnapshot(dev.DeviceId);
            return $"PC Master Volume: {snap.VolumePercent}% {(snap.IsMuted ? "(Muted)" : "")}";
        }
    }

    private static string FormatPcRemoteActivity(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw, "Active and ready", StringComparison.Ordinal))
        {
            return "Ready";
        }
        if (raw.StartsWith("Last action: ", StringComparison.Ordinal))
        {
            var body = raw["Last action: ".Length..];
            var action = body.Split(' ')[0];
            var label = action switch
            {
                "set_volume" => "Volume updated",
                "toggle_mute" => "Mute toggled",
                "type_text" => "Text typed",
                "key_tap" => "Key pressed",
                "pointer_click" or "pointer_down" or "pointer_up" => "Mouse clicked",
                "pointer_scroll" => "Scrolled",
                "presentation" => "Slide changed",
                "lock_pc" => "PC locked",
                "find_pc" => "PC located",
                "ring_pc" => "Ringing PC",
                "stop_ring_pc" => "Ring stopped",
                "sleep_pc" => "Sleep requested",
                "hibernate_pc" => "Hibernate requested",
                "restart_pc" => "Restart requested",
                "shutdown_pc" => "Shutdown requested",
                _ => action
            };
            return body.Contains("(rate_limited)", StringComparison.Ordinal)
                ? $"{label} (rate limited)"
                : label;
        }
        return raw;
    }

    private void OnPcRemoteChanged() => _dispatcher.Invoke(RefreshPcRemotePresentation);

    private void OnPcFindRequested(string deviceId)
    {
        _dispatcher.Invoke(() =>
        {
            RefreshPcRemotePresentation();
            PcFindAttentionRequested?.Invoke();
        });
    }

    private void RefreshPcRemotePresentation()
    {
        OnPropertyChanged(nameof(PcRemoteEnabledForSelectedDevice));
        OnPropertyChanged(nameof(PcRemotePowerActionsEnabledForSelectedDevice));
        OnPropertyChanged(nameof(PcIsRinging));
        OnPropertyChanged(nameof(HasFindPcBanner));
        OnPropertyChanged(nameof(FindPcBannerTitle));
        OnPropertyChanged(nameof(FindPcBannerSubtitle));
        OnPropertyChanged(nameof(PcRemotePowerSupportText));
        OnPropertyChanged(nameof(PcRemoteStatusText));
        OnPropertyChanged(nameof(PcRemoteSelectedDeviceName));
        OnPropertyChanged(nameof(PcRemoteIsReady));
        OnPropertyChanged(nameof(PcRemoteStatusPillText));
        OnPropertyChanged(nameof(PcRemoteHeroStatusText));
        OnPropertyChanged(nameof(PcRemoteCapabilityText));
        OnPropertyChanged(nameof(PcRemoteVolumePercent));
        OnPropertyChanged(nameof(PcRemoteVolumeText));
        OnPropertyChanged(nameof(PcRemoteIsMuted));
        OnPropertyChanged(nameof(PcRemoteVolumeStateText));
        OnPropertyChanged(nameof(PcRemoteVolumeSummary));
        StopPcRingCommand.RaiseCanExecuteChanged();
        DismissFindPcAlertCommand.RaiseCanExecuteChanged();
    }

    public bool HasWebcamPreviewFrame => _hasWebcamPreviewFrame && _webcamPreviewBitmap is not null;
    public bool ShowWebcamPreviewPlaceholder => !HasWebcamPreviewFrame;
    public System.Windows.Media.Imaging.WriteableBitmap? WebcamPreviewBitmap => _webcamPreviewBitmap;
    public double WebcamPreviewMirrorScaleX =>
        _webcamMirrorLocalPreview && !_webcamActivePreviewFacing.Equals("back", StringComparison.OrdinalIgnoreCase)
            ? -1.0
            : 1.0;

    public bool IsWebcamQuality480p =>
        _webcamRemoteState.Preset.Equals("data_saver", StringComparison.OrdinalIgnoreCase) ||
        _webcamRemoteState.Preset.Equals("480p", StringComparison.OrdinalIgnoreCase);

    public bool IsWebcamQuality720p =>
        !IsWebcamQuality480p && !IsWebcamQuality1080p;

    public bool IsWebcamQuality1080p =>
        _webcamRemoteState.Preset.Equals("high_quality", StringComparison.OrdinalIgnoreCase) ||
        _webcamRemoteState.Preset.Equals("1080p", StringComparison.OrdinalIgnoreCase);

    public string WebcamPreviewPlaceholderTitle => WebcamTileStateLabel switch
    {
        "Paused" => "Webcam paused",
        "Waiting for phone approval" => "Starting on phone…",
        "Connecting" => "Connecting to phone camera…",
        "Reconnecting" => "Reconnecting…",
        "Error" => "Camera unavailable",
        _ => "Live preview inactive"
    };

    public string WebcamPreviewPlaceholderHint => WebcamTileStateLabel switch
    {
        "Paused" => "Private video is paused and cleared. Tap Resume to continue.",
        "Waiting for phone approval" => "Opening Nexus Webcam on your phone to begin streaming.",
        _ => "Start the webcam from Windows or directly from the Nexus Android app."
    };

    public bool CanStartWebcamFromWindows =>
        (_selectedDevice?.IsAuthenticatedOnline == true || Devices.Any(d => d.IsAuthenticatedOnline)) &&
        _webcamStatus.State is Nexus.Runtime.Webcam.WebcamSessionState.Standby or Nexus.Runtime.Webcam.WebcamSessionState.Error;

    public System.Windows.Media.Brush WebcamStatusDotBrush => WebcamTileStateLabel switch
    {
        "Streaming" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0xD3, 0x66)),
        "Error" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5, 0x53, 0x4B)),
        _ => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xC5, 0x42))
    };

    public bool CanControlActiveWebcam =>
        _webcamStatus.State is Nexus.Runtime.Webcam.WebcamSessionState.Streaming
            or Nexus.Runtime.Webcam.WebcamSessionState.WaitingForStream &&
        !_webcamRemoteState.Paused;

    public bool CanPauseOrResumeWebcam =>
        _webcamStatus.State is Nexus.Runtime.Webcam.WebcamSessionState.Streaming
            or Nexus.Runtime.Webcam.WebcamSessionState.WaitingForStream;

    public string WebcamPauseResumeLabel => _webcamRemoteState.Paused ? "Resume" : "Pause";
    public double WebcamMinZoom => Math.Max(0.5, _webcamRemoteState.MinZoom);
    public double WebcamMaxZoom => Math.Max(WebcamMinZoom + 0.01, _webcamRemoteState.MaxZoom);
    public bool CanAdjustWebcamZoom => CanControlActiveWebcam && _webcamRemoteState.MaxZoom > _webcamRemoteState.MinZoom + 0.05;
    public string WebcamZoomLabel => $"{_webcamZoomValue:F1}×";
    public double WebcamZoomValue
    {
        get => _webcamZoomValue;
        set
        {
            var clamped = Math.Clamp(value, WebcamMinZoom, WebcamMaxZoom);
            if (Math.Abs(_webcamZoomValue - clamped) < 0.02) return;
            _webcamZoomValue = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WebcamZoomLabel));
            var now = DateTimeOffset.UtcNow;
            if ((now - _lastZoomSentUtc).TotalMilliseconds >= 80 && CanAdjustWebcamZoom)
            {
                _lastZoomSentUtc = now;
                _controller.SendWebcamRemoteCommand(
                    WebcamProtocolConstants.CmdSetZoom,
                    clamped.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }

    public bool CanToggleWebcamFlash => CanControlActiveWebcam && _webcamRemoteState.FlashSupported;
    public string WebcamFlashButtonLabel => _webcamRemoteState.FlashEnabled ? "Flash: On" : "Flash: Off";
    public bool CanTriggerWebcamFocus => CanControlActiveWebcam && _webcamRemoteState.FocusSupported;
    public string WebcamEncoderNameText => string.IsNullOrWhiteSpace(_webcamRemoteState.EncoderName) ? "—" : _webcamRemoteState.EncoderName;

    public bool WebcamAutoOrientation
    {
        get => _webcamAutoOrientation;
        set
        {
            if (_webcamAutoOrientation == value) return;
            _webcamAutoOrientation = value;
            OnPropertyChanged();
            _controller.SetWebcamOrientationOptions(_webcamAutoOrientation, _webcamManualRotationOffset, _webcamMirrorOutput);
        }
    }

    public bool WebcamFillFrameMode
    {
        get => _webcamFillFrameMode;
        set
        {
            if (_webcamFillFrameMode == value) return;
            _webcamFillFrameMode = value;
            OnPropertyChanged();
            _controller.SetWebcamFillFrameMode(_webcamFillFrameMode);
        }
    }

    public bool WebcamMirrorLocalPreview
    {
        get => _webcamMirrorLocalPreview;
        set
        {
            if (_webcamMirrorLocalPreview == value) return;
            _webcamMirrorLocalPreview = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WebcamPreviewMirrorScaleX));
        }
    }

    public bool WebcamMirrorOutput
    {
        get => _webcamMirrorOutput;
        set
        {
            if (_webcamMirrorOutput == value) return;
            _webcamMirrorOutput = value;
            OnPropertyChanged();
            _controller.SetWebcamOrientationOptions(_webcamAutoOrientation, _webcamManualRotationOffset, _webcamMirrorOutput);
        }
    }

    public void SetWebcamPreviewActive(bool active) => _controller.SetWebcamPreviewEnabled(active);

    private void RaiseWebcamNavigationChanged()
    {
        OnPropertyChanged(nameof(ShowToolsList));
        OnPropertyChanged(nameof(ShowWebcamWorkspace));
        OnPropertyChanged(nameof(ShowScreenMirrorWorkspace));
        OnPropertyChanged(nameof(ShowPcDisplayWorkspace));
        OnPropertyChanged(nameof(ShowPcRemoteWorkspace));
    }

    private void OnWebcamPreviewFrameReady(byte[] bgraBuffer, int width, int height, ulong generation)
    {
        if (_activeToolsWorkspace != ToolsWorkspaceKind.Webcam) return;
        // Coalesce preview updates: at most ONE frame queued on WPF Dispatcher at a time.
        if (Interlocked.CompareExchange(ref _webcamPreviewPending, 1, 0) != 0) return;

        var needed = width * height * 4;
        if (_webcamPreviewCopy is null || _webcamPreviewCopy.Length < needed)
        {
            _webcamPreviewCopy = new byte[needed];
        }
        Buffer.BlockCopy(bgraBuffer, 0, _webcamPreviewCopy, 0, needed);
        _webcamPreviewW = width;
        _webcamPreviewH = height;
        _webcamPreviewGeneration = generation;

        // Post, not Invoke: this runs on the video decode thread, which must never wait for the UI.
        _dispatcher.Post(() =>
        {
            try
            {
                if (_activeToolsWorkspace != ToolsWorkspaceKind.Webcam || _webcamPreviewCopy is null) return;
                var w = _webcamPreviewW;
                var h = _webcamPreviewH;
                var frameGen = _webcamPreviewGeneration;
                if (_webcamGenerationFacing.TryGetValue(frameGen, out var genFacing) &&
                    !string.Equals(_webcamActivePreviewFacing, genFacing, StringComparison.OrdinalIgnoreCase))
                {
                    _webcamActivePreviewFacing = genFacing;
                    OnPropertyChanged(nameof(WebcamPreviewMirrorScaleX));
                }
                if (_webcamPreviewBitmap is null || _webcamPreviewBitmap.PixelWidth != w || _webcamPreviewBitmap.PixelHeight != h)
                {
                    _webcamPreviewBitmap = new System.Windows.Media.Imaging.WriteableBitmap(
                        w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
                    OnPropertyChanged(nameof(WebcamPreviewBitmap));
                }
                _webcamPreviewBitmap.WritePixels(
                    new System.Windows.Int32Rect(0, 0, w, h), _webcamPreviewCopy, w * 4, 0);
                if (!_hasWebcamPreviewFrame)
                {
                    _hasWebcamPreviewFrame = true;
                    OnPropertyChanged(nameof(HasWebcamPreviewFrame));
                    OnPropertyChanged(nameof(ShowWebcamPreviewPlaceholder));
                }
            }
            finally
            {
                Interlocked.Exchange(ref _webcamPreviewPending, 0);
            }
        });
    }

    private void ClearWebcamPreview()
    {
        _hasWebcamPreviewFrame = false;
        _webcamPreviewGeneration = 0;
        _webcamGenerationFacing.Clear();
        OnPropertyChanged(nameof(HasWebcamPreviewFrame));
        OnPropertyChanged(nameof(ShowWebcamPreviewPlaceholder));
        OnPropertyChanged(nameof(WebcamPreviewPlaceholderTitle));
        OnPropertyChanged(nameof(WebcamPreviewPlaceholderHint));
    }

    private void ApplyWebcamRemoteState(WebcamRemoteState rs)
    {
        _webcamRemoteState = rs;
        if (rs.StreamGeneration > 0 && !string.IsNullOrWhiteSpace(rs.Facing))
        {
            _webcamGenerationFacing[rs.StreamGeneration] = rs.Facing;
            if (_webcamGenerationFacing.Count > 8)
            {
                var cutoff = rs.StreamGeneration > 4 ? rs.StreamGeneration - 4 : 0;
                foreach (var k in _webcamGenerationFacing.Keys.Where(k => k < cutoff).ToList())
                {
                    _webcamGenerationFacing.Remove(k);
                }
            }
            if (!_hasWebcamPreviewFrame || _webcamPreviewGeneration == rs.StreamGeneration)
            {
                _webcamActivePreviewFacing = rs.Facing;
            }
        }
        _webcamZoomValue = Math.Clamp(rs.Zoom, Math.Max(0.5, rs.MinZoom), Math.Max(1.0, rs.MaxZoom));
        OnPropertyChanged(nameof(WebcamActiveCameraText));
        OnPropertyChanged(nameof(WebcamPreviewMirrorScaleX));
        OnPropertyChanged(nameof(CanControlActiveWebcam));
        OnPropertyChanged(nameof(CanPauseOrResumeWebcam));
        OnPropertyChanged(nameof(WebcamPauseResumeLabel));
        OnPropertyChanged(nameof(WebcamMinZoom));
        OnPropertyChanged(nameof(WebcamMaxZoom));
        OnPropertyChanged(nameof(CanAdjustWebcamZoom));
        OnPropertyChanged(nameof(WebcamZoomValue));
        OnPropertyChanged(nameof(WebcamZoomLabel));
        OnPropertyChanged(nameof(CanToggleWebcamFlash));
        OnPropertyChanged(nameof(WebcamFlashButtonLabel));
        OnPropertyChanged(nameof(CanTriggerWebcamFocus));
        OnPropertyChanged(nameof(WebcamEncoderNameText));
        OnPropertyChanged(nameof(IsWebcamQuality480p));
        OnPropertyChanged(nameof(IsWebcamQuality720p));
        OnPropertyChanged(nameof(IsWebcamQuality1080p));
        OnPropertyChanged(nameof(WebcamTileStateLabel));
        OnPropertyChanged(nameof(WebcamStatusDotBrush));
        OnPropertyChanged(nameof(WebcamTileSubtitleText));
        OnPropertyChanged(nameof(WebcamPreviewPlaceholderTitle));
        OnPropertyChanged(nameof(WebcamPreviewPlaceholderHint));
    }

    public bool HasWebcamError =>
        _webcamStatus.State == Nexus.Runtime.Webcam.WebcamSessionState.Error ||
        !string.IsNullOrWhiteSpace(_webcamStatus.LastError);

    public string WebcamActiveErrorText => _webcamStatus.LastError ?? string.Empty;

    public bool HasVirtualCameraSetupNotice =>
        _virtualCameraSnapshot.Availability is not (VirtualCameraAvailability.RegisteredStandby or VirtualCameraAvailability.RegisteredDiagnostic);

    public bool IsVirtualCameraComponentMissing =>
        _virtualCameraSnapshot.IsPlatformSupported && !_virtualCameraSnapshot.IsNativeComponentInstalled;

    public bool CanSetupVirtualCamera =>
        _virtualCameraSnapshot.IsPlatformSupported &&
        _virtualCameraSnapshot.IsNativeComponentInstalled &&
        _virtualCameraSnapshot.Availability is VirtualCameraAvailability.NotRegistered
            or VirtualCameraAvailability.IncompatibleScope
            or VirtualCameraAvailability.Error;

    public string VirtualCameraSetupButtonText =>
        _virtualCameraSnapshot.Availability is VirtualCameraAvailability.IncompatibleScope or VirtualCameraAvailability.Error
            ? "Repair virtual camera"
            : "Set up virtual camera";

    public string VirtualCameraSetupBannerText =>
        !string.IsNullOrWhiteSpace(VirtualCameraNotice)
            ? VirtualCameraNotice
            : !string.IsNullOrWhiteSpace(_virtualCameraSnapshot.LastError)
                ? _virtualCameraSnapshot.LastError!
                : _virtualCameraSnapshot.ActionableHint;

    public string WebcamTileStateLabel
    {
        get
        {
            if (HasWebcamError) return "Error";
            if (_webcamRemoteState.Paused) return "Paused";
            if (_webcamStatus.State == Nexus.Runtime.Webcam.WebcamSessionState.Streaming &&
                _webcamStatus.FramesDecoded > 0 &&
                _webcamStatus.DecodedFps > 0)
            {
                return "Streaming";
            }
            if (_webcamStatus.State == Nexus.Runtime.Webcam.WebcamSessionState.Streaming)
            {
                return "Connecting";
            }
            if (_webcamStatus.State == Nexus.Runtime.Webcam.WebcamSessionState.WaitingForStream)
            {
                return "Starting on phone…";
            }
            if (_webcamStatus.State == Nexus.Runtime.Webcam.WebcamSessionState.Reconnecting)
            {
                return "Reconnecting";
            }
            if (_selectedDevice?.IsAuthenticatedOnline == true)
            {
                return "Ready";
            }
            return _lifecycleState == HostLifecycleState.Running
                ? "Waiting for phone"
                : "Disconnected";
        }
    }

    public string WebcamTileSubtitleText
    {
        get
        {
            var state = WebcamTileStateLabel;
            var phone = _webcamStatus.DeviceName ?? (_selectedDevice?.IsAuthenticatedOnline == true ? _selectedDevice.DeviceName : null);
            return string.IsNullOrWhiteSpace(phone) || phone == "No device paired"
                ? state
                : $"{state} • {phone}";
        }
    }

    public string WebcamConnectedPhoneText =>
        !string.IsNullOrWhiteSpace(_webcamStatus.DeviceName)
            ? _webcamStatus.DeviceName!
            : _selectedDevice?.IsAuthenticatedOnline == true
                ? _selectedDevice.DeviceName
                : "None";

    public string WebcamAndroidStreamingText => _webcamStatus.State switch
    {
        Nexus.Runtime.Webcam.WebcamSessionState.Streaming when _webcamStatus.FramesDecoded > 0 && _webcamStatus.DecodedFps > 0
            => "Streaming (live frames received)",
        Nexus.Runtime.Webcam.WebcamSessionState.Streaming
            => "Connected (awaiting decoded frames)",
        Nexus.Runtime.Webcam.WebcamSessionState.WaitingForStream
            => "Authorized (waiting for video)",
        Nexus.Runtime.Webcam.WebcamSessionState.Reconnecting
            => "Reconnecting…",
        Nexus.Runtime.Webcam.WebcamSessionState.Error
            => "Error",
        _ => "Idle (start from Android)"
    };

    public string WebcamInputFormatText =>
        _webcamStatus.Width > 0 && _webcamStatus.Height > 0
            ? $"{_webcamStatus.Width}×{_webcamStatus.Height}"
            : "—";

    public string WebcamActiveCameraText => string.IsNullOrWhiteSpace(_webcamRemoteState.Facing)
        ? "Controlled on Android"
        : (_webcamRemoteState.Facing.Equals("front", StringComparison.OrdinalIgnoreCase) ? "Front camera" : "Rear camera");
    public string WebcamReceivedFpsText => $"{_webcamStatus.ReceivedFps:F1} fps";
    public string WebcamDecodedFpsText => $"{_webcamStatus.DecodedFps:F1} fps";
    public string WebcamBitrateText => $"{_webcamStatus.BitrateKbps:F0} kbps";
    public string WebcamFrameAgeText => _webcamStatus.LastFrameAgeMs > 0 ? $"{_webcamStatus.LastFrameAgeMs:F0} ms" : "—";

    public string WebcamSessionStatusText => _webcamStatus.State switch
    {
        Nexus.Runtime.Webcam.WebcamSessionState.Streaming when _webcamStatus.FramesDecoded > 0 && _webcamStatus.DecodedFps > 0
            => $"Streaming — {_webcamStatus.DeviceName ?? "Phone"}",
        Nexus.Runtime.Webcam.WebcamSessionState.Streaming
            => $"Connected — waiting for frames ({_webcamStatus.DeviceName ?? "Phone"})",
        Nexus.Runtime.Webcam.WebcamSessionState.WaitingForStream
            => $"Authorized — waiting for {_webcamStatus.DeviceName ?? "phone"}",
        Nexus.Runtime.Webcam.WebcamSessionState.Reconnecting
            => "Reconnecting…",
        Nexus.Runtime.Webcam.WebcamSessionState.Error
            => $"Error: {_webcamStatus.LastError ?? "Unknown"}",
        _ => "Standby (no active phone stream)"
    };

    public string WebcamMetricsText => _webcamStatus.State == Nexus.Runtime.Webcam.WebcamSessionState.Streaming
        ? $"{_webcamStatus.Width}×{_webcamStatus.Height} • Rx {_webcamStatus.PacketsReceived} pkts • Dec {_webcamStatus.FramesDecoded} frames • Drop {_webcamStatus.FramesDropped}"
        : $"Rx {_webcamStatus.PacketsReceived} pkts • Dec {_webcamStatus.FramesDecoded} frames";

    public bool CanStopWebcamSession =>
        _webcamStatus.State is Nexus.Runtime.Webcam.WebcamSessionState.Streaming
            or Nexus.Runtime.Webcam.WebcamSessionState.WaitingForStream
            or Nexus.Runtime.Webcam.WebcamSessionState.Reconnecting;

    private void ApplyWebcamStatus(Nexus.Runtime.Webcam.WebcamStatusSnapshot snapshot)
    {
        _webcamStatus = snapshot;
        OnPropertyChanged(nameof(HasWebcamError));
        OnPropertyChanged(nameof(WebcamActiveErrorText));
        OnPropertyChanged(nameof(WebcamTileStateLabel));
        OnPropertyChanged(nameof(WebcamStatusDotBrush));
        OnPropertyChanged(nameof(WebcamTileSubtitleText));
        OnPropertyChanged(nameof(WebcamConnectedPhoneText));
        OnPropertyChanged(nameof(WebcamAndroidStreamingText));
        OnPropertyChanged(nameof(WebcamInputFormatText));
        OnPropertyChanged(nameof(WebcamReceivedFpsText));
        OnPropertyChanged(nameof(WebcamDecodedFpsText));
        OnPropertyChanged(nameof(WebcamBitrateText));
        OnPropertyChanged(nameof(WebcamFrameAgeText));
        OnPropertyChanged(nameof(WebcamSessionStatusText));
        OnPropertyChanged(nameof(WebcamMetricsText));
        OnPropertyChanged(nameof(CanStopWebcamSession));
        OnPropertyChanged(nameof(CanStartWebcamFromWindows));
        OnPropertyChanged(nameof(CanControlActiveWebcam));
        OnPropertyChanged(nameof(CanPauseOrResumeWebcam));
        OnPropertyChanged(nameof(CanAdjustWebcamZoom));
        OnPropertyChanged(nameof(CanToggleWebcamFlash));
        OnPropertyChanged(nameof(CanTriggerWebcamFocus));
        OnPropertyChanged(nameof(WebcamPreviewPlaceholderTitle));
        OnPropertyChanged(nameof(WebcamPreviewPlaceholderHint));
    }
    public RelayCommand DisableVirtualCameraDiagnosticCommand { get; }
    public AsyncRelayCommand RepairVirtualCameraCommand { get; }
    public AsyncRelayCommand SetupVirtualCameraCommand { get; }
    public RelayCommand CopyVirtualCameraBuildCommand { get; }

    public string VirtualCameraAvailabilityText => _virtualCameraSnapshot.IsPlatformSupported
        ? $"Supported (Windows build {_virtualCameraSnapshot.OsBuild})"
        : $"Unavailable (Windows build {_virtualCameraSnapshot.OsBuild}; requires 22000+)";

    public string VirtualCameraComponentText => _virtualCameraSnapshot.IsNativeComponentInstalled
        ? $"Installed ({_virtualCameraSnapshot.NativeDllPath})"
        : "Not installed (Nexus.VirtualCamera.dll missing)";

    public string VirtualCameraRegistrationText => _virtualCameraSnapshot.StatusText;

    public string VirtualCameraHintText => string.IsNullOrWhiteSpace(_virtualCameraSnapshot.LastError)
        ? _virtualCameraSnapshot.ActionableHint
        : $"{_virtualCameraSnapshot.LastError} — {_virtualCameraSnapshot.ActionableHint}";

    public string VirtualCameraNotice
    {
        get => _virtualCameraNotice;
        private set => SetProperty(ref _virtualCameraNotice, value);
    }

    public bool CanEnableVirtualCameraDiagnostic =>
        _virtualCameraSnapshot.IsPlatformSupported &&
        _virtualCameraSnapshot.IsNativeComponentInstalled &&
        !_virtualCameraSnapshot.IsDiagnosticModeEnabled;

    public bool CanDisableVirtualCameraDiagnostic =>
        _virtualCameraSnapshot.IsPlatformSupported &&
        _virtualCameraSnapshot.IsNativeComponentInstalled &&
        _virtualCameraSnapshot.IsDiagnosticModeEnabled;

    public bool CanRepairVirtualCamera =>
        _virtualCameraSnapshot.IsPlatformSupported &&
        _virtualCameraSnapshot.IsNativeComponentInstalled;

    private void ApplyVirtualCameraSnapshot(VirtualCameraSnapshot snapshot, string notice)
    {
        _virtualCameraSnapshot = snapshot;
        VirtualCameraNotice = notice;
        OnPropertyChanged(nameof(VirtualCameraAvailabilityText));
        OnPropertyChanged(nameof(VirtualCameraComponentText));
        OnPropertyChanged(nameof(VirtualCameraRegistrationText));
        OnPropertyChanged(nameof(VirtualCameraHintText));
        OnPropertyChanged(nameof(HasVirtualCameraSetupNotice));
        OnPropertyChanged(nameof(IsVirtualCameraComponentMissing));
        OnPropertyChanged(nameof(CanSetupVirtualCamera));
        OnPropertyChanged(nameof(VirtualCameraSetupButtonText));
        OnPropertyChanged(nameof(VirtualCameraSetupBannerText));
        OnPropertyChanged(nameof(CanEnableVirtualCameraDiagnostic));
        OnPropertyChanged(nameof(CanDisableVirtualCameraDiagnostic));
        OnPropertyChanged(nameof(CanRepairVirtualCamera));
        OnPropertyChanged(nameof(HasWebcamError));
        OnPropertyChanged(nameof(WebcamActiveErrorText));
        OnPropertyChanged(nameof(CanStartWebcamFromWindows));
        OnPropertyChanged(nameof(WebcamTileStateLabel));
        OnPropertyChanged(nameof(WebcamStatusDotBrush));
        OnPropertyChanged(nameof(WebcamTileSubtitleText));
    }
    public RelayCommand<DeviceViewItem> ManageDeviceCommand { get; }
    public RelayCommand<string> CopyTextCommand { get; }

    public event Action<HostLifecycleState, bool>? TrayStateUpdated;
    public event Action? TroubleshootingRequested;

    public bool IsTransitioning => _isTransitioning;

    public bool StartWithWindows
    {
        get => _desktopSettings.StartWithWindows;
        set
        {
            if (_desktopSettings.StartWithWindows == value) return;
            if (_startupService is not null)
            {
                var (ok, err) = _startupService.SetEnabled(value, _desktopSettings.StartMinimized);
                if (!ok)
                {
                    StartupStatusText = err;
                    OnPropertyChanged(nameof(StartWithWindows));
                    return;
                }
            }
            _desktopSettings = _desktopSettings with { StartWithWindows = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            ReconcileStartupStatus();
        }
    }

    public bool StartMinimized
    {
        get => _desktopSettings.StartMinimized;
        set
        {
            if (_desktopSettings.StartMinimized == value) return;
            _desktopSettings = _desktopSettings with { StartMinimized = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            if (_desktopSettings.StartWithWindows && _startupService is not null)
            {
                var (ok, err) = _startupService.SetEnabled(true, value);
                if (!ok) StartupStatusText = err;
                else ReconcileStartupStatus();
            }
        }
    }

    public bool AutoStartHostOnLaunch
    {
        get => _desktopSettings.AutoStartHostOnLaunch;
        set
        {
            if (_desktopSettings.AutoStartHostOnLaunch == value) return;
            _desktopSettings = _desktopSettings with { AutoStartHostOnLaunch = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public bool MinimizeToTray
    {
        get => _desktopSettings.MinimizeToTray;
        set
        {
            if (_desktopSettings.MinimizeToTray == value) return;
            _desktopSettings = _desktopSettings with { MinimizeToTray = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public bool CloseToTray
    {
        get => _desktopSettings.CloseToTray;
        set
        {
            if (_desktopSettings.CloseToTray == value) return;
            _desktopSettings = _desktopSettings with { CloseToTray = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public string? StartupStatusText { get => _startupStatusText; private set => SetProperty(ref _startupStatusText, value); }
    public string? SettingsNotice { get => _settingsNotice; private set => SetProperty(ref _settingsNotice, value); }
    public bool HasSeenTrayNotice => _desktopSettings.HasSeenTrayNotice;
    public bool IsCloseToTrayPromptVisible { get => _isCloseToTrayPromptVisible; private set => SetProperty(ref _isCloseToTrayPromptVisible, value); }
    public bool DontShowCloseToTrayPromptAgain { get => _dontShowCloseToTrayPromptAgain; set => SetProperty(ref _dontShowCloseToTrayPromptAgain, value); }

    public void SetHideToTrayAction(Action hideToTrayAction) => _hideToTrayAction = hideToTrayAction;

    public void ShowCloseToTrayPrompt()
    {
        DontShowCloseToTrayPromptAgain = false;
        IsCloseToTrayPromptVisible = true;
    }

    private void ConfirmCloseToTrayPrompt()
    {
        if (DontShowCloseToTrayPromptAgain && !_desktopSettings.HasSeenTrayNotice)
        {
            _desktopSettings = _desktopSettings with { HasSeenTrayNotice = true };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged(nameof(HasSeenTrayNotice));
        }
        IsCloseToTrayPromptVisible = false;
        _hideToTrayAction?.Invoke();
    }

    public bool TryMarkFirstTrayNotice()
    {
        if (_desktopSettings.HasSeenTrayNotice) return false;
        _desktopSettings = _desktopSettings with { HasSeenTrayNotice = true };
        _settingsStore.Save(_desktopSettings);
        SettingsNotice = "Nexus has been minimized to the system tray and is still active in the background. Use 'Exit Nexus' from the tray menu or sidebar to stop the host completely.";
        return true;
    }

    private void ReconcileStartupStatus()
    {
        if (_startupService is null)
        {
            StartupStatusText = null;
            return;
        }
        var state = _startupService.GetState();
        StartupStatusText = state.StatusMessage ?? (state.IsRegistered
            ? $"Registered in Windows Startup ({state.RegisteredCommand})"
            : "Not registered in Windows Startup.");
        if (_desktopSettings.StartWithWindows && !state.IsRegistered && !state.IsExternallyDisabled)
        {
            _desktopSettings = _desktopSettings with { StartWithWindows = false };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged(nameof(StartWithWindows));
        }
    }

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

    public SettingsCategory SelectedSettingsCategory
    {
        get => _selectedSettingsCategory;
        set
        {
            if (SetProperty(ref _selectedSettingsCategory, value))
            {
                OnPropertyChanged(nameof(IsSettingsAppearanceSelected));
                OnPropertyChanged(nameof(IsSettingsGeneralSelected));
                OnPropertyChanged(nameof(IsSettingsDevicesSelected));
                OnPropertyChanged(nameof(IsSettingsNotificationsSelected));
                OnPropertyChanged(nameof(IsSettingsFilesSelected));
                OnPropertyChanged(nameof(IsSettingsStorageSelected));
                OnPropertyChanged(nameof(IsSettingsAboutSelected));
            }
        }
    }

    public bool IsSettingsAppearanceSelected { get => _selectedSettingsCategory == SettingsCategory.Appearance; set { if (value) SelectedSettingsCategory = SettingsCategory.Appearance; } }
    public bool IsSettingsGeneralSelected { get => _selectedSettingsCategory == SettingsCategory.General; set { if (value) SelectedSettingsCategory = SettingsCategory.General; } }
    public bool IsSettingsDevicesSelected { get => _selectedSettingsCategory == SettingsCategory.Devices; set { if (value) SelectedSettingsCategory = SettingsCategory.Devices; } }
    public bool IsSettingsNotificationsSelected { get => _selectedSettingsCategory == SettingsCategory.Notifications; set { if (value) SelectedSettingsCategory = SettingsCategory.Notifications; } }
    public bool IsSettingsFilesSelected { get => _selectedSettingsCategory == SettingsCategory.FilesAndSync; set { if (value) SelectedSettingsCategory = SettingsCategory.FilesAndSync; } }
    public bool IsSettingsStorageSelected { get => _selectedSettingsCategory == SettingsCategory.StorageAndPrivacy; set { if (value) SelectedSettingsCategory = SettingsCategory.StorageAndPrivacy; } }
    public bool IsSettingsAboutSelected { get => _selectedSettingsCategory == SettingsCategory.AboutNexus; set { if (value) SelectedSettingsCategory = SettingsCategory.AboutNexus; } }

    private string? _diagnosticReportNotice;

    public string? DiagnosticReportNotice
    {
        get => _diagnosticReportNotice;
        private set => SetProperty(ref _diagnosticReportNotice, value);
    }

    public bool IsTroubleshootingExpanded
    {
        get => _isTroubleshootingExpanded;
        set => SetProperty(ref _isTroubleshootingExpanded, value);
    }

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

    public bool IsDevicePreferencesExpanded
    {
        get => _isDevicePreferencesExpanded;
        set => SetProperty(ref _isDevicePreferencesExpanded, value);
    }

    public string SettingsSearchQuery
    {
        get => _settingsSearchQuery;
        set
        {
            if (SetProperty(ref _settingsSearchQuery, value))
            {
                RefreshSettingsSearchResults();
            }
        }
    }

    public bool HasSettingsSearchQuery => !string.IsNullOrWhiteSpace(_settingsSearchQuery);
    public bool HasSettingsSearchResults => SettingsSearchResults.Count > 0;

    public string ClipboardHistoryCountText => ClipboardHistoryEntries.Count == 1
        ? "1 item stored"
        : $"{ClipboardHistoryEntries.Count} items stored";

    public string TransferHistoryCountText => TransferHistory.Count == 1
        ? "1 entry recorded"
        : $"{TransferHistory.Count} entries recorded";

    private static readonly SettingsSearchItem[] SettingsIndex =
    [
        new("Mode", "Switch between System, Light, or Dark", SettingsCategory.Appearance, "Appearance", "theme dark light system mode color"),
        new("Background pattern", "Show subtle background illustrations", SettingsCategory.Appearance, "Appearance", "wallpaper pattern background doodle"),
        new("Interactive background", "Highlight nearby background icons on hover", SettingsCategory.Appearance, "Appearance", "cursor hover glow illumination highlight"),
        new("Reduced motion", "Minimize animations and transitions", SettingsCategory.Appearance, "Appearance", "motion animation accessibility"),
        new("Start Nexus with Windows", "Launch automatically when you sign in", SettingsCategory.General, "General", "startup boot windows login"),
        new("Start minimized", "Open directly into the system tray", SettingsCategory.General, "General", "minimized tray startup"),
        new("Make Nexus available automatically", "Connect with your paired phone automatically on launch", SettingsCategory.General, "General", "auto host launch connect discoverable"),
        new("Minimize to system tray", "Hide taskbar icon when minimized", SettingsCategory.General, "General", "minimize tray"),
        new("Keep Nexus running when closed", "Stay connected in the background when closing the window", SettingsCategory.General, "General", "close tray background"),
        new("Paired devices", "Pair, disconnect, test, or remove trusted phones", SettingsCategory.Devices, "Devices", "phone pair disconnect remove device trust"),
        new("Show battery & device status", "Display battery level, charging state, and Android version for the selected phone", SettingsCategory.Devices, "Devices", "battery charging telemetry health device info status"),
        new("Control phone media", "Enable opt-in remote playback controls and artwork from the selected phone", SettingsCategory.Devices, "Devices", "media playback music spotify youtube play pause next previous artwork"),
        new("Phone controls", "Enable opt-in remote volume, brightness, Do Not Disturb, torch, and ring mode controls", SettingsCategory.Devices, "Devices", "phone controls volume brightness dnd do not disturb torch flashlight ring vibrate silent audio routing"),
        new("Pause media display on this PC", "Temporarily pause live media display locally on Windows without changing phone sharing", SettingsCategory.Devices, "Devices", "pause media display local pc"),
        new("Hide & discard track titles and artwork on this PC", "Clear and suppress song titles, artist names, and album artwork locally", SettingsCategory.Devices, "Devices", "hide media metadata artwork privacy redaction"),
        new("Mirror phone notifications", "Receive notifications from your paired phone", SettingsCategory.Notifications, "Notifications", "alerts mirror notifications messages sms whatsapp telegram"),
        new("Windows notification pop-ups", "Show desktop alerts for incoming notifications", SettingsCategory.Notifications, "Notifications", "popup toast alert tray"),
        new("Hide notification content", "Redact sensitive notification text", SettingsCategory.Notifications, "Notifications", "privacy redaction hide"),
        new("Pause notification mirroring", "Temporarily pause incoming notifications", SettingsCategory.Notifications, "Notifications", "pause mute notifications"),
        new("Received files destination", "Choose where incoming files are saved", SettingsCategory.FilesAndSync, "Files & Sync", "folder download path destination"),
        new("Auto-accept incoming files", "Save incoming files without prompting", SettingsCategory.FilesAndSync, "Files & Sync", "auto accept files transfer"),
        new("Smart Clipboard", "Synchronize clipboard items with your phone", SettingsCategory.FilesAndSync, "Files & Sync", "clipboard sync auto send receive win+v"),
        new("Secure local clipboard history", "Keep up to 50 encrypted clips for 7 days", SettingsCategory.StorageAndPrivacy, "Storage & Privacy", "clipboard history retention privacy"),
        new("Clear history", "Delete saved clipboard or transfer history", SettingsCategory.StorageAndPrivacy, "Storage & Privacy", "clear delete history storage"),
        new("About Nexus", "Version, repository, open-source licences, and troubleshooting", SettingsCategory.AboutNexus, "About Nexus", "version github license licence about"),
        new("Troubleshoot connection", "Connection availability, test connection, and advanced details", SettingsCategory.AboutNexus, "About Nexus", "port mdns discovery logs fingerprint tls diagnostics host troubleshoot", ExpandTroubleshooting: true)
    ];

    private void RefreshSettingsSearchResults()
    {
        SettingsSearchResults.Clear();
        var q = _settingsSearchQuery.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            foreach (var item in SettingsIndex)
            {
                if (item.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.CategoryLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || item.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    SettingsSearchResults.Add(item);
                }
            }
        }
        OnPropertyChanged(nameof(HasSettingsSearchQuery));
        OnPropertyChanged(nameof(HasSettingsSearchResults));
    }

    private void SelectSettingsSearchItem(SettingsSearchItem? item)
    {
        if (item is null) return;
        SelectedSettingsCategory = item.Category;
        if (item.ExpandTroubleshooting)
        {
            IsTroubleshootingExpanded = true;
            TroubleshootingRequested?.Invoke();
        }
        SettingsSearchQuery = string.Empty;
    }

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

    public CallsTab SelectedCallsTab
    {
        get => _selectedCallsTab;
        set
        {
            if (SetProperty(ref _selectedCallsTab, value))
            {
                OnPropertyChanged(nameof(IsCallsRecentsSelected));
                OnPropertyChanged(nameof(IsCallsContactsSelected));
                OnPropertyChanged(nameof(ShowCallRecentsList));
                OnPropertyChanged(nameof(ShowCallContactsList));
                OnPropertyChanged(nameof(IsCallsEmptyStateVisible));
                OnPropertyChanged(nameof(CallsEmptyHeadline));
                OnPropertyChanged(nameof(CallsEmptyDetail));
            }
        }
    }

    public bool IsCallsRecentsSelected { get => _selectedCallsTab == CallsTab.Recents; set { if (value) SelectedCallsTab = CallsTab.Recents; } }
    public bool IsCallsContactsSelected { get => _selectedCallsTab == CallsTab.Contacts; set { if (value) SelectedCallsTab = CallsTab.Contacts; } }

    public string DialPadInput
    {
        get => _dialPadInput;
        set
        {
            if (SetProperty(ref _dialPadInput, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasDialPadInput));
                OnPropertyChanged(nameof(CanDialNow));
                OnPropertyChanged(nameof(DialMatchedContactLabel));
                OnPropertyChanged(nameof(HasDialMatchedContact));
                DialBackspaceCommand.RaiseCanExecuteChanged();
                ClearDialPadCommand.RaiseCanExecuteChanged();
                DialNumberCommand.RaiseCanExecuteChanged();
                TextNumberCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private string _callsSearchQuery = string.Empty;
    private string? _callsLocalFeedback;
    private string _selectedCallWithKey = CallsProviders.Sim + ":default";
    private Nexus.Runtime.Calls.DeviceCallsSnapshot _callsSnapshot = new(string.Empty, false, false, false, null, [], [], null, false, null, false);

    public ObservableCollection<CallRecentViewItem> FilteredCallRecents { get; } = [];
    public ObservableCollection<CallHistoryGroupView> GroupedCallRecents { get; } = [];
    public ObservableCollection<CallContactViewItem> FilteredCallContacts { get; } = [];
    public ObservableCollection<CallProviderOption> CallWithOptions { get; } = [];
    public ObservableCollection<Nexus.Runtime.Calls.AudioDeviceOption> CallSpeakers { get; } = [];
    public ObservableCollection<Nexus.Runtime.Calls.AudioDeviceOption> CallMicrophones { get; } = [];

    public string CallsSearchQuery
    {
        get => _callsSearchQuery;
        set
        {
            if (SetProperty(ref _callsSearchQuery, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasCallsSearchQuery));
                ClearCallsSearchCommand.RaiseCanExecuteChanged();
                RebuildFilteredCallsLists();
            }
        }
    }

    public bool HasCallsSearchQuery => !string.IsNullOrWhiteSpace(_callsSearchQuery);
    public bool HasDialPadInput => !string.IsNullOrEmpty(_dialPadInput);

    public bool CallsEnabledForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.CallsDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.CallsDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { CallsDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetCallsEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshCallsPresentation();
        }
    }

    public bool CanOperateCalls =>
        _selectedDevice is { IsAuthenticatedOnline: true } &&
        _callsSnapshot.IsConnected &&
        _callsSnapshot.IsSupportedByPeer &&
        CallsEnabledForSelectedDevice &&
        _callsSnapshot.AndroidStatus?.EnabledForHost == true;

    public bool CallsIsReady =>
        CanOperateCalls &&
        (_callsSnapshot.AndroidStatus?.HasCallPhonePermission == true) &&
        (_callsSnapshot.AndroidStatus?.HasPhoneStatePermission == true);

    public bool CanDialNow =>
        CanOperateCalls &&
        CallsProtocolValidator.SanitizeDialableNumber(_dialPadInput) is not null;

    public string CallsStatusPillText
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true }) return "Offline";
            if (!_callsSnapshot.IsSupportedByPeer) return "Update phone app";
            if (!CallsEnabledForSelectedDevice) return "Access off";
            var android = _callsSnapshot.AndroidStatus;
            if (android is null) return "Syncing";
            if (!android.EnabledForHost) return "Off on phone";
            if (!android.HasCallPhonePermission || !android.HasPhoneStatePermission || !android.HasAnswerCallsPermission)
                return "Setup needed";
            return "Ready";
        }
    }

    public string CallsHeaderSubtitle =>
        _selectedDevice is { IsAuthenticatedOnline: true } dev
            ? $"{dev.DeviceName} · {_callsSnapshot.Recents.Count} recents, {_callsSnapshot.Contacts.Count} contacts"
            : "Connect your paired Android phone on Wi-Fi to browse calls and place calls";

    public bool HasCallsSetupBanner
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true }) return false;
            if (!CallsEnabledForSelectedDevice) return true;
            var android = _callsSnapshot.AndroidStatus;
            if (android is null) return false;
            return !android.EnabledForHost ||
                   !android.HasCallLogPermission ||
                   !android.HasContactsPermission ||
                   !android.HasCallPhonePermission ||
                   !android.HasPhoneStatePermission ||
                   !android.HasAnswerCallsPermission ||
                   !android.HasBluetoothConnectPermission;
        }
    }

    public string CallsSetupBannerText
    {
        get
        {
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return string.Empty;
            if (!CallsEnabledForSelectedDevice)
                return $"Turn on the Allow calls toggle above to access {dev.DeviceName}'s recent calls, contacts, and dialer.";
            var android = _callsSnapshot.AndroidStatus;
            if (android is null) return string.Empty;
            if (!android.EnabledForHost)
                return $"Enable 'Phone Calls & Contacts' in Nexus Settings > Permissions & notifications on {dev.DeviceName}.";
            var missing = new List<string>();
            if (!android.HasCallLogPermission) missing.Add("Call log");
            if (!android.HasContactsPermission) missing.Add("Contacts");
            if (!android.HasCallPhonePermission) missing.Add("Make calls");
            if (!android.HasPhoneStatePermission) missing.Add("Call status");
            if (!android.HasAnswerCallsPermission) missing.Add("Answer/End");
            if (!android.HasBluetoothConnectPermission) missing.Add("Nearby devices (Bluetooth)");
            return missing.Count > 0
                ? $"Grant {string.Join(", ", missing)} in Nexus Settings > Permissions on {dev.DeviceName} so incoming/active calls and audio work properly."
                : string.Empty;
        }
    }

    public string CallsRecentsTabLabel => "Recent";
    public string CallsContactsTabLabel => "Contacts";
    public bool HasCallWithOptions => CallWithOptions.Count > 0;
    public string SelectedCallWithProvider => CallWithOptions.FirstOrDefault(o => o.IsSelected)?.Provider ?? CallsProviders.Sim;
    public string? SelectedCallWithSimId => CallWithOptions.FirstOrDefault(o => o.IsSelected)?.SimId;

    public bool ShowCallRecentsList => IsCallsRecentsSelected && FilteredCallRecents.Count > 0;
    public bool ShowCallContactsList => IsCallsContactsSelected && FilteredCallContacts.Count > 0;
    public bool IsCallsEmptyStateVisible =>
        (IsCallsRecentsSelected && FilteredCallRecents.Count == 0) ||
        (IsCallsContactsSelected && FilteredCallContacts.Count == 0);

    public string CallsEmptyHeadline => IsCallsRecentsSelected
        ? (HasCallsSearchQuery ? "No matching calls" : "No call history yet")
        : (HasCallsSearchQuery ? "No matching contacts" : "No contacts synced");

    public string CallsEmptyDetail
    {
        get
        {
            if (HasCallsSearchQuery) return "Try another name or phone number.";
            if (_selectedDevice is not { IsAuthenticatedOnline: true })
                return "Connect your paired phone to sync call history and contacts.";
            if (!CallsEnabledForSelectedDevice)
                return "Turn on the Phone calls switch in the header above to load call history and contacts.";
            if (_callsSnapshot.AndroidStatus is { EnabledForHost: false })
                return "Turn on 'Share recent calls & place calls from PC' on your phone under Nexus Settings > Permissions.";
            return IsCallsRecentsSelected
                ? "Grant Call log permission on your phone and click Refresh."
                : "Grant Contacts permission on your phone and click Refresh.";
        }
    }

    public bool HasLiveCallBanner =>
        CanOperateCalls &&
        _callsSnapshot.LiveCall is { CallState: CallsLiveStates.Ringing or CallsLiveStates.Offhook };

    public bool ShowDialerWorkspace => !HasLiveCallBanner;

    public string LiveCallStatusBadgeText => _callsSnapshot.LiveCall?.CallState switch
    {
        CallsLiveStates.Ringing => "INCOMING CALL",
        CallsLiveStates.Offhook => "ACTIVE CALL",
        _ => "CALL"
    };

    public string LiveCallHeadline => _callsSnapshot.LiveCall is { } live
        ? (live.CallState == CallsLiveStates.Ringing
            ? $"Incoming call: {live.DisplayName ?? live.PhoneNumber ?? "Unknown caller"}"
            : $"Active call: {live.DisplayName ?? live.PhoneNumber ?? "On call"}")
        : string.Empty;

    public string LiveCallSubline => _callsSnapshot.LiveCall is { } live
        ? (live.PhoneNumber is not null && !string.Equals(live.PhoneNumber, live.DisplayName, StringComparison.Ordinal)
            ? live.PhoneNumber
            : (_selectedDevice?.DeviceName ?? "Connected phone"))
        : string.Empty;

    private Nexus.Runtime.Calls.CallsAudioState? _callsAudioState;
    private System.Windows.Threading.DispatcherTimer? _callDurationTimer;
    private DateTimeOffset? _activeCallStartedAt;

    public event Action<bool, bool>? CallsPopupStateChanged; // (showIncoming, showActive)

    public bool CanAnswerLiveCall => _callsSnapshot.LiveCall is { CallState: CallsLiveStates.Ringing, CanAnswer: true };
    public bool CanEndLiveCall => _callsSnapshot.LiveCall is { CallState: not CallsLiveStates.Idle, CanEnd: true };

    public bool IsIncomingCallPopupVisible =>
        CanOperateCalls && _callsSnapshot.LiveCall is { CallState: CallsLiveStates.Ringing };

    public bool IsActiveCallPopupVisible =>
        CanOperateCalls && _callsSnapshot.LiveCall is { CallState: CallsLiveStates.Offhook };

    public string IncomingCallerDisplayName => _callsSnapshot.LiveCall is { } live
        ? (live.DisplayName ?? live.PhoneNumber ?? "Unknown caller")
        : "Unknown caller";

    public string IncomingCallerSubline => _callsSnapshot.LiveCall is { } live
        ? (live.PhoneNumber is not null && !string.Equals(live.PhoneNumber, live.DisplayName, StringComparison.Ordinal)
            ? live.PhoneNumber
            : (_selectedDevice?.DeviceName ?? "Connected phone"))
        : (_selectedDevice?.DeviceName ?? "Connected phone");

    public string ActiveCallerInitials
    {
        get
        {
            var label = IncomingCallerDisplayName.Trim();
            if (string.IsNullOrEmpty(label) || string.Equals(label, "Unknown caller", StringComparison.OrdinalIgnoreCase))
                return "?";
            var parts = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
            return label[0].ToString().ToUpperInvariant();
        }
    }

    public string CallDurationText
    {
        get
        {
            if (_activeCallStartedAt is not { } started) return "00:00";
            var elapsed = DateTimeOffset.UtcNow - started;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            return elapsed.TotalHours >= 1
                ? elapsed.ToString(@"hh\:mm\:ss")
                : elapsed.ToString(@"mm\:ss");
        }
    }

    public bool IsCallHfpReady => _callsAudioState?.IsHfpAudioReady == true;
    public bool IsCallHfpPaired => _callsAudioState?.IsBluetoothPaired == true;
    public bool IsCallHfpEndpointsMissing => _callsAudioState is { IsBluetoothPaired: true, HasHfpEndpoints: false };
    public bool IsCallAudioRelayActive => _callsAudioState?.IsRelayActive == true;
    public bool IsPcCallRoute => _callsAudioState?.CanRequestPhoneAudio == true;
    public bool IsPhoneCallRoute => _callsAudioState?.CanRequestPcAudio == true;
    public string PopupAudioStatus => IsCallAudioRelayActive ? "PC"
        : IsPhoneCallRoute ? "Phone or headset"
        : IsPcCallRoute ? "Check audio" : "Connecting…";
    public bool CanSwitchCallAudio => IsActiveCallPopupVisible &&
        (_callsAudioState?.CanRequestPcAudio == true || _callsAudioState?.CanRequestPhoneAudio == true);
    public string SwitchCallAudioLabel => _callsAudioState?.CanRequestPhoneAudio == true
        ? "Use phone audio" : "Use PC audio";
    public bool IsCallMicCapturing => _callsAudioState?.IsMicCapturing == true;
    public bool IsCallMicMuted => _callsAudioState?.IsMicrophoneMuted == true;
    public bool CanMuteCallMicrophone => _callsAudioState?.CanMuteMicrophone == true;
    public string CallMuteButtonLabel => IsCallMicMuted ? "Unmute mic" : "Mute mic";
    public string CallsAudioStateSummary => _callsAudioState?.StatusSummary ?? "Checking Bluetooth HFP audio...";
    public bool HasCallsAudioStateSummary => !string.IsNullOrWhiteSpace(_callsAudioState?.StatusSummary);
    public bool HasCallAudioDeviceOptions => CallSpeakers.Count > 0 || CallMicrophones.Count > 0;

    public Nexus.Runtime.Calls.AudioDeviceOption? SelectedCallSpeaker
    {
        get
        {
            var id = _desktopSettings.PreferredCallSpeakerEndpointId;
            return CallSpeakers.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? CallSpeakers.FirstOrDefault();
        }
        set
        {
            if (value is null) return;
            var id = string.IsNullOrEmpty(value.Id) ? null : value.Id;
            if (string.Equals(_desktopSettings.PreferredCallSpeakerEndpointId, id, StringComparison.OrdinalIgnoreCase)) return;
            _desktopSettings = _desktopSettings with { PreferredCallSpeakerEndpointId = id };
            _settingsStore.Save(_desktopSettings);
            _controller.SetPreferredCallAudioDevices(id, _desktopSettings.PreferredCallMicrophoneEndpointId);
            OnPropertyChanged();
        }
    }

    public Nexus.Runtime.Calls.AudioDeviceOption? SelectedCallMicrophone
    {
        get
        {
            var id = _desktopSettings.PreferredCallMicrophoneEndpointId;
            return CallMicrophones.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? CallMicrophones.FirstOrDefault();
        }
        set
        {
            if (value is null) return;
            var id = string.IsNullOrEmpty(value.Id) ? null : value.Id;
            if (string.Equals(_desktopSettings.PreferredCallMicrophoneEndpointId, id, StringComparison.OrdinalIgnoreCase)) return;
            _desktopSettings = _desktopSettings with { PreferredCallMicrophoneEndpointId = id };
            _settingsStore.Save(_desktopSettings);
            _controller.SetPreferredCallAudioDevices(_desktopSettings.PreferredCallSpeakerEndpointId, id);
            OnPropertyChanged();
        }
    }

    public string CallAudioRouteCaption =>
        $"Speaker: {_callsAudioState?.SelectedSpeakerName ?? "Default"} · Mic: {_callsAudioState?.SelectedMicrophoneName ?? "Default"}";

    public string CurrentCallSpeaker => _callsAudioState?.SelectedSpeakerName ?? "Default speaker";
    public string CurrentCallMic => _callsAudioState?.SelectedMicrophoneName ?? "Default microphone";

    public string? CallsFeedbackText => !string.IsNullOrWhiteSpace(_callsLocalFeedback)
        ? _callsLocalFeedback
        : _callsSnapshot.LastFeedback;

    public bool CallsFeedbackIsError => !string.IsNullOrWhiteSpace(_callsLocalFeedback) || _callsSnapshot.LastFeedbackIsError;
    public bool HasCallsFeedback => !string.IsNullOrWhiteSpace(CallsFeedbackText);

    public string? DialMatchedContactLabel
    {
        get
        {
            var digits = NormalizeDigits(_dialPadInput);
            if (digits.Length < 3) return null;
            var match = _callsSnapshot.Contacts.FirstOrDefault(c =>
                NormalizeDigits(c.Number).Contains(digits, StringComparison.Ordinal));
            return match is not null ? $"Matches: {match.DisplayName} ({match.NumberType})" : null;
        }
    }

    public bool HasDialMatchedContact => !string.IsNullOrEmpty(DialMatchedContactLabel);

    private void OnCallsChanged() => _dispatcher.Invoke(RefreshCallsPresentation);

    private void RefreshCallsPresentation()
    {
        var devId = _selectedDevice?.DeviceId;
        _callsSnapshot = _controller.GetCallsSnapshot(devId);
        if (_callsSnapshot.LiveCall is not null)
        {
            _callsLocalFeedback = null;
        }
        _callsAudioState = _controller.GetCallsAudioState();
        RebuildCallAudioOptions();
        UpdateCallDurationTimer();
        RebuildCallWithOptions();
        RebuildFilteredCallsLists();

        OnPropertyChanged(nameof(CallsEnabledForSelectedDevice));
        OnPropertyChanged(nameof(CanOperateCalls));
        OnPropertyChanged(nameof(CallsIsReady));
        OnPropertyChanged(nameof(CanDialNow));
        OnPropertyChanged(nameof(CallsStatusPillText));
        OnPropertyChanged(nameof(CallsHeaderSubtitle));
        OnPropertyChanged(nameof(HasCallsSetupBanner));
        OnPropertyChanged(nameof(CallsSetupBannerText));
        OnPropertyChanged(nameof(HasLiveCallBanner));
        OnPropertyChanged(nameof(ShowDialerWorkspace));
        OnPropertyChanged(nameof(LiveCallStatusBadgeText));
        OnPropertyChanged(nameof(LiveCallHeadline));
        OnPropertyChanged(nameof(LiveCallSubline));
        OnPropertyChanged(nameof(CanAnswerLiveCall));
        OnPropertyChanged(nameof(CanEndLiveCall));
        OnPropertyChanged(nameof(IsIncomingCallPopupVisible));
        OnPropertyChanged(nameof(IsActiveCallPopupVisible));
        OnPropertyChanged(nameof(IncomingCallerDisplayName));
        OnPropertyChanged(nameof(IncomingCallerSubline));
        OnPropertyChanged(nameof(ActiveCallerInitials));
        OnPropertyChanged(nameof(CallDurationText));
        OnPropertyChanged(nameof(IsCallHfpReady));
        OnPropertyChanged(nameof(IsCallHfpPaired));
        OnPropertyChanged(nameof(IsCallHfpEndpointsMissing));
        OnPropertyChanged(nameof(IsCallAudioRelayActive));
        OnPropertyChanged(nameof(IsPcCallRoute));
        OnPropertyChanged(nameof(IsPhoneCallRoute));
        OnPropertyChanged(nameof(PopupAudioStatus));
        OnPropertyChanged(nameof(CanSwitchCallAudio));
        OnPropertyChanged(nameof(SwitchCallAudioLabel));
        OnPropertyChanged(nameof(IsCallMicCapturing));
        OnPropertyChanged(nameof(IsCallMicMuted));
        OnPropertyChanged(nameof(CanMuteCallMicrophone));
        OnPropertyChanged(nameof(CallMuteButtonLabel));
        OnPropertyChanged(nameof(CallsAudioStateSummary));
        OnPropertyChanged(nameof(HasCallsAudioStateSummary));
        OnPropertyChanged(nameof(HasCallAudioDeviceOptions));
        OnPropertyChanged(nameof(SelectedCallSpeaker));
        OnPropertyChanged(nameof(SelectedCallMicrophone));
        OnPropertyChanged(nameof(CallAudioRouteCaption));
        OnPropertyChanged(nameof(CurrentCallSpeaker));
        OnPropertyChanged(nameof(CurrentCallMic));
        OnPropertyChanged(nameof(DialMatchedContactLabel));
        OnPropertyChanged(nameof(HasDialMatchedContact));
        OnPropertyChanged(nameof(CallsFeedbackText));
        OnPropertyChanged(nameof(CallsFeedbackIsError));
        OnPropertyChanged(nameof(HasCallsFeedback));
        OnPropertyChanged(nameof(CallsCapability));
        OnPropertyChanged(nameof(HasCallWithOptions));
        OnPropertyChanged(nameof(SelectedCallWithProvider));
        OnPropertyChanged(nameof(SelectedCallWithSimId));
        DialNumberCommand.RaiseCanExecuteChanged();
        TextNumberCommand.RaiseCanExecuteChanged();
        DialBackspaceCommand.RaiseCanExecuteChanged();
        ClearDialPadCommand.RaiseCanExecuteChanged();
        AnswerCallCommand.RaiseCanExecuteChanged();
        EndCallCommand.RaiseCanExecuteChanged();
        ToggleCallMuteCommand.RaiseCanExecuteChanged();
        RefreshCallsCommand.RaiseCanExecuteChanged();
        CallsPopupStateChanged?.Invoke(IsIncomingCallPopupVisible, IsActiveCallPopupVisible);
    }

    private void UpdateCallDurationTimer()
    {
        if (IsActiveCallPopupVisible)
        {
            if (_activeCallStartedAt is null)
            {
                if (_callsSnapshot.LiveCall?.StartedAtUtc is { } raw &&
                    DateTimeOffset.TryParse(raw, out var parsed))
                {
                    _activeCallStartedAt = parsed;
                }
                else
                {
                    _activeCallStartedAt = DateTimeOffset.UtcNow;
                }
            }
            if (_callDurationTimer is null)
            {
                _callDurationTimer = new System.Windows.Threading.DispatcherTimer(
                    TimeSpan.FromSeconds(1),
                    System.Windows.Threading.DispatcherPriority.Background,
                    (_, _) => OnPropertyChanged(nameof(CallDurationText)),
                    System.Windows.Application.Current?.Dispatcher ?? System.Windows.Threading.Dispatcher.CurrentDispatcher);
            }
            if (!_callDurationTimer.IsEnabled) _callDurationTimer.Start();
        }
        else
        {
            _callDurationTimer?.Stop();
            _activeCallStartedAt = null;
        }
    }

    private void ToggleCallMute()
    {
        var (ok, err) = _controller.SetCallMicrophoneMuted(!IsCallMicMuted);
        if (!ok && !string.IsNullOrWhiteSpace(err))
        {
            _callsLocalFeedback = err;
            OnPropertyChanged(nameof(CallsFeedbackText));
            OnPropertyChanged(nameof(CallsFeedbackIsError));
            OnPropertyChanged(nameof(HasCallsFeedback));
        }
    }

    private void RebuildCallAudioOptions()
    {
        UpdateOptions(CallSpeakers, _callsAudioState?.AvailableSpeakers ?? [], _desktopSettings.PreferredCallSpeakerEndpointId);
        UpdateOptions(CallMicrophones, _callsAudioState?.AvailableMicrophones ?? [], _desktopSettings.PreferredCallMicrophoneEndpointId);

        static void UpdateOptions(ObservableCollection<Nexus.Runtime.Calls.AudioDeviceOption> options,
            IReadOnlyList<Nexus.Runtime.Calls.AudioDeviceOption> devices, string? savedId)
        {
            List<Nexus.Runtime.Calls.AudioDeviceOption> next = [];
            if (devices.Count > 0)
            {
                next.Add(new("", "Windows call default"));
                next.AddRange(devices);
                if (!string.IsNullOrEmpty(savedId) && !devices.Any(x => x.Id.Equals(savedId, StringComparison.OrdinalIgnoreCase)))
                    next.Add(new(savedId, "Saved device offline · Using fallback"));
            }
            if (options.SequenceEqual(next)) return;
            options.Clear();
            foreach (var device in next) options.Add(device);
        }
    }

    private void RebuildCallWithOptions()
    {
        var options = new List<CallProviderOption>();
        var android = _callsSnapshot.AndroidStatus;
        if (android?.SimAccounts is { Count: > 0 } sims)
        {
            foreach (var sim in sims)
            {
                var key = $"{CallsProviders.Sim}:{sim.Id}";
                options.Add(new CallProviderOption(key, CallsProviders.Sim, sim.Id, sim.Label, false));
            }
        }
        else
        {
            options.Add(new CallProviderOption($"{CallsProviders.Sim}:default", CallsProviders.Sim, null, "SIM 1", false));
        }

        if (android?.HasWhatsApp == true)
        {
            options.Add(new CallProviderOption(CallsProviders.WhatsApp, CallsProviders.WhatsApp, null, "WhatsApp", false));
        }

        var matchedKey = options.Any(o => string.Equals(o.Key, _selectedCallWithKey, StringComparison.Ordinal))
            ? _selectedCallWithKey
            : options[0].Key;
        _selectedCallWithKey = matchedKey;

        CallWithOptions.Clear();
        foreach (var opt in options)
        {
            CallWithOptions.Add(opt with { IsSelected = string.Equals(opt.Key, matchedKey, StringComparison.Ordinal) });
        }
    }

    private void SelectCallWithOption(CallProviderOption? option)
    {
        if (option is null) return;
        _selectedCallWithKey = option.Key;
        for (var i = 0; i < CallWithOptions.Count; i++)
        {
            var item = CallWithOptions[i];
            var selected = string.Equals(item.Key, _selectedCallWithKey, StringComparison.Ordinal);
            if (item.IsSelected != selected)
            {
                CallWithOptions[i] = item with { IsSelected = selected };
            }
        }
        OnPropertyChanged(nameof(SelectedCallWithProvider));
        OnPropertyChanged(nameof(SelectedCallWithSimId));
    }

    private void RebuildFilteredCallsLists()
    {
        var q = _callsSearchQuery.Trim();
        var qDigits = NormalizeDigits(q);
        var nowLocalDate = DateTimeOffset.Now.LocalDateTime.Date;

        FilteredCallRecents.Clear();
        GroupedCallRecents.Clear();
        CallHistoryGroupView? activeGroup = null;
        foreach (var r in _callsSnapshot.Recents)
        {
            if (q.Length > 0)
            {
                var nameMatch = r.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase);
                var numMatch = r.Number.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                               (qDigits.Length > 0 && NormalizeDigits(r.Number).Contains(qDigits, StringComparison.Ordinal));
                if (!nameMatch && !numMatch) continue;
            }
            var item = ToCallRecentViewItem(r, nowLocalDate, out var groupTitle);
            FilteredCallRecents.Add(item);
            if (activeGroup is null || !string.Equals(activeGroup.Title, groupTitle, StringComparison.Ordinal))
            {
                activeGroup = new CallHistoryGroupView(groupTitle, []);
                GroupedCallRecents.Add(activeGroup);
            }
            activeGroup.Items.Add(item);
        }

        FilteredCallContacts.Clear();
        foreach (var c in _callsSnapshot.Contacts)
        {
            if (q.Length > 0)
            {
                var nameMatch = c.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase);
                var numMatch = c.Number.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                               (qDigits.Length > 0 && NormalizeDigits(c.Number).Contains(qDigits, StringComparison.Ordinal));
                if (!nameMatch && !numMatch) continue;
            }
            FilteredCallContacts.Add(ToCallContactViewItem(c));
        }

        OnPropertyChanged(nameof(CallsRecentsTabLabel));
        OnPropertyChanged(nameof(CallsContactsTabLabel));
        OnPropertyChanged(nameof(ShowCallRecentsList));
        OnPropertyChanged(nameof(ShowCallContactsList));
        OnPropertyChanged(nameof(IsCallsEmptyStateVisible));
        OnPropertyChanged(nameof(CallsEmptyHeadline));
        OnPropertyChanged(nameof(CallsEmptyDetail));
    }

    private void DialPhoneNumberInternal(string rawNumber)
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _callsLocalFeedback = null;
        var (sent, err) = _controller.DialPhoneNumber(dev.DeviceId, rawNumber, SelectedCallWithProvider, SelectedCallWithSimId);
        if (!sent)
        {
            _callsLocalFeedback = err ?? "Unable to dial phone number.";
            OnPropertyChanged(nameof(CallsFeedbackText));
            OnPropertyChanged(nameof(HasCallsFeedback));
        }
    }

    private void OpenSmsForNumberInternal(string rawNumber, string provider)
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _callsLocalFeedback = null;
        var (sent, err) = _controller.OpenSmsForNumber(dev.DeviceId, rawNumber, provider);
        if (!sent)
        {
            _callsLocalFeedback = err ?? "Unable to open messaging on phone.";
            OnPropertyChanged(nameof(CallsFeedbackText));
            OnPropertyChanged(nameof(HasCallsFeedback));
        }
    }

    private async Task AnswerLiveCallAsync()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var (_, err) = await _controller.AnswerPhoneCallAsync(dev.DeviceId);
        if (_selectedDevice?.DeviceId != dev.DeviceId) return;
        if (!string.IsNullOrWhiteSpace(err))
        {
            _callsLocalFeedback = err;
            OnPropertyChanged(nameof(CallsFeedbackText));
            OnPropertyChanged(nameof(HasCallsFeedback));
        }
    }

    private void EndLiveCall()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var (_, err) = _controller.EndPhoneCall(dev.DeviceId);
        if (!string.IsNullOrWhiteSpace(err))
        {
            _callsLocalFeedback = err;
            OnPropertyChanged(nameof(CallsFeedbackText));
            OnPropertyChanged(nameof(HasCallsFeedback));
        }
    }

    private void RefreshCalls()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var (_, msg) = _controller.RequestCallsRefresh(dev.DeviceId);
        _callsLocalFeedback = msg;
        OnPropertyChanged(nameof(CallsFeedbackText));
        OnPropertyChanged(nameof(HasCallsFeedback));
    }

    private void OpenWindowsBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch { }
    }

    private void OpenWindowsPhoneLink()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-phone:") { UseShellExecute = true });
        }
        catch { }
    }

    private static string NormalizeDigits(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsDigit(ch)) sb.Append(ch);
        }
        return sb.ToString();
    }

    private static readonly (string Bg, string Fg)[] CallAvatarPalette =
    [
        ("#3B4028", "#D5DA95"),
        ("#2E3633", "#A5AEAE"),
        ("#3A3428", "#E8B85A"),
        ("#26362E", "#67D196"),
        ("#382D2C", "#E87D75"),
        ("#2C3133", "#F0F1E9")
    ];

    private static (string Bg, string Fg) PickCallAvatarColors(string seed)
    {
        if (string.IsNullOrEmpty(seed)) return CallAvatarPalette[0];
        var hash = 23;
        foreach (var ch in seed)
        {
            hash = unchecked((hash * 31) + ch);
        }
        var idx = Math.Abs(hash) % CallAvatarPalette.Length;
        return CallAvatarPalette[idx];
    }

    private static string GetCallAvatarInitial(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return "#";
        foreach (var ch in displayName.Trim())
        {
            if (char.IsLetter(ch)) return char.ToUpperInvariant(ch).ToString();
        }
        foreach (var ch in displayName.Trim())
        {
            if (char.IsDigit(ch)) return ch.ToString();
        }
        return "#";
    }

    private static CallRecentViewItem ToCallRecentViewItem(CallEntryDto r, DateTime nowLocalDate, out string groupTitle)
    {
        var isMissed = string.Equals(r.CallType, CallEntryTypes.Missed, StringComparison.Ordinal) ||
                       string.Equals(r.CallType, CallEntryTypes.Rejected, StringComparison.Ordinal) ||
                       string.Equals(r.CallType, CallEntryTypes.Blocked, StringComparison.Ordinal);
        var isOutgoing = string.Equals(r.CallType, CallEntryTypes.Outgoing, StringComparison.Ordinal);
        var directionLabel = r.CallType switch
        {
            CallEntryTypes.Outgoing => "Outgoing",
            CallEntryTypes.Incoming => "Incoming",
            CallEntryTypes.Missed => "Missed",
            CallEntryTypes.Rejected => "Declined",
            CallEntryTypes.Blocked => "Blocked",
            _ => "Call"
        };
        var directionSymbol = isOutgoing ? "\u2197" : (isMissed ? "\u21BA" : "\u2199");

        string timeLabel;
        if (DateTimeOffset.TryParse(r.TimestampUtc, out var dto))
        {
            var local = dto.ToLocalTime();
            var localDate = local.LocalDateTime.Date;
            if (localDate == nowLocalDate)
            {
                groupTitle = "Today";
                timeLabel = local.ToString("h:mm tt");
            }
            else if (localDate == nowLocalDate.AddDays(-1))
            {
                groupTitle = "Yesterday";
                timeLabel = "Yesterday";
            }
            else
            {
                groupTitle = localDate.Year == nowLocalDate.Year
                    ? localDate.ToString("ddd, dd MMM")
                    : localDate.ToString("dd MMM yyyy");
                timeLabel = local.ToString("dd MMM");
            }
        }
        else
        {
            groupTitle = "Earlier";
            timeLabel = string.Empty;
        }

        var parts = new List<string>(3) { directionLabel };
        if (!isMissed && r.DurationSeconds > 0)
        {
            parts.Add(r.DurationSeconds >= 60
                ? $"{r.DurationSeconds / 60}m {r.DurationSeconds % 60}s"
                : $"{r.DurationSeconds}s");
        }
        if (!string.IsNullOrEmpty(timeLabel))
        {
            parts.Add(timeLabel);
        }

        var sub = string.Join(" · ", parts);
        var numDisplay = string.IsNullOrWhiteSpace(r.Number) ? "Private" : r.Number;
        var hasCallable = CallsProtocolValidator.SanitizeDialableNumber(r.Number) is not null;
        var primaryLabel = string.IsNullOrWhiteSpace(r.DisplayName) ? numDisplay : r.DisplayName;
        var initial = GetCallAvatarInitial(primaryLabel);
        var (bgHex, fgHex) = PickCallAvatarColors(primaryLabel);
        return new CallRecentViewItem(
            r.Id,
            primaryLabel,
            r.Number,
            numDisplay,
            sub,
            directionSymbol,
            initial,
            bgHex,
            fgHex,
            isOutgoing,
            isMissed,
            hasCallable);
    }

    private static CallContactViewItem ToCallContactViewItem(ContactEntryDto c)
    {
        var initial = GetCallAvatarInitial(c.DisplayName);
        var (bgHex, fgHex) = PickCallAvatarColors(c.DisplayName);
        var hasCallable = CallsProtocolValidator.SanitizeDialableNumber(c.Number) is not null;
        return new CallContactViewItem(c.Id, c.DisplayName, c.Number, c.NumberType, initial, bgHex, fgHex, hasCallable);
    }

    public bool BackgroundPatternEnabled
    {
        get => _desktopSettings.BackgroundPatternEnabled;
        set
        {
            if (_desktopSettings.BackgroundPatternEnabled == value) return;
            _desktopSettings = _desktopSettings with { BackgroundPatternEnabled = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public bool InteractiveDoodleIllumination
    {
        get => _desktopSettings.InteractiveDoodleIllumination;
        set
        {
            if (_desktopSettings.InteractiveDoodleIllumination == value) return;
            _desktopSettings = _desktopSettings with { InteractiveDoodleIllumination = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
        }
    }

    public bool ReducedMotion
    {
        get => _desktopSettings.ReducedMotion;
        set
        {
            if (_desktopSettings.ReducedMotion == value) return;
            _desktopSettings = _desktopSettings with { ReducedMotion = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            SyncMediaProgressTimer();
        }
    }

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
    public CapabilityDescriptor MediaControlsCapability => ResolveMediaCapability();
    public CapabilityDescriptor MultiDeviceCapability => _capabilityRegistry.Resolve(FeatureCapabilityId.MultiDeviceConnections, HasPairedDevices, SelectedDeviceIsOnline);

    public AppThemePreference ThemePreference
    {
        get => _desktopSettings.ThemePreference;
        set
        {
            if (_desktopSettings.ThemePreference == value) return;
            _desktopSettings = _desktopSettings with { ThemePreference = value };
            _settingsStore.Save(_desktopSettings);
            _themeManager?.Apply(value);
            OnPropertyChanged(nameof(ThemePreference));
            OnPropertyChanged(nameof(IsSystemThemeSelected));
            OnPropertyChanged(nameof(IsLightThemeSelected));
            OnPropertyChanged(nameof(IsDarkThemeSelected));
        }
    }

    public bool IsSystemThemeSelected { get => ThemePreference == AppThemePreference.System; set { if (value) ThemePreference = AppThemePreference.System; } }
    public bool IsLightThemeSelected { get => ThemePreference == AppThemePreference.Light; set { if (value) ThemePreference = AppThemePreference.Light; } }
    public bool IsDarkThemeSelected { get => ThemePreference == AppThemePreference.Dark; set { if (value) ThemePreference = AppThemePreference.Dark; } }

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
    public int TrustedCount { get => _trustedCount; private set => SetProperty(ref _trustedCount, value); }
    public int AuthenticatedCount { get => _authenticatedCount; private set => SetProperty(ref _authenticatedCount, value); }

    public DeviceViewItem? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (_suppressNullSelectedDevice && value is null) return;
            if (_selectedDevice?.DeviceId != value?.DeviceId)
            {
                if (_phoneGalleryViewerOpen) ClosePhoneGalleryPreview();
                foreach (var item in PhoneGalleryItems) ReleasePhoneGalleryThumbnail(item);
                PhoneGalleryRows.Clear();
                PhoneGalleryItems.Clear();
            }
            if (SetProperty(ref _selectedDevice, value))
            {
                DisconnectDeviceCommand.RaiseCanExecuteChanged();
                RevokeDeviceCommand.RaiseCanExecuteChanged();
                SendPingCommand.RaiseCanExecuteChanged();
                SendClipboardCommand.RaiseCanExecuteChanged();
                SendSelectedFileCommand.RaiseCanExecuteChanged();
                QuickSendFilesHomeCommand.RaiseCanExecuteChanged();
                LoadStorageAccess();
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
                OnPropertyChanged(nameof(SelectedDeviceDisplayName));
                OnPropertyChanged(nameof(SelectedDeviceStatusLabel));
                OnPropertyChanged(nameof(SelectedDeviceIsOnline));
                OnPropertyChanged(nameof(SelectedDeviceKindLabel));
                OnPropertyChanged(nameof(DropZoneSubtitle));
                OnPropertyChanged(nameof(HomeClipboardSummary));
                OnPropertyChanged(nameof(CanToggleClipboardPauseOnHome));
                OnPropertyChanged(nameof(DeviceTelemetryForSelectedDevice));
                RefreshDeviceTelemetryPresentation();
                OnPropertyChanged(nameof(MediaControlForSelectedDevice));
                RefreshMediaPresentation();
                OnPropertyChanged(nameof(DeviceControlsForSelectedDevice));
                RefreshDeviceControlsPresentation();
                RefreshFindPhonePresentation();
                RefreshCallsPresentation();
                RefreshPcRemotePresentation();
                RefreshCrossControlPresentation();
                OnPropertyChanged(nameof(NotificationsCapability));
                OnPropertyChanged(nameof(FilesCapability));
                OnPropertyChanged(nameof(PhoneStorageCapability));
                OnPropertyChanged(nameof(GalleryCapability));
                OnPropertyChanged(nameof(ClipboardCapability));
                _phoneStorageBackStack.Clear();
                _phoneStorageForwardStack.Clear();
                _phoneStorageBannerNotice = null;
                EnsurePhoneStorageLoaded();
                _selectedGalleryMediaIds.Clear();
                _phoneGalleryBannerNotice = null;
                ApplyPhoneGallerySnapshot(_controller.GetPhoneGallerySnapshot(value?.DeviceId));
                if (_selectedFilesTab == FilesTab.Gallery) EnsurePhoneGalleryLoaded();
            }
        }
    }

    public string SelectedDeviceDisplayName => _selectedDevice?.DeviceName ?? "No device paired";
    public string SelectedDeviceStatusLabel => _selectedDevice?.FriendlyStatus ?? "Not paired";
    public bool SelectedDeviceIsOnline => _selectedDevice?.IsAuthenticatedOnline == true;
    public string SelectedDeviceKindLabel => _selectedDevice?.DeviceKind ?? "Android";
    public bool HasPairedDevices => TrustedCount > 0;
    public bool HasNoPairedDevices => TrustedCount == 0;
    public string DropZoneSubtitle => SelectedDeviceIsOnline
        ? $"Drop files or folders here to send to {SelectedDeviceDisplayName}"
        : (HasPairedDevices ? $"{SelectedDeviceDisplayName} is offline — connect to share files" : "Pair your phone first to start sharing");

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

    public string HeroBatteryLabel => BuildHeroBatteryLabel();
    public string HeroChargingLabel => BuildHeroChargingLabel();
    public string HeroDeviceContextLabel => BuildHeroDeviceContextLabel();
    public int? HeroBatteryPercent => ResolveHeroBatteryPercent();
    public double HeroBatteryBarValue => HeroBatteryPercent ?? 0;
    public string HeroBatteryPercentText => HeroBatteryPercent is { } pct ? $"{pct}%" : "—";
    public string HeroBatteryStatusShort => BuildHeroBatteryStatusShort();
    public string HeroChargingCleanLabel => BuildHeroChargingCleanLabel();
    public string HeroNetworkCleanLabel => BuildHeroNetworkCleanLabel();
    public string HeroOsCleanLabel => BuildHeroOsCleanLabel();
    public System.Windows.Media.Brush HeroBatteryRingBrush => BuildHeroBatteryRingBrush();
    public bool HasHeroBatteryLevel => HeroBatteryPercent is not null;
    public bool IsHeroBatteryCharging => ResolveIsHeroBatteryCharging();
    public bool IsHeroBatteryStale => ResolveIsHeroBatteryStale();

    public string HealthBatteryValueText => BuildHealthBatteryValueText();
    public string HealthBatterySubtext => BuildHealthBatterySubtext();
    public string HealthDeviceIdentityValueText => BuildHealthDeviceIdentityValueText();
    public string HealthDeviceIdentitySubtext => BuildHealthDeviceIdentitySubtext();
    public string HealthLinkQualityValueText => SelectedDeviceIsOnline ? "Connected" : (HasPairedDevices ? "Offline" : "—");
    public string HealthLinkQualitySubtext
    {
        get
        {
            if (!HasPairedDevices) return "Unavailable";
            if (!SelectedDeviceIsOnline) return "Disconnected";
            if (_selectedDevice is { } dev && _lastRttMsByDevice.TryGetValue(dev.DeviceId, out var rtt))
            {
                return $"Encrypted WSS · Last ping {rtt} ms";
            }
            return "Encrypted LAN (WSS)";
        }
    }

    public bool DeviceTelemetryForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return true;
            return !(_desktopSettings.DisabledDeviceTelemetryIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true);
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var disabledList = (_desktopSettings.DisabledDeviceTelemetryIds ?? []).ToList();
            if (value)
            {
                disabledList.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            else if (!disabledList.Contains(dev.DeviceId, StringComparer.Ordinal))
            {
                disabledList.Add(dev.DeviceId);
            }
            _desktopSettings = _desktopSettings with { DisabledDeviceTelemetryIds = disabledList };
            _settingsStore.Save(_desktopSettings);
            _controller.SetDeviceTelemetryEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshDeviceTelemetryPresentation();
        }
    }

    private readonly Dictionary<string, long> _lastRttMsByDevice = new(StringComparer.Ordinal);

    private bool CanRefreshDeviceTelemetry()
    {
        var dev = _selectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline || !DeviceTelemetryForSelectedDevice) return false;
        var snap = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId);
        return snap is null || (snap.SupportedByPeer && !snap.RemoteSharingDisabled);
    }

    private void RefreshDeviceTelemetry()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var (sent, msg) = _controller.RequestDeviceTelemetryRefresh(dev.DeviceId);
        if (!string.IsNullOrWhiteSpace(msg))
        {
            ShowHomeFeedback(msg, isError: !sent);
        }
    }

    private void OnDeviceTelemetryChanged() =>
        _dispatcher.Invoke(() =>
        {
            UpdateDeviceTelemetrySummariesInPlace();
            RefreshDeviceTelemetryPresentation();
            EvaluateAutomationForTelemetry();
            if (_selectedSection == NavSection.Workspace)
            {
                RefreshWorkspaceHealthExtras();
            }
        });

    private void OnMediaStateChanged() =>
        _dispatcher.Invoke(RefreshMediaPresentation);

    private void OnDeviceControlsChanged() =>
        _dispatcher.Invoke(RefreshDeviceControlsPresentation);

    private Nexus.Runtime.Audio.AudioBridgeStatusSnapshot _audioBridgeStatus = new(false, null, null, false, null);

    public bool AudioAsSpeakerActive =>
        _audioBridgeStatus.IsActive &&
        string.Equals(_audioBridgeStatus.Mode, AudioBridgeProtocolConstants.ModePcToPhone, StringComparison.Ordinal);

    public bool AudioPhoneSoundActive =>
        _audioBridgeStatus.IsActive &&
        string.Equals(_audioBridgeStatus.Mode, AudioBridgeProtocolConstants.ModePhoneToPc, StringComparison.Ordinal);

    public bool AudioPhoneMicActive =>
        _audioBridgeStatus.IsActive &&
        string.Equals(_audioBridgeStatus.Mode, AudioBridgeProtocolConstants.ModeMicToPc, StringComparison.Ordinal);

    public bool AudioBridgeActive => _audioBridgeStatus.IsActive;

    public string AudioBridgeModeLabel => _audioBridgeStatus.IsActive
        ? _audioBridgeStatus.Mode switch
        {
            AudioBridgeProtocolConstants.ModePcToPhone => "Streaming PC audio -> Phone",
            AudioBridgeProtocolConstants.ModePhoneToPc => "Streaming Phone sound -> PC",
            AudioBridgeProtocolConstants.ModeMicToPc => "Streaming Phone mic -> PC speakers",
            _ => "Audio bridge active"
        }
        : CanToggleAudioBridge ? "Stream PC, phone audio, or mic" : "Connect phone to stream";

    public bool CanToggleAudioBridge => _selectedDevice is { IsAuthenticatedOnline: true };

    public string? AudioBridgeErrorText => _audioBridgeStatus.LastError;

    private void OnAudioBridgeStatusChanged(Nexus.Runtime.Audio.AudioBridgeStatusSnapshot snapshot)
    {
        _dispatcher.Invoke(() =>
        {
            _audioBridgeStatus = snapshot;
            OnPropertyChanged(nameof(AudioAsSpeakerActive));
            OnPropertyChanged(nameof(AudioPhoneSoundActive));
            OnPropertyChanged(nameof(AudioPhoneMicActive));
            OnPropertyChanged(nameof(AudioBridgeActive));
            OnPropertyChanged(nameof(AudioBridgeModeLabel));
            OnPropertyChanged(nameof(AudioBridgeErrorText));
            OnPropertyChanged(nameof(CanToggleAudioBridge));
            TogglePhoneAsSpeakerCommand.RaiseCanExecuteChanged();
            TogglePhoneSoundOnPcCommand.RaiseCanExecuteChanged();
            TogglePhoneMicOnPcCommand.RaiseCanExecuteChanged();
            StopAudioBridgeCommand.RaiseCanExecuteChanged();
        });
    }

    private void ToggleAudioBridgeMode(string mode)
    {
        if (_audioBridgeStatus.IsActive &&
            string.Equals(_audioBridgeStatus.Mode, mode, StringComparison.Ordinal))
        {
            _controller.StopAudioBridgeSession();
            return;
        }

        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        if (!_controller.StartAudioBridgeSession(dev.DeviceId, mode, out var err) && !string.IsNullOrWhiteSpace(err))
        {
            _audioBridgeStatus = _audioBridgeStatus with { LastError = err };
            OnPropertyChanged(nameof(AudioBridgeErrorText));
        }
    }

    private void UpdateDeviceTelemetrySummariesInPlace()
    {
        var snaps = _controller.GetDeviceTelemetrySnapshots();
        for (var i = 0; i < Devices.Count; i++)
        {
            var item = Devices[i];
            snaps.TryGetValue(item.DeviceId, out var tSnap);
            var summary = (!item.IsRevoked && tSnap is { WindowsEnabled: true, RemoteSharingDisabled: false, LatestTelemetry: { } info })
                ? BuildCompactTelemetrySummary(info, tSnap)
                : null;
            if (string.Equals(item.TelemetrySummary, summary, StringComparison.Ordinal)) continue;
            var updated = item with { TelemetrySummary = summary };
            var wasSelected = _selectedDevice is { } cur && string.Equals(cur.DeviceId, item.DeviceId, StringComparison.Ordinal);
            _suppressNullSelectedDevice = true;
            try
            {
                Devices[i] = updated;
                var activeIdx = ActiveDevices.IndexOf(item);
                if (activeIdx >= 0)
                {
                    ActiveDevices[activeIdx] = updated;
                }
            }
            finally
            {
                _suppressNullSelectedDevice = false;
            }
            if (wasSelected)
            {
                SelectedDevice = updated;
            }
        }
    }

    private void RefreshDeviceTelemetryPresentation()
    {
        OnPropertyChanged(nameof(HeroBatteryLabel));
        OnPropertyChanged(nameof(HeroChargingLabel));
        OnPropertyChanged(nameof(HeroDeviceContextLabel));
        OnPropertyChanged(nameof(HeroBatteryPercent));
        OnPropertyChanged(nameof(HeroBatteryBarValue));
        OnPropertyChanged(nameof(HeroBatteryPercentText));
        OnPropertyChanged(nameof(HeroBatteryStatusShort));
        OnPropertyChanged(nameof(HeroChargingCleanLabel));
        OnPropertyChanged(nameof(HeroNetworkCleanLabel));
        OnPropertyChanged(nameof(HeroOsCleanLabel));
        OnPropertyChanged(nameof(HeroBatteryRingBrush));
        OnPropertyChanged(nameof(HasHeroBatteryLevel));
        OnPropertyChanged(nameof(IsHeroBatteryCharging));
        OnPropertyChanged(nameof(IsHeroBatteryStale));
        OnPropertyChanged(nameof(HealthBatteryValueText));
        OnPropertyChanged(nameof(HealthBatterySubtext));
        OnPropertyChanged(nameof(HealthDeviceIdentityValueText));
        OnPropertyChanged(nameof(HealthDeviceIdentitySubtext));
        OnPropertyChanged(nameof(HealthLinkQualityValueText));
        OnPropertyChanged(nameof(HealthLinkQualitySubtext));
        OnPropertyChanged(nameof(DeviceTelemetryCapability));
        OnPropertyChanged(nameof(DeviceHealthCapability));
        RefreshWorkspaceHealthExtras();
        RefreshDeviceTelemetryCommand.RaiseCanExecuteChanged();
    }

    private CapabilityDescriptor ResolveTelemetryCapability(FeatureCapabilityId id)
    {
        var baseDesc = _capabilityRegistry.Resolve(id, HasPairedDevices, SelectedDeviceIsOnline);
        if (!baseDesc.CanOperate || _selectedDevice is not { } dev)
        {
            return baseDesc;
        }
        var snap = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId);
        if (!DeviceTelemetryForSelectedDevice)
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PlannedNotImplemented,
                StatusLabel = "Turned off",
                DetailText = $"Battery & device telemetry is turned off for {dev.DeviceName} in Windows Settings.",
                CanOperate = false
            };
        }
        if (snap is { RemoteSharingDisabled: true })
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PermissionRequired,
                StatusLabel = "Off on phone",
                DetailText = $"Battery & device status sharing is turned off on {dev.DeviceName}. Enable it in Nexus Android Privacy settings.",
                CanOperate = false
            };
        }
        if (snap is { SupportedByPeer: false })
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PlannedNotImplemented,
                StatusLabel = "Unsupported by phone",
                DetailText = $"Update Nexus on {dev.DeviceName} to support device.info.v1 telemetry.",
                CanOperate = false
            };
        }
        return baseDesc;
    }

    private static string BuildCompactTelemetrySummary(DeviceInfoPayload info, DeviceTelemetryState state)
    {
        var modelLabel = string.IsNullOrWhiteSpace(info.Model) ? info.DeviceName : info.Model!;
        var batteryLabel = info.BatteryPercent is { } pct
            ? $"{pct}%"
            : (info.BatteryPresent == false ? "AC" : "—");
        return state.IsStale && !state.IsConnected
            ? $"{modelLabel} · Android {info.AndroidVersion} · Last known {batteryLabel}"
            : $"{modelLabel} · Android {info.AndroidVersion} · {batteryLabel}";
    }

    private DeviceTelemetryState? SelectedTelemetrySnapshot =>
        _selectedDevice is { } dev ? _controller.GetDeviceTelemetrySnapshot(dev.DeviceId) : null;

    private int? ResolveHeroBatteryPercent()
    {
        if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return null;
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return null;
        if (info.BatteryPresent == false || info.BatteryPercent is not { } pct) return null;
        return Math.Clamp(pct, 0, 100);
    }

    private bool ResolveIsHeroBatteryStale()
    {
        if (ResolveHeroBatteryPercent() is null) return false;
        var snap = SelectedTelemetrySnapshot;
        return snap is { IsStale: true, IsConnected: false };
    }

    private bool ResolveIsHeroBatteryCharging()
    {
        if (ResolveHeroBatteryPercent() is null) return false;
        var snap = SelectedTelemetrySnapshot;
        if (snap is null || !snap.IsConnected || snap.IsStale || snap.RemoteSharingDisabled) return false;
        return string.Equals(snap.LatestTelemetry?.ChargingState, DeviceChargingStates.Charging, StringComparison.Ordinal);
    }

    private string BuildHeroBatteryLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Battery: —";
        if (!DeviceTelemetryForSelectedDevice) return "Battery: Off";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true }) return "Battery: Off on phone";
        if (snap?.LatestTelemetry is not { } info)
        {
            return SelectedDeviceIsOnline && snap is { SupportedByPeer: false }
                ? "Battery: Unsupported"
                : "Battery: —";
        }
        if (info.BatteryPresent == false) return "Battery: Not present";
        if (info.BatteryPercent is not { } pct) return "Battery: Unavailable";
        var saver = info.PowerSaveMode == true ? " · Saver" : string.Empty;
        return snap.IsStale && !snap.IsConnected
            ? $"Battery: Offline ({pct}%)"
            : $"Battery: {pct}%{saver}";
    }

    private string BuildHeroChargingLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return "Charging: —";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return "Charging: —";
        return FormatChargingLabel(info.ChargingState, info.PowerSource, includePrefix: true);
    }

    private string BuildHeroBatteryStatusShort()
    {
        if (!HasPairedDevices || _selectedDevice is null || !SelectedDeviceIsOnline) return "Offline";
        if (!DeviceTelemetryForSelectedDevice) return "Hidden";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return "Connected";
        return info.ChargingState switch
        {
            DeviceChargingStates.Full => "Charged",
            DeviceChargingStates.Charging => "Charging",
            DeviceChargingStates.Discharging => "On battery",
            _ => "Connected"
        };
    }

    private string BuildHeroChargingCleanLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null || !SelectedDeviceIsOnline) return "Offline";
        if (!DeviceTelemetryForSelectedDevice) return "Hidden";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return "—";
        return info.ChargingState switch
        {
            DeviceChargingStates.Full => "Fully charged",
            DeviceChargingStates.Charging => "Charging",
            DeviceChargingStates.Discharging => "On battery",
            _ => "—"
        };
    }

    private string BuildHeroNetworkCleanLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null || !SelectedDeviceIsOnline) return "Offline";
        var snap = SelectedTelemetrySnapshot;
        if (snap?.LatestTelemetry is not { } info) return "LAN connected";
        var netLabel = FormatNetworkLabel(info.NetworkTransport);
        return string.IsNullOrEmpty(netLabel) ? "LAN connected" : netLabel;
    }

    private string BuildHeroOsCleanLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "—";
        var snap = SelectedTelemetrySnapshot;
        if (snap?.LatestTelemetry is not { } info || string.IsNullOrWhiteSpace(info.AndroidVersion)) return "Android";
        return $"Android {info.AndroidVersion}";
    }

    private System.Windows.Media.Brush BuildHeroBatteryRingBrush()
    {
        if (!SelectedDeviceIsOnline || HeroBatteryPercent is not { } pct)
        {
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x52, 0x5B, 0x5D));
        }
        if (pct < 15)
        {
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5, 0x53, 0x4B));
        }
        if (pct < 30)
        {
            return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF5, 0xC5, 0x42));
        }
        return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x25, 0xD3, 0x66));
    }

    private string BuildHeroDeviceContextLabel()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Telemetry unavailable";
        if (!DeviceTelemetryForSelectedDevice) return "Hidden on this PC";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true }) return "Sharing off on phone";
        if (SelectedDeviceIsOnline && snap is { SupportedByPeer: false }) return "Telemetry unavailable (update Android app)";
        if (snap?.LatestTelemetry is not { } info)
        {
            return SelectedDeviceIsOnline ? "Waiting for phone telemetry..." : "Offline";
        }
        var parts = new List<string> { $"Android {info.AndroidVersion}" };
        var netLabel = FormatNetworkLabel(info.NetworkTransport);
        if (!string.IsNullOrEmpty(netLabel)) parts.Add(netLabel);
        if (snap.IsStale && !snap.IsConnected && snap.LastReceivedAtUtc is { } lastAt)
        {
            parts.Add($"Last known {lastAt.ToLocalTime():t}");
        }
        return string.Join(" · ", parts);
    }

    private System.Windows.Threading.DispatcherTimer? _mediaProgressTimer;
    private bool _isWindowVisibleForMedia = true;
    private readonly Dictionary<string, (string ArtworkHash, BitmapSource Image)> _decodedArtworkCache = new(StringComparer.Ordinal);
    private BitmapSource? _currentMediaArtworkImage;

    public bool MediaControlForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.MediaControlDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.MediaControlDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
                PurgeDecodedArtworkForDevice(dev.DeviceId);
            }
            _desktopSettings = _desktopSettings with { MediaControlDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetMediaControlsEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshMediaPresentation();
        }
    }

    public bool IsMediaDisplayPausedLocally
    {
        get => _desktopSettings.IsMediaDisplayPausedLocally;
        set
        {
            if (_desktopSettings.IsMediaDisplayPausedLocally == value) return;
            _desktopSettings = _desktopSettings with { IsMediaDisplayPausedLocally = value };
            _settingsStore.Save(_desktopSettings);
            if (value)
            {
                _decodedArtworkCache.Clear();
                _currentMediaArtworkImage = null;
            }
            _controller.SetMediaDisplayPausedLocally(value);
            OnPropertyChanged();
            RefreshMediaPresentation();
        }
    }

    public bool HideMediaMetadata
    {
        get => _desktopSettings.HideMediaMetadata;
        set
        {
            if (_desktopSettings.HideMediaMetadata == value) return;
            _desktopSettings = _desktopSettings with { HideMediaMetadata = value };
            _settingsStore.Save(_desktopSettings);
            if (value)
            {
                _decodedArtworkCache.Clear();
                _currentMediaArtworkImage = null;
            }
            _controller.SetHideMediaMetadata(value);
            OnPropertyChanged();
            RefreshMediaPresentation();
        }
    }

    public void SetWindowVisibleForMedia(bool isVisible)
    {
        if (_isWindowVisibleForMedia == isVisible) return;
        _isWindowVisibleForMedia = isVisible;
        SyncMediaProgressTimer();
        if (isVisible)
        {
            RefreshMediaProgressDisplay();
        }
    }

    private DeviceMediaState? SelectedMediaSnapshot =>
        _selectedDevice is { } dev ? _controller.GetMediaState(dev.DeviceId) : null;

    private MediaSessionItem? ResolveVisibleActiveMediaSession()
    {
        if (!HasPairedDevices || _selectedDevice is not { IsAuthenticatedOnline: true }) return null;
        if (!MediaControlForSelectedDevice || IsMediaDisplayPausedLocally) return null;
        var state = SelectedMediaSnapshot;
        if (state is null || !state.IsConnected || !state.SupportedByPeer) return null;
        if (state.RemoteStatus is { } rs &&
            !string.Equals(rs.SharingStatus, MediaSharingStatuses.Enabled, StringComparison.Ordinal))
        {
            return null;
        }
        var sessions = state.LatestState?.Sessions;
        if (sessions is null || sessions.Count == 0) return null;
        var chosenKey = state.SelectedSessionKey ?? state.LatestState?.ActiveSessionKey;
        return sessions.FirstOrDefault(s => string.Equals(s.SessionKey, chosenKey, StringComparison.Ordinal))
            ?? sessions[0];
    }

    public bool MediaHasActiveSession => ResolveVisibleActiveMediaSession() is not null;
    public bool MediaShowSessionPicker => ActiveMediaSessions.Count > 1;
    public bool CanOfferQuickEnableMedia =>
        HasPairedDevices &&
        SelectedDeviceIsOnline &&
        !MediaControlForSelectedDevice &&
        (SelectedMediaSnapshot is null || SelectedMediaSnapshot.SupportedByPeer);
    public bool CanRefreshMediaButton =>
        _selectedDevice is { IsAuthenticatedOnline: true } &&
        MediaControlForSelectedDevice &&
        !IsMediaDisplayPausedLocally &&
        SelectedMediaSnapshot is { SupportedByPeer: true };

    private double _homeMediaVolumePercent;
    private double _homeBrightnessPercent;
    private bool _isVolumeDragging;
    private bool _isBrightnessDragging;
    private bool _isPhoneControlsHighlighted;
    private CancellationTokenSource? _phoneControlsHighlightCts;

    public bool IsPhoneControlsHighlighted
    {
        get => _isPhoneControlsHighlighted;
        private set => SetProperty(ref _isPhoneControlsHighlighted, value);
    }

    private void OpenPhoneControls()
    {
        SelectedSection = NavSection.Home;
        if (_selectedDevice is { IsAuthenticatedOnline: true } dev)
        {
            if (!DeviceControlsForSelectedDevice && SelectedDeviceControlsSnapshot?.SupportedByPeer == true)
            {
                EnableDeviceControlsQuick();
            }
            else
            {
                _controller.RequestDeviceControlsRefresh(dev.DeviceId);
            }
            ShowHomeFeedback("Phone controls panel is active on the right column.", isError: false);
        }
        else
        {
            ShowHomeFeedback("Connect your Android phone first to control volume, brightness, DND, or torch.", isError: true);
        }

        _phoneControlsHighlightCts?.Cancel();
        _phoneControlsHighlightCts?.Dispose();
        _phoneControlsHighlightCts = new CancellationTokenSource();
        var ct = _phoneControlsHighlightCts.Token;
        IsPhoneControlsHighlighted = true;
        _ = Task.Delay(1800, ct).ContinueWith(_ =>
        {
            if (!ct.IsCancellationRequested)
            {
                _dispatcher.Invoke(() => IsPhoneControlsHighlighted = false);
            }
        }, TaskScheduler.Default);
    }

    private DeviceFindPhoneState? ActiveFindPhoneSnapshot =>
        _selectedDevice is { } dev ? _controller.GetFindPhoneSnapshot(dev.DeviceId) : null;

    public bool CanTriggerFindPhone =>
        _selectedDevice is { IsAuthenticatedOnline: true } &&
        ActiveFindPhoneSnapshot is { IsSupported: true, EnabledForHost: true, IsBusy: false };

    public bool FindPhoneIsRinging => ActiveFindPhoneSnapshot?.IsRinging == true;

    public string FindPhoneTileLabel => FindPhoneIsRinging
        ? $"Stop ({ActiveFindPhoneSnapshot?.RemainingSeconds ?? 0}s)"
        : "Find phone";

    public string FindPhoneActionButtonLabel => FindPhoneIsRinging ? "Stop ringing" : "Ring device";

    public string FindPhoneToolTip =>
        _selectedDevice is not { IsAuthenticatedOnline: true }
            ? "Connect your phone to ring it remotely."
            : ActiveFindPhoneSnapshot is { IsSupported: false }
                ? "Update Nexus on your phone to use Find My Phone."
                : ActiveFindPhoneSnapshot is { EnabledForHost: false }
                    ? "Disabled on phone settings for this PC."
                    : FindPhoneIsRinging
                        ? "Phone alarm is ringing. Click to stop."
                        : "Ring phone at alarm volume even when on silent.";

    private void OnFindPhoneStateChanged() =>
        _dispatcher.Invoke(RefreshFindPhonePresentation);

    private void RefreshFindPhonePresentation()
    {
        OnPropertyChanged(nameof(CanTriggerFindPhone));
        OnPropertyChanged(nameof(FindPhoneIsRinging));
        OnPropertyChanged(nameof(FindPhoneTileLabel));
        OnPropertyChanged(nameof(FindPhoneActionButtonLabel));
        OnPropertyChanged(nameof(FindPhoneToolTip));
        TriggerFindPhoneCommand.RaiseCanExecuteChanged();
    }

    private void TriggerFindPhone()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var shouldStart = !FindPhoneIsRinging;
        var (sent, msg) = shouldStart
            ? _controller.TriggerFindPhoneRing(dev.DeviceId, durationSeconds: 60, flashTorch: true)
            : _controller.StopFindPhoneRing(dev.DeviceId);
        ShowHomeFeedback(msg, isError: !sent);
        RefreshFindPhonePresentation();
    }
    private DateTimeOffset _suppressVolumeEchoUntilUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _suppressBrightnessEchoUntilUtc = DateTimeOffset.MinValue;
    private int? _pendingVolumeTargetPercent;
    private int? _pendingBrightnessTargetPercent;
    private System.Threading.Timer? _volumeDebounceTimer;
    private System.Threading.Timer? _brightnessDebounceTimer;

    public bool DeviceControlsForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.DeviceControlsDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.DeviceControlsDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { DeviceControlsDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetDeviceControlsEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshDeviceControlsPresentation();
        }
    }

    private DeviceControlsSnapshot? SelectedDeviceControlsSnapshot =>
        _selectedDevice is { } dev ? _controller.GetDeviceControlSnapshot(dev.DeviceId) : null;

    private DeviceControlsStatePayload? ActivePhoneControlsState
    {
        get
        {
            if (!HasPairedDevices || _selectedDevice is not { IsAuthenticatedOnline: true }) return null;
            if (!DeviceControlsForSelectedDevice) return null;
            var snap = SelectedDeviceControlsSnapshot;
            if (snap is null || !snap.IsConnected || !snap.SupportedByPeer) return null;
            if (snap.RemoteStatus is { } rs &&
                !string.Equals(rs.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                return null;
            }
            return snap.LatestState;
        }
    }

    public bool CanOfferQuickEnableDeviceControls =>
        HasPairedDevices &&
        SelectedDeviceIsOnline &&
        !DeviceControlsForSelectedDevice &&
        (SelectedDeviceControlsSnapshot is null || SelectedDeviceControlsSnapshot.SupportedByPeer);

    public bool CanRefreshPhoneControls =>
        _selectedDevice is { IsAuthenticatedOnline: true } &&
        DeviceControlsForSelectedDevice &&
        SelectedDeviceControlsSnapshot is { SupportedByPeer: true };

    public bool CanOperatePhoneControls => ActivePhoneControlsState is not null;
    public bool CanAdjustPhoneVolume => ActivePhoneControlsState is not null;
    public bool CanAdjustPhoneBrightness => ActivePhoneControlsState is { BrightnessWritable: true };
    public bool CanTogglePhoneAudioRoute => ActivePhoneControlsState is { InCallRoutingSupported: true };
    public bool CanTogglePhoneTorch => ActivePhoneControlsState is { TorchSupported: true, TorchAvailable: true };

    public string PhoneControlsBadgeText
    {
        get
        {
            if (!HasPairedDevices || _selectedDevice is null) return "Not paired";
            if (!SelectedDeviceIsOnline) return "Offline";
            if (!DeviceControlsForSelectedDevice) return "Off";
            var snap = SelectedDeviceControlsSnapshot;
            if (snap is { SupportedByPeer: false }) return "Unsupported";
            if (snap?.RemoteStatus is { } rs &&
                !string.Equals(rs.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                return "Off on phone";
            }
            return ActivePhoneControlsState is not null ? "Live" : "Syncing";
        }
    }

    public double HomeMediaVolumePercent
    {
        get => _homeMediaVolumePercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (Math.Abs(_homeMediaVolumePercent - clamped) < 0.01) return;
            _homeMediaVolumePercent = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HomeMediaVolumeLabel));
            if (CanAdjustPhoneVolume)
            {
                ScheduleVolumeDispatch((int)clamped);
            }
        }
    }

    public double HomeBrightnessPercent
    {
        get => _homeBrightnessPercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (Math.Abs(_homeBrightnessPercent - clamped) < 0.01) return;
            _homeBrightnessPercent = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HomeBrightnessLabel));
            if (CanAdjustPhoneBrightness)
            {
                ScheduleBrightnessDispatch((int)clamped);
            }
        }
    }

    public string HomeMediaVolumeLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return "—";
            return st.MediaMuted || (int)_homeMediaVolumePercent == 0
                ? "Muted"
                : $"{(int)_homeMediaVolumePercent}%";
        }
    }

    public string HomeBrightnessLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return "—";
            if (!st.BrightnessWritable) return "Permission req.";
            var pctText = $"{(int)_homeBrightnessPercent}%";
            return st.BrightnessAuto == true ? $"{pctText} · Auto" : pctText;
        }
    }

    public string HomeAudioRouteLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return DeviceControlsForSelectedDevice ? "Unavailable" : "Turned off";
            var label = st.AudioRoute switch
            {
                DeviceAudioRoutes.Speaker => "Phone speaker",
                DeviceAudioRoutes.Bluetooth => "Bluetooth audio",
                DeviceAudioRoutes.WiredHeadset => "Wired headset",
                DeviceAudioRoutes.UsbAudio => "USB audio",
                DeviceAudioRoutes.Earpiece => "Earpiece",
                _ => "Unknown"
            };
            return st.InCallRoutingSupported ? $"{label} · Call" : label;
        }
    }

    public string HomeAudioRouteTooltip
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return "Enable Phone controls to view active Android audio output.";
            return st.InCallRoutingSupported
                ? "Active call detected: click to toggle speakerphone vs headset/earpiece."
                : "Shows current Android audio output route. Android restricts non-call output switching to the OS media switcher.";
        }
    }

    public bool HomeDndEnabled => ActivePhoneControlsState?.DndEnabled == true;
    public string HomeDndLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return DeviceControlsForSelectedDevice ? "Unavailable" : "Turned off";
            if (!st.DndAccessGranted) return "Permission req.";
            return st.DndEnabled ? "On" : "Off";
        }
    }

    public bool HomeTorchEnabled => ActivePhoneControlsState?.TorchEnabled == true;
    public string HomeTorchLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return DeviceControlsForSelectedDevice ? "Unavailable" : "Turned off";
            if (!st.TorchSupported) return "Unsupported";
            if (!st.TorchAvailable) return "Camera in use";
            return st.TorchEnabled ? "On" : "Off";
        }
    }

    public bool IsPhoneRingNormal =>
        string.Equals(ActivePhoneControlsState?.RingMode, DeviceRingModes.Normal, StringComparison.Ordinal);
    public bool IsPhoneRingVibrate =>
        string.Equals(ActivePhoneControlsState?.RingMode, DeviceRingModes.Vibrate, StringComparison.Ordinal);
    public bool IsPhoneRingSilent =>
        string.Equals(ActivePhoneControlsState?.RingMode, DeviceRingModes.Silent, StringComparison.Ordinal);

    public string HomeRingModeLabel
    {
        get
        {
            var st = ActivePhoneControlsState;
            if (st is null) return DeviceControlsForSelectedDevice ? "Unavailable" : "Turned off";
            return st.RingMode switch
            {
                DeviceRingModes.Normal => "Sound",
                DeviceRingModes.Vibrate => "Vibrate",
                DeviceRingModes.Silent => "Silent",
                _ => "Unknown"
            };
        }
    }

    public string PhoneControlsFooterText
    {
        get
        {
            var fb = SelectedDeviceControlsSnapshot?.LastCommandFeedback;
            if (fb is { IsError: true } &&
                !string.IsNullOrWhiteSpace(fb.Message) &&
                DateTimeOffset.UtcNow - fb.OccurredAtUtc <= TimeSpan.FromSeconds(6))
            {
                return fb.Message;
            }
            if (!HasPairedDevices || _selectedDevice is null)
            {
                return "Pair your phone to adjust volume, brightness, Do Not Disturb, torch, and ring mode.";
            }
            if (!SelectedDeviceIsOnline)
            {
                return $"Connect {_selectedDevice.DeviceName} over LAN to unlock live phone controls.";
            }
            if (!DeviceControlsForSelectedDevice)
            {
                return $"Click Enable to control {_selectedDevice.DeviceName}'s volume, brightness, DND, torch, and ring mode.";
            }
            var snap = SelectedDeviceControlsSnapshot;
            if (snap is { SupportedByPeer: false })
            {
                return $"Update Nexus on {_selectedDevice.DeviceName} to support device.controls.v1.";
            }
            if (snap?.RemoteStatus is { } rs &&
                !string.Equals(rs.Status, DeviceControlsSharingStatuses.Enabled, StringComparison.Ordinal))
            {
                return $"Enable Share phone controls in Nexus on {_selectedDevice.DeviceName}.";
            }
            if (snap?.LatestState is { } st && (!st.BrightnessWritable || !st.DndAccessGranted))
            {
                return "Some controls need Modify system settings or Do Not Disturb access in Nexus on your phone.";
            }
            return "Live Android public APIs active (non-call audio route is read-only per Android OS).";
        }
    }

    public void SetVolumeDragging(bool dragging)
    {
        _isVolumeDragging = dragging;
        if (!dragging && _pendingVolumeTargetPercent is { } target)
        {
            _pendingVolumeTargetPercent = null;
            _volumeDebounceTimer?.Dispose();
            _volumeDebounceTimer = null;
            DispatchDeviceControlCommand(DeviceControlTargets.MediaVolume, DeviceControlActions.SetPercent, intValue: target);
        }
    }

    public void SetBrightnessDragging(bool dragging)
    {
        _isBrightnessDragging = dragging;
        if (!dragging && _pendingBrightnessTargetPercent is { } target)
        {
            _pendingBrightnessTargetPercent = null;
            _brightnessDebounceTimer?.Dispose();
            _brightnessDebounceTimer = null;
            DispatchDeviceControlCommand(DeviceControlTargets.Brightness, DeviceControlActions.SetPercent, intValue: target);
        }
    }

    private void ScheduleVolumeDispatch(int targetPercent)
    {
        _pendingVolumeTargetPercent = targetPercent;
        _suppressVolumeEchoUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(600);
        _volumeDebounceTimer?.Dispose();
        _volumeDebounceTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed) return;
            _dispatcher.Invoke(() =>
            {
                if (_disposed || _isVolumeDragging) return;
                if (_pendingVolumeTargetPercent is { } pending)
                {
                    _pendingVolumeTargetPercent = null;
                    DispatchDeviceControlCommand(DeviceControlTargets.MediaVolume, DeviceControlActions.SetPercent, intValue: pending);
                }
            });
        }, null, 120, System.Threading.Timeout.Infinite);
    }

    private void ScheduleBrightnessDispatch(int targetPercent)
    {
        _pendingBrightnessTargetPercent = targetPercent;
        _suppressBrightnessEchoUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(600);
        _brightnessDebounceTimer?.Dispose();
        _brightnessDebounceTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed) return;
            _dispatcher.Invoke(() =>
            {
                if (_disposed || _isBrightnessDragging) return;
                if (_pendingBrightnessTargetPercent is { } pending)
                {
                    _pendingBrightnessTargetPercent = null;
                    DispatchDeviceControlCommand(DeviceControlTargets.Brightness, DeviceControlActions.SetPercent, intValue: pending);
                }
            });
        }, null, 120, System.Threading.Timeout.Infinite);
    }

    private void EnableDeviceControlsQuick()
    {
        if (!DeviceControlsForSelectedDevice)
        {
            DeviceControlsForSelectedDevice = true;
        }
    }

    private void RefreshPhoneControlsState()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var (sent, msg) = _controller.RequestDeviceControlsRefresh(dev.DeviceId);
        if (!sent && !string.IsNullOrWhiteSpace(msg))
        {
            ShowHomeFeedback(msg, isError: true);
        }
    }

    private void DispatchDeviceControlCommand(
        string target,
        string action,
        int? intValue = null,
        bool? boolValue = null,
        string? modeValue = null)
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var (sent, err) = _controller.SendDeviceControlCommand(dev.DeviceId, target, action, intValue, boolValue, modeValue);
        if (!sent && !string.IsNullOrWhiteSpace(err))
        {
            ShowHomeFeedback(err, isError: true);
        }
    }

    private void RefreshDeviceControlsPresentation()
    {
        var st = ActivePhoneControlsState;
        var now = DateTimeOffset.UtcNow;
        if (st is null)
        {
            if (!_isVolumeDragging)
            {
                _homeMediaVolumePercent = 0;
                OnPropertyChanged(nameof(HomeMediaVolumePercent));
            }
            if (!_isBrightnessDragging)
            {
                _homeBrightnessPercent = 0;
                OnPropertyChanged(nameof(HomeBrightnessPercent));
            }
        }
        else
        {
            if (!_isVolumeDragging && now >= _suppressVolumeEchoUntilUtc && st.MediaVolumeMax > 0)
            {
                var pct = Math.Clamp(Math.Round((st.MediaVolume * 100.0) / st.MediaVolumeMax), 0, 100);
                if (Math.Abs(_homeMediaVolumePercent - pct) >= 0.5)
                {
                    _homeMediaVolumePercent = pct;
                    OnPropertyChanged(nameof(HomeMediaVolumePercent));
                }
            }
            if (!_isBrightnessDragging && now >= _suppressBrightnessEchoUntilUtc && st.BrightnessPercent is { } bp)
            {
                var clamped = Math.Clamp((double)bp, 0, 100);
                if (Math.Abs(_homeBrightnessPercent - clamped) >= 0.5)
                {
                    _homeBrightnessPercent = clamped;
                    OnPropertyChanged(nameof(HomeBrightnessPercent));
                }
            }
        }

        OnPropertyChanged(nameof(CanOfferQuickEnableDeviceControls));
        OnPropertyChanged(nameof(CanRefreshPhoneControls));
        OnPropertyChanged(nameof(CanOperatePhoneControls));
        OnPropertyChanged(nameof(CanAdjustPhoneVolume));
        OnPropertyChanged(nameof(CanAdjustPhoneBrightness));
        OnPropertyChanged(nameof(CanTogglePhoneAudioRoute));
        OnPropertyChanged(nameof(CanTogglePhoneTorch));
        OnPropertyChanged(nameof(PhoneControlsBadgeText));
        OnPropertyChanged(nameof(HomeMediaVolumeLabel));
        OnPropertyChanged(nameof(HomeBrightnessLabel));
        OnPropertyChanged(nameof(HomeAudioRouteLabel));
        OnPropertyChanged(nameof(HomeAudioRouteTooltip));
        OnPropertyChanged(nameof(HomeDndEnabled));
        OnPropertyChanged(nameof(HomeDndLabel));
        OnPropertyChanged(nameof(HomeTorchEnabled));
        OnPropertyChanged(nameof(HomeTorchLabel));
        OnPropertyChanged(nameof(HomeRingModeLabel));
        OnPropertyChanged(nameof(IsPhoneRingNormal));
        OnPropertyChanged(nameof(IsPhoneRingVibrate));
        OnPropertyChanged(nameof(IsPhoneRingSilent));
        OnPropertyChanged(nameof(PhoneControlsFooterText));

        EnablePhoneControlsCommand.RaiseCanExecuteChanged();
        RefreshPhoneControlsCommand.RaiseCanExecuteChanged();
        TogglePhoneAudioRouteCommand.RaiseCanExecuteChanged();
        TogglePhoneDndCommand.RaiseCanExecuteChanged();
        TogglePhoneTorchCommand.RaiseCanExecuteChanged();
        CyclePhoneRingModeCommand.RaiseCanExecuteChanged();
        SetPhoneRingModeCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanToggleAudioBridge));
        TogglePhoneAsSpeakerCommand.RaiseCanExecuteChanged();
        TogglePhoneSoundOnPcCommand.RaiseCanExecuteChanged();
    }

    public string MediaAppName => ResolveVisibleActiveMediaSession()?.AppName ?? string.Empty;
    public string MediaTitleText => BuildMediaTitleText();
    public string MediaSubtitleText => BuildMediaSubtitleText();
    public BitmapSource? MediaArtworkImage => _currentMediaArtworkImage;
    public bool HasMediaArtwork => _currentMediaArtworkImage is not null;
    public bool IsMediaPlaying =>
        ResolveVisibleActiveMediaSession()?.PlaybackState is MediaPlaybackStates.Playing
            or MediaPlaybackStates.Buffering
            or MediaPlaybackStates.Connecting;

    public bool CanMediaPrevious => SupportsActiveMediaCommand(MediaCommands.Previous);
    public bool CanMediaPlayPause => ResolvePlayPauseDispatchCommand(ResolveVisibleActiveMediaSession()) is not null;
    public bool CanMediaNext => SupportsActiveMediaCommand(MediaCommands.Next);
    public bool CanMediaStop => SupportsActiveMediaCommand(MediaCommands.Stop);
    public bool CanMediaSeekBackward => SupportsActiveMediaCommand(MediaCommands.SeekBackward);
    public bool CanMediaSeekForward => SupportsActiveMediaCommand(MediaCommands.SeekForward);
    public bool CanMediaSeek => CanMediaSeekBackward || CanMediaSeekForward;

    public double MediaProgressPercent => ComputeMediaProgressMetrics().Percent;
    public string MediaPositionText => ComputeMediaProgressMetrics().PositionText;
    public bool HasMediaPositionText => !string.IsNullOrEmpty(MediaPositionText);

    public string? MediaFeedbackText
    {
        get
        {
            var fb = SelectedMediaSnapshot?.LastCommandFeedback;
            if (fb is null || !fb.IsError || string.IsNullOrWhiteSpace(fb.Message)) return null;
            if (DateTimeOffset.UtcNow - fb.OccurredAtUtc > TimeSpan.FromSeconds(6)) return null;
            return fb.Message;
        }
    }
    public bool HasMediaFeedback => !string.IsNullOrWhiteSpace(MediaFeedbackText);

    public static bool ShouldRunMediaProgressTimer(
        bool isHomeSelected,
        bool isWindowVisible,
        bool isMediaPlaying,
        long? durationMs,
        bool reducedMotion) =>
        isHomeSelected &&
        isWindowVisible &&
        isMediaPlaying &&
        durationMs is > 0 &&
        !reducedMotion;

    public static long? ComputeInterpolatedMediaPositionMs(MediaSessionItem? item, DateTimeOffset nowUtc)
    {
        if (item is null || item.PositionMs is not { } anchorPos || anchorPos < 0L) return null;
        var duration = item.DurationMs;
        if (duration is null || duration <= 0L)
        {
            return Math.Clamp(anchorPos, 0L, MediaControlsProtocolBounds.MaxPositionMs);
        }
        if (!string.Equals(item.PlaybackState, MediaPlaybackStates.Playing, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(item.PositionUpdatedAtUtc) ||
            !NotificationProtocolValidator.TryParseStrictUtcTimestamp(item.PositionUpdatedAtUtc, out var updatedAt))
        {
            return Math.Clamp(anchorPos, 0L, duration.Value);
        }

        var elapsedSec = Math.Clamp((nowUtc - updatedAt).TotalSeconds, 0.0, 600.0);
        var speed = item.PlaybackSpeed is { } s && double.IsFinite(s) && s > 0.0 && s <= MediaControlsProtocolBounds.MaxPlaybackSpeed ? s : 1.0;
        var interpolated = anchorPos + (long)(elapsedSec * speed * 1000.0);
        return Math.Clamp(interpolated, 0L, duration.Value);
    }

    public static BitmapSource? TryDecodeVerifiedArtwork(CachedMediaArtwork artwork)
    {
        if (artwork.Width < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
            artwork.Width > MediaControlsProtocolBounds.MaxArtworkDimensionPx ||
            artwork.Height < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
            artwork.Height > MediaControlsProtocolBounds.MaxArtworkDimensionPx ||
            (long)artwork.Width * artwork.Height * 4L > MediaControlsProtocolBounds.MaxDecodedBitmapBytes ||
            artwork.EncodedBytes.Length == 0 ||
            artwork.EncodedBytes.Length > MediaControlsProtocolBounds.MaxEncodedArtworkBytes)
        {
            return null;
        }

        var actualHash = MediaControlsProtocolValidator.ComputeEncodedArtworkSha256Hex(artwork.EncodedBytes);
        if (!string.Equals(actualHash, artwork.ArtworkHash, StringComparison.Ordinal))
        {
            return null;
        }

        if (!MediaControlsProtocolValidator.TryInspectImageHeaderDimensions(
                artwork.EncodedBytes, artwork.MimeType, out var hdrW, out var hdrH, out _) ||
            hdrW != artwork.Width ||
            hdrH != artwork.Height)
        {
            return null;
        }

        try
        {
            using (var inspectStream = new MemoryStream(artwork.EncodedBytes, writable: false))
            {
                var decoder = BitmapDecoder.Create(
                    inspectStream,
                    BitmapCreateOptions.DelayCreation,
                    BitmapCacheOption.None);
                if (decoder.Frames.Count == 0) return null;
                var frame = decoder.Frames[0];
                if (frame.PixelWidth != artwork.Width ||
                    frame.PixelHeight != artwork.Height ||
                    frame.PixelWidth < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
                    frame.PixelWidth > MediaControlsProtocolBounds.MaxArtworkDimensionPx ||
                    frame.PixelHeight < MediaControlsProtocolBounds.MinArtworkDimensionPx ||
                    frame.PixelHeight > MediaControlsProtocolBounds.MaxArtworkDimensionPx ||
                    (long)frame.PixelWidth * frame.PixelHeight * 4L > MediaControlsProtocolBounds.MaxDecodedBitmapBytes)
                {
                    return null;
                }
            }

            using var decodeStream = new MemoryStream(artwork.EncodedBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = artwork.Width;
            bmp.StreamSource = decodeStream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void RefreshMediaPresentation()
    {
        RebuildActiveMediaSessionChoices();
        UpdateActiveMediaArtworkBitmap();
        SyncMediaProgressTimer();

        OnPropertyChanged(nameof(MediaHasActiveSession));
        OnPropertyChanged(nameof(MediaShowSessionPicker));
        OnPropertyChanged(nameof(CanOfferQuickEnableMedia));
        OnPropertyChanged(nameof(CanRefreshMediaButton));
        OnPropertyChanged(nameof(MediaAppName));
        OnPropertyChanged(nameof(MediaTitleText));
        OnPropertyChanged(nameof(MediaSubtitleText));
        OnPropertyChanged(nameof(MediaArtworkImage));
        OnPropertyChanged(nameof(HasMediaArtwork));
        OnPropertyChanged(nameof(IsMediaPlaying));
        OnPropertyChanged(nameof(CanMediaPrevious));
        OnPropertyChanged(nameof(CanMediaPlayPause));
        OnPropertyChanged(nameof(CanMediaNext));
        OnPropertyChanged(nameof(CanMediaStop));
        OnPropertyChanged(nameof(CanMediaSeekBackward));
        OnPropertyChanged(nameof(CanMediaSeekForward));
        OnPropertyChanged(nameof(CanMediaSeek));
        OnPropertyChanged(nameof(MediaProgressPercent));
        OnPropertyChanged(nameof(MediaPositionText));
        OnPropertyChanged(nameof(HasMediaPositionText));
        OnPropertyChanged(nameof(MediaFeedbackText));
        OnPropertyChanged(nameof(HasMediaFeedback));
        OnPropertyChanged(nameof(MediaControlsCapability));

        MediaPreviousCommand.RaiseCanExecuteChanged();
        MediaPlayPauseCommand.RaiseCanExecuteChanged();
        MediaNextCommand.RaiseCanExecuteChanged();
        MediaStopCommand.RaiseCanExecuteChanged();
        MediaSeekBackwardCommand.RaiseCanExecuteChanged();
        MediaSeekForwardCommand.RaiseCanExecuteChanged();
        EnableMediaControlsCommand.RaiseCanExecuteChanged();
        RefreshMediaCommand.RaiseCanExecuteChanged();
    }

    private void RefreshMediaProgressDisplay()
    {
        OnPropertyChanged(nameof(MediaProgressPercent));
        OnPropertyChanged(nameof(MediaPositionText));
        OnPropertyChanged(nameof(HasMediaPositionText));
    }

    private void TickMediaProgressInterpolation()
    {
        var item = ResolveVisibleActiveMediaSession();
        if (!ShouldRunMediaProgressTimer(IsHomeSelected, _isWindowVisibleForMedia, IsMediaPlaying, item?.DurationMs, ReducedMotion))
        {
            _mediaProgressTimer?.Stop();
            return;
        }
        RefreshMediaProgressDisplay();
    }

    private void SyncMediaProgressTimer()
    {
        var timer = _mediaProgressTimer;
        if (timer is null) return;
        var item = ResolveVisibleActiveMediaSession();
        var shouldRun = ShouldRunMediaProgressTimer(IsHomeSelected, _isWindowVisibleForMedia, IsMediaPlaying, item?.DurationMs, ReducedMotion);
        if (shouldRun && !timer.IsEnabled)
        {
            timer.Start();
        }
        else if (!shouldRun && timer.IsEnabled)
        {
            timer.Stop();
        }
    }

    private void RebuildActiveMediaSessionChoices()
    {
        var activeItem = ResolveVisibleActiveMediaSession();
        var sessions = SelectedMediaSnapshot?.LatestState?.Sessions;
        ActiveMediaSessions.Clear();
        if (activeItem is null || sessions is null || sessions.Count == 0) return;
        foreach (var item in sessions)
        {
            var titlePart = HideMediaMetadata || string.IsNullOrWhiteSpace(item.Title)
                ? item.AppName
                : $"{item.AppName} — {item.Title}";
            ActiveMediaSessions.Add(new MediaSessionChoiceView(
                item.SessionKey,
                item.AppName,
                titlePart,
                string.Equals(item.SessionKey, activeItem.SessionKey, StringComparison.Ordinal)));
        }
    }

    private void UpdateActiveMediaArtworkBitmap()
    {
        var dev = _selectedDevice;
        var state = SelectedMediaSnapshot;
        var item = ResolveVisibleActiveMediaSession();
        if (HideMediaMetadata || state?.RemoteStatus?.MetadataRedacted == true)
        {
            _decodedArtworkCache.Clear();
            _currentMediaArtworkImage = null;
            return;
        }
        if (dev is null || state is null || item is null ||
            string.IsNullOrEmpty(item.ArtworkHash) ||
            !state.ArtworkBySessionKey.TryGetValue(item.SessionKey, out var cached) ||
            !string.Equals(cached.ArtworkHash, item.ArtworkHash, StringComparison.Ordinal))
        {
            _currentMediaArtworkImage = null;
            return;
        }

        var cacheKey = $"{dev.DeviceId}|{item.SessionKey}";
        if (_decodedArtworkCache.TryGetValue(cacheKey, out var existing) &&
            string.Equals(existing.ArtworkHash, cached.ArtworkHash, StringComparison.Ordinal))
        {
            _currentMediaArtworkImage = existing.Image;
            return;
        }

        var decoded = TryDecodeVerifiedArtwork(cached);
        if (decoded is null)
        {
            _decodedArtworkCache.Remove(cacheKey);
            _currentMediaArtworkImage = null;
            return;
        }

        if (_decodedArtworkCache.Count >= 8)
        {
            _decodedArtworkCache.Clear();
        }
        _decodedArtworkCache[cacheKey] = (cached.ArtworkHash, decoded);
        _currentMediaArtworkImage = decoded;
    }

    private void PurgeDecodedArtworkForDevice(string deviceId)
    {
        var prefix = $"{deviceId}|";
        foreach (var key in _decodedArtworkCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _decodedArtworkCache.Remove(key);
        }
        _currentMediaArtworkImage = null;
    }

    private bool SupportsActiveMediaCommand(string command)
    {
        var item = ResolveVisibleActiveMediaSession();
        return item?.SupportedCommands?.Contains(command, StringComparer.Ordinal) == true;
    }

    private static string? ResolvePlayPauseDispatchCommand(MediaSessionItem? item)
    {
        if (item is null) return null;
        var cmds = item.SupportedCommands;
        if (cmds is null) return null;
        if (cmds.Contains(MediaCommands.TogglePlayPause, StringComparer.Ordinal))
        {
            return MediaCommands.TogglePlayPause;
        }
        var isPlayingLike = item.PlaybackState is MediaPlaybackStates.Playing or MediaPlaybackStates.Buffering or MediaPlaybackStates.Connecting;
        if (isPlayingLike && cmds.Contains(MediaCommands.Pause, StringComparer.Ordinal)) return MediaCommands.Pause;
        if (!isPlayingLike && cmds.Contains(MediaCommands.Play, StringComparer.Ordinal)) return MediaCommands.Play;
        return null;
    }

    private void DispatchSelectedMediaCommand(string requestedCommand, long? deltaMs = null)
    {
        var dev = _selectedDevice;
        var item = ResolveVisibleActiveMediaSession();
        if (dev is null || item is null) return;

        var wireCommand = requestedCommand == MediaCommands.TogglePlayPause
            ? ResolvePlayPauseDispatchCommand(item)
            : requestedCommand;
        if (wireCommand is null) return;

        var (sent, err) = _controller.SendMediaCommand(dev.DeviceId, item.SessionKey, wireCommand, deltaMs: deltaMs);
        if (!sent && !string.IsNullOrWhiteSpace(err))
        {
            ShowHomeFeedback(err, isError: true);
        }
    }

    private void SelectMediaSession(string? sessionKey)
    {
        var dev = _selectedDevice;
        if (dev is null || string.IsNullOrWhiteSpace(sessionKey)) return;
        if (_controller.SelectMediaSession(dev.DeviceId, sessionKey))
        {
            RefreshMediaPresentation();
        }
    }

    private void EnableMediaControlsQuick()
    {
        if (!MediaControlForSelectedDevice)
        {
            MediaControlForSelectedDevice = true;
        }
    }

    private void RefreshMediaState()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var (sent, msg) = _controller.RequestMediaRefresh(dev.DeviceId);
        if (!sent && !string.IsNullOrWhiteSpace(msg))
        {
            ShowHomeFeedback(msg, isError: true);
        }
    }

    private (double Percent, string PositionText) ComputeMediaProgressMetrics()
    {
        var item = ResolveVisibleActiveMediaSession();
        if (item is null || item.DurationMs is not { } dur || dur <= 0L)
        {
            return (0.0, string.Empty);
        }
        var pos = ComputeInterpolatedMediaPositionMs(item, DateTimeOffset.UtcNow);
        if (pos is null) return (0.0, string.Empty);
        var pct = Math.Clamp((pos.Value * 100.0) / dur, 0.0, 100.0);
        return (pct, $"{FormatMediaDuration(pos.Value)} / {FormatMediaDuration(dur)}");
    }

    private static string FormatMediaDuration(long durationMs)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0L, durationMs));
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private string BuildMediaTitleText()
    {
        if (!HasPairedDevices || _selectedDevice is not { IsAuthenticatedOnline: true }) return "Media playback unavailable";
        if (!MediaControlForSelectedDevice) return "Media controls off";
        if (IsMediaDisplayPausedLocally) return "Media display paused on PC";
        var state = SelectedMediaSnapshot;
        if (state is { SupportedByPeer: false }) return "Media controls unsupported";
        if (state?.RemoteStatus is { } rs)
        {
            switch (rs.SharingStatus)
            {
                case MediaSharingStatuses.Disabled:
                    return "Media sharing off on phone";
                case MediaSharingStatuses.PermissionDenied:
                    return "Notification access required";
                case MediaSharingStatuses.ListenerDisconnected:
                    return "Notification listener disconnected";
                case MediaSharingStatuses.SharingPaused:
                    return "Media sharing paused on phone";
            }
        }
        var item = ResolveVisibleActiveMediaSession();
        if (item is null) return "No active media";
        if (HideMediaMetadata || state?.RemoteStatus?.MetadataRedacted == true)
        {
            return $"{item.AppName} · Track details hidden";
        }
        return string.IsNullOrWhiteSpace(item.Title) ? item.AppName : item.Title!;
    }

    private string BuildMediaSubtitleText()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Pair your phone to control playback from Windows";
        if (!SelectedDeviceIsOnline) return $"Connect {SelectedDeviceDisplayName} to control media playback";
        if (!MediaControlForSelectedDevice) return $"Opt in to control media playing on {SelectedDeviceDisplayName}";
        if (IsMediaDisplayPausedLocally) return "Paused locally in Windows Devices settings";
        var state = SelectedMediaSnapshot;
        if (state is { SupportedByPeer: false }) return $"Update Nexus on {SelectedDeviceDisplayName} to use media.controls.v1";
        if (state?.RemoteStatus is { } rs)
        {
            switch (rs.SharingStatus)
            {
                case MediaSharingStatuses.Disabled:
                    return $"Enable Share media controls for this PC in Nexus on {SelectedDeviceDisplayName}";
                case MediaSharingStatuses.PermissionDenied:
                    return $"Grant Notification access in Nexus on {SelectedDeviceDisplayName}";
                case MediaSharingStatuses.ListenerDisconnected:
                    return $"Re-open Nexus on {SelectedDeviceDisplayName} to reconnect Notification access";
                case MediaSharingStatuses.SharingPaused:
                    return $"Resume media sharing in Nexus on {SelectedDeviceDisplayName}";
            }
        }
        var item = ResolveVisibleActiveMediaSession();
        if (item is null) return $"No active media session on {SelectedDeviceDisplayName}";
        if (HideMediaMetadata || state?.RemoteStatus?.MetadataRedacted == true)
        {
            return "Track metadata and artwork hidden by privacy setting";
        }
        var parts = new[] { item.Artist, item.Album, MediaShowSessionPicker ? null : item.AppName }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
        return parts.Length > 0 ? string.Join(" · ", parts) : item.AppName;
    }

    private CapabilityDescriptor ResolveMediaCapability()
    {
        var baseDesc = _capabilityRegistry.Resolve(FeatureCapabilityId.MediaControls, HasPairedDevices, SelectedDeviceIsOnline);
        if (!baseDesc.CanOperate || _selectedDevice is not { } dev) return baseDesc;
        if (!MediaControlForSelectedDevice)
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PlannedNotImplemented,
                StatusLabel = "Turned off",
                DetailText = $"Media controls are turned off for {dev.DeviceName} in Windows Devices settings.",
                CanOperate = false
            };
        }
        if (IsMediaDisplayPausedLocally)
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PlannedNotImplemented,
                StatusLabel = "Paused on PC",
                DetailText = "Media display is paused locally on this PC.",
                CanOperate = false
            };
        }
        var state = SelectedMediaSnapshot;
        if (state is { SupportedByPeer: false })
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PlannedNotImplemented,
                StatusLabel = "Unsupported by phone",
                DetailText = $"Update Nexus on {dev.DeviceName} to support media.controls.v1.",
                CanOperate = false
            };
        }
        if (state?.RemoteStatus is { } rs && !string.Equals(rs.SharingStatus, MediaSharingStatuses.Enabled, StringComparison.Ordinal))
        {
            return baseDesc with
            {
                Availability = CapabilityAvailability.PermissionRequired,
                StatusLabel = rs.SharingStatus == MediaSharingStatuses.PermissionDenied ? "Permission required" : "Unavailable",
                DetailText = BuildMediaSubtitleText(),
                CanOperate = false
            };
        }
        return baseDesc;
    }

    private string BuildHealthBatteryValueText()
    {
        if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return "—";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return "—";
        if (info.BatteryPresent == false) return "Not present";
        return info.BatteryHealth switch
        {
            DeviceBatteryHealthStates.Good => "Good",
            DeviceBatteryHealthStates.Overheat => "Overheat",
            DeviceBatteryHealthStates.Dead => "Replace",
            DeviceBatteryHealthStates.OverVoltage => "Over-voltage",
            DeviceBatteryHealthStates.UnspecifiedFailure => "Fault",
            DeviceBatteryHealthStates.Cold => "Cold",
            _ => "Unknown"
        };
    }

    private string BuildHealthBatterySubtext()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Pair a phone to view battery health";
        if (!DeviceTelemetryForSelectedDevice) return "Turned off in Windows settings";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true }) return "Turned off on phone";
        if (snap?.LatestTelemetry is not { } info) return "Unavailable";
        var parts = new List<string>();
        if (info.BatteryTemperatureCelsius is { } temp) parts.Add($"{temp:F1} °C");
        if (info.PowerSaveMode is { } saver) parts.Add(saver ? "Power saver on" : "Power saver off");
        parts.Add("OEM wear % unavailable on Android");
        return string.Join(" · ", parts);
    }

    private string BuildHealthDeviceIdentityValueText()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "—";
        var snap = SelectedTelemetrySnapshot;
        if (!DeviceTelemetryForSelectedDevice || snap is { RemoteSharingDisabled: true }) return _selectedDevice.DeviceName;
        if (snap?.LatestTelemetry is not { } info) return _selectedDevice.DeviceName;
        if (string.IsNullOrWhiteSpace(info.Manufacturer) && string.IsNullOrWhiteSpace(info.Model)) return info.DeviceName;
        return $"{info.Manufacturer} {info.Model}".Trim();
    }

    private string BuildHealthDeviceIdentitySubtext()
    {
        if (!HasPairedDevices || _selectedDevice is null) return "Unavailable";
        if (!DeviceTelemetryForSelectedDevice) return "Turned off in Windows settings";
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true }) return "Turned off on phone";
        if (snap?.LatestTelemetry is not { } info) return SelectedDeviceIsOnline ? "Waiting for snapshot..." : "Offline";
        var parts = new List<string> { $"Android {info.AndroidVersion} (API {info.SdkInt})" };
        if (FormatNetworkLabel(info.NetworkTransport) is { } net) parts.Add(net);
        if (snap.LastReceivedAtUtc is { } lastAt)
        {
            parts.Add(snap.IsStale && !snap.IsConnected
                ? $"Last known {lastAt.ToLocalTime():t}"
                : $"Updated {lastAt.ToLocalTime():T}");
        }
        return string.Join(" · ", parts);
    }

    private static string FormatChargingLabel(string chargingState, string powerSource, bool includePrefix)
    {
        var sourceSuffix = powerSource switch
        {
            DevicePowerSources.Ac => " (AC)",
            DevicePowerSources.Usb => " (USB)",
            DevicePowerSources.Wireless => " (Wireless)",
            DevicePowerSources.Dock => " (Dock)",
            _ => string.Empty
        };
        return chargingState switch
        {
            DeviceChargingStates.Charging => $"Charging{sourceSuffix}",
            DeviceChargingStates.Full => $"Full{sourceSuffix}",
            DeviceChargingStates.Discharging => includePrefix ? "Discharging" : "Battery",
            DeviceChargingStates.NotCharging => $"Plugged{sourceSuffix} · Not charging",
            _ => includePrefix ? "Charging: Unknown" : "Unknown"
        };
    }

    private static string? FormatNetworkLabel(string? transport) => transport switch
    {
        DeviceNetworkTransports.Wifi => "Wi-Fi",
        DeviceNetworkTransports.Cellular => "Mobile data",
        DeviceNetworkTransports.Ethernet => "Ethernet",
        DeviceNetworkTransports.Other => "Network active",
        DeviceNetworkTransports.None => "No network",
        _ => null
    };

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

    private async Task PairPhoneAsync()
    {
        SelectedSection = NavSection.Home;
        if (_lifecycleState is HostLifecycleState.Stopped or HostLifecycleState.BindFailed)
        {
            await StartHostAsync();
        }
        if (_lifecycleState == HostLifecycleState.Running)
        {
            StartPairing();
        }
    }

    private void QuickSendFilesHome()
    {
        var dev = _selectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline)
        {
            ShowHomeFeedback("Connect your phone before sending files.", isError: true);
            return;
        }
        var paths = _pickFilesAction?.Invoke();
        if (paths is not { Count: > 0 }) return;
        var (queued, errs) = _controller.EnqueueFiles(dev.DeviceId, paths);
        if (queued > 0)
        {
            ShowHomeFeedback($"Queued {queued} file(s) for {dev.DeviceName}.");
        }
        else if (errs.Count > 0)
        {
            ShowHomeFeedback(errs[0], isError: true);
        }
    }

    public void HandleHomeDroppedPaths(string[] paths)
    {
        var dev = _selectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline)
        {
            ShowHomeFeedback("Connect your phone before sharing files.", isError: true);
            return;
        }
        var files = paths.Where(File.Exists).ToList();
        var dirs = paths.Where(Directory.Exists).ToList();
        var totalQueued = 0;
        string? firstErr = null;
        if (files.Count > 0)
        {
            var (q, errs) = _controller.EnqueueFiles(dev.DeviceId, files);
            totalQueued += q;
            firstErr ??= errs.FirstOrDefault();
        }
        foreach (var dir in dirs)
        {
            var (q, errs) = _controller.EnqueueFolder(dev.DeviceId, dir);
            totalQueued += q;
            firstErr ??= errs.FirstOrDefault();
        }
        if (totalQueued > 0)
        {
            ShowHomeFeedback($"Queued {totalQueued} item(s) for {dev.DeviceName}.");
        }
        else if (!string.IsNullOrEmpty(firstErr))
        {
            ShowHomeFeedback(firstErr, isError: true);
        }
    }

    public string LastPingStatus { get => _lastPingStatus; private set => SetProperty(ref _lastPingStatus, value); }

    public bool IsPairingVisible { get => _isPairingVisible; private set => SetProperty(ref _isPairingVisible, value); }
    public BitmapImage? PairingQrImage { get => _pairingQrImage; private set => SetProperty(ref _pairingQrImage, value); }
    public string PairingCountdownText { get => _pairingCountdownText; private set => SetProperty(ref _pairingCountdownText, value); }
    public string PairingStatusText { get => _pairingStatusText; private set => SetProperty(ref _pairingStatusText, value); }
    public PendingApprovalRequest? PendingApproval
    {
        get => _pendingApproval;
        private set
        {
            if (SetProperty(ref _pendingApproval, value))
            {
                OnPropertyChanged(nameof(HasPendingApproval));
                ApprovePairingCommand.RaiseCanExecuteChanged();
                RejectPairingCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasPendingApproval => _pendingApproval is not null;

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

    private void StartPairing()
    {
        var payload = _controller.CreatePairingSession(out var err);
        if (payload is null)
        {
            PairingStatusText = err ?? "Could not start pairing.";
            return;
        }

        var json = JsonSerializer.Serialize(payload, ProtocolJson.Options);
        PairingQrImage = _qrRenderer(json);
        _activePairingId = payload.PairingId;
        _pairingExpiresAtUtc = payload.ExpiresAtUtc;
        IsPairingVisible = true;
        PairingStatusText = "Scan QR with Nexus Android app. Waiting for pairing request...";
        UpdateCountdownDisplay();
        CancelPairingCommand.RaiseCanExecuteChanged();
    }

    public void CancelPairing()
    {
        _controller.CancelPairing();
        ClearPairingUi("Pairing cancelled.");
    }

    private void ApprovePendingPairing()
    {
        var req = _pendingApproval;
        if (req is null) return;
        _controller.ApprovePairing(req.PairingId);
        PendingApproval = null;
        PairingStatusText = $"Approved {req.DeviceName}; completing cryptographic commit...";
        ShowHomeFeedback($"Paired {req.DeviceName}.");
    }

    private void RejectPendingPairing()
    {
        var req = _pendingApproval;
        if (req is null) return;
        _controller.RejectPairing(req.PairingId);
        PendingApproval = null;
        ClearPairingUi($"Rejected pairing for {req.DeviceName}.");
    }

    private async Task DisconnectSelectedDeviceAsync()
    {
        var item = _selectedDevice;
        if (item is null || !item.IsAuthenticatedOnline) return;
        _isTransitioning = true;
        DisconnectDeviceCommand.RaiseCanExecuteChanged();
        try
        {
            var outcome = await _controller.DisconnectDeviceAsync(item.DeviceId);
            LastPingStatus = outcome.Message;
            RefreshDevices();
        }
        finally
        {
            _isTransitioning = false;
            DisconnectDeviceCommand.RaiseCanExecuteChanged();
        }
    }

    private void RevokeDevice(DeviceViewItem? item)
    {
        if (item is null || item.IsRevoked) return;
        if (!_confirmRevoke(item.DeviceName)) return;
        var notifList = _desktopSettings.NotificationMirrorDeviceIds?.ToList();
        var settingsChanged = false;
        if (notifList is not null && notifList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            _desktopSettings = _desktopSettings with { NotificationMirrorDeviceIds = notifList };
            settingsChanged = true;
        }
        var disabledTelemetry = _desktopSettings.DisabledDeviceTelemetryIds?.ToList();
        if (disabledTelemetry is not null && disabledTelemetry.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            _desktopSettings = _desktopSettings with { DisabledDeviceTelemetryIds = disabledTelemetry };
            settingsChanged = true;
        }
        var mediaList = _desktopSettings.MediaControlDeviceIds?.ToList();
        if (mediaList is not null && mediaList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            _desktopSettings = _desktopSettings with { MediaControlDeviceIds = mediaList };
            settingsChanged = true;
        }
        var controlsList = _desktopSettings.DeviceControlsDeviceIds?.ToList();
        if (controlsList is not null && controlsList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            _desktopSettings = _desktopSettings with { DeviceControlsDeviceIds = controlsList };
            settingsChanged = true;
        }
        var pcRemoteList = _desktopSettings.PcRemoteDeviceIds?.ToList();
        if (pcRemoteList is not null && pcRemoteList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            _desktopSettings = _desktopSettings with { PcRemoteDeviceIds = pcRemoteList };
            settingsChanged = true;
        }
        var pcRemotePowerDisabled = _desktopSettings.PcRemotePowerDisabledDeviceIds?.ToList();
        if (pcRemotePowerDisabled is not null && pcRemotePowerDisabled.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            _desktopSettings = _desktopSettings with { PcRemotePowerDisabledDeviceIds = pcRemotePowerDisabled };
            settingsChanged = true;
        }
        var callsList = _desktopSettings.CallsDeviceIds?.ToList();
        if (callsList is not null && callsList.RemoveAll(id => string.Equals(id, item.DeviceId, StringComparison.Ordinal)) > 0)
        {
            _desktopSettings = _desktopSettings with { CallsDeviceIds = callsList };
            settingsChanged = true;
        }
        if (settingsChanged)
        {
            _settingsStore.Save(_desktopSettings);
        }
        _controller.RevokeDevice(item.DeviceId);
        RefreshDevices();
        RefreshDeviceTelemetryPresentation();
        RefreshMediaPresentation();
        RefreshDeviceControlsPresentation();
        RefreshFindPhonePresentation();
        RefreshCallsPresentation();
    }

    private void SendPing()
    {
        var dev = _selectedDevice;
        if (dev is null) return;
        var ok = _controller.SendPing(dev.DeviceId);
        LastPingStatus = ok ? $"Ping queued to {dev.DeviceName}..." : $"Ping failed: {dev.DeviceName} is offline.";
    }

    private void OnStatusChanged(HostStatusSnapshot snapshot) =>
        _dispatcher.Invoke(() => ApplyStatus(snapshot));

    private void OnDevicesChanged() =>
        _dispatcher.Invoke(RefreshDevices);

    private void OnPairingApprovalRequested(PendingApprovalRequest req) =>
        _dispatcher.Invoke(() =>
        {
            if (!_isPairingVisible || !string.Equals(_activePairingId, req.PairingId, StringComparison.Ordinal))
            {
                return;
            }
            PendingApproval = req;
        });

    private void OnPairingStateChanged(PairingLifecycleEvent evt) =>
        _dispatcher.Invoke(() =>
        {
            if (!string.Equals(_activePairingId, evt.PairingId, StringComparison.Ordinal))
            {
                return;
            }

            if (evt.Status == "Closed")
            {
                ClearPairingUi("Pairing session finished or closed.");
                RefreshDevices();
            }
        });

    private void OnPongReceived(string deviceId, long rttMs) =>
        _dispatcher.Invoke(() =>
        {
            _lastRttMsByDevice[deviceId] = rttMs;
            LastPingStatus = $"Pong from {deviceId[..Math.Min(14, deviceId.Length)]}... — RTT: {rttMs} ms";
            if (_selectedDevice is { } dev && string.Equals(dev.DeviceId, deviceId, StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(HealthLinkQualitySubtext));
            }
        });

    private void OnLogEmitted(string message) =>
        _dispatcher.Invoke(() =>
        {
            var clean = ProtocolValidator.SanitizeForLog(message, 256);
            AddBounded(DiagnosticLogs, $"[{DateTime.Now:HH:mm:ss}] {clean}", MaxDiagnosticLogs);
        });

    private void ApplyStatus(HostStatusSnapshot s)
    {
        LifecycleState = s.LifecycleState;
        OnPropertyChanged(nameof(HostStatusDisplay));
        OnPropertyChanged(nameof(CanEditSettings));

        HostDeviceId = string.IsNullOrEmpty(s.HostDeviceId) ? "(Not loaded — start host)" : s.HostDeviceId;
        HostName = s.HostName;
        TlsFingerprint = string.IsNullOrEmpty(s.TlsCertSha256) ? "(Not loaded — start host)" : s.TlsCertSha256;
        DataDir = s.DataDir;
        LastError = s.LastError;

        BoundEndpointsText = s.BoundEndpoints.Count > 0
            ? string.Join(", ", s.BoundEndpoints.Select(u => $"{u.TrimEnd('/')}/ws"))
            : "(None)";

        DiscoveryStatusText = s.IsMdnsAdvertising && s.AdvertisedEndpoints.Count > 0
            ? $"Advertising _nexus._tcp.local. ({string.Join(", ", s.AdvertisedEndpoints)})"
            : "Inactive";

        SecurityStatusText = s.LifecycleState == HostLifecycleState.Running
            ? "Active — TLS 1.2/1.3 + Exact Leaf Pinning + Session-Bound ECDSA P-256"
            : "Inactive (Host not running)";

        if (s.LifecycleState != HostLifecycleState.Running && _isPairingVisible)
        {
            ClearPairingUi("Pairing cleared because host stopped or rebound.");
        }

        if (s.LifecycleState == HostLifecycleState.Running)
        {
            SyncAutoAcceptToController();
        }

        RaiseCommandStates();
    }

    private void RefreshDevices()
    {
        var trusted = _controller.ListTrustedDevices();
        var activeSessions = _controller.GetAuthenticatedSessions();
        var onlineIds = activeSessions.Select(s => s.DeviceId).ToHashSet(StringComparer.Ordinal);
        var telemetrySnaps = _controller.GetDeviceTelemetrySnapshots();

        var selectedId = _selectedDevice?.DeviceId;
        Devices.Clear();
        ActiveDevices.Clear();

        foreach (var d in trusted)
        {
            var isRevoked = d.RevokedAtUtc is not null;
            var isOnline = !isRevoked && onlineIds.Contains(d.DeviceId);
            var status = isRevoked
                ? "Revoked"
                : (isOnline ? "Authenticated (Online)" : "Trusted (Offline)");

            telemetrySnaps.TryGetValue(d.DeviceId, out var tSnap);
            var telemetrySummary = (!isRevoked && tSnap is { WindowsEnabled: true, RemoteSharingDisabled: false, LatestTelemetry: { } info })
                ? BuildCompactTelemetrySummary(info, tSnap)
                : null;

            var viewItem = new DeviceViewItem(
                d.DeviceId,
                d.DeviceName,
                d.DeviceKind,
                status,
                isOnline,
                isRevoked,
                d.LastSeenAtUtc.ToLocalTime().ToString("g"),
                telemetrySummary);

            Devices.Add(viewItem);
            if (!isRevoked)
            {
                ActiveDevices.Add(viewItem);
            }
        }

        TrustedCount = trusted.Count(d => d.RevokedAtUtc is null);
        AuthenticatedCount = activeSessions.Select(s => s.DeviceId).Distinct(StringComparer.Ordinal).Count();
        OnPropertyChanged(nameof(HasPairedDevices));
        OnPropertyChanged(nameof(HasNoPairedDevices));
        OnPropertyChanged(nameof(DropZoneSubtitle));
        SelectedDevice = selectedId is not null
            ? ActiveDevices.FirstOrDefault(x => x.DeviceId == selectedId) ?? ActiveDevices.FirstOrDefault()
            : ActiveDevices.FirstOrDefault();
        OnPropertyChanged(nameof(FilesCapability));
        OnPropertyChanged(nameof(ClipboardCapability));
        SyncAutoAcceptToController();
        RefreshClipboardMonitoring();
        RefreshDeviceTelemetryPresentation();
        RefreshFolderSyncPairs();
        TriggerAutoSyncForNewlyConnectedDevices(onlineIds);
        EvaluateAutomationForConnectivity(onlineIds);
        if (_selectedSection == NavSection.Workspace)
        {
            RefreshWorkspaceAll();
        }
    }

    private void UpdateCountdownTick()
    {
        if (_disposed || !_isPairingVisible || _pairingExpiresAtUtc is null) return;
        _dispatcher.Invoke(UpdateCountdownDisplay);
    }

    private void UpdateCountdownDisplay()
    {
        if (!_isPairingVisible || _pairingExpiresAtUtc is null) return;
        var remaining = _pairingExpiresAtUtc.Value - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            ClearPairingUi("Pairing session expired.");
            return;
        }
        PairingCountdownText = $"Expires in {(int)remaining.TotalMinutes:D2}:{remaining.Seconds:D2}";
    }

    private void ClearPairingUi(string? statusMessage = null)
    {
        IsPairingVisible = false;
        PairingQrImage = null;
        _activePairingId = string.Empty;
        _pairingExpiresAtUtc = null;
        PairingCountdownText = string.Empty;
        PendingApproval = null;
        if (statusMessage is not null)
        {
            PairingStatusText = statusMessage;
        }
        CancelPairingCommand.RaiseCanExecuteChanged();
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
        _mediaProgressTimer?.Stop();
        ClosePhoneGalleryPreview();
        _volumeDebounceTimer?.Dispose();
        _volumeDebounceTimer = null;
        _brightnessDebounceTimer?.Dispose();
        _brightnessDebounceTimer = null;
        _decodedArtworkCache.Clear();
        await _countdownTimer.DisposeAsync();

        _controller.StatusChanged -= OnStatusChanged;
        _controller.DevicesChanged -= OnDevicesChanged;
        _controller.PairingApprovalRequested -= OnPairingApprovalRequested;
        _controller.PairingStateChanged -= OnPairingStateChanged;
        _controller.PongReceived -= OnPongReceived;
        _controller.LogEmitted -= OnLogEmitted;
        _controller.FileTransferUpdated -= OnFileTransferUpdated;
        _controller.TransferQueueChanged -= OnTransferQueueChanged;
        _controller.ClipboardUpdated -= OnClipboardUpdated;
        _controller.ApplyLocalClipboardRequested -= OnApplyLocalClipboardRequested;
        _controller.NotificationsUpdated -= OnNotificationsUpdated;
        _controller.NotificationAlertRequested -= OnNotificationAlertRequested;
        _controller.DeviceTelemetryChanged -= OnDeviceTelemetryChanged;
        _controller.MediaStateChanged -= OnMediaStateChanged;
        _controller.DeviceControlsChanged -= OnDeviceControlsChanged;
        _controller.FindPhoneStateChanged -= OnFindPhoneStateChanged;
        _controller.CallsChanged -= OnCallsChanged;
        _callDurationTimer?.Stop();
        _callDurationTimer = null;
        CallsPopupStateChanged?.Invoke(false, false);
        _controller.PcRemoteChanged -= OnPcRemoteChanged;
        _controller.PcFindRequested -= OnPcFindRequested;
        _controller.ScreenMirrorStatusChanged -= OnScreenMirrorStatusChanged;
        _controller.ScreenMirrorPreviewFrameReady -= OnScreenMirrorPreviewFrameReady;
        _controller.ScreenMirrorPreviewCleared -= OnScreenMirrorPreviewCleared;
        _controller.PcDisplayStatusChanged -= OnPcDisplayStatusChanged;
        _controller.AudioBridgeStatusChanged -= OnAudioBridgeStatusChanged;
        _controller.PhoneStorageStateChanged -= OnPhoneStorageStateChanged;
        _controller.PhoneStorageClipboardCopyReady -= OnPhoneStorageClipboardCopyReady;
        _controller.GalleryThumbnailChanged -= OnGalleryThumbnail;
        _controller.PhoneGalleryStateChanged -= OnPhoneGalleryStateChanged;
        _controller.PhoneGalleryPreviewReady -= OnPhoneGalleryPreviewReady;
        _controller.PhoneGalleryShareReady -= OnPhoneGalleryShareReady;
        _phoneControlsHighlightCts?.Cancel();
        _phoneControlsHighlightCts?.Dispose();

        await _controller.DisposeAsync();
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
        get => _desktopSettings.AutoAcceptTrustedFiles;
        set
        {
            if (_desktopSettings.AutoAcceptTrustedFiles == value) return;
            _desktopSettings = _desktopSettings with { AutoAcceptTrustedFiles = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            SyncAutoAcceptToController();
        }
    }

    public bool AutoAcceptForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.AutoAcceptDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.AutoAcceptDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { AutoAcceptDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetAutoAcceptForDevice(dev.DeviceId, value);
            OnPropertyChanged();
        }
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

    private string _clipboardStatusText = "Clipboard sync is off for this device.";
    private bool _hasPendingReceivedClipboard;
    private Func<WindowsClipboardContent>? _readRichClipboardAction;
    private Func<string, uint?, string?, bool>? _writeLocalClipboardAction;
    private Func<IReadOnlyList<string>, bool>? _writeLocalClipboardFilesAction;
    private Action<bool>? _setClipboardMonitoring;
    private Action<bool>? _setIncludeClipboardHistory;

    public string ClipboardStatusText
    {
        get => _clipboardStatusText;
        private set => SetProperty(ref _clipboardStatusText, value);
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

    public string ClipboardAvailabilityText
    {
        get
        {
            var dev = _selectedDevice;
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
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.ClipboardSyncDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            var sendList = (_desktopSettings.ClipboardAutoSendDeviceIds ?? _desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            var receiveList = (_desktopSettings.ClipboardAutoReceiveDeviceIds ?? _desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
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
            _desktopSettings = _desktopSettings with
            {
                ClipboardSyncDeviceIds = list,
                ClipboardAutoSendDeviceIds = sendList,
                ClipboardAutoReceiveDeviceIds = receiveList
            };
            _settingsStore.Save(_desktopSettings);
            _controller.SetClipboardSyncForDevice(dev.DeviceId, value);
            _controller.SetClipboardAutoSendForDevice(dev.DeviceId, value);
            _controller.SetClipboardAutoReceiveForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            ClipboardStatusText = value
                ? $"Universal clipboard enabled for {dev.DeviceName}."
                : $"Universal clipboard disabled for {dev.DeviceName}.";
            OnPropertyChanged();
            OnPropertyChanged(nameof(ClipboardAvailabilityText));
            OnPropertyChanged(nameof(HomeClipboardSummary));
            OnPropertyChanged(nameof(CanToggleClipboardPauseOnHome));
            OnPropertyChanged(nameof(ClipboardAutoSendForSelectedDevice));
            OnPropertyChanged(nameof(ClipboardAutoReceiveForSelectedDevice));
        }
    }

    public bool ClipboardAutoSendForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            if (_desktopSettings.ClipboardAutoSendDeviceIds is null) return ClipboardSyncForSelectedDevice;
            return _desktopSettings.ClipboardAutoSendDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.ClipboardAutoSendDeviceIds ?? _desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { ClipboardAutoSendDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetClipboardAutoSendForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            OnPropertyChanged();
        }
    }

    public bool ClipboardAutoReceiveForSelectedDevice
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return false;
            if (_desktopSettings.ClipboardAutoReceiveDeviceIds is null) return ClipboardSyncForSelectedDevice;
            return _desktopSettings.ClipboardAutoReceiveDeviceIds.Contains(dev.DeviceId, StringComparer.Ordinal);
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.ClipboardAutoReceiveDeviceIds ?? _desktopSettings.ClipboardSyncDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { ClipboardAutoReceiveDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetClipboardAutoReceiveForDevice(dev.DeviceId, value);
            RefreshClipboardMonitoring();
            OnPropertyChanged();
        }
    }

    public bool IncludeReceivedClipsInHistory
    {
        get => _desktopSettings.IncludeReceivedClipsInHistory;
        set
        {
            if (_desktopSettings.IncludeReceivedClipsInHistory == value) return;
            _desktopSettings = _desktopSettings with { IncludeReceivedClipsInHistory = value };
            _settingsStore.Save(_desktopSettings);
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
            OnPropertyChanged(nameof(HomeClipboardSummary));
            OnPropertyChanged(nameof(CanToggleClipboardPauseOnHome));
        }
    }

    public string ClipboardPauseButtonText => IsClipboardSyncPaused ? "Resume Sync" : "Pause Sync";

    public bool ClipboardHistoryEnabled
    {
        get => _desktopSettings.ClipboardHistoryEnabled;
        set
        {
            if (_desktopSettings.ClipboardHistoryEnabled == value) return;
            _desktopSettings = _desktopSettings with { ClipboardHistoryEnabled = value };
            _settingsStore.Save(_desktopSettings);
            _controller.SetClipboardHistoryEnabled(value);
            RefreshClipboardHistory();
            OnPropertyChanged();
        }
    }

    public bool CopyReceivedFilesToClipboard
    {
        get => _desktopSettings.CopyReceivedFilesToClipboard;
        set
        {
            if (_desktopSettings.CopyReceivedFilesToClipboard == value) return;
            _desktopSettings = _desktopSettings with { CopyReceivedFilesToClipboard = value };
            _settingsStore.Save(_desktopSettings);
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
        _setIncludeClipboardHistory?.Invoke(_desktopSettings.IncludeReceivedClipsInHistory);
        _controller.SetClipboardHistoryEnabled(_desktopSettings.ClipboardHistoryEnabled);
        RefreshClipboardHistory();
    }

    private void RefreshClipboardHistory()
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

    private bool SupportsClipboard(string id) => _controller.GetAuthenticatedSessions()
        .Where(s => s.DeviceId == id)
        .OrderByDescending(s => s.ConnectedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)
        .FirstOrDefault()?.Capabilities?.Any(c => c is Capabilities.ClipboardSyncV1 or Capabilities.ClipboardV1) == true;

    private bool SupportsClipboardMedia(string id) => _controller.GetAuthenticatedSessions()
        .Where(s => s.DeviceId == id)
        .OrderByDescending(s => s.ConnectedAtUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)
        .FirstOrDefault()?.Capabilities?.Contains(Capabilities.ClipboardMediaV1, StringComparer.Ordinal) == true;

    public void RefreshClipboardMonitoring()
    {
        _setClipboardMonitoring?.Invoke(Devices.Any(d => d.IsAuthenticatedOnline &&
            (_controller.IsClipboardAutoSendEnabledForDevice(d.DeviceId) ||
                _controller.IsClipboardAutoReceiveEnabledForDevice(d.DeviceId)) && SupportsClipboard(d.DeviceId)));
    }

    public void NotifyLocalClipboardChanged()
    {
        _controller.RecordLocalClipboardChange();
        var targets = Devices.Where(d => d.IsAuthenticatedOnline &&
            _controller.IsClipboardAutoSendEnabledForDevice(d.DeviceId) && SupportsClipboard(d.DeviceId)).ToList();
        if (targets.Count == 0 || _readRichClipboardAction is null) return;
        var content = _readRichClipboardAction();
        DispatchClipboardContent(targets, content, requireAutoSyncEnabled: true);
    }

    private void SendCurrentClipboard()
    {
        var dev = _selectedDevice;
        if (dev is null || !dev.IsAuthenticatedOnline || _readRichClipboardAction is null) return;
        if (!ClipboardSyncForSelectedDevice || !SupportsClipboard(dev.DeviceId))
        {
            ClipboardStatusText = ClipboardAvailabilityText;
            ShowHomeFeedback(ClipboardAvailabilityText, isError: true);
            return;
        }
        var content = _readRichClipboardAction();
        DispatchClipboardContent([dev], content, requireAutoSyncEnabled: false);
        if (!string.IsNullOrEmpty(ClipboardStatusText))
        {
            ShowHomeFeedback(ClipboardStatusText);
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

    public void SetTransferNoticeAction(Action<string, string> showNotice)
    {
        _showTransferNoticeAction = showNotice;
    }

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
            var dev = _selectedDevice;
            if (dev is null) return false;
            return _desktopSettings.NotificationMirrorDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = _selectedDevice;
            if (dev is null) return;
            var list = (_desktopSettings.NotificationMirrorDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _desktopSettings = _desktopSettings with { NotificationMirrorDeviceIds = list };
            _settingsStore.Save(_desktopSettings);
            _controller.SetNotificationMirrorForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NotificationsEmptyMessage));
            RefreshNotificationStatusPresentation();
            RefreshNotificationsSnapshotCommand.RaiseCanExecuteChanged();
        }
    }

    public bool ShowDesktopNotificationAlerts
    {
        get => _desktopSettings.ShowDesktopNotificationAlerts;
        set
        {
            if (_desktopSettings.ShowDesktopNotificationAlerts == value) return;
            _desktopSettings = _desktopSettings with { ShowDesktopNotificationAlerts = value };
            _settingsStore.Save(_desktopSettings);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DesktopAlertsPauseButtonText));
        }
    }

    public string DesktopAlertsPauseButtonText => ShowDesktopNotificationAlerts ? "Pause pop-ups" : "Resume pop-ups";

    public bool HideNotificationContent
    {
        get => _desktopSettings.HideNotificationContent;
        set
        {
            if (_desktopSettings.HideNotificationContent == value) return;
            _desktopSettings = _desktopSettings with { HideNotificationContent = value };
            _settingsStore.Save(_desktopSettings);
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
            var dev = _selectedDevice;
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
            var dev = _selectedDevice;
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
            var dev = _selectedDevice;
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
            var dev = _selectedDevice;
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
        var dev = _selectedDevice;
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
        var dev = _selectedDevice;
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
        var dev = _selectedDevice;
        if (dev is null) return;
        NotificationActionStatusText = _controller.RequestNotificationSnapshot(dev.DeviceId)
            ? string.Empty
            : "Snapshot request unavailable right now (check connection and phone permission).";
    }

    private void OnNotificationsUpdated(NotificationFeedSnapshot feed) =>
        _dispatcher.Invoke(() => ApplyNotificationFeedSnapshot(feed));

    private void OnNotificationAlertRequested(NotificationAlertEvent alert) =>
        _dispatcher.Invoke(() =>
        {
            if (!_desktopSettings.ShowDesktopNotificationAlerts || IsNotificationsPaused) return;

            var devName = Devices.FirstOrDefault(d => string.Equals(d.DeviceId, alert.DeviceId, StringComparison.Ordinal))?.DeviceName ?? "Phone";
            var hideContent = _desktopSettings.HideNotificationContent ||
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
        });

    private void ApplyNotificationFeedSnapshot(NotificationFeedSnapshot feed)
    {
        _latestNotificationFeed = feed;
        var deviceNames = Devices.ToDictionary(d => d.DeviceId, d => d.DeviceName, StringComparer.Ordinal);
        var hideLocal = _desktopSettings.HideNotificationContent;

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

    private void RefreshNotificationStatusPresentation()
    {
        OnPropertyChanged(nameof(IsNotificationSyncActive));
        OnPropertyChanged(nameof(ShowNotificationSetupCard));
        OnPropertyChanged(nameof(NotificationSetupTitle));
        OnPropertyChanged(nameof(NotificationSetupDetail));
        OnPropertyChanged(nameof(NotificationSetupActionText));
        OnPropertyChanged(nameof(HasNotificationSetupAction));
        OnPropertyChanged(nameof(ShowInlineNotificationRecoveryBanner));

        var dev = _selectedDevice;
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
                var dev = _selectedDevice;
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
        var dev = _selectedDevice;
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
        var dev = _selectedDevice;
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

    private void RefreshTransferQueueAndHistory()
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
                    ClipboardStatusText = snap.Direction == FileTransferDirection.AndroidToWindows
                        ? "Clipboard image applied from peer."
                        : "Clipboard image sent to peer.";
                }
                else if (snap.State == FileTransferState.Failed)
                {
                    ClipboardStatusText = $"Clipboard transfer failed: {snap.ErrorMessage}";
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
                    CopyReceivedFilesToClipboard &&
                    !string.IsNullOrEmpty(snap.FinalFilePath))
                {
                    _writeLocalClipboardFilesAction?.Invoke([snap.FinalFilePath]);
                }
                FileTransferStatusText = $"Completed: {snap.FileName}";
                var verb = snap.Direction == FileTransferDirection.AndroidToWindows ? "Received" : "Sent";
                ShowHomeFeedback($"File {verb.ToLowerInvariant()}: {snap.FileName}");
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
                ShowHomeFeedback($"Transfer failed: {snap.FileName} ({snap.ErrorMessage})", isError: true);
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
        if (_toastService is not null)
        {
            _toastService.ShowLocalNotice(title, body, tagKey: tagKey, heroImagePath: heroImagePath, openFilesOnClick: true);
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
    private string? _previewDevice;
    private BitmapSource? _phoneGalleryPreviewImage;
    private GalleryVideoPlayer? _galleryPlayer;
    public bool GalleryVideoActive => _galleryPlayer is not null;
    public void ToggleGalleryVideo() => _galleryPlayer?.Toggle();
    private bool _requestedDetail;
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
    public bool CanPhoneStorageBack => _phoneStorageBackStack.Count > 0 && _selectedDevice is { IsAuthenticatedOnline: true };
    public bool CanPhoneStorageForward => _phoneStorageForwardStack.Count > 0 && _selectedDevice is { IsAuthenticatedOnline: true };
    public bool CanPhoneStorageUp => !string.IsNullOrEmpty(_phoneStorageSnapshot.CurrentPath) && _selectedDevice is { IsAuthenticatedOnline: true };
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

    private void EnsurePhoneStorageLoaded()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev)
        {
            ApplyPhoneStorageSnapshot(_controller.GetPhoneStorageSnapshot(_selectedDevice?.DeviceId));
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
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _phoneStorageBannerNotice = null;
        _controller.RequestPhoneStorageAccessStatus(dev.DeviceId);
    }

    private void RefreshPhoneStorage()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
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
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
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
        if (_phoneStorageBackStack.Count == 0 || _selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        _phoneStorageForwardStack.Push(_phoneStorageSnapshot.CurrentPath);
        var prev = _phoneStorageBackStack.Pop();
        _controller.ListPhoneStorageDirectory(dev.DeviceId, prev);
        RaisePhoneStorageNavCanExecute();
    }

    private void NavigatePhoneStorageForward()
    {
        if (_phoneStorageForwardStack.Count == 0 || _selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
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
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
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
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev) return;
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
            if (_selectedDevice?.DeviceId == deviceId || string.IsNullOrEmpty(deviceId))
            {
                ApplyPhoneStorageSnapshot(_controller.GetPhoneStorageSnapshot(_selectedDevice?.DeviceId));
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
        var dev = _selectedDevice;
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
        var existing = (_desktopSettings.FolderSyncPairs ?? []).ToList();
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

        _desktopSettings = _desktopSettings with { FolderSyncPairs = existing };
        _settingsStore.Save(_desktopSettings);
        NewSyncLocalPath = string.Empty;
        SetFolderSyncStatus($"Added folder pair for {dev.DeviceName}.", isError: false);
        RefreshFolderSyncPairs();
    }

    private void RemoveFolderSyncPair(string? pairId)
    {
        if (string.IsNullOrWhiteSpace(pairId)) return;
        var list = (_desktopSettings.FolderSyncPairs ?? []).Where(p => !string.Equals(p.Id, pairId, StringComparison.Ordinal)).ToList();
        _desktopSettings = _desktopSettings with { FolderSyncPairs = list };
        _settingsStore.Save(_desktopSettings);
        RefreshFolderSyncPairs();
    }

    private void ToggleFolderSyncAuto(string? pairId)
    {
        if (string.IsNullOrWhiteSpace(pairId)) return;
        var list = (_desktopSettings.FolderSyncPairs ?? []).Select(p =>
            string.Equals(p.Id, pairId, StringComparison.Ordinal)
                ? p with { AutoSyncOnConnect = !p.AutoSyncOnConnect }
                : p).ToList();
        _desktopSettings = _desktopSettings with { FolderSyncPairs = list };
        _settingsStore.Save(_desktopSettings);
        RefreshFolderSyncPairs();
    }

    private void OpenFolderSyncLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true }); } catch { }
    }

    private void RefreshFolderSyncPairs()
    {
        var pairs = _desktopSettings.FolderSyncPairs ?? [];
        var devMap = Devices.ToDictionary(d => d.DeviceId, d => d.DeviceName, StringComparer.Ordinal);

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

    private void TriggerAutoSyncForNewlyConnectedDevices(HashSet<string> onlineIds)
    {
        _autoSyncedOnlineDeviceIds.RemoveWhere(id => !onlineIds.Contains(id));
        var pairs = _desktopSettings.FolderSyncPairs ?? [];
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

    private async Task SyncAllFolderPairsAsync()
    {
        var pairs = (_desktopSettings.FolderSyncPairs ?? []).Select(p => p.Id).ToList();
        foreach (var id in pairs)
        {
            await SyncFolderPairByIdAsync(id);
        }
    }

    private async Task SyncFolderPairByIdAsync(string? pairId)
    {
        if (string.IsNullOrWhiteSpace(pairId)) return;
        var pair = (_desktopSettings.FolderSyncPairs ?? []).FirstOrDefault(p => string.Equals(p.Id, pairId, StringComparison.Ordinal));
        if (pair is null || !_syncingPairIds.Add(pair.Id)) return;

        RefreshFolderSyncPairs();
        try
        {
            var dev = Devices.FirstOrDefault(d => string.Equals(d.DeviceId, pair.DeviceId, StringComparison.Ordinal));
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
        var list = (_desktopSettings.FolderSyncPairs ?? []).Select(p =>
            string.Equals(p.Id, pairId, StringComparison.Ordinal)
                ? p with { LastSyncedUtc = lastSyncedUtc ?? p.LastSyncedUtc, LastSummary = summary }
                : p).ToList();
        _desktopSettings = _desktopSettings with { FolderSyncPairs = list };
        _settingsStore.Save(_desktopSettings);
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
    public bool IsPhoneGalleryPreviewOpen => _phoneGalleryPreviewImage is not null;
    public bool IsPhoneGalleryPreviewImage => IsPhoneGalleryPreviewOpen;
    public BitmapSource? PhoneGalleryPreviewImage => _phoneGalleryPreviewImage;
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

    public async void RequestPhoneGalleryThumbnail(PhoneGalleryItemView? item)
    {
        if (item is null || _selectedDevice is not { IsAuthenticatedOnline: true } device)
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
        // Let recycled rows settle before doing a trust-store lookup and a network request.
        await Task.Delay(60);
        if (!item.InViewport || item.HasThumbnailBytes || _selectedDevice?.DeviceId != device.DeviceId) return;
        await Task.Run(() => _controller.RequestPhoneGalleryThumbnail(device.DeviceId, item.ItemId, item.MediaType));
    }

    public void ReleasePhoneGalleryThumbnail(PhoneGalleryItemView? item)
    {
        if (item is null) return;
        var pending = item.InViewport && !item.HasThumbnailBytes;
        item.ReleaseThumbnail();
        if (pending && _selectedDevice is { } device) _controller.CancelGalleryImage(device.DeviceId, item.ItemId);
    }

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

    private void OpenPhoneGallery()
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

    private void EnsurePhoneGalleryLoaded(bool resetToAll = false)
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } device)
        {
            ApplyPhoneGallerySnapshot(_controller.GetPhoneGallerySnapshot(_selectedDevice?.DeviceId));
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
        if (_selectedDevice is not { IsAuthenticatedOnline: true } device) return;
        _phoneGalleryBannerNotice = null;
        _controller.RequestPhoneGalleryAccessStatus(device.DeviceId);
        OnPropertyChanged(nameof(PhoneGalleryStatusText));
        OnPropertyChanged(nameof(HasPhoneGalleryNotice));
    }

    private void RefreshPhoneGallery()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } device) return;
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
        if (_selectedDevice is not { IsAuthenticatedOnline: true } device) return;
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
        if (_selectedDevice is not { IsAuthenticatedOnline: true } device) return;
        _controller.LoadNextPhoneGalleryPage(device.DeviceId);
    }

    private void DownloadSelectedPhoneGalleryMedia()
    {
        if (_selectedDevice is not { IsAuthenticatedOnline: true } device) return;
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
        if (_selectedDevice is not { IsAuthenticatedOnline: true } device) return;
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
        if (item is null || _selectedDevice is not { IsAuthenticatedOnline: true } device) return;
        _phoneGalleryViewerOpen = true;
        _phoneGalleryViewerItemId = item.ItemId;
        _phoneGalleryViewerZoom = 1;
        _phoneGalleryViewerLoading = true;
        _phoneGalleryViewerStatusText = "Loading preview...";
        NotifyPhoneGalleryViewerChanged();

        if (_phoneGalleryViewerWindow is null)
        {
            _phoneGalleryViewerWindow = new Nexus.Desktop.Views.PhoneGalleryViewerWindow(this)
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
        StopVideo();
        _previewDevice = deviceId;
        _requestedDetail = item.IsVideo;
        _phoneGalleryPreviewImage = item.Thumbnail;
        NotifyPhoneGalleryViewerChanged();

        if (item.IsVideo)
        {
            var stream = _controller.OpenGalleryVideo(deviceId, item.ItemId);
            if (stream is null) { VideoFailed(); return; }
            GalleryVideoPlayer? player = null;
            var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            player = new GalleryVideoPlayer(stream, item.VideoMime, (pixels, width, height) =>
                ui.Invoke(() =>
                {
                    if (_galleryPlayer != player) return;
                    var frame = _phoneGalleryPreviewImage as WriteableBitmap;
                    if (frame is null)
                    {
                        frame = new WriteableBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null);
                        _phoneGalleryPreviewImage = frame;
                        _phoneGalleryViewerLoading = false;
                        _phoneGalleryViewerStatusText = null;
                        NotifyPhoneGalleryViewerChanged();
                    }
                    frame.WritePixels(new System.Windows.Int32Rect(0, 0, width, height), pixels, width * 4, 0);
                }), () => _dispatcher.Invoke(() => { if (_galleryPlayer == player) VideoFailed(); }));
            _galleryPlayer = player;
            player.Start();
            return;
        }
        var (sent, error) = _controller.PreviewPhoneGalleryMedia(deviceId, item.ItemId);
        if (sent) return;

        _phoneGalleryViewerLoading = false;
        _phoneGalleryViewerStatusText = error ?? "Could not load the original media.";
        NotifyPhoneGalleryViewerChanged();
    }

    private void StopVideo()
    {
        var previous = _galleryPlayer;
        _galleryPlayer = null;
        if (previous is not null) _ = Task.Run(previous.Dispose);
    }

    private void VideoFailed()
    {
        StopVideo();
        _phoneGalleryViewerLoading = false;
        _phoneGalleryViewerStatusText = "Video playback failed. Check the connection, phone app version and Windows codec support.";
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
            if (_selectedDevice is not { IsAuthenticatedOnline: true } device ||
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
            _selectedDevice is not { IsAuthenticatedOnline: true } device)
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
        if (next > 1 && !_requestedDetail && _previewDevice is { } id && _phoneGalleryViewerItemId is { } item)
        {
            _requestedDetail = true;
            _controller.PreviewPhoneGalleryMedia(id, item, 2560);
        }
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
        OnPropertyChanged(nameof(GalleryVideoActive));
        OnPropertyChanged(nameof(IsPhoneGalleryPreviewImage));
        OnPropertyChanged(nameof(PhoneGalleryPreviewImage));
        OnPropertyChanged(nameof(PhoneGalleryViewerZoom));
        OnPropertyChanged(nameof(PhoneGalleryViewerZoomText));
        NotifyPhoneGalleryViewerNavigationChanged();
        PhoneGalleryViewerDownloadCommand.RaiseCanExecuteChanged();
        PhoneGalleryCloseViewerCommand.RaiseCanExecuteChanged();
    }

    private void ClosePhoneGalleryPreview() => ClosePhoneGalleryPreview(closeWindow: true);

    private void ClosePhoneGalleryPreview(bool closeWindow)
    {
        if (_previewDevice is { } id) _controller.CancelGalleryImage(id);
        StopVideo();
        _previewDevice = null;
        var window = _phoneGalleryViewerWindow;
        _phoneGalleryViewerWindow = null;
        _phoneGalleryViewerOpen = false;
        _phoneGalleryViewerLoading = false;
        _phoneGalleryViewerItemId = null;
        _phoneGalleryViewerPendingNavigation = 0;
        _phoneGalleryViewerStatusText = null;
        _phoneGalleryPreviewImage = null;
        NotifyPhoneGalleryViewerChanged();
        if (closeWindow && window?.IsVisible == true) window.Close();
    }

    public void OnPhoneGalleryViewerWindowClosed()
    {
        _phoneGalleryViewerWindow = null;
        if (_phoneGalleryViewerOpen)
        {
            ClosePhoneGalleryPreview(closeWindow: false);
        }
    }

    private void OnGalleryThumbnail((string Device, string Item) change)
    {
        _dispatcher.Invoke(() =>
        {
            if (_selectedDevice?.DeviceId != change.Device) return;
            var index = FindPhoneGalleryItemIndex(change.Item);
            if (index >= 0 && PhoneGalleryItems[index].InViewport)
                PhoneGalleryItems[index].UpdateThumbnail(_controller.GetPhoneGalleryThumbnail(change.Device, change.Item), _dispatcher);
        });
    }

    private void OnPhoneGalleryStateChanged(string deviceId)
    {
        _dispatcher.Invoke(() =>
        {
            if (_selectedDevice?.DeviceId == deviceId || string.IsNullOrEmpty(deviceId))
            {
                ApplyPhoneGallerySnapshot(_controller.GetPhoneGallerySnapshot(_selectedDevice?.DeviceId));
            }
        });
    }

    private async void OnPhoneGalleryPreviewReady(PhoneGalleryPreviewReadyEvent evt)
    {
        BitmapImage? image = null;
        try
        {
            image = await Task.Run(() => PhoneGalleryItemView.DecodeThumbnail(evt.Bytes, 2560), evt.Cancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception) { /* Unsupported or malformed image. */ }
        _dispatcher.Invoke(() =>
        {
            if (evt.Cancellation.IsCancellationRequested || !_phoneGalleryViewerOpen ||
                _selectedDevice?.DeviceId != evt.DeviceId || _phoneGalleryViewerItemId != evt.ItemId) return;
            if (image is not null) _phoneGalleryPreviewImage = image;
            _phoneGalleryViewerLoading = false;
            _phoneGalleryViewerStatusText = image is null && _phoneGalleryPreviewImage is null
                ? "This photo cannot be previewed. Refresh Gallery and try again." : null;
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

    private void ApplyPhoneGallerySnapshot(PhoneGalleryDeviceSnapshot snapshot)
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

    // ---- Workspace (Continuity, Shared Workspace, Cross-Device Search, Automation, Device Health) ----
    private string _continuityHandoffText = string.Empty;
    private string? _continuityFeedbackText;
    private bool _continuityFeedbackIsError;
    private string _newSharedItemTitle = string.Empty;
    private string _newSharedItemContent = string.Empty;
    private string? _sharedWorkspaceFeedbackText;
    private bool _sharedWorkspaceFeedbackIsError;
    private string _crossDeviceSearchQuery = string.Empty;
    private string _crossDeviceSearchFilter = "all";
    private string _newAutomationRuleName = string.Empty;
    private AutomationTriggerKind _newAutomationTrigger = AutomationTriggerKind.PhoneConnected;
    private AutomationActionKind _newAutomationAction = AutomationActionKind.ShowDesktopAlert;
    private string? _automationFeedbackText;
    private bool _automationFeedbackIsError;
    private readonly HashSet<string> _lastOnlineDevicesForAutomation = new(StringComparer.Ordinal);
    private bool _automationConnectivityInitialized;
    private readonly Dictionary<string, (int? Battery, bool? IsCharging)> _lastTelemetryForAutomation = new(StringComparer.Ordinal);

    public IReadOnlyList<AutomationOption<AutomationTriggerKind>> AutomationTriggerOptions { get; } =
    [
        new(AutomationTriggerKind.PhoneConnected, "Phone connects"),
        new(AutomationTriggerKind.PhoneDisconnected, "Phone disconnects"),
        new(AutomationTriggerKind.BatteryLow, "Battery low (≤ 20%)"),
        new(AutomationTriggerKind.ChargingStarted, "Charging started")
    ];

    public IReadOnlyList<AutomationOption<AutomationActionKind>> AutomationActionOptions { get; } =
    [
        new(AutomationActionKind.ShowDesktopAlert, "Show status alert"),
        new(AutomationActionKind.SyncFolders, "Sync configured folders"),
        new(AutomationActionKind.RefreshTelemetry, "Refresh phone telemetry"),
        new(AutomationActionKind.PauseMediaDisplay, "Pause media display locally")
    ];

    public string ContinuityHandoffText
    {
        get => _continuityHandoffText;
        set => SetProperty(ref _continuityHandoffText, value ?? string.Empty);
    }

    public string? ContinuityFeedbackText
    {
        get => _continuityFeedbackText;
        private set
        {
            if (SetProperty(ref _continuityFeedbackText, value))
                OnPropertyChanged(nameof(HasContinuityFeedback));
        }
    }

    public bool ContinuityFeedbackIsError
    {
        get => _continuityFeedbackIsError;
        private set => SetProperty(ref _continuityFeedbackIsError, value);
    }

    public bool HasContinuityFeedback => !string.IsNullOrWhiteSpace(_continuityFeedbackText);
    public bool HasContinuityActivity => ContinuityActivityItems.Count > 0;
    public bool HasNoContinuityActivity => ContinuityActivityItems.Count == 0;

    public string NewSharedItemTitle
    {
        get => _newSharedItemTitle;
        set => SetProperty(ref _newSharedItemTitle, value ?? string.Empty);
    }

    public string NewSharedItemContent
    {
        get => _newSharedItemContent;
        set => SetProperty(ref _newSharedItemContent, value ?? string.Empty);
    }

    public string? SharedWorkspaceFeedbackText
    {
        get => _sharedWorkspaceFeedbackText;
        private set
        {
            if (SetProperty(ref _sharedWorkspaceFeedbackText, value))
                OnPropertyChanged(nameof(HasSharedWorkspaceFeedback));
        }
    }

    public bool SharedWorkspaceFeedbackIsError
    {
        get => _sharedWorkspaceFeedbackIsError;
        private set => SetProperty(ref _sharedWorkspaceFeedbackIsError, value);
    }

    public bool HasSharedWorkspaceFeedback => !string.IsNullOrWhiteSpace(_sharedWorkspaceFeedbackText);
    public bool HasSharedWorkspaceItems => SharedWorkspaceItems.Count > 0;
    public bool HasNoSharedWorkspaceItems => SharedWorkspaceItems.Count == 0;

    public string CrossDeviceSearchQuery
    {
        get => _crossDeviceSearchQuery;
        set
        {
            if (SetProperty(ref _crossDeviceSearchQuery, value ?? string.Empty))
            {
                RebuildCrossDeviceSearchResults();
                OnPropertyChanged(nameof(HasCrossDeviceSearchQuery));
            }
        }
    }

    public bool HasCrossDeviceSearchQuery => !string.IsNullOrWhiteSpace(_crossDeviceSearchQuery);
    public string CrossDeviceSearchFilter => _crossDeviceSearchFilter;
    public bool IsSearchFilterAll => _crossDeviceSearchFilter == "all";
    public bool IsSearchFilterFiles => _crossDeviceSearchFilter == "files";
    public bool IsSearchFilterGallery => _crossDeviceSearchFilter == "gallery";
    public bool IsSearchFilterNotes => _crossDeviceSearchFilter == "notes";
    public bool IsSearchFilterMessages => _crossDeviceSearchFilter == "messages";
    public bool IsSearchFilterClipboard => _crossDeviceSearchFilter == "clipboard";
    public bool HasCrossDeviceSearchResults => CrossDeviceSearchResults.Count > 0;
    public bool HasNoCrossDeviceSearchResults => CrossDeviceSearchResults.Count == 0;
    public string CrossDeviceSearchSummaryText =>
        string.IsNullOrWhiteSpace(_crossDeviceSearchQuery)
            ? $"{CrossDeviceSearchResults.Count} indexed item{(CrossDeviceSearchResults.Count == 1 ? "" : "s")} available across connected & local sources."
            : $"{CrossDeviceSearchResults.Count} result{(CrossDeviceSearchResults.Count == 1 ? "" : "s")} for \"{_crossDeviceSearchQuery.Trim()}\"";

    public string NewAutomationRuleName
    {
        get => _newAutomationRuleName;
        set => SetProperty(ref _newAutomationRuleName, value ?? string.Empty);
    }

    public AutomationTriggerKind NewAutomationTrigger
    {
        get => _newAutomationTrigger;
        set => SetProperty(ref _newAutomationTrigger, value);
    }

    public AutomationActionKind NewAutomationAction
    {
        get => _newAutomationAction;
        set => SetProperty(ref _newAutomationAction, value);
    }

    public string? AutomationFeedbackText
    {
        get => _automationFeedbackText;
        private set
        {
            if (SetProperty(ref _automationFeedbackText, value))
                OnPropertyChanged(nameof(HasAutomationFeedback));
        }
    }

    public bool AutomationFeedbackIsError
    {
        get => _automationFeedbackIsError;
        private set => SetProperty(ref _automationFeedbackIsError, value);
    }

    public bool HasAutomationFeedback => !string.IsNullOrWhiteSpace(_automationFeedbackText);
    public bool HasAutomationRules => AutomationRules.Count > 0;
    public bool HasNoAutomationRules => AutomationRules.Count == 0;

    public string HealthChargingValueText
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null || !dev.IsAuthenticatedOnline) return "—";
            var telemetry = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId)?.LatestTelemetry;
            if (telemetry is null) return "Unknown";
            return telemetry.ChargingState switch
            {
                DeviceChargingStates.Charging => "Charging",
                DeviceChargingStates.Full => "Full",
                DeviceChargingStates.Discharging => "On battery",
                DeviceChargingStates.NotCharging => "Not charging",
                _ => "Unknown"
            };
        }
    }

    public string HealthChargingSubtext
    {
        get
        {
            var dev = _selectedDevice;
            if (dev is null) return "No paired phone selected";
            if (!dev.IsAuthenticatedOnline) return "Phone is offline";
            var snap = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId);
            if (snap is null || !snap.SupportedByPeer) return "Telemetry unavailable";
            if (snap.RemoteSharingDisabled) return "Sharing paused on phone";
            var telemetry = snap.LatestTelemetry;
            if (telemetry is null) return "Waiting for telemetry";
            return telemetry.PowerSaveMode == true ? "Power-saving mode is active" : "Normal power mode";
        }
    }

    public string HealthStorageReadinessValueText
    {
        get
        {
            var syncCount = _desktopSettings.FolderSyncPairs?.Count ?? 0;
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev)
                return syncCount == 0 ? "Offline" : $"{syncCount} sync pair{(syncCount == 1 ? "" : "s")}";
            var storageSnap = _controller.GetPhoneStorageSnapshot(dev.DeviceId);
            var gallerySnap = _controller.GetPhoneGallerySnapshot(dev.DeviceId);
            if (storageSnap.AccessGranted && gallerySnap.AccessGranted) return "Ready";
            if (storageSnap.AccessGranted || gallerySnap.AccessGranted) return "Partial";
            return "Needs access";
        }
    }

    public string HealthStorageReadinessSubtext
    {
        get
        {
            var syncCount = _desktopSettings.FolderSyncPairs?.Count ?? 0;
            if (_selectedDevice is not { IsAuthenticatedOnline: true } dev)
                return $"{syncCount} folder sync pair{(syncCount == 1 ? "" : "s")} configured";
            var storageSnap = _controller.GetPhoneStorageSnapshot(dev.DeviceId);
            var gallerySnap = _controller.GetPhoneGallerySnapshot(dev.DeviceId);
            var s = storageSnap.AccessGranted ? "Storage OK" : "Storage off";
            var g = gallerySnap.AccessGranted ? "Gallery OK" : "Gallery off";
            return $"{s} · {g} · {syncCount} sync pair{(syncCount == 1 ? "" : "s")}";
        }
    }

    private void RefreshWorkspaceAll()
    {
        RefreshContinuityActivity();
        RefreshSharedWorkspaceItems();
        RebuildCrossDeviceSearchResults();
        RefreshAutomationRules();
        RefreshWorkspaceHealthExtras();
    }

    public bool HasHealthStorageData => TryGetHealthStorageMetrics(out _, out _, out _);

    public double HealthStorageUsedPercent
    {
        get
        {
            if (!TryGetHealthStorageMetrics(out var total, out var avail, out var used)) return 0;
            return Math.Clamp((double)used * 100.0 / total, 0, 100);
        }
    }

    public bool HealthStorageIsHigh => HealthStorageUsedPercent >= 75.0 && HealthStorageUsedPercent < 90.0;
    public bool HealthStorageIsCritical => HealthStorageUsedPercent >= 90.0;

    public string HealthStorageFreeValueText
    {
        get
        {
            if (!TryGetHealthStorageMetrics(out _, out var avail, out _)) return "—";
            return $"{FormatBytes(avail)} free";
        }
    }

    public string HealthStorageUsedDisplay =>
        TryGetHealthStorageMetrics(out _, out _, out var used) ? FormatBytes(used) : "—";

    public string HealthStorageFreeDisplay =>
        TryGetHealthStorageMetrics(out _, out var avail, out _) ? FormatBytes(avail) : "—";

    public string HealthStorageTotalDisplay =>
        TryGetHealthStorageMetrics(out var total, out _, out _) ? FormatBytes(total) : "—";

    public string HealthStoragePercentLabel
    {
        get
        {
            if (!TryGetHealthStorageMetrics(out _, out _, out _)) return "Unavailable";
            var pct = HealthStorageUsedPercent;
            return pct >= 90 ? $"{pct:F0}% used · Low space" : $"{pct:F0}% used";
        }
    }

    public string HealthStorageStatusText
    {
        get
        {
            if (!HasPairedDevices || _selectedDevice is null)
                return "Pair an Android phone to view live internal storage usage.";
            if (!DeviceTelemetryForSelectedDevice)
                return "Device telemetry is turned off in Windows settings.";
            var snap = SelectedTelemetrySnapshot;
            if (snap is { RemoteSharingDisabled: true })
                return "Device telemetry sharing is turned off on your phone.";
            if (snap?.LatestTelemetry is not { } info)
                return SelectedDeviceIsOnline ? "Waiting for phone telemetry snapshot…" : "Phone is offline.";
            if (info.StorageTotalBytes is not { } total || total <= 0 ||
                info.StorageAvailableBytes is not { } avail || avail < 0 || avail > total)
                return "Install the updated Nexus Android app on your phone to report live storage usage.";
            return snap.IsStale && !snap.IsConnected
                ? "Showing last known internal storage reading while phone is offline."
                : "Internal shared storage reported live via device.info.v1.";
        }
    }

    public string HealthBatteryPercentBadge
    {
        get
        {
            if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return "—";
            var snap = SelectedTelemetrySnapshot;
            if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry?.BatteryPercent is not { } pct)
                return "—";
            return $"{pct}%";
        }
    }

    public string HealthPowerSourceBadge
    {
        get
        {
            if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return "—";
            var snap = SelectedTelemetrySnapshot;
            if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info)
                return "—";
            return info.PowerSource switch
            {
                DevicePowerSources.Ac => "AC",
                DevicePowerSources.Usb => "USB",
                DevicePowerSources.Wireless => "Wireless",
                DevicePowerSources.Dock => "Dock",
                DevicePowerSources.None => "Battery",
                _ => "Unknown"
            };
        }
    }

    public string HealthConnectionBadgeText =>
        SelectedDeviceIsOnline ? "Online" : (HasPairedDevices ? "Offline" : "Not paired");

    private bool TryGetHealthStorageMetrics(out long totalBytes, out long availableBytes, out long usedBytes)
    {
        totalBytes = 0;
        availableBytes = 0;
        usedBytes = 0;
        if (!HasPairedDevices || _selectedDevice is null || !DeviceTelemetryForSelectedDevice) return false;
        var snap = SelectedTelemetrySnapshot;
        if (snap is { RemoteSharingDisabled: true } || snap?.LatestTelemetry is not { } info) return false;
        if (info.StorageTotalBytes is not { } total || total <= 0 || info.StorageAvailableBytes is not { } avail) return false;
        if (avail < 0 || avail > total) return false;
        totalBytes = total;
        availableBytes = avail;
        usedBytes = total - avail;
        return true;
    }

    private void RefreshWorkspaceHealthExtras()
    {
        OnPropertyChanged(nameof(HealthChargingValueText));
        OnPropertyChanged(nameof(HealthChargingSubtext));
        OnPropertyChanged(nameof(HealthStorageReadinessValueText));
        OnPropertyChanged(nameof(HealthStorageReadinessSubtext));
        OnPropertyChanged(nameof(HasHealthStorageData));
        OnPropertyChanged(nameof(HealthStorageUsedPercent));
        OnPropertyChanged(nameof(HealthStorageIsHigh));
        OnPropertyChanged(nameof(HealthStorageIsCritical));
        OnPropertyChanged(nameof(HealthStorageFreeValueText));
        OnPropertyChanged(nameof(HealthStorageUsedDisplay));
        OnPropertyChanged(nameof(HealthStorageFreeDisplay));
        OnPropertyChanged(nameof(HealthStorageTotalDisplay));
        OnPropertyChanged(nameof(HealthStoragePercentLabel));
        OnPropertyChanged(nameof(HealthStorageStatusText));
        OnPropertyChanged(nameof(HealthBatteryPercentBadge));
        OnPropertyChanged(nameof(HealthPowerSourceBadge));
        OnPropertyChanged(nameof(HealthConnectionBadgeText));
    }

    private void SendContinuityText()
    {
        var text = _continuityHandoffText.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            ContinuityFeedbackIsError = true;
            ContinuityFeedbackText = "Enter a link or note to send.";
            return;
        }
        try { System.Windows.Clipboard.SetText(text); } catch { }
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev)
        {
            ContinuityFeedbackIsError = true;
            ContinuityFeedbackText = "Copied locally. Connect your phone to send it over Wi-Fi.";
            return;
        }
        var (sent, msg) = _controller.PublishClipboard(dev.DeviceId, text, isSensitive: false, requireAutoSyncEnabled: false);
        ContinuityFeedbackIsError = !sent;
        ContinuityFeedbackText = sent
            ? $"Sent to {dev.DeviceName} clipboard."
            : (msg ?? "Copied locally, but could not send to phone clipboard.");
        if (sent) ContinuityHandoffText = string.Empty;
        RefreshContinuityActivity();
    }

    private void RefreshContinuityActivity()
    {
        ContinuityActivityItems.Clear();
        foreach (var t in FileTransfers.Take(3))
        {
            ContinuityActivityItems.Add(new ContinuityActivityItem(
                "Transfer", t.FileName, $"{t.DirectionLabel} {t.PeerDeviceName} · {t.StateLabel}", "Active", "Files"));
        }
        foreach (var h in TransferHistory.Take(4))
        {
            ContinuityActivityItems.Add(new ContinuityActivityItem(
                "File", h.FileName, $"{h.DirectionLabel} {h.PeerDeviceName} · {h.FinalStatusLabel}", h.RelativeTimestamp, "Files"));
        }
        foreach (var c in ClipboardHistoryEntries.Take(4))
        {
            var preview = c.Text.ReplaceLineEndings(" ");
            if (preview.Length > 72) preview = preview[..72] + "…";
            ContinuityActivityItems.Add(new ContinuityActivityItem(
                "Clipboard", preview, c.Direction, c.CreatedAtUtc.ToLocalTime().ToString("t"), "Clipboard"));
        }
        foreach (var n in Notifications.Take(3))
        {
            ContinuityActivityItems.Add(new ContinuityActivityItem(
                "Message", string.IsNullOrWhiteSpace(n.TitleDisplay) ? n.AppName : n.TitleDisplay, n.AppName, n.TimestampDisplay, "Messages"));
        }
        OnPropertyChanged(nameof(HasContinuityActivity));
        OnPropertyChanged(nameof(HasNoContinuityActivity));
    }

    private void AddSharedWorkspaceItem()
    {
        var content = _newSharedItemContent.Trim();
        if (string.IsNullOrWhiteSpace(content))
        {
            SharedWorkspaceFeedbackIsError = true;
            SharedWorkspaceFeedbackText = "Enter a note or URL before pinning.";
            return;
        }
        var isLink = IsValidHttpUrl(content);
        var title = _newSharedItemTitle.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            title = isLink && Uri.TryCreate(content, UriKind.Absolute, out var uri)
                ? uri.Host
                : (content.Length > 40 ? content[..40] + "…" : content);
        }
        var list = (_desktopSettings.SharedWorkspaceItems ?? []).ToList();
        list.Insert(0, new SharedWorkspaceItemRecord(
            Guid.NewGuid().ToString("N"),
            title,
            content,
            isLink,
            DateTimeOffset.UtcNow));
        _desktopSettings = _desktopSettings with { SharedWorkspaceItems = list };
        _settingsStore.Save(_desktopSettings);
        NewSharedItemTitle = string.Empty;
        NewSharedItemContent = string.Empty;
        SharedWorkspaceFeedbackIsError = false;
        SharedWorkspaceFeedbackText = isLink ? "Pinned link to shared workspace." : "Pinned note to shared workspace.";
        RefreshSharedWorkspaceItems();
        RebuildCrossDeviceSearchResults();
    }

    private void CopySharedWorkspaceItem(string? id)
    {
        var item = (_desktopSettings.SharedWorkspaceItems ?? []).FirstOrDefault(x => x.Id == id);
        if (item is null) return;
        try
        {
            System.Windows.Clipboard.SetText(item.Content);
            SharedWorkspaceFeedbackIsError = false;
            SharedWorkspaceFeedbackText = $"Copied \"{item.Title}\" to clipboard.";
        }
        catch { }
    }

    private void OpenSharedWorkspaceItem(string? id)
    {
        var item = (_desktopSettings.SharedWorkspaceItems ?? []).FirstOrDefault(x => x.Id == id);
        if (item is null || !IsValidHttpUrl(item.Content)) return;
        try
        {
            Process.Start(new ProcessStartInfo(item.Content) { UseShellExecute = true });
        }
        catch { }
    }

    private void SendSharedWorkspaceItemToPhone(string? id)
    {
        var item = (_desktopSettings.SharedWorkspaceItems ?? []).FirstOrDefault(x => x.Id == id);
        if (item is null) return;
        if (_selectedDevice is not { IsAuthenticatedOnline: true } dev)
        {
            SharedWorkspaceFeedbackIsError = true;
            SharedWorkspaceFeedbackText = "Connect your paired phone first to send.";
            return;
        }
        var (sent, msg) = _controller.PublishClipboard(dev.DeviceId, item.Content, isSensitive: false, requireAutoSyncEnabled: false);
        SharedWorkspaceFeedbackIsError = !sent;
        SharedWorkspaceFeedbackText = sent ? $"Sent \"{item.Title}\" to {dev.DeviceName}." : (msg ?? "Could not send item.");
    }

    private void DeleteSharedWorkspaceItem(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var list = (_desktopSettings.SharedWorkspaceItems ?? []).Where(x => x.Id != id).ToList();
        _desktopSettings = _desktopSettings with { SharedWorkspaceItems = list };
        _settingsStore.Save(_desktopSettings);
        RefreshSharedWorkspaceItems();
        RebuildCrossDeviceSearchResults();
    }

    private void RefreshSharedWorkspaceItems()
    {
        SharedWorkspaceItems.Clear();
        foreach (var item in _desktopSettings.SharedWorkspaceItems ?? [])
        {
            SharedWorkspaceItems.Add(new SharedWorkspaceItemView(
                item.Id,
                item.Title,
                item.Content,
                item.IsLink,
                item.IsLink ? "Link" : "Note",
                item.CreatedAtUtc.ToLocalTime().ToString("g")));
        }
        OnPropertyChanged(nameof(HasSharedWorkspaceItems));
        OnPropertyChanged(nameof(HasNoSharedWorkspaceItems));
    }

    private void SelectCrossDeviceSearchFilter(string? filter)
    {
        var next = (filter ?? "all").ToLowerInvariant();
        if (next is not ("all" or "files" or "gallery" or "notes" or "messages" or "clipboard")) return;
        _crossDeviceSearchFilter = next;
        OnPropertyChanged(nameof(CrossDeviceSearchFilter));
        OnPropertyChanged(nameof(IsSearchFilterAll));
        OnPropertyChanged(nameof(IsSearchFilterFiles));
        OnPropertyChanged(nameof(IsSearchFilterGallery));
        OnPropertyChanged(nameof(IsSearchFilterNotes));
        OnPropertyChanged(nameof(IsSearchFilterMessages));
        OnPropertyChanged(nameof(IsSearchFilterClipboard));
        RebuildCrossDeviceSearchResults();
    }

    public static bool MatchesCrossDeviceQuery(string? query, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var trimmed = query.Trim();
        return fields.Any(f => !string.IsNullOrWhiteSpace(f) && f.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private void RebuildCrossDeviceSearchResults()
    {
        var q = _crossDeviceSearchQuery;
        var filter = _crossDeviceSearchFilter;
        var results = new List<CrossDeviceSearchResultView>();

        if (filter is "all" or "notes")
        {
            foreach (var n in _desktopSettings.SharedWorkspaceItems ?? [])
            {
                if (!MatchesCrossDeviceQuery(q, n.Title, n.Content)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    n.IsLink ? "Link" : "Note", "notes", n.Title, n.Content,
                    n.IsLink ? "Open" : "Copy", n.Content, n.IsLink ? "url" : "copy"));
            }
        }
        if (filter is "all" or "files")
        {
            foreach (var f in PhoneStorageItems)
            {
                if (!MatchesCrossDeviceQuery(q, f.Name, f.Path, f.TypeDisplay)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    "Phone file", "files", f.Name, $"{f.TypeDisplay} · {f.SizeDisplay} · {f.Path}",
                    "Show", f.Path, "phone_storage"));
            }
            foreach (var h in TransferHistory)
            {
                if (!MatchesCrossDeviceQuery(q, h.FileName, h.PeerDeviceName, h.SavedFilePath)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    "Transfer", "files", h.FileName, $"{h.DirectionLabel} {h.PeerDeviceName} · {h.FinalStatusLabel}",
                    h.CanOpenFile ? "Open" : "Show", h.SavedFilePath ?? string.Empty, h.CanOpenFile ? "open_file" : "transfers"));
            }
        }
        if (filter is "all" or "gallery")
        {
            foreach (var g in PhoneGalleryItems)
            {
                if (!MatchesCrossDeviceQuery(q, g.DisplayName, g.MediaType)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    g.IsVideo ? "Video" : "Photo", "gallery", g.DisplayName, "Phone gallery",
                    "View", g.ItemId, "gallery"));
            }
        }
        if (filter is "all" or "messages")
        {
            foreach (var m in Notifications)
            {
                if (!MatchesCrossDeviceQuery(q, m.TitleDisplay, m.TextDisplay, m.AppName)) continue;
                results.Add(new CrossDeviceSearchResultView(
                    m.AppName, "messages", string.IsNullOrWhiteSpace(m.TitleDisplay) ? m.AppName : m.TitleDisplay, m.TextDisplay,
                    "Open", m.Id, "messages"));
            }
        }
        if (filter is "all" or "clipboard")
        {
            foreach (var c in ClipboardHistoryEntries)
            {
                if (!MatchesCrossDeviceQuery(q, c.Text, c.DetectedValue, c.Direction)) continue;
                var title = c.Text.ReplaceLineEndings(" ");
                if (title.Length > 60) title = title[..60] + "…";
                results.Add(new CrossDeviceSearchResultView(
                    "Clipboard", "clipboard", title, $"{c.Direction} · {c.CreatedAtUtc.ToLocalTime():g}",
                    "Copy", c.Text, "copy"));
            }
        }

        CrossDeviceSearchResults.Clear();
        foreach (var r in results.Take(80)) CrossDeviceSearchResults.Add(r);
        OnPropertyChanged(nameof(HasCrossDeviceSearchResults));
        OnPropertyChanged(nameof(HasNoCrossDeviceSearchResults));
        OnPropertyChanged(nameof(CrossDeviceSearchSummaryText));
    }

    private void OpenCrossDeviceSearchResult(CrossDeviceSearchResultView? result)
    {
        if (result is null) return;
        switch (result.TargetKey)
        {
            case "url":
                if (IsValidHttpUrl(result.Payload))
                {
                    try { Process.Start(new ProcessStartInfo(result.Payload) { UseShellExecute = true }); } catch { }
                }
                break;
            case "copy":
                if (!string.IsNullOrEmpty(result.Payload))
                {
                    try { System.Windows.Clipboard.SetText(result.Payload); } catch { }
                }
                break;
            case "open_file":
                if (!string.IsNullOrWhiteSpace(result.Payload) && File.Exists(result.Payload))
                {
                    try { Process.Start(new ProcessStartInfo(result.Payload) { UseShellExecute = true }); } catch { }
                }
                break;
            case "phone_storage":
                SelectedSection = NavSection.Files;
                SelectedFilesTab = FilesTab.PhoneStorage;
                break;
            case "transfers":
                SelectedSection = NavSection.Files;
                SelectedFilesTab = FilesTab.Transfers;
                break;
            case "gallery":
                SelectedSection = NavSection.Files;
                SelectedFilesTab = FilesTab.Gallery;
                break;
            case "messages":
                SelectedSection = NavSection.Messages;
                break;
        }
    }

    private void AddAutomationRule()
    {
        var name = _newAutomationRuleName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"{FormatAutomationTrigger(_newAutomationTrigger)} → {FormatAutomationAction(_newAutomationAction)}";
        }
        var list = (_desktopSettings.AutomationRules ?? []).ToList();
        list.Insert(0, new AutomationRuleRecord(
            Guid.NewGuid().ToString("N"),
            name,
            _newAutomationTrigger,
            _newAutomationAction,
            IsEnabled: true,
            LastTriggeredUtc: null,
            LastResult: "Ready"));
        _desktopSettings = _desktopSettings with { AutomationRules = list };
        _settingsStore.Save(_desktopSettings);
        NewAutomationRuleName = string.Empty;
        AutomationFeedbackIsError = false;
        AutomationFeedbackText = $"Added rule \"{name}\".";
        RefreshAutomationRules();
    }

    private void ToggleAutomationRule(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var list = (_desktopSettings.AutomationRules ?? []).Select(r =>
            r.Id == id ? r with { IsEnabled = !r.IsEnabled } : r).ToList();
        _desktopSettings = _desktopSettings with { AutomationRules = list };
        _settingsStore.Save(_desktopSettings);
        RefreshAutomationRules();
    }

    private void RemoveAutomationRule(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var list = (_desktopSettings.AutomationRules ?? []).Where(r => r.Id != id).ToList();
        _desktopSettings = _desktopSettings with { AutomationRules = list };
        _settingsStore.Save(_desktopSettings);
        RefreshAutomationRules();
    }

    private void RunAutomationRuleNow(string? id)
    {
        var rule = (_desktopSettings.AutomationRules ?? []).FirstOrDefault(r => r.Id == id);
        if (rule is null) return;
        ExecuteAutomationRule(rule, "Manual test");
    }

    private void EvaluateAutomationForConnectivity(HashSet<string> onlineIds)
    {
        if (!_automationConnectivityInitialized)
        {
            _lastOnlineDevicesForAutomation.Clear();
            foreach (var id in onlineIds) _lastOnlineDevicesForAutomation.Add(id);
            _automationConnectivityInitialized = true;
            return;
        }
        var connected = onlineIds.Where(id => !_lastOnlineDevicesForAutomation.Contains(id)).ToList();
        var disconnected = _lastOnlineDevicesForAutomation.Where(id => !onlineIds.Contains(id)).ToList();
        _lastOnlineDevicesForAutomation.Clear();
        foreach (var id in onlineIds) _lastOnlineDevicesForAutomation.Add(id);

        var rules = (_desktopSettings.AutomationRules ?? []).Where(r => r.IsEnabled).ToList();
        if (connected.Count > 0)
        {
            foreach (var rule in rules.Where(r => r.Trigger == AutomationTriggerKind.PhoneConnected))
                ExecuteAutomationRule(rule, "Phone connected");
        }
        if (disconnected.Count > 0)
        {
            foreach (var rule in rules.Where(r => r.Trigger == AutomationTriggerKind.PhoneDisconnected))
                ExecuteAutomationRule(rule, "Phone disconnected");
        }
    }

    private void EvaluateAutomationForTelemetry()
    {
        var rules = (_desktopSettings.AutomationRules ?? []).Where(r => r.IsEnabled).ToList();
        if (rules.Count == 0) return;

        foreach (var dev in ActiveDevices)
        {
            if (!dev.IsAuthenticatedOnline) continue;
            var snap = _controller.GetDeviceTelemetrySnapshot(dev.DeviceId);
            if (snap is null || !snap.SupportedByPeer || snap.RemoteSharingDisabled) continue;
            var telemetry = snap.LatestTelemetry;
            if (telemetry is null) continue;
            var isCharging = string.Equals(telemetry.ChargingState, DeviceChargingStates.Charging, StringComparison.Ordinal);
            _lastTelemetryForAutomation.TryGetValue(dev.DeviceId, out var prev);
            _lastTelemetryForAutomation[dev.DeviceId] = (telemetry.BatteryPercent, isCharging);

            if (telemetry.BatteryPercent is <= 20 && (prev.Battery is null || prev.Battery > 20))
            {
                foreach (var rule in rules.Where(r => r.Trigger == AutomationTriggerKind.BatteryLow))
                    ExecuteAutomationRule(rule, $"{dev.DeviceName} battery at {telemetry.BatteryPercent}%");
            }
            if (isCharging && prev.IsCharging == false)
            {
                foreach (var rule in rules.Where(r => r.Trigger == AutomationTriggerKind.ChargingStarted))
                    ExecuteAutomationRule(rule, $"{dev.DeviceName} started charging");
            }
        }
    }

    private void ExecuteAutomationRule(AutomationRuleRecord rule, string reason)
    {
        var resultMessage = reason;
        switch (rule.Action)
        {
            case AutomationActionKind.ShowDesktopAlert:
                ShowHomeFeedback($"Automation: {rule.Name} ({reason})");
                resultMessage = $"Alert shown ({reason})";
                break;
            case AutomationActionKind.SyncFolders:
                _ = SyncAllFolderPairsAsync();
                resultMessage = $"Started folder sync ({reason})";
                break;
            case AutomationActionKind.RefreshTelemetry:
                if (_selectedDevice is { IsAuthenticatedOnline: true } dev)
                {
                    _controller.RequestDeviceTelemetryRefresh(dev.DeviceId);
                    resultMessage = $"Refreshed telemetry ({reason})";
                }
                else
                {
                    resultMessage = "Skipped (phone offline)";
                }
                break;
            case AutomationActionKind.PauseMediaDisplay:
                IsMediaDisplayPausedLocally = true;
                resultMessage = $"Paused media display ({reason})";
                break;
        }
        var updated = (_desktopSettings.AutomationRules ?? []).Select(r =>
            r.Id == rule.Id
                ? r with { LastTriggeredUtc = DateTimeOffset.UtcNow, LastResult = resultMessage }
                : r).ToList();
        _desktopSettings = _desktopSettings with { AutomationRules = updated };
        _settingsStore.Save(_desktopSettings);
        AutomationFeedbackIsError = false;
        AutomationFeedbackText = $"Ran \"{rule.Name}\": {resultMessage}.";
        RefreshAutomationRules();
    }

    private void RefreshAutomationRules()
    {
        AutomationRules.Clear();
        foreach (var r in _desktopSettings.AutomationRules ?? [])
        {
            var lastRun = r.LastTriggeredUtc.HasValue
                ? $"Last run {r.LastTriggeredUtc.Value.ToLocalTime():g}"
                : "Not run yet";
            AutomationRules.Add(new AutomationRuleView(
                r.Id,
                r.Name,
                r.Trigger,
                FormatAutomationTrigger(r.Trigger),
                r.Action,
                FormatAutomationAction(r.Action),
                r.IsEnabled,
                lastRun,
                r.LastResult ?? "Ready"));
        }
        OnPropertyChanged(nameof(HasAutomationRules));
        OnPropertyChanged(nameof(HasNoAutomationRules));
    }

    private static string FormatAutomationTrigger(AutomationTriggerKind trigger) => trigger switch
    {
        AutomationTriggerKind.PhoneConnected => "Phone connects",
        AutomationTriggerKind.PhoneDisconnected => "Phone disconnects",
        AutomationTriggerKind.BatteryLow => "Battery ≤ 20%",
        AutomationTriggerKind.ChargingStarted => "Charging started",
        _ => trigger.ToString()
    };

    private static string FormatAutomationAction(AutomationActionKind action) => action switch
    {
        AutomationActionKind.ShowDesktopAlert => "Show alert",
        AutomationActionKind.SyncFolders => "Sync folders",
        AutomationActionKind.RefreshTelemetry => "Refresh telemetry",
        AutomationActionKind.PauseMediaDisplay => "Pause media display",
        _ => action.ToString()
    };

    private static bool IsValidHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string FormatBytes(long bytes)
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
    public string SyncButtonLabel => IsSyncing ? "Syncing…" : "Sync now";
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
