using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace Nexus.Runtime.PcStorage;

public sealed record SharedFolder(string Path, string Identity, Guid Id)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Alias => $@"Z:\{Id:N}";
}

public sealed record StorageAccess(bool Enabled, bool Removable, SharedFolder[] Folders)
{
    public static StorageAccess Off => new(false, false, []);

    public StorageAccess Add(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        using var pin = PathPin.Open(path, Removable);
        if (!Enabled || pin is null || !Directory.Exists(path) || Folders.Length >= 64 ||
            Folders.Any(f => Contains(f.Path, path) || Contains(path, f.Path)))
            throw new InvalidOperationException();
        return this with { Folders = [.. Folders, new(path, pin.Identity, Guid.NewGuid())] };
    }

    internal static bool Contains(string root, string path) =>
        path.Equals(root, StringComparison.Ordinal) || path.StartsWith(root + '\\', StringComparison.Ordinal);
}

// A grant is scoped to one authenticated connection and one revision of the sharing settings.
public sealed class StorageGrant(StorageAccess access)
{
    private readonly CancellationTokenSource _stop = new();
    public CancellationToken Token => _stop.Token;
    public StorageAccess Access => access;
    public void Revoke() => _stop.Cancel();

    internal string? Resolve(string? alias)
    {
        if (!access.Enabled || Token.IsCancellationRequested || alias is null || alias.Length > Nexus.Core.Protocol.PhoneStorageProtocolBounds.MaxPathLength) return null;
        var folder = access.Folders.FirstOrDefault(f => StorageAccess.Contains(f.Alias, alias));
        if (folder is null) return null;
        var path = folder.Path + alias[folder.Alias.Length..];
        using var pin = Pin(path);
        return pin is null ? null : path;
    }

    internal PathPin? Pin(string? path)
    {
        if (!access.Enabled || Token.IsCancellationRequested || path is null) return null;
        var folder = access.Folders.FirstOrDefault(f => StorageAccess.Contains(f.Path, path));
        return folder is null ? null : PathPin.Open(path, access.Removable, folder);
    }
}

// Hold every component without delete/write sharing while the caller enumerates or opens it.
// OPEN_REPARSE_POINT inspects the link itself. Never follow a junction, even above the share.
internal sealed class PathPin : IDisposable
{
    private readonly List<SafeFileHandle> _handles = [];
    public string Identity { get; private set; } = "";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);

    internal static PathPin? Open(string path, bool removable, SharedFolder? folder = null)
    {
        var pin = new PathPin();
        var valid = false;
        try
        {
            if (path.Length is < 4 or > 2048 || !char.IsAsciiLetter(path[0]) || path[1..3] != @":\" ||
                Path.GetFullPath(path) != path) return null;
            var drive = new DriveInfo(path[..3]);
            if (drive.DriveType != DriveType.Fixed && !(removable && drive.DriveType == DriveType.Removable)) return null;
            var current = path[..3];
            var verified = folder is null;
            foreach (var part in path[3..].Split('\\'))
            {
                if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
                current = Path.Combine(current, part);
                var handle = CreateFileW(@"\\?\" + current, 0x80, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                pin._handles.Add(handle);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                    (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ||
                    ((info.Attributes & (uint)FileAttributes.Directory) == 0 && info.Links != 1)) return null;
                var resolved = new StringBuilder(4096);
                if (GetFinalPathNameByHandleW(handle, resolved, 4096, 0) is 0 or >= 4096 ||
                    resolved.ToString() != @"\\?\" + current) return null;
                pin.Identity = $"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}{info.CreatedHigh:X8}{info.CreatedLow:X8}";
                if (current == folder?.Path) verified = pin.Identity == folder.Identity;
            }
            valid = verified;
            return verified ? pin : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
        finally { if (!valid) pin.Dispose(); }
    }

    public void Dispose()
    {
        foreach (var handle in _handles) handle.Dispose();
    }
}
