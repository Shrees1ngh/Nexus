using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Runtime;
using Nexus.Runtime.CrossControl;
using Nexus.Runtime.ScreenMirror;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Single source of truth for phone screen mirroring session state, preview frame
/// rendering, audio mute state, and mirror cross-control input coordination.
/// Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class ScreenShareViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly DevicesViewModel _devices;
    private readonly Action? _onOpenWorkspace;
    private readonly Action? _onOpenFullscreen;
    private readonly Action<string, bool>? _showHomeFeedback;

    private ScreenMirrorStatusSnapshot _screenMirrorStatus = new(ScreenMirrorState.Standby, null, null, 0, 0, 0, 0, "Ready");
    private bool _isScreenMirrorAudioMuted;
    private WriteableBitmap? _screenMirrorPreviewBitmap;
    private int _screenMirrorPreviewPending;
    private byte[]? _screenMirrorPreviewCopy;
    private int _screenMirrorPreviewW;
    private int _screenMirrorPreviewH;
    private bool _hasScreenMirrorFrame;
    private string? _mirrorControlError;
    private bool _disposed;

    public ScreenShareViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        DevicesViewModel devices,
        Action? onOpenWorkspace = null,
        Action? onOpenFullscreen = null,
        Action<string, bool>? showHomeFeedback = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _onOpenWorkspace = onOpenWorkspace;
        _onOpenFullscreen = onOpenFullscreen;
        _showHomeFeedback = showHomeFeedback;

        OpenScreenMirrorWorkspaceCommand = new RelayCommand(() =>
        {
            _onOpenWorkspace?.Invoke();
            ApplyScreenMirrorStatus(_controller.GetScreenMirrorStatus());
        });
        StartScreenMirrorCommand = new RelayCommand(() =>
        {
            var dev = _devices.SelectedDevice?.IsAuthenticatedOnline == true
                ? _devices.SelectedDevice
                : _devices.Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
            if (dev is null)
            {
                _showHomeFeedback?.Invoke("Connect your Android phone first to mirror its screen.", true);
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
                _onOpenFullscreen?.Invoke();
            }
        });

        _controller.ScreenMirrorStatusChanged += OnScreenMirrorStatusChanged;
        _controller.ScreenMirrorPreviewFrameReady += OnScreenMirrorPreviewFrameReady;
        _controller.ScreenMirrorPreviewCleared += OnScreenMirrorPreviewCleared;

        ApplyScreenMirrorStatus(_controller.GetScreenMirrorStatus());
    }

    public RelayCommand OpenScreenMirrorWorkspaceCommand { get; }
    public RelayCommand StartScreenMirrorCommand { get; }
    public RelayCommand StopScreenMirrorCommand { get; }
    public RelayCommand ToggleScreenMirrorMuteCommand { get; }
    public RelayCommand OpenScreenMirrorFullscreenCommand { get; }

    public WriteableBitmap? ScreenMirrorPreviewImage => _screenMirrorPreviewBitmap;
    public bool HasScreenMirrorFrame => _hasScreenMirrorFrame && _screenMirrorPreviewBitmap is not null;
    public bool IsScreenMirrorIdle => !HasScreenMirrorFrame;
    public string ScreenMirrorStatusText => _screenMirrorStatus.StatusMessage ?? "Ready to mirror phone screen";

    public bool IsScreenMirrorStreaming => _screenMirrorStatus.State == ScreenMirrorState.Streaming;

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

    public void RefreshMirrorControl()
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

    public void ApplyScreenMirrorStatus(ScreenMirrorStatusSnapshot snap)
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

    private void OnScreenMirrorStatusChanged(ScreenMirrorStatusSnapshot snap)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            ApplyScreenMirrorStatus(snap);
        });
    }

    private void OnScreenMirrorPreviewCleared()
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            _hasScreenMirrorFrame = false;
            StopMirrorControl();
            RefreshMirrorControl();
            OnPropertyChanged(nameof(HasScreenMirrorFrame));
            OnPropertyChanged(nameof(IsScreenMirrorIdle));
        });
    }

    private void OnScreenMirrorPreviewFrameReady(byte[] bgraBuffer, int width, int height, ulong generation)
    {
        if (_disposed) return;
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
                if (_disposed || _screenMirrorPreviewCopy is null) return;
                var w = _screenMirrorPreviewW;
                var h = _screenMirrorPreviewH;
                if (_screenMirrorPreviewBitmap is null || _screenMirrorPreviewBitmap.PixelWidth != w || _screenMirrorPreviewBitmap.PixelHeight != h)
                {
                    _screenMirrorPreviewBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                    OnPropertyChanged(nameof(ScreenMirrorPreviewImage));
                }
                _screenMirrorPreviewBitmap.WritePixels(new Int32Rect(0, 0, w, h), _screenMirrorPreviewCopy, w * 4, 0);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopMirrorControl();
        _controller.ScreenMirrorStatusChanged -= OnScreenMirrorStatusChanged;
        _controller.ScreenMirrorPreviewFrameReady -= OnScreenMirrorPreviewFrameReady;
        _controller.ScreenMirrorPreviewCleared -= OnScreenMirrorPreviewCleared;
        _hasScreenMirrorFrame = false;
        _screenMirrorPreviewBitmap = null;
        _screenMirrorPreviewCopy = null;
    }
}
