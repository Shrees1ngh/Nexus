using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Runtime;
using Nexus.Runtime.Webcam;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Single source of truth for wireless webcam session state, preview frame rendering,
/// remote camera controls (pause, switch, quality, zoom, flash, focus, orientation),
/// and Windows Virtual Camera setup/diagnostics. Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class WebcamViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly DevicesViewModel _devices;
    private readonly VirtualCameraService _virtualCameraService;
    private readonly Action? _onOpenWorkspace;
    private readonly Action? _onCloseWorkspace;
    private readonly Action? _onOpenFullscreen;
    private readonly Action? _onOpenManager;
    private readonly Action? _onOpenTroubleshooting;
    private readonly Func<bool>? _isWebcamWorkspaceActive;
    private readonly Func<HostLifecycleState>? _getLifecycleState;
    private readonly Action<string, bool>? _showHomeFeedback;

    private VirtualCameraSnapshot _virtualCameraSnapshot;
    private WebcamStatusSnapshot _webcamStatus = new(
        WebcamSessionState.Standby, null, null, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);
    private WebcamRemoteState _webcamRemoteState = new();
    private bool _hasWebcamPreviewFrame;
    private WriteableBitmap? _webcamPreviewBitmap;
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
    private bool _disposed;

    public WebcamViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        DevicesViewModel devices,
        VirtualCameraService? virtualCameraService = null,
        Action? onOpenWorkspace = null,
        Action? onCloseWorkspace = null,
        Action? onOpenFullscreen = null,
        Action? onOpenManager = null,
        Action? onOpenTroubleshooting = null,
        Action<string, bool>? showHomeFeedback = null,
        Func<bool>? isWebcamWorkspaceActive = null,
        Func<HostLifecycleState>? getLifecycleState = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _virtualCameraService = virtualCameraService ?? new VirtualCameraService();
        _onOpenWorkspace = onOpenWorkspace;
        _onCloseWorkspace = onCloseWorkspace;
        _onOpenFullscreen = onOpenFullscreen;
        _onOpenManager = onOpenManager;
        _onOpenTroubleshooting = onOpenTroubleshooting;
        _showHomeFeedback = showHomeFeedback;
        _isWebcamWorkspaceActive = isWebcamWorkspaceActive;
        _getLifecycleState = getLifecycleState;

        _virtualCameraSnapshot = _virtualCameraService.CurrentSnapshot;
        _webcamStatus = _controller.GetWebcamStatus();
        _webcamRemoteState = _controller.GetWebcamRemoteState();

        // Named handlers ensure all 5 controller subscriptions can be cleanly detached in Dispose().
        _controller.WebcamStatusChanged += OnWebcamStatusChanged;
        _controller.WebcamRemoteStateChanged += OnWebcamRemoteStateChanged;
        _controller.WebcamPreviewCleared += OnWebcamPreviewCleared;
        _controller.WebcamPreviewFrameReady += OnWebcamPreviewFrameReady;
        _controller.WebcamPhoneSessionStarted += OnWebcamPhoneSessionStarted;
        OpenWebcamWorkspaceCommand = new RelayCommand(() =>
        {
            _onOpenWorkspace?.Invoke();
            ApplyVirtualCameraSnapshot(_virtualCameraService.RefreshStatus(), string.Empty);
            ApplyWebcamStatus(_controller.GetWebcamStatus());
            ApplyWebcamRemoteState(_controller.GetWebcamRemoteState());
        });
        CloseWebcamWorkspaceCommand = new RelayCommand(() =>
        {
            SetWebcamPreviewActive(false); _onCloseWorkspace?.Invoke();
        });
        StartWebcamFromWindowsCommand = new RelayCommand(() =>
        {
            var dev = _devices.SelectedDevice?.IsAuthenticatedOnline == true ? _devices.SelectedDevice : _devices.Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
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
                _onOpenFullscreen?.Invoke();
            }
        });
        StopWebcamSessionCommand = new RelayCommand(() => _controller.StopWebcamSession("Stopped from Nexus Desktop."));
        OpenWebcamManagerCommand = new RelayCommand(() =>
        {
            _onOpenManager?.Invoke();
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
            _onOpenTroubleshooting?.Invoke();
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
    }

    public RelayCommand OpenWebcamWorkspaceCommand { get; }
    public RelayCommand CloseWebcamWorkspaceCommand { get; }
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
    public RelayCommand StopWebcamSessionCommand { get; }
    public RelayCommand OpenWebcamManagerCommand { get; }
    public RelayCommand OpenWindowsCameraCommand { get; }
    public RelayCommand OpenWebcamTroubleshootingCommand { get; }
    public RelayCommand RefreshVirtualCameraStatusCommand { get; }
    public RelayCommand EnableVirtualCameraDiagnosticCommand { get; }
    public RelayCommand DisableVirtualCameraDiagnosticCommand { get; }
    public AsyncRelayCommand RepairVirtualCameraCommand { get; }
    public AsyncRelayCommand SetupVirtualCameraCommand { get; }
    public RelayCommand CopyVirtualCameraBuildCommand { get; }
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
        (_devices.SelectedDevice?.IsAuthenticatedOnline == true || _devices.Devices.Any(d => d.IsAuthenticatedOnline)) &&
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

    private void OnWebcamPreviewFrameReady(byte[] bgraBuffer, int width, int height, ulong generation)
    {
        if (_disposed) return;
        if (_isWebcamWorkspaceActive?.Invoke() != true) return;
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
                if (_disposed || _isWebcamWorkspaceActive?.Invoke() != true || _webcamPreviewCopy is null) return;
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
            if (_devices.SelectedDevice?.IsAuthenticatedOnline == true)
            {
                return "Ready";
            }
            return _getLifecycleState?.Invoke() == HostLifecycleState.Running
                ? "Waiting for phone"
                : "Disconnected";
        }
    }

    public string WebcamTileSubtitleText
    {
        get
        {
            var state = WebcamTileStateLabel;
            var phone = _webcamStatus.DeviceName ?? (_devices.SelectedDevice?.IsAuthenticatedOnline == true ? _devices.SelectedDevice.DeviceName : null);
            return string.IsNullOrWhiteSpace(phone) || phone == "No device paired"
                ? state
                : $"{state} • {phone}";
        }
    }

    public string WebcamConnectedPhoneText =>
        !string.IsNullOrWhiteSpace(_webcamStatus.DeviceName)
            ? _webcamStatus.DeviceName!
            : _devices.SelectedDevice?.IsAuthenticatedOnline == true
                ? _devices.SelectedDevice.DeviceName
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
        internal set => SetProperty(ref _virtualCameraNotice, value);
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
    private void OnWebcamStatusChanged(WebcamStatusSnapshot snap)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            ApplyWebcamStatus(snap);
        });
    }

    private void OnWebcamRemoteStateChanged(WebcamRemoteState rs)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            ApplyWebcamRemoteState(rs);
        });
    }

    private void OnWebcamPreviewCleared()
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            ClearWebcamPreview();
        });
    }

    private void OnWebcamPhoneSessionStarted(string devName)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            VirtualCameraNotice = $"Wireless webcam is active: {devName} is streaming its camera to this PC.";
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.WebcamStatusChanged -= OnWebcamStatusChanged;
        _controller.WebcamRemoteStateChanged -= OnWebcamRemoteStateChanged;
        _controller.WebcamPreviewCleared -= OnWebcamPreviewCleared;
        _controller.WebcamPreviewFrameReady -= OnWebcamPreviewFrameReady;
        _controller.WebcamPhoneSessionStarted -= OnWebcamPhoneSessionStarted;
        _hasWebcamPreviewFrame = false;
        _webcamPreviewBitmap = null;
        _webcamPreviewCopy = null;
        _webcamGenerationFacing.Clear();
    }
}