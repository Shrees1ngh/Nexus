using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Threading;
using Nexus.Core.Protocol;
using Nexus.Desktop.Services;
using Nexus.Runtime;
using Nexus.Runtime.Calls;

namespace Nexus.Desktop.ViewModels;

/// <summary>
/// Manages phone calls presentation state, dialer, call history/contacts, SIM/provider
/// selection, Bluetooth HFP audio state, speaker/microphone endpoint preferences,
/// microphone mute, live call duration timer, and Incoming/Active call popup coordination.
/// Composed inside <see cref="MainViewModel"/>.
/// </summary>
public sealed class CallsViewModel : BaseViewModel, IDisposable
{
    private readonly INexusHostController _controller;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<DesktopSettings> _getSettings;
    private readonly Action<DesktopSettings> _updateSettings;
    private readonly Func<DeviceViewItem?> _getSelectedDevice;
    private readonly Func<CapabilityDescriptor> _getCallsCapability;

    private CallsTab _selectedCallsTab = CallsTab.Recents;
    private string _dialPadInput = string.Empty;
    private string _callsSearchQuery = string.Empty;
    private string? _callsLocalFeedback;
    private string _selectedCallWithKey = CallsProviders.Sim + ":default";
    private DeviceCallsSnapshot _callsSnapshot = new(string.Empty, false, false, false, null, [], [], null, false, null, false);
    private CallsAudioState? _callsAudioState;
    private DispatcherTimer? _callDurationTimer;
    private DateTimeOffset? _activeCallStartedAt;
    private bool _disposed;

    public CallsViewModel(
        INexusHostController controller,
        IUiDispatcher dispatcher,
        Func<DesktopSettings> getSettings,
        Action<DesktopSettings> updateSettings,
        Func<DeviceViewItem?> getSelectedDevice,
        Func<CapabilityDescriptor> getCallsCapability)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _updateSettings = updateSettings ?? throw new ArgumentNullException(nameof(updateSettings));
        _getSelectedDevice = getSelectedDevice ?? throw new ArgumentNullException(nameof(getSelectedDevice));
        _getCallsCapability = getCallsCapability ?? throw new ArgumentNullException(nameof(getCallsCapability));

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
            if (CanSwitchCallAudio && _getSelectedDevice() is { IsAuthenticatedOnline: true } dev)
                _controller.RequestCallAudio(dev.DeviceId, _callsAudioState!.CanRequestPhoneAudio
                    ? CallAudioTarget.Phone : CallAudioTarget.Pc);
        });
        EndCallCommand = new RelayCommand(EndLiveCall, () => CanEndLiveCall);
        ToggleCallMuteCommand = new RelayCommand(ToggleCallMute, () => CanMuteCallMicrophone);
        RefreshCallsCommand = new RelayCommand(RefreshCalls, () => CanOperateCalls);
        ClearCallsSearchCommand = new RelayCommand(() => CallsSearchQuery = string.Empty, () => HasCallsSearchQuery);
        OpenBluetoothSettingsCommand = new RelayCommand(OpenWindowsBluetoothSettings);
        OpenPhoneLinkCommand = new RelayCommand(OpenWindowsPhoneLink);

        _controller.CallsChanged += OnCallsChanged;
    }

    public event Action<bool, bool>? CallsPopupStateChanged; // (showIncoming, showActive)

    public ObservableCollection<CallRecentViewItem> FilteredCallRecents { get; } = [];
    public ObservableCollection<CallHistoryGroupView> GroupedCallRecents { get; } = [];
    public ObservableCollection<CallContactViewItem> FilteredCallContacts { get; } = [];
    public ObservableCollection<CallProviderOption> CallWithOptions { get; } = [];
    public ObservableCollection<AudioDeviceOption> CallSpeakers { get; } = [];
    public ObservableCollection<AudioDeviceOption> CallMicrophones { get; } = [];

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

    private DeviceViewItem? SelectedDevice => _getSelectedDevice();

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
            var dev = SelectedDevice;
            if (dev is null) return false;
            return _getSettings().CallsDeviceIds?.Contains(dev.DeviceId, StringComparer.Ordinal) == true;
        }
        set
        {
            var dev = SelectedDevice;
            if (dev is null) return;
            var current = _getSettings();
            var list = (current.CallsDeviceIds ?? []).ToList();
            if (value)
            {
                if (!list.Contains(dev.DeviceId, StringComparer.Ordinal)) list.Add(dev.DeviceId);
            }
            else
            {
                list.RemoveAll(id => string.Equals(id, dev.DeviceId, StringComparison.Ordinal));
            }
            _updateSettings(current with { CallsDeviceIds = list });
            _controller.SetCallsEnabledForDevice(dev.DeviceId, value);
            OnPropertyChanged();
            RefreshCallsPresentation();
        }
    }

    public bool CanOperateCalls =>
        SelectedDevice is { IsAuthenticatedOnline: true } &&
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
            if (SelectedDevice is not { IsAuthenticatedOnline: true }) return "Offline";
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
        SelectedDevice is { IsAuthenticatedOnline: true } dev
            ? $"{dev.DeviceName} · {_callsSnapshot.Recents.Count} recents, {_callsSnapshot.Contacts.Count} contacts"
            : "Connect your paired Android phone on Wi-Fi to browse calls and place calls";

    public bool HasCallsSetupBanner
    {
        get
        {
            if (SelectedDevice is not { IsAuthenticatedOnline: true }) return false;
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
            if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return string.Empty;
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
            if (SelectedDevice is not { IsAuthenticatedOnline: true })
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
            : (SelectedDevice?.DeviceName ?? "Connected phone"))
        : string.Empty;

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
            : (SelectedDevice?.DeviceName ?? "Connected phone"))
        : (SelectedDevice?.DeviceName ?? "Connected phone");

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

    public AudioDeviceOption? SelectedCallSpeaker
    {
        get
        {
            var id = _getSettings().PreferredCallSpeakerEndpointId;
            return CallSpeakers.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? CallSpeakers.FirstOrDefault();
        }
        set
        {
            if (value is null) return;
            var current = _getSettings();
            var id = string.IsNullOrEmpty(value.Id) ? null : value.Id;
            if (string.Equals(current.PreferredCallSpeakerEndpointId, id, StringComparison.OrdinalIgnoreCase)) return;
            _updateSettings(current with { PreferredCallSpeakerEndpointId = id });
            _controller.SetPreferredCallAudioDevices(id, current.PreferredCallMicrophoneEndpointId);
            OnPropertyChanged();
        }
    }

    public AudioDeviceOption? SelectedCallMicrophone
    {
        get
        {
            var id = _getSettings().PreferredCallMicrophoneEndpointId;
            return CallMicrophones.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? CallMicrophones.FirstOrDefault();
        }
        set
        {
            if (value is null) return;
            var current = _getSettings();
            var id = string.IsNullOrEmpty(value.Id) ? null : value.Id;
            if (string.Equals(current.PreferredCallMicrophoneEndpointId, id, StringComparison.OrdinalIgnoreCase)) return;
            _updateSettings(current with { PreferredCallMicrophoneEndpointId = id });
            _controller.SetPreferredCallAudioDevices(current.PreferredCallSpeakerEndpointId, id);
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

    public void RefreshCallsPresentation()
    {
        if (_disposed) return;
        var devId = SelectedDevice?.DeviceId;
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

    public CapabilityDescriptor CallsCapability => _getCallsCapability();

    private void OnCallsChanged() => _dispatcher.Invoke(RefreshCallsPresentation);

    private void OnCallDurationTimerTick(object? sender, EventArgs e) =>
        OnPropertyChanged(nameof(CallDurationText));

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
                _callDurationTimer = new DispatcherTimer(
                    TimeSpan.FromSeconds(1),
                    DispatcherPriority.Background,
                    OnCallDurationTimerTick,
                    System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);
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
        var current = _getSettings();
        UpdateOptions(CallSpeakers, _callsAudioState?.AvailableSpeakers ?? [], current.PreferredCallSpeakerEndpointId);
        UpdateOptions(CallMicrophones, _callsAudioState?.AvailableMicrophones ?? [], current.PreferredCallMicrophoneEndpointId);

        static void UpdateOptions(ObservableCollection<AudioDeviceOption> options,
            IReadOnlyList<AudioDeviceOption> devices, string? savedId)
        {
            List<AudioDeviceOption> next = [];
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
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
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
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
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
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var (_, err) = await _controller.AnswerPhoneCallAsync(dev.DeviceId);
        if (SelectedDevice?.DeviceId != dev.DeviceId) return;
        if (!string.IsNullOrWhiteSpace(err))
        {
            _callsLocalFeedback = err;
            OnPropertyChanged(nameof(CallsFeedbackText));
            OnPropertyChanged(nameof(HasCallsFeedback));
        }
    }

    private void EndLiveCall()
    {
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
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
        if (SelectedDevice is not { IsAuthenticatedOnline: true } dev) return;
        var (_, msg) = _controller.RequestCallsRefresh(dev.DeviceId);
        _callsLocalFeedback = msg;
        OnPropertyChanged(nameof(CallsFeedbackText));
        OnPropertyChanged(nameof(HasCallsFeedback));
    }

    private static void OpenWindowsBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenWindowsPhoneLink()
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller.CallsChanged -= OnCallsChanged;
        if (_callDurationTimer is not null)
        {
            _callDurationTimer.Stop();
            _callDurationTimer.Tick -= OnCallDurationTimerTick;
            _callDurationTimer = null;
        }
        _activeCallStartedAt = null;
        CallsPopupStateChanged?.Invoke(false, false);
    }
}
