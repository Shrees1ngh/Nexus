using Nexus.Desktop.Services;
using Nexus.Runtime;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Single source of truth for PC Remote control preferences, status/activity formatting,
/// volume/mute display, power-action opt-in state, and Find-This-PC banner/ringing coordination.
/// Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class PcRemoteViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly DevicesViewModel _devices;
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly Action? _onOpenWorkspace;
    private bool _disposed;

    public PcRemoteViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        DevicesViewModel devices,
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        Action? onOpenWorkspace = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _onOpenWorkspace = onOpenWorkspace;

        OpenPcRemoteWorkspaceCommand = new RelayCommand(() =>
        {
            _onOpenWorkspace?.Invoke();
            RefreshPcRemotePresentation();
        });
        StopPcRingCommand = new RelayCommand(() => _controller.StopPcRing(), () => PcIsRinging);
        DismissFindPcAlertCommand = new RelayCommand(() => _controller.DismissFindPcAlert(), () => HasFindPcBanner);

        _controller.PcRemoteChanged += OnPcRemoteChanged;
        _controller.PcFindRequested += OnPcFindRequested;
        RefreshPcRemotePresentation();
    }

    public event Action? PcFindAttentionRequested;

    public RelayCommand OpenPcRemoteWorkspaceCommand { get; }
    public RelayCommand StopPcRingCommand { get; }
    public RelayCommand DismissFindPcAlertCommand { get; }

    private DeviceViewItem? SelectedDevice => _devices.SelectedDevice;

    public bool PcRemoteEnabledForSelectedDevice
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null) return false;
            return _getSettings().PcRemoteDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = SelectedDevice;
            if (dev is null) return;
            var current = _getSettings();
            var list = (current.PcRemoteDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _updateSettings(current with { PcRemoteDeviceIds = list });
            _controller.SetPcRemoteEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshPcRemotePresentation();
        }
    }

    public string PcRemoteStatusText =>
        SelectedDevice is not { IsAuthenticatedOnline: true }
            ? "Connect your phone first to allow PC remote access."
            : _controller.GetPcRemoteSnapshot(SelectedDevice.DeviceId).StatusMessage;

    public bool PcRemotePowerActionsEnabledForSelectedDevice
    {
        get
        {
            var dev = SelectedDevice;
            if (dev is null) return true;
            return _getSettings().PcRemotePowerDisabledDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) != true;
        }
        set
        {
            var dev = SelectedDevice;
            if (dev is null) return;
            var current = _getSettings();
            var list = (current.PcRemotePowerDisabledDeviceIds ?? []).ToList();
            if (value)
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            else if (!list.Contains(dev.DeviceId, StringComparer.Ordinal))
            {
                list.Add(dev.DeviceId);
            }
            _updateSettings(current with { PcRemotePowerDisabledDeviceIds = list });
            _controller.SetPcRemotePowerActionsEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshPcRemotePresentation();
        }
    }

    public bool PcIsRinging
    {
        get
        {
            var devId = SelectedDevice?.DeviceId ?? string.Empty;
            return _controller.GetPcRemoteSnapshot(devId).IsRinging;
        }
    }

    public bool HasFindPcBanner
    {
        get
        {
            var snap = _controller.GetPcRemoteSnapshot(SelectedDevice?.DeviceId ?? string.Empty);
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
            var snap = _controller.GetPcRemoteSnapshot(SelectedDevice?.DeviceId ?? string.Empty);
            var devName = _devices.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, snap.FindAlertDeviceName, StringComparison.Ordinal))?.DeviceName
                ?? SelectedDevice?.DeviceName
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
            var snap = _controller.GetPcRemoteSnapshot(SelectedDevice?.DeviceId ?? string.Empty);
            return snap.CanHibernate
                ? "Lock, Sleep, Hibernate, Restart & Shut down available"
                : "Lock, Sleep, Restart & Shut down available (Hibernate off in Windows)";
        }
    }

    public string PcRemoteSelectedDeviceName =>
        SelectedDevice?.DeviceName ?? "No phone selected";

    public bool PcRemoteIsReady
    {
        get
        {
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return false;
            var snap = _controller.GetPcRemoteSnapshot(dev.DeviceId);
            return snap.IsSupported && snap.EnabledForDevice;
        }
    }

    public string PcRemoteStatusPillText
    {
        get
        {
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return "Offline";
            var snap = _controller.GetPcRemoteSnapshot(dev.DeviceId);
            if (!snap.IsSupported) return "Update phone app";
            return snap.EnabledForDevice ? "Active" : "Access off";
        }
    }

    public string PcRemoteHeroStatusText
    {
        get
        {
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev)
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
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return "Offline";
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
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return 0;
            return Math.Clamp(_controller.GetPcRemoteSnapshot(dev.DeviceId).VolumePercent, 0, 100);
        }
    }

    public string PcRemoteVolumeText =>
        SelectedDevice is { IsAuthenticatedOnline: true } dev
            ? $"{Math.Clamp(_controller.GetPcRemoteSnapshot(dev.DeviceId).VolumePercent, 0, 100)}%"
            : "—";

    public bool PcRemoteIsMuted =>
        SelectedDevice is { IsAuthenticatedOnline: true } dev &&
        _controller.GetPcRemoteSnapshot(dev.DeviceId).IsMuted;

    public string PcRemoteVolumeStateText
    {
        get
        {
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return "Offline";
            return _controller.GetPcRemoteSnapshot(dev.DeviceId).IsMuted ? "Muted" : "Audio active";
        }
    }

    public string PcRemoteVolumeSummary
    {
        get
        {
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return "PC Master Volume: —";
            var snap = _controller.GetPcRemoteSnapshot(dev.DeviceId);
            return $"PC Master Volume: {snap.VolumePercent}% {(snap.IsMuted ? "(Muted)" : "")}";
        }
    }

    public void RefreshPcRemotePresentation()
    {
        if (_disposed) return;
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

    private void OnPcRemoteChanged()
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            RefreshPcRemotePresentation();
        });
    }

    private void OnPcFindRequested(string deviceId)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
            RefreshPcRemotePresentation();
            PcFindAttentionRequested?.Invoke();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.PcRemoteChanged -= OnPcRemoteChanged;
        _controller.PcFindRequested -= OnPcFindRequested;
    }
}
