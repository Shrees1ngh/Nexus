using Nexus.Runtime;
using Nexus.Runtime.CrossControl;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Single source of truth for Cross-Control (edge mouse/keyboard handoff to Android)
/// configuration, status, diagnostics, and commands. Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class CrossControlViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly DevicesViewModel _devices;
    private readonly Action? _onOpenSettings;
    private readonly Action? _onStateRefreshed;

    private bool _crossControlEnabled;
    private string _crossControlEdge = "right";
    private double _crossControlSensitivity = 1.8;
    private double _crossControlScrollSensitivity = 1.0;
    private bool _crossControlNaturalScrolling = true;
    private bool _crossControlRightClickGoesBack;
    private bool _showCrossControlAdvanced;
    private bool _disposed;

    public CrossControlViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        DevicesViewModel devices,
        Action? onOpenSettings = null,
        Action? onStateRefreshed = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _onOpenSettings = onOpenSettings;
        _onStateRefreshed = onStateRefreshed;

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
        OpenCrossControlSettingsCommand = new RelayCommand(() => _onOpenSettings?.Invoke());
        ToggleCrossControlAdvancedCommand = new RelayCommand(() =>
        {
            _showCrossControlAdvanced = !_showCrossControlAdvanced;
            OnPropertyChanged(nameof(ShowCrossControlAdvanced));
        });

        _controller.CrossControlStateChanged += OnCrossControlStateChanged;
        RefreshCrossControlPresentation();
    }

    public RelayCommand<string> SetCrossControlEdgeCommand { get; }
    public RelayCommand StopCrossControlCommand { get; }
    public RelayCommand ToggleCrossControlCommand { get; }
    public RelayCommand OpenCrossControlSettingsCommand { get; }
    public RelayCommand ToggleCrossControlAdvancedCommand { get; }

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

    private DeviceViewItem? ResolveTargetDevice() =>
        _devices.SelectedDevice?.IsAuthenticatedOnline == true
            ? _devices.SelectedDevice
            : _devices.Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);

    public string CrossControlTargetName => ResolveTargetDevice()?.DeviceName ?? "No connected phone";

    public string CrossControlStatusText => _controller.GetCrossControlState().StatusMessage;

    public bool IsCrossControlControlling =>
        _controller.GetCrossControlState().Ownership != CrossControlOwnership.LocalWindows;

    public string CrossControlHomeStateLabel
    {
        get
        {
            var dev = ResolveTargetDevice();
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
            var dev = ResolveTargetDevice();
            if (dev is null) return "No connected phone.";
            var d = _controller.GetCrossControlDiagnostics(dev.DeviceId);
            var st = _controller.GetCrossControlState();
            return $"Rate: {st.MeasuredHz:0.0} Hz | Win Gen: {d.GeneratedCount} · Sent: {d.SentCount} · TxFail: {d.TransportFailures} ({d.LastTransportError}) | " +
                   $"Phone Svc: {d.PhoneServiceAvailable} · Armed: {d.PhoneArmed} · Rx: {d.PhoneReceivedCount} · Acc: {d.PhoneAcceptedCount} · Rej: {d.PhoneRejectedCount} · Last: {d.PhoneLastRejection} · Gesture: {d.PhoneLastGestureResult}";
        }
    }

    public void RefreshCrossControlPresentation()
    {
        if (_disposed) return;
        _onStateRefreshed?.Invoke();
        OnPropertyChanged(nameof(CrossControlEnabled));
        OnPropertyChanged(nameof(CrossControlToggleLabel));
        OnPropertyChanged(nameof(CrossControlTargetName));
        OnPropertyChanged(nameof(CrossControlStatusText));
        OnPropertyChanged(nameof(IsCrossControlControlling));
        OnPropertyChanged(nameof(CrossControlHomeStateLabel));
        OnPropertyChanged(nameof(CrossControlDiagnosticsText));
    }

    private void ApplyCrossControlConfig()
    {
        var dev = ResolveTargetDevice();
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

    private void OnCrossControlStateChanged()
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            RefreshCrossControlPresentation();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.CrossControlStateChanged -= OnCrossControlStateChanged;
    }
}
