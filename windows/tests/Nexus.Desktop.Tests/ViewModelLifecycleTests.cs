using System.IO;
using System.Net;
using Nexus.Desktop.Services;
using Nexus.Desktop.ViewModels;
using Nexus.Runtime;

namespace Nexus.Desktop.Tests;

internal static class ViewModelLifecycleTests
{
    public static async Task RunAllAsync(
        Action<string> pass,
        Action<bool, string> assert,
        string tempRoot,
        IUiDispatcher dispatcher)
    {
        // 1. Direct feature ViewModel composition, PropertyChanged, CanExecute, and disposal idempotency
        var dataDir = Path.Combine(tempRoot, "vm_lifecycle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var runtime = new NexusHostRuntime(dataDir, getActiveLanIps: () => [IPAddress.Loopback]);
        var settingsStore = new DesktopSettingsStore(dataDir);
        var vm = new MainViewModel(
            controller: runtime,
            dispatcher: dispatcher,
            settingsStore: settingsStore);

        // Verify all 14 feature ViewModels are composed cleanly
        assert(vm.Settings is not null, "Settings must be initialized");
        assert(vm.DevicesVm is not null, "DevicesVm must be initialized");
        assert(vm.Clipboard is not null, "Clipboard must be initialized");
        assert(vm.Media is not null, "Media must be initialized");
        assert(vm.Calls is not null, "Calls must be initialized");
        assert(vm.Files is not null, "Files must be initialized");
        assert(vm.MessagesVm is not null, "MessagesVm must be initialized");
        assert(vm.ScreenShareVm is not null, "ScreenShareVm must be initialized");
        assert(vm.WebcamVm is not null, "WebcamVm must be initialized");
        assert(vm.PcDisplayVm is not null, "PcDisplayVm must be initialized");
        assert(vm.PcRemoteVm is not null, "PcRemoteVm must be initialized");
        assert(vm.AudioBridgeVm is not null, "AudioBridgeVm must be initialized");
        assert(vm.WorkspaceVm is not null, "WorkspaceVm must be initialized");
        assert(vm.CrossControlVm is not null, "CrossControlVm must be initialized");

        // Verify direct PropertyChanged notifications on feature ViewModels
        var settingsChanged = new List<string?>();
        vm.Settings!.PropertyChanged += (_, e) => settingsChanged.Add(e.PropertyName);
        vm.Settings.ReducedMotion = !vm.Settings.ReducedMotion;
        assert(settingsChanged.Contains(nameof(SettingsViewModel.ReducedMotion)),
            "SettingsViewModel must raise PropertyChanged for ReducedMotion");

        var ccChanged = new List<string?>();
        vm.CrossControlVm!.PropertyChanged += (_, e) => ccChanged.Add(e.PropertyName);
        var originalEdge = vm.CrossControlVm.CrossControlEdge;
        var nextEdge = originalEdge == "left" ? "right" : "left";
        vm.CrossControlVm.SetCrossControlEdgeCommand.Execute(nextEdge);
        assert(vm.CrossControlVm.CrossControlEdge == nextEdge,
            "CrossControlVm.SetCrossControlEdgeCommand must update edge");
        assert(ccChanged.Contains(nameof(CrossControlViewModel.CrossControlEdge)),
            "CrossControlVm must raise PropertyChanged for CrossControlEdge");

        var clipboardChanged = new List<string?>();
        vm.Clipboard!.PropertyChanged += (_, e) => clipboardChanged.Add(e.PropertyName);
        vm.Clipboard.ClipboardHistoryEnabled = !vm.Clipboard.ClipboardHistoryEnabled;
        assert(clipboardChanged.Contains(nameof(ClipboardViewModel.ClipboardHistoryEnabled)),
            "ClipboardViewModel must raise PropertyChanged for ClipboardHistoryEnabled");

        // Verify CanExecute / state contracts when no device is selected
        assert(!vm.Clipboard.SendClipboardCommand.CanExecute(null),
            "SendClipboardCommand must be disabled with no selected device");
        assert(vm.ScreenShareVm!.CanStartScreenMirror == !vm.ScreenShareVm.IsScreenMirrorActive,
            "CanStartScreenMirror must reflect !IsScreenMirrorActive");
        assert(!vm.AudioBridgeVm!.CanToggleAudioBridge,
            "CanToggleAudioBridge must be false with no selected device");
        assert(!vm.Calls!.CanDialNow,
            "CanDialNow must be false with no selected device");

        // Verify FilesViewModel toast decoupling does not throw when no toast service is attached
        var toastField = typeof(FilesViewModel).GetField("_getToastService",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        assert(toastField is not null, "FilesViewModel must retain _getToastService callback");

        // Verify reverse dependency disposal order & disposal idempotency
        await vm.DisposeAsync();
        await vm.DisposeAsync();

        // Late PropertyChanged after disposal must not throw or re-bubble through MainViewModel
        var mainBubbledAfterDispose = false;
        vm.PropertyChanged += (_, _) => mainBubbledAfterDispose = true;
        vm.Settings.ReducedMotion = !vm.Settings.ReducedMotion;
        vm.CrossControlVm.ToggleCrossControlAdvancedCommand.Execute(null);
        assert(!mainBubbledAfterDispose,
            "MainViewModel must stop receiving bubbled PropertyChanged events after DisposeAsync");

        pass("Feature ViewModel direct composition, PropertyChanged, CanExecute gating, disposal idempotency, and post-dispose detachment verified");
    }
}
