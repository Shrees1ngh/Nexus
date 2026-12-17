using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Nexus.Desktop.Services;

public enum VirtualCameraAvailability
{
    UnsupportedOs,
    ComponentMissing,
    NotRegistered,
    IncompatibleScope,
    RegisteredStandby,
    RegisteredDiagnostic,
    Error
}

public sealed record VirtualCameraSnapshot(
    VirtualCameraAvailability Availability,
    bool IsPlatformSupported,
    int OsBuild,
    bool IsNativeComponentInstalled,
    string? NativeDllPath,
    bool IsComRegistered,
    bool IsRegisteredInCurrentUser,
    bool IsRegisteredInAllUsers,
    bool IsDiagnosticModeEnabled,
    string StatusText,
    string? LastError,
    string ActionableHint);

public sealed record VirtualCameraOperationResult(bool Succeeded, string Message);

public interface IVirtualCameraEnvironment
{
    int GetOsBuild();
    string? FindNativeDllPath();
    string? FindControlExePath();
    bool IsComRegisteredInHive(bool localMachine, string clsid);
    VirtualCameraOperationResult RunRegSvr32(string dllPath, bool unregister);
    VirtualCameraOperationResult RunControlCommand(string controlExePath, string command);
    bool TrySetCrossProcessDiagnosticMode(bool enabled, out string? error);
    bool TryGetCrossProcessDiagnosticMode(out bool enabled, out string? error);
    bool IsElevated => true;
    VirtualCameraOperationResult RunElevatedSetup(string dllPath, string? controlExePath, bool unregister, bool repair = false) =>
        new(false, "Administrator privileges are required.");
}

public sealed class WindowsVirtualCameraEnvironment : IVirtualCameraEnvironment
{
    private const string DiagnosticRegKeyPath = @"SOFTWARE\ProjectNexus\VirtualCamera";
    private const string DiagnosticModeValueName = "DiagnosticMode";
    private const string DiagnosticExpiresValueName = "DiagnosticExpiresUtcUnix";
    private const long DiagnosticDefaultTtlSeconds = 3600;

    public bool IsElevated
    {
        get
        {
            try
            {
                using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(id)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    public VirtualCameraOperationResult RunElevatedSetup(string dllPath, string? controlExePath, bool unregister, bool repair = false)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
        {
            return new VirtualCameraOperationResult(false, "Native virtual camera library was not found.");
        }

        // Execute strictly quoted paths via cmd.exe under UAC elevation (no shell interpolation of user input).
        var commands = new List<string>();
        var regSvr = Path.Combine(Environment.SystemDirectory, "regsvr32.exe");
        var hasControl = !string.IsNullOrWhiteSpace(controlExePath) && File.Exists(controlExePath);

        if (repair)
        {
            var preClean = new List<string>();
            if (hasControl) preClean.Add($"\"{controlExePath}\" remove");
            preClean.Add($"\"{regSvr}\" /u /s \"{dllPath}\"");
            // Pre-clean is best-effort ('&') so clean machines still execute strict registration ('&&') in one UAC prompt.
            var postInstall = hasControl
                ? $"\"{regSvr}\" /s \"{dllPath}\" && \"{controlExePath}\" register"
                : $"\"{regSvr}\" /s \"{dllPath}\"";
            commands.Add(string.Join(" & ", preClean) + " & " + postInstall);
        }
        else if (unregister)
        {
            if (hasControl) commands.Add($"\"{controlExePath}\" remove");
            commands.Add($"\"{regSvr}\" /u /s \"{dllPath}\"");
        }
        else
        {
            commands.Add($"\"{regSvr}\" /s \"{dllPath}\"");
            if (hasControl) commands.Add($"\"{controlExePath}\" register");
        }

        var cmdLine = "/c " + (repair ? commands[0] : string.Join(" && ", commands));
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = cmdLine,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new VirtualCameraOperationResult(false, "Could not launch elevated setup process.");
            }
            if (!proc.WaitForExit(30000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new VirtualCameraOperationResult(false, "Virtual camera setup timed out.");
            }
            if (proc.ExitCode != 0)
            {
                return new VirtualCameraOperationResult(false, $"Elevated setup exited with code {proc.ExitCode}.");
            }
            return new VirtualCameraOperationResult(
                true,
                unregister ? "Nexus Virtual Camera unregistered." : "Nexus Virtual Camera registered cleanly.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new VirtualCameraOperationResult(false, "Administrator approval was cancelled.");
        }
        catch (Exception ex)
        {
            return new VirtualCameraOperationResult(false, $"Elevated setup failed: {ex.Message}");
        }
    }

    public int GetOsBuild() => Environment.OSVersion.Version.Build;

    public string? FindNativeDllPath()
    {
        var found = FindCompanionBinary(VirtualCameraService.NativeDllFileName);
        if (found is not null) return found;

        // Also check the actual HKLM COM registration path so already-registered builds
        // are recognized as installed rather than falsely reporting "Component missing".
        return TryGetRegisteredInprocServerPath(localMachine: true, VirtualCameraService.MediaSourceClsid);
    }

    public string? FindControlExePath()
    {
        var found = FindCompanionBinary(VirtualCameraService.ControlExeFileName);
        if (found is not null) return found;

        var dllPath = FindNativeDllPath();
        if (!string.IsNullOrWhiteSpace(dllPath))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(dllPath)!, VirtualCameraService.ControlExeFileName);
            if (File.Exists(sibling)) return sibling;
        }
        return null;
    }

    private static string? TryGetRegisteredInprocServerPath(bool localMachine, string clsid)
    {
        try
        {
            var root = localMachine ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = root.OpenSubKey($@"Software\Classes\CLSID\{clsid}\InprocServer32", writable: false);
            var registeredPath = key?.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(registeredPath) && File.Exists(registeredPath)
                ? registeredPath
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindCompanionBinary(string fileName)
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, fileName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Nexus", "VirtualCamera", fileName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Nexus", fileName),
            Path.Combine(Environment.CurrentDirectory, "windows", "src", "Nexus.VirtualCamera", "build", "Release", fileName),
            Path.Combine(Environment.CurrentDirectory, "windows", "src", "Nexus.VirtualCamera", "build", "Debug", fileName),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Nexus.VirtualCamera", "build", "Release", fileName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Nexus.VirtualCamera", "build", "Debug", fileName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "windows", "src", "Nexus.VirtualCamera", "build", "Release", fileName)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "windows", "src", "Nexus.VirtualCamera", "build", "Debug", fileName))
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    public bool IsComRegisteredInHive(bool localMachine, string clsid)
    {
        try
        {
            var root = localMachine ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = root.OpenSubKey($@"Software\Classes\CLSID\{clsid}\InprocServer32", writable: false);
            var registeredPath = key?.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(registeredPath) && File.Exists(registeredPath);
        }
        catch
        {
            return false;
        }
    }

    public VirtualCameraOperationResult RunRegSvr32(string dllPath, bool unregister)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
        {
            return new VirtualCameraOperationResult(false, "Native virtual camera library was not found.");
        }

        var args = unregister ? $"/u /s \"{dllPath}\"" : $"/s \"{dllPath}\"";
        return RunProcess(
            Path.Combine(Environment.SystemDirectory, "regsvr32.exe"),
            args,
            unregister ? "Virtual camera COM server unregistered." : "Virtual camera COM server registered in HKLM.");
    }

    public VirtualCameraOperationResult RunControlCommand(string controlExePath, string command)
    {
        if (string.IsNullOrWhiteSpace(controlExePath) || !File.Exists(controlExePath))
        {
            return new VirtualCameraOperationResult(false, $"{VirtualCameraService.ControlExeFileName} was not found.");
        }

        return RunProcess(controlExePath, command, $"Virtual camera command '{command}' succeeded.");
    }

    private static VirtualCameraOperationResult RunProcess(string fileName, string arguments, string successMessage)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return new VirtualCameraOperationResult(false, $"Could not start {Path.GetFileName(fileName)}.");
            }

            if (!process.WaitForExit(15000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new VirtualCameraOperationResult(false, $"{Path.GetFileName(fileName)} timed out.");
            }

            if (process.ExitCode != 0)
            {
                return new VirtualCameraOperationResult(
                    false,
                    $"{Path.GetFileName(fileName)} exited with code {process.ExitCode}. Administrator privileges are required for HKLM virtual camera registration.");
            }

            return new VirtualCameraOperationResult(true, successMessage);
        }
        catch (Exception ex)
        {
            return new VirtualCameraOperationResult(false, $"Command failed: {ex.Message}");
        }
    }

    public bool TrySetCrossProcessDiagnosticMode(bool enabled, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(DiagnosticRegKeyPath, writable: true);
            if (key is null)
            {
                error = "Could not open HKLM diagnostic control key.";
                return false;
            }

            key.SetValue(DiagnosticModeValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
            var expiresUnix = enabled
                ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + DiagnosticDefaultTtlSeconds
                : 0L;
            key.SetValue(DiagnosticExpiresValueName, expiresUnix, RegistryValueKind.QWord);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            error = "Administrator privileges are required to toggle diagnostic mode (HKLM cross-process control for Windows Camera Frame Server). Run scripts/register-virtual-camera.ps1 -Action DiagOn|DiagOff in an elevated PowerShell.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Could not update cross-process diagnostic mode: {ex.Message}";
            return false;
        }
    }

    public bool TryGetCrossProcessDiagnosticMode(out bool enabled, out string? error)
    {
        enabled = false;
        error = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(DiagnosticRegKeyPath, writable: false);
            if (key is null)
            {
                return true; // Defaults to standby (disabled)
            }

            var rawMode = key.GetValue(DiagnosticModeValueName);
            if (rawMode is not int modeInt || modeInt == 0)
            {
                return true;
            }

            var rawExpires = key.GetValue(DiagnosticExpiresValueName);
            if (rawExpires is long expiresUnix && expiresUnix > 0)
            {
                if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expiresUnix)
                {
                    enabled = false; // Expired diagnostic session reverts to standby
                    return true;
                }
            }

            enabled = true;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not read diagnostic control state: {ex.Message}";
            return false;
        }
    }
}

/// <summary>
/// Managed controller and status reporter for the native Windows Media Foundation
/// Nexus Virtual Camera foundation. Uses HKLM cross-process state (readable by
/// Windows Camera Frame Server LOCAL SERVICE) with bounded TTL expiration.
/// </summary>
public sealed class VirtualCameraService
{
    public const string NativeDllFileName = "Nexus.VirtualCamera.dll";
    public const string ControlExeFileName = "Nexus.VirtualCamera.Control.exe";
    public const string MediaSourceClsid = "{11873CA2-6D74-49EB-9AFB-51400DB2E86F}";
    public const string CameraFriendlyName = "Nexus Virtual Camera";
    public const int MinimumWindowsBuild = 22000;

    private readonly IVirtualCameraEnvironment _environment;
    private readonly object _gate = new();
    private string? _lastError;

    public VirtualCameraSnapshot CurrentSnapshot { get; private set; }

    public VirtualCameraService(IVirtualCameraEnvironment? environment = null)
    {
        _environment = environment ?? new WindowsVirtualCameraEnvironment();
        CurrentSnapshot = BuildSnapshot();
    }

    public VirtualCameraSnapshot RefreshStatus()
    {
        lock (_gate)
        {
            CurrentSnapshot = BuildSnapshot();
            return CurrentSnapshot;
        }
    }

    public VirtualCameraOperationResult SetDiagnosticMode(bool enabled)
    {
        lock (_gate)
        {
            var snapshot = BuildSnapshot();
            if (!snapshot.IsPlatformSupported)
            {
                _lastError = $"Windows 11 (build {MinimumWindowsBuild}+) is required for Nexus Virtual Camera.";
                CurrentSnapshot = BuildSnapshot();
                return new VirtualCameraOperationResult(false, _lastError);
            }

            if (!snapshot.IsNativeComponentInstalled)
            {
                _lastError = $"{NativeDllFileName} is not installed.";
                CurrentSnapshot = BuildSnapshot();
                return new VirtualCameraOperationResult(false, _lastError);
            }

            if (!_environment.TrySetCrossProcessDiagnosticMode(enabled, out var error))
            {
                _lastError = error ?? "Failed to update cross-process diagnostic feed mode.";
                CurrentSnapshot = BuildSnapshot();
                return new VirtualCameraOperationResult(false, _lastError);
            }

            _lastError = null;
            CurrentSnapshot = BuildSnapshot();
            return new VirtualCameraOperationResult(
                true,
                enabled
                    ? "Diagnostic test feed enabled (auto-reverts to standby after TTL or when disabled)."
                    : "Diagnostic test feed disabled. Standby frame active.");
        }
    }

    public Task<VirtualCameraOperationResult> RegisterAsync(CancellationToken ct = default)
        => Task.Run(() => RegisterCore(ct), ct);

    public Task<VirtualCameraOperationResult> UnregisterAsync(CancellationToken ct = default)
        => Task.Run(() => UnregisterCore(ct), ct);

    public Task<VirtualCameraOperationResult> RepairRegistrationAsync(CancellationToken ct = default)
        => Task.Run(() => RepairCore(ct), ct);

    private VirtualCameraOperationResult RegisterCore(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var snapshot = BuildSnapshot();
            if (!snapshot.IsPlatformSupported)
            {
                _lastError = $"Windows 11 (build {MinimumWindowsBuild}+) is required.";
                CurrentSnapshot = BuildSnapshot();
                return new VirtualCameraOperationResult(false, _lastError);
            }
            if (!snapshot.IsNativeComponentInstalled || string.IsNullOrWhiteSpace(snapshot.NativeDllPath))
            {
                _lastError = $"{NativeDllFileName} is not installed.";
                CurrentSnapshot = BuildSnapshot();
                return new VirtualCameraOperationResult(false, _lastError);
            }
            if (snapshot.IsRegisteredInAllUsers)
            {
                _lastError = null;
                CurrentSnapshot = snapshot;
                return new VirtualCameraOperationResult(true, "Nexus Virtual Camera is already registered (HKLM / AllUsers).");
            }

            var controlExe = _environment.FindControlExePath();
            if (!_environment.IsElevated)
            {
                var elevatedResult = _environment.RunElevatedSetup(snapshot.NativeDllPath, controlExe, unregister: false);
                _lastError = elevatedResult.Succeeded ? null : elevatedResult.Message;
                CurrentSnapshot = BuildSnapshot();
                return elevatedResult;
            }

            var comResult = _environment.RunRegSvr32(snapshot.NativeDllPath, unregister: false);
            if (!comResult.Succeeded)
            {
                _lastError = comResult.Message;
                CurrentSnapshot = BuildSnapshot();
                return comResult;
            }

            if (!string.IsNullOrWhiteSpace(controlExe))
            {
                var mfResult = _environment.RunControlCommand(controlExe, "register");
                if (!mfResult.Succeeded)
                {
                    _lastError = mfResult.Message;
                    CurrentSnapshot = BuildSnapshot();
                    return mfResult;
                }
            }

            _lastError = null;
            CurrentSnapshot = BuildSnapshot();
            return comResult;
        }
    }

    private VirtualCameraOperationResult UnregisterCore(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var snapshot = BuildSnapshot();
            if (!snapshot.IsNativeComponentInstalled || string.IsNullOrWhiteSpace(snapshot.NativeDllPath))
            {
                _lastError = $"{NativeDllFileName} is not installed.";
                CurrentSnapshot = BuildSnapshot();
                return new VirtualCameraOperationResult(false, _lastError);
            }

            // Always remove the Media Foundation virtual camera before unregistering COM.
            var controlExe = _environment.FindControlExePath();
            if (!_environment.IsElevated)
            {
                var elevatedResult = _environment.RunElevatedSetup(snapshot.NativeDllPath, controlExe, unregister: true);
                _lastError = elevatedResult.Succeeded ? null : elevatedResult.Message;
                CurrentSnapshot = BuildSnapshot();
                return elevatedResult;
            }

            if (!string.IsNullOrWhiteSpace(controlExe))
            {
                _environment.RunControlCommand(controlExe, "remove");
            }

            var result = _environment.RunRegSvr32(snapshot.NativeDllPath, unregister: true);
            _environment.TrySetCrossProcessDiagnosticMode(false, out _);
            _lastError = result.Succeeded ? null : result.Message;
            CurrentSnapshot = BuildSnapshot();
            return result;
        }
    }

    private VirtualCameraOperationResult RepairCore(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var snapshot = BuildSnapshot();
            if (!snapshot.IsPlatformSupported)
            {
                _lastError = $"Windows 11 (build {MinimumWindowsBuild}+) is required.";
                CurrentSnapshot = BuildSnapshot();
                return new VirtualCameraOperationResult(false, _lastError);
            }
            if (!snapshot.IsNativeComponentInstalled || string.IsNullOrWhiteSpace(snapshot.NativeDllPath))
            {
                _lastError = $"{NativeDllFileName} is not installed. Build with scripts/build-virtual-camera.ps1 first.";
                CurrentSnapshot = BuildSnapshot();
                return new VirtualCameraOperationResult(false, _lastError);
            }

            var controlExe = _environment.FindControlExePath();
            if (!_environment.IsElevated)
            {
                var elevatedReg = _environment.RunElevatedSetup(snapshot.NativeDllPath, controlExe, unregister: false, repair: true);
                _lastError = elevatedReg.Succeeded ? null : elevatedReg.Message;
                CurrentSnapshot = BuildSnapshot();
                return elevatedReg;
            }

            if (!string.IsNullOrWhiteSpace(controlExe))
            {
                _environment.RunControlCommand(controlExe, "remove");
            }

            _environment.RunRegSvr32(snapshot.NativeDllPath, unregister: true);
            var comRegister = _environment.RunRegSvr32(snapshot.NativeDllPath, unregister: false);
            if (!comRegister.Succeeded)
            {
                _lastError = comRegister.Message;
                CurrentSnapshot = BuildSnapshot();
                return comRegister;
            }

            if (!string.IsNullOrWhiteSpace(controlExe))
            {
                var mfRegister = _environment.RunControlCommand(controlExe, "register");
                _lastError = mfRegister.Succeeded ? null : mfRegister.Message;
                CurrentSnapshot = BuildSnapshot();
                return mfRegister;
            }

            _lastError = null;
            CurrentSnapshot = BuildSnapshot();
            return comRegister;
        }
    }

    private VirtualCameraSnapshot BuildSnapshot()
    {
        var osBuild = _environment.GetOsBuild();
        var supported = osBuild >= MinimumWindowsBuild;
        var dllPath = _environment.FindNativeDllPath();
        var installed = !string.IsNullOrWhiteSpace(dllPath);
        var regAllUsers = _environment.IsComRegisteredInHive(localMachine: true, MediaSourceClsid);
        var regCurrentUser = _environment.IsComRegisteredInHive(localMachine: false, MediaSourceClsid);
        var registered = regAllUsers || regCurrentUser;

        var diagEnabled = false;
        if (supported)
        {
            _environment.TryGetCrossProcessDiagnosticMode(out diagEnabled, out _);
        }

        if (!supported)
        {
            return new VirtualCameraSnapshot(
                VirtualCameraAvailability.UnsupportedOs,
                false,
                osBuild,
                installed,
                dllPath,
                registered,
                regCurrentUser,
                regAllUsers,
                false,
                $"Unavailable on Windows build {osBuild}",
                _lastError,
                $"Wireless webcam requires Windows 11 (build {MinimumWindowsBuild} or later).");
        }

        if (!installed)
        {
            return new VirtualCameraSnapshot(
                VirtualCameraAvailability.ComponentMissing,
                true,
                osBuild,
                false,
                null,
                registered,
                regCurrentUser,
                regAllUsers,
                false,
                "Virtual camera component not installed",
                _lastError,
                "External virtual camera (for OBS, Meet & Windows Camera) is not installed on this PC. In-app preview still works; build with scripts/build-virtual-camera.ps1 (MSVC + Windows 11 SDK) or reinstall Nexus with the virtual camera option.");
        }

        if (!registered)
        {
            return new VirtualCameraSnapshot(
                VirtualCameraAvailability.NotRegistered,
                true,
                osBuild,
                true,
                dllPath,
                false,
                false,
                false,
                diagEnabled,
                "Virtual camera installed, not registered",
                _lastError,
                "Click Set up virtual camera to finish registering Nexus Virtual Camera.");
        }

        if (regCurrentUser && !regAllUsers)
        {
            return new VirtualCameraSnapshot(
                VirtualCameraAvailability.IncompatibleScope,
                true,
                osBuild,
                true,
                dllPath,
                true,
                true,
                false,
                diagEnabled,
                "HKCU-only registration (incompatible with Frame Server)",
                _lastError,
                "Windows Camera Frame Server runs as LOCAL SERVICE and requires HKLM registration. Re-register with Administrator privileges.");
        }

        if (!string.IsNullOrWhiteSpace(_lastError))
        {
            return new VirtualCameraSnapshot(
                VirtualCameraAvailability.Error,
                true,
                osBuild,
                true,
                dllPath,
                true,
                regCurrentUser,
                regAllUsers,
                diagEnabled,
                "Registered (attention required)",
                _lastError,
                "Review the error above and try Repair registration.");
        }

        return new VirtualCameraSnapshot(
            diagEnabled ? VirtualCameraAvailability.RegisteredDiagnostic : VirtualCameraAvailability.RegisteredStandby,
            true,
            osBuild,
            true,
            dllPath,
            true,
            regCurrentUser,
            regAllUsers,
            diagEnabled,
            diagEnabled ? "Virtual camera ready (diagnostic feed active)" : "Virtual camera ready",
            null,
            "Open Windows Camera or Google Meet and select Nexus Virtual Camera.");
    }
}
