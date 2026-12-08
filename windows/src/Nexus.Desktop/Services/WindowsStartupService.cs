using System.IO;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Nexus.Desktop.Services;

public sealed record StartupRegistrationState(
    bool IsRegistered,
    bool IsExternallyDisabled,
    bool CanRegisterCurrentExecutable,
    string? RegisteredCommand,
    string? StatusMessage
);

public interface IStartupRegistrationService
{
    StartupRegistrationState GetState(string? currentExePath = null);
    (bool Success, string? ErrorMessage) SetEnabled(bool enabled, bool startMinimized, string? currentExePath = null);
}

/// <summary>
/// Manages per-user Windows login startup via HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// Only registers verified installed Nexus executables (rejecting dotnet.exe and dev build dirs).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStartupService : IStartupRegistrationService
{
    public const string DefaultRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    public const string ValueName = "Nexus";

    private readonly string _runKeyPath;
    private readonly string _approvedKeyPath;

    public WindowsStartupService(
        string runKeyPath = DefaultRunKeyPath,
        string approvedKeyPath = DefaultApprovedKeyPath)
    {
        _runKeyPath = runKeyPath;
        _approvedKeyPath = approvedKeyPath;
    }

    public static bool IsEligibleInstalledExecutable(string? exePath, out string? reason)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            reason = "Executable path is unavailable.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(exePath);
        }
        catch
        {
            reason = "Executable path is invalid.";
            return false;
        }

        if (!fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Startup registration requires a compiled .exe.";
            return false;
        }

        var fileName = Path.GetFileName(fullPath);
        if (fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Cannot register dotnet.exe for Windows startup. Install Nexus using the Windows installer.";
            return false;
        }

        if (!fileName.Equals("Nexus.Desktop.exe", StringComparison.OrdinalIgnoreCase) &&
            !fileName.Equals("Nexus.exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"Unexpected executable '{fileName}' for Nexus startup.";
            return false;
        }

        var normalized = fullPath.Replace('/', '\\');
        if (normalized.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Cannot register a development build directory for Windows startup. Use the installed Nexus application.";
            return false;
        }

        var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + "\\";
        if (normalized.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
        {
            reason = "Cannot register a temporary directory executable for Windows startup.";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            reason = "Installed Nexus executable was not found on disk.";
            return false;
        }

        reason = null;
        return true;
    }

    public static string BuildStartupCommand(string exePath, bool startMinimized)
    {
        var fullPath = Path.GetFullPath(exePath);
        return startMinimized ? $"\"{fullPath}\" --minimized" : $"\"{fullPath}\"";
    }

    public StartupRegistrationState GetState(string? currentExePath = null)
    {
        var exe = currentExePath ?? Environment.ProcessPath;
        var eligible = IsEligibleInstalledExecutable(exe, out var ineligibleReason);

        using var runKey = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: false);
        var registeredCommand = runKey?.GetValue(ValueName) as string;
        var isRegistered = !string.IsNullOrWhiteSpace(registeredCommand);
        var externallyDisabled = IsDisabledInStartupApproved();

        var status = whenStatusMessage(isRegistered, externallyDisabled, eligible, ineligibleReason, registeredCommand);
        return new StartupRegistrationState(
            IsRegistered: isRegistered,
            IsExternallyDisabled: externallyDisabled,
            CanRegisterCurrentExecutable: eligible,
            RegisteredCommand: registeredCommand,
            StatusMessage: status);
    }

    private static string? whenStatusMessage(
        bool isRegistered,
        bool externallyDisabled,
        bool eligible,
        string? ineligibleReason,
        string? registeredCommand)
    {
        if (externallyDisabled && isRegistered)
        {
            return "Startup is registered, but disabled in Windows Startup Apps / Task Manager.";
        }
        if (isRegistered && !string.IsNullOrWhiteSpace(registeredCommand))
        {
            var exePart = ExtractExePath(registeredCommand);
            if (!string.IsNullOrWhiteSpace(exePart) && !File.Exists(exePart))
            {
                return "Registered startup target no longer exists on disk.";
            }
        }
        if (!eligible)
        {
            return ineligibleReason;
        }
        return null;
    }

    private static string? ExtractExePath(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            return end > 1 ? trimmed[1..end] : null;
        }
        var space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    private bool IsDisabledInStartupApproved()
    {
        using var approvedKey = Registry.CurrentUser.OpenSubKey(_approvedKeyPath, writable: false);
        if (approvedKey?.GetValue(ValueName) is byte[] bytes && bytes.Length >= 1)
        {
            // Windows StartupApproved uses 0x02 / 0x06 for enabled, 0x03 / 0x07 for disabled.
            return (bytes[0] & 0x01) == 0x01;
        }
        return false;
    }

    public (bool Success, string? ErrorMessage) SetEnabled(bool enabled, bool startMinimized, string? currentExePath = null)
    {
        if (!enabled)
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: true);
            if (runKey?.GetValue(ValueName) is not null)
            {
                runKey.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return (true, null);
        }

        var exe = currentExePath ?? Environment.ProcessPath;
        if (!IsEligibleInstalledExecutable(exe, out var reason))
        {
            return (false, reason);
        }

        var command = BuildStartupCommand(exe!, startMinimized);
        using var writeKey = Registry.CurrentUser.CreateSubKey(_runKeyPath, writable: true);
        if (writeKey is null)
        {
            return (false, "Could not open current-user Windows Run registry key.");
        }

        writeKey.SetValue(ValueName, command, RegistryValueKind.String);
        return (true, null);
    }
}
