using Nexus.Host.Notifications;

namespace Nexus.Desktop.ViewModels;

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
