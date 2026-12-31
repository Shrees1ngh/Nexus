using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Host.Notifications;
using Nexus.Runtime;
using Nexus.Runtime.Media;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Manages remote phone media controls, active session selection, verified album
/// artwork decoding/caching, playback progress interpolation timer, media privacy
/// preferences, and capability descriptors. Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class MediaViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly SettingsViewModel _settings;
    private readonly FeatureCapabilityRegistry _capabilityRegistry;
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly Func<DeviceViewItem?> _getSelectedDevice;
    private readonly Func<bool> _getHasPairedDevices;
    private readonly Func<bool> _getIsHomeSelected;
    private readonly Action<string, bool>? _showHomeFeedback;

    private DispatcherTimer? _mediaProgressTimer;
    private bool _isWindowVisibleForMedia = true;
    private readonly Dictionary<string, (string ArtworkHash, BitmapSource Image)> _decodedArtworkCache = new(StringComparer.Ordinal);
    private BitmapSource? _currentMediaArtworkImage;
    private bool _disposed;

    public MediaViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        SettingsViewModel settings,
        FeatureCapabilityRegistry capabilityRegistry,
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        Func<DeviceViewItem?> getSelectedDevice,
        Func<bool> getHasPairedDevices,
        Func<bool> getIsHomeSelected,
        Action<string, bool>? showHomeFeedback = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _capabilityRegistry = capabilityRegistry ?? throw new ArgumentNullException(nameof(capabilityRegistry));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _getSelectedDevice = getSelectedDevice ?? throw new ArgumentNullException(nameof(getSelectedDevice));
        _getHasPairedDevices = getHasPairedDevices ?? throw new ArgumentNullException(nameof(getHasPairedDevices));
        _getIsHomeSelected = getIsHomeSelected ?? throw new ArgumentNullException(nameof(getIsHomeSelected));
        _showHomeFeedback = showHomeFeedback;

        MediaPreviousCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.Previous), () => CanMediaPrevious);
        MediaPlayPauseCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.TogglePlayPause), () => CanMediaPlayPause);
        MediaNextCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.Next), () => CanMediaNext);
        MediaStopCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.Stop), () => CanMediaStop);
        MediaSeekBackwardCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.SeekBackward, deltaMs: MediaControlsProtocolBounds.DefaultSeekDeltaMs), () => CanMediaSeekBackward);
        MediaSeekForwardCommand = new RelayCommand(() => DispatchSelectedMediaCommand(MediaCommands.SeekForward, deltaMs: MediaControlsProtocolBounds.DefaultSeekDeltaMs), () => CanMediaSeekForward);
        SelectMediaSessionCommand = new RelayCommand<string>(SelectMediaSession);
        EnableMediaControlsCommand = new RelayCommand(EnableMediaControlsQuick, () => CanOfferQuickEnableMedia);
        RefreshMediaCommand = new RelayCommand(RefreshMediaState, () => _getSelectedDevice() is { IsAuthenticatedOnline: true } && MediaControlForSelectedDevice && !IsMediaDisplayPausedLocally);

        _controller.MediaStateChanged += OnMediaStateChanged;

        if (System.Windows.Application.Current?.Dispatcher is { } appDispatcher)
        {
            _mediaProgressTimer = new DispatcherTimer(
                TimeSpan.FromSeconds(1),
                DispatcherPriority.Background,
                OnMediaProgressTimerTick,
                appDispatcher);
        }
    }

    public ObservableCollection<MediaSessionChoiceView> ActiveMediaSessions { get; } = [];

    public RelayCommand MediaPreviousCommand { get; }
    public RelayCommand MediaPlayPauseCommand { get; }
    public RelayCommand MediaNextCommand { get; }
    public RelayCommand MediaStopCommand { get; }
    public RelayCommand MediaSeekBackwardCommand { get; }
    public RelayCommand MediaSeekForwardCommand { get; }
    public RelayCommand<string> SelectMediaSessionCommand { get; }
    public RelayCommand EnableMediaControlsCommand { get; }
    public RelayCommand RefreshMediaCommand { get; }

    private bool HasPairedDevices => _getHasPairedDevices();
    private DeviceViewItem? SelectedDevice => _getSelectedDevice();
    private bool SelectedDeviceIsOnline => SelectedDevice is { IsAuthenticatedOnline: true };
    private string SelectedDeviceDisplayName => SelectedDevice?.DeviceName ?? "No device paired";

    public bool MediaControlForSelectedDevice
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null) return false;
            return _getSettings().MediaControlDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = SelectedDevice;
            if (dev is null) return;
            var current = _getSettings();
            var list = (current.MediaControlDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
                PurgeDecodedArtworkForDevice(dev.DeviceId);
            }
            _updateSettings(current with { MediaControlDeviceIds = list });
            _controller.SetMediaControlsEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshMediaPresentation();
        }
    }

    public bool IsMediaDisplayPausedLocally
    {
        get => _getSettings().IsMediaDisplayPausedLocally;
        set
        {
            var current = _getSettings();
            if (current.IsMediaDisplayPausedLocally == value) return;
            _updateSettings(current with { IsMediaDisplayPausedLocally = value });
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
        get => _getSettings().HideMediaMetadata;
        set
        {
            var current = _getSettings();
            if (current.HideMediaMetadata == value) return;
            _updateSettings(current with { HideMediaMetadata = value });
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
        SelectedDevice is { } dev ? _controller.GetMediaState(dev.DeviceId) : null;

    private MediaSessionItem? ResolveVisibleActiveMediaSession()
    {
        if (!HasPairedDevices || SelectedDevice is not { IsAuthenticatedOnline: true }) return null;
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
        SelectedDevice is { IsAuthenticatedOnline: true } &&
        MediaControlForSelectedDevice &&
        !IsMediaDisplayPausedLocally &&
        SelectedMediaSnapshot is { SupportedByPeer: true };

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

    public CapabilityDescriptor MediaControlsCapability => ResolveMediaCapability();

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

    public void RefreshMediaPresentation()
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

    public void SyncMediaProgressTimer()
    {
        var timer = _mediaProgressTimer;
        if (timer is null || _disposed) return;
        var item = ResolveVisibleActiveMediaSession();
        var shouldRun = ShouldRunMediaProgressTimer(
            _getIsHomeSelected(),
            _isWindowVisibleForMedia,
            IsMediaPlaying,
            item?.DurationMs,
            _settings.ReducedMotion);
        if (shouldRun && !timer.IsEnabled)
        {
            timer.Start();
        }
        else if (!shouldRun && timer.IsEnabled)
        {
            timer.Stop();
        }
    }

    private void OnMediaStateChanged() =>
        _dispatcher.Invoke(RefreshMediaPresentation);

    private void OnMediaProgressTimerTick(object? sender, EventArgs e) =>
        TickMediaProgressInterpolation();

    private void RefreshMediaProgressDisplay()
    {
        OnPropertyChanged(nameof(MediaProgressPercent));
        OnPropertyChanged(nameof(MediaPositionText));
        OnPropertyChanged(nameof(HasMediaPositionText));
    }

    private void TickMediaProgressInterpolation()
    {
        var item = ResolveVisibleActiveMediaSession();
        if (!ShouldRunMediaProgressTimer(
                _getIsHomeSelected(),
                _isWindowVisibleForMedia,
                IsMediaPlaying,
                item?.DurationMs,
                _settings.ReducedMotion))
        {
            _mediaProgressTimer?.Stop();
            return;
        }
        RefreshMediaProgressDisplay();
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
        var dev = SelectedDevice;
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
        var dev = SelectedDevice;
        var item = ResolveVisibleActiveMediaSession();
        if (dev is null || item is null) return;

        var wireCommand = requestedCommand == MediaCommands.TogglePlayPause
            ? ResolvePlayPauseDispatchCommand(item)
            : requestedCommand;
        if (wireCommand is null) return;

        var (sent, err) = _controller.SendMediaCommand(dev.DeviceId, item.SessionKey, wireCommand, deltaMs: deltaMs);
        if (!sent && !string.IsNullOrWhiteSpace(err))
        {
            _showHomeFeedback?.Invoke(err, true);
        }
    }

    private void SelectMediaSession(string? sessionKey)
    {
        var dev = SelectedDevice;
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
        var dev = SelectedDevice;
        if (dev is null) return;
        var (sent, msg) = _controller.RequestMediaRefresh(dev.DeviceId);
        if (!sent && !string.IsNullOrWhiteSpace(msg))
        {
            _showHomeFeedback?.Invoke(msg, true);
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
        if (!HasPairedDevices || SelectedDevice is not { IsAuthenticatedOnline: true }) return "Media playback unavailable";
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
        if (!HasPairedDevices || SelectedDevice is null) return "Pair your phone to control playback from Windows";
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
        if (!baseDesc.CanOperate || SelectedDevice is not { } dev) return baseDesc;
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mediaProgressTimer is not null)
        {
            _mediaProgressTimer.Stop();
            _mediaProgressTimer.Tick -= OnMediaProgressTimerTick;
            _mediaProgressTimer = null;
        }
        _decodedArtworkCache.Clear();
        _currentMediaArtworkImage = null;
        _controller.MediaStateChanged -= OnMediaStateChanged;
    }
}
