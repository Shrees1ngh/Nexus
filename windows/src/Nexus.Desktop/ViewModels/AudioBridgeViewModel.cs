using Nexus.Core.Protocol;
using Nexus.Runtime;
using Nexus.Runtime.Audio;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Single source of truth for bidirectional AudioBridge session presentation state
/// (PC audio → Phone, Phone sound → PC, Phone mic → PC speakers), mode toggling,
/// and error reporting. Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class AudioBridgeViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly DevicesViewModel _devices;

    private AudioBridgeStatusSnapshot _audioBridgeStatus = new(false, null, null, false, null);
    private bool _disposed;

    public AudioBridgeViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        DevicesViewModel devices)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));

        TogglePhoneAsSpeakerCommand = new RelayCommand(
            () => ToggleAudioBridgeMode(AudioBridgeProtocolConstants.ModePcToPhone),
            () => CanToggleAudioBridge);
        TogglePhoneSoundOnPcCommand = new RelayCommand(
            () => ToggleAudioBridgeMode(AudioBridgeProtocolConstants.ModePhoneToPc),
            () => CanToggleAudioBridge);
        TogglePhoneMicOnPcCommand = new RelayCommand(
            () => ToggleAudioBridgeMode(AudioBridgeProtocolConstants.ModeMicToPc),
            () => CanToggleAudioBridge);
        StopAudioBridgeCommand = new RelayCommand(
            () => _controller.StopAudioBridgeSession(),
            () => AudioBridgeActive);

        _controller.AudioBridgeStatusChanged += OnAudioBridgeStatusChanged;
    }

    public RelayCommand TogglePhoneAsSpeakerCommand { get; }
    public RelayCommand TogglePhoneSoundOnPcCommand { get; }
    public RelayCommand TogglePhoneMicOnPcCommand { get; }
    public RelayCommand StopAudioBridgeCommand { get; }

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

    public bool CanToggleAudioBridge => _devices.SelectedDevice is { IsAuthenticatedOnline: true };

    public string? AudioBridgeErrorText => _audioBridgeStatus.LastError;

    public void RefreshCanExecute()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(CanToggleAudioBridge));
        TogglePhoneAsSpeakerCommand.RaiseCanExecuteChanged();
        TogglePhoneSoundOnPcCommand.RaiseCanExecuteChanged();
        TogglePhoneMicOnPcCommand.RaiseCanExecuteChanged();
        StopAudioBridgeCommand.RaiseCanExecuteChanged();
    }

    private void OnAudioBridgeStatusChanged(AudioBridgeStatusSnapshot snapshot)
    {
        if (_disposed) return;
        _dispatcher.Invoke(() =>
        {
            if (_disposed) return;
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

        if (_devices.SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        if (!_controller.StartAudioBridgeSession(dev.DeviceId, mode, out var err) && !string.IsNullOrWhiteSpace(err))
        {
            _audioBridgeStatus = _audioBridgeStatus with { LastError = err };
            OnPropertyChanged(nameof(AudioBridgeErrorText));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.AudioBridgeStatusChanged -= OnAudioBridgeStatusChanged;
    }
}
