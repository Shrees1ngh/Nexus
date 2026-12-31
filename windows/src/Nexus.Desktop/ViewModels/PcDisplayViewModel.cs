using System.Collections.ObjectModel;
using Nexus.Runtime;
using Nexus.Runtime.PcDisplay;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Single source of truth for PC Display casting presentation state, monitor selection,
/// streaming status, and cast lifecycle commands. Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class PcDisplayViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly DevicesViewModel _devices;
    private readonly Action? _onOpenWorkspace;
    private readonly Action<string, bool>? _showHomeFeedback;

    private PcDisplayStatusSnapshot _pcDisplayStatus = new(false, null, null, 0, 0, 0, false, [], "Standby");
    private PcDisplayMonitorDescriptor? _selectedPcDisplayMonitor;
    private bool _disposed;

    public PcDisplayViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        DevicesViewModel devices,
        Action? onOpenWorkspace = null,
        Action<string, bool>? showHomeFeedback = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _onOpenWorkspace = onOpenWorkspace;
        _showHomeFeedback = showHomeFeedback;

        OpenPcDisplayWorkspaceCommand = new RelayCommand(() =>
        {
            _onOpenWorkspace?.Invoke();
            ApplyPcDisplayStatus(_controller.GetPcDisplayStatus());
        });
        StartPcDisplayCastCommand = new RelayCommand(() =>
        {
            var dev = _devices.SelectedDevice?.IsAuthenticatedOnline == true
                ? _devices.SelectedDevice
                : _devices.Devices.FirstOrDefault(d => d.IsAuthenticatedOnline);
            if (dev is null)
            {
                _showHomeFeedback?.Invoke("Connect your Android phone first to cast a PC display.", true);
                return;
            }
            var (started, msg) = _controller.StartPcDisplayCast(dev.DeviceId, _selectedPcDisplayMonitor?.DisplayId);
            _showHomeFeedback?.Invoke(msg, !started);
            ApplyPcDisplayStatus(_controller.GetPcDisplayStatus());
        });
        StopPcDisplayCastCommand = new RelayCommand(() =>
        {
            _controller.StopPcDisplayCast("Stopped from Nexus Desktop.");
            ApplyPcDisplayStatus(_controller.GetPcDisplayStatus());
        });

        _controller.PcDisplayStatusChanged += OnPcDisplayStatusChanged;
        ApplyPcDisplayStatus(_controller.GetPcDisplayStatus());
    }

    public ObservableCollection<PcDisplayMonitorDescriptor> PcDisplayMonitors { get; } = [];

    public RelayCommand OpenPcDisplayWorkspaceCommand { get; }
    public RelayCommand StartPcDisplayCastCommand { get; }
    public RelayCommand StopPcDisplayCastCommand { get; }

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

    public void ApplyPcDisplayStatus(PcDisplayStatusSnapshot snap)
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

    private void OnPcDisplayStatusChanged(PcDisplayStatusSnapshot snap)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            ApplyPcDisplayStatus(snap);
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.PcDisplayStatusChanged -= OnPcDisplayStatusChanged;
    }
}
