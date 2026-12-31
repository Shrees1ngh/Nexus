using Nexus.Core.Protocol;
using Nexus.Host.Transfers;

namespace Nexus.Desktop.ViewModels;

public sealed record MediaSessionChoiceView(
    string SessionKey,
    string AppName,
    string DisplayLabel,
    bool IsSelected);

public sealed record SentNotificationReplyView(
    string Text,
    string SentAtDisplay);

public sealed record SettingsSearchItem(
    string Title,
    string Description,
    SettingsCategory Category,
    string CategoryLabel,
    string Keywords,
    bool ExpandTroubleshooting = false);

public sealed record PhoneStorageBreadcrumbView(string Label, string Path);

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
