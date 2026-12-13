using System.Buffers.Binary;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Nexus.Runtime.Webcam;

/// <summary>
/// Publishes decoded NV12 frames into the bounded file-backed shared-memory region
/// read by Nexus.VirtualCamera.dll inside Windows Camera Frame Server.
/// Layout matches `SharedMemoryFrameProtocol.h` byte-for-byte.
///
/// Security &amp; privacy notes (temporary file-backed IPC):
/// - Standard (non-elevated) desktop processes in Session 1 lack SeCreateGlobalPrivilege
///   needed for Global\ pagefile-backed mappings visible to Frame Server (Session 0, LOCAL SERVICE).
/// - Access is restricted via explicit DACLs to: owning user SID (FullControl),
///   SYSTEM (FullControl), Administrators (FullControl), and LOCAL SERVICE (Read only).
///   Inherited Users/Everyone access is removed.
/// - Reparse points / symlinks are rejected before mapping.
/// - Per-frame disk flushing is NOT performed; frames reside in the OS unified page cache.
/// - Clear() sets producerState = 0, payloadBytes = 0, and zeroes the mapped payload bytes.
///   NOTE: Zeroing a file-backed view does NOT guarantee secure erasure of prior disk/SSD blocks.
/// </summary>
public sealed class WebcamFramePublisher : IDisposable
{
    public const uint SharedFrameMagic = 0x4E585643u; // "NXVC"
    public const uint SharedFrameVersion = 1u;
    public const int HeaderSizeBytes = 56;
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    public const int MaxPayloadBytes = MaxWidth * MaxHeight * 3 / 2;
    public const long TotalMappingBytes = HeaderSizeBytes + MaxPayloadBytes;

    [DllImport("mfplat.dll")]
    private static extern long MFGetSystemTime();

    private readonly string _backingFilePath;
    private readonly bool _applyRestrictedAcl;
    private readonly object _gate = new();
    private FileStream? _fileStream;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private byte[]? _scratchBuffer;
    private byte[]? _zeroBuffer;
    private ulong _sequence;
    private bool _disposed;

    public string BackingFilePath => _backingFilePath;

    public WebcamFramePublisher(string? backingFilePath = null)
    {
        _applyRestrictedAcl = backingFilePath is null;
        _backingFilePath = backingFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ProjectNexus",
            "vcam-frame.bin");
    }

    public bool PublishNv12(
        ReadOnlySpan<byte> nv12Data,
        int width,
        int height,
        int strideBytes,
        ulong streamGeneration = 0,
        int rotationDegrees = 0)
    {
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0) return false;
        // Support both landscape (up to 1920x1080) and rotated portrait (up to 1080x1920) NV12 frames.
        if (Math.Max(width, height) > MaxWidth || Math.Min(width, height) > MaxHeight) return false;
        if (strideBytes < width) return false;
        if (rotationDegrees is not (0 or 90 or 180 or 270)) rotationDegrees = 0;

        var requiredBytes = strideBytes * height * 3 / 2;
        if (nv12Data.Length < requiredBytes || requiredBytes > MaxPayloadBytes) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            EnsureMapped();
            var accessor = _accessor!;

            // Odd sequence MUST be written FIRST (before touching payload/metadata) so the reader
            // never sees (evenSeq + producerState == 0) mid-write and mistakes it for an explicit stop!
            var oddSeq = (_sequence & ~1UL) + 1UL;
            _sequence = oddSeq;
            accessor.Write(32, oddSeq);
            Thread.MemoryBarrier();

            // Write payload into the mapped view using a reusable scratch buffer (zero per-frame allocations).
            if (_scratchBuffer is null || _scratchBuffer.Length < requiredBytes)
            {
                _scratchBuffer = new byte[Math.Max(requiredBytes, 1280 * 720 * 3 / 2)];
            }
            nv12Data[..requiredBytes].CopyTo(_scratchBuffer);
            accessor.WriteArray(HeaderSizeBytes, _scratchBuffer, 0, requiredBytes);

            var nowHns = GetClockHns();
            var evenSeq = oddSeq + 1UL;
            _sequence = evenSeq;

            accessor.Write(0, SharedFrameMagic);
            accessor.Write(4, SharedFrameVersion);
            accessor.Write(8, (uint)width);
            accessor.Write(12, (uint)height);
            accessor.Write(16, (uint)strideBytes);
            accessor.Write(20, 1u); // PixelFormat::NV12
            accessor.Write(24, (uint)requiredBytes);
            accessor.Write(28, 1u); // producerState = active
            accessor.Write(40, nowHns);
            accessor.Write(48, (uint)(streamGeneration & 0xFFFF_FFFFUL));
            accessor.Write(52, (uint)rotationDegrees);
            Thread.MemoryBarrier();

            // Commit by publishing evenSeq LAST.
            accessor.Write(32, evenSeq);
            // Intentionally do NOT call Flush() per frame — OS unified page cache makes writes
            // immediately visible to Frame Server without incurring 30 FPS disk flushes.
            return true;
        }
    }

    /// <summary>
    /// Immediately marks the producer stopped and zeroes the mapped payload region so
    /// Frame Server reverts to the neutral standby frame instead of holding private pixels.
    /// NOTE: Zeroing a file-backed view does not securely erase prior physical disk blocks.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_accessor is null) return;
            try
            {
                var oddSeq = (_sequence & ~1UL) + 1UL;
                _sequence = oddSeq;
                _accessor.Write(28, 0u); // producerState = stopped
                _accessor.Write(24, 0u); // payloadBytes = 0
                _accessor.Write(32, oddSeq);
                Thread.MemoryBarrier();

                _zeroBuffer ??= new byte[64 * 1024];
                long offset = HeaderSizeBytes;
                long remaining = MaxPayloadBytes;
                while (remaining > 0)
                {
                    int chunk = (int)Math.Min(remaining, _zeroBuffer.Length);
                    _accessor.WriteArray(offset, _zeroBuffer, 0, chunk);
                    offset += chunk;
                    remaining -= chunk;
                }

                var evenSeq = oddSeq + 1UL;
                _sequence = evenSeq;
                Thread.MemoryBarrier();
                _accessor.Write(32, evenSeq);
            }
            catch
            {
                // Best-effort cleanup on shutdown.
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Clear();
            _accessor?.Dispose();
            _accessor = null;
            _mmf?.Dispose();
            _mmf = null;
            _fileStream?.Dispose();
            _fileStream = null;
            _scratchBuffer = null;
            _zeroBuffer = null;
        }
    }

    private void EnsureMapped()
    {
        if (_accessor is not null) return;

        var dir = Path.GetDirectoryName(_backingFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
            if (_applyRestrictedAcl && OperatingSystem.IsWindows())
            {
                ApplyRestrictedDirectoryAcl(dir);
            }
        }

        // Reject reparse points / symlinks before opening.
        if (File.Exists(_backingFilePath))
        {
            var attrs = File.GetAttributes(_backingFilePath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Refusing to open reparse point as webcam IPC mapping.");
            }
        }

        _fileStream = new FileStream(
            _backingFilePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);

        if (_applyRestrictedAcl && OperatingSystem.IsWindows())
        {
            ApplyRestrictedFileAcl(_backingFilePath);
        }

        if (_fileStream.Length < TotalMappingBytes)
        {
            _fileStream.SetLength(TotalMappingBytes);
        }

        _mmf = MemoryMappedFile.CreateFromFile(
            _fileStream,
            mapName: null,
            capacity: TotalMappingBytes,
            MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None,
            leaveOpen: false);
        _accessor = _mmf.CreateViewAccessor(0, TotalMappingBytes, MemoryMappedFileAccess.ReadWrite);
    }

    private static void ApplyRestrictedDirectoryAcl(string directoryPath)
    {
        try
        {
            var dirInfo = new DirectoryInfo(directoryPath);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
                FileSystemRights.ReadAndExecute | FileSystemRights.Read,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            dirInfo.SetAccessControl(security);
        }
        catch
        {
            // Do not crash if directory already exists with equivalent restrictive ACL owned by Administrators.
        }
    }

    private static void ApplyRestrictedFileAcl(string filePath)
    {
        try
        {
            var fileInfo = new FileInfo(filePath);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
            }
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
                FileSystemRights.Read,
                AccessControlType.Allow));

            fileInfo.SetAccessControl(security);
        }
        catch
        {
            // Best-effort; if another user owns the file, FileStream open above already failed closed.
        }
    }

    private static long GetClockHns()
    {
        try
        {
            return MFGetSystemTime();
        }
        catch
        {
            return Environment.TickCount64 * 10_000L;
        }
    }

    /// <summary>
    /// Helper for validating serialized header bytes in cross-language contract tests.
    /// </summary>
    public static bool ValidateHeaderBytes(ReadOnlySpan<byte> headerBytes, long nowHns, long maxAgeHns = 10_000_000L)
    {
        if (headerBytes.Length < HeaderSizeBytes) return false;
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[0..4]);
        var version = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[4..8]);
        var width = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[8..12]);
        var height = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[12..16]);
        var stride = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[16..20]);
        var fmt = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[20..24]);
        var payloadBytes = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[24..28]);
        var producerState = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[28..32]);
        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(headerBytes[32..40]);
        var timestampHns = BinaryPrimitives.ReadInt64LittleEndian(headerBytes[40..48]);

        if (magic != SharedFrameMagic || version != SharedFrameVersion) return false;
        if (producerState != 1u || (sequence & 1UL) != 0UL || fmt != 1u) return false;
        if (width == 0 || height == 0 || (width & 1) != 0 || (height & 1) != 0) return false;
        if (Math.Max(width, height) > MaxWidth || Math.Min(width, height) > MaxHeight || stride < width) return false;
        var minPayload = (ulong)stride * height * 3UL / 2UL;
        if (payloadBytes < minPayload || payloadBytes > MaxPayloadBytes) return false;
        if (maxAgeHns > 0 && nowHns >= timestampHns && (nowHns - timestampHns) > maxAgeHns) return false;
        return true;
    }
}
