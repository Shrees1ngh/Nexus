using System.Runtime.InteropServices;
using System.Windows.Interop;
using Nexus.Core.Protocol;

namespace Nexus.Desktop.Services;

internal sealed class WindowsClipboardAdapter(Action onClipboardChanged) : IDisposable
{
    private const int ClipboardUpdate = 0x031D;
    private const uint UnicodeText = 13;
    private const uint MoveableMemory = 0x0002;
    private static readonly uint ViewerIgnore = RegisterClipboardFormat("Clipboard Viewer Ignore");
    private static readonly uint ExcludeFromMonitor = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint IncludeInHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint UploadToCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");

    private HwndSource? _source;
    private bool _monitoring;
    private uint _lastRevision;
    private uint? _ownRevision;

    public static uint Revision => GetClipboardSequenceNumber();

    public void Attach(HwndSource? source)
    {
        _source = source;
        _source?.AddHook(WindowMessage);
    }

    public void SetMonitoring(bool enabled)
    {
        if (_source is null || _monitoring == enabled) return;
        if (enabled)
        {
            _lastRevision = Revision;
            _monitoring = AddClipboardFormatListener(_source.Handle);
        }
        else
        {
            _monitoring = false;
            RemoveClipboardFormatListener(_source.Handle);
        }
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != ClipboardUpdate || !_monitoring) return 0;
        var revision = Revision;
        if (revision == _lastRevision) return 0;
        _lastRevision = revision;
        if (revision != _ownRevision) onClipboardChanged();
        return 0;
    }

    private static bool TryOpenClipboard(nint owner)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (OpenClipboard(owner)) return true;
            if (attempt < 3) System.Threading.Thread.Sleep(15);
        }
        return false;
    }

    public (string? Text, bool IsSensitive) Read()
    {
        if (!TryOpenClipboard(0)) return (null, false);
        try
        {
            if (Revision == _ownRevision || IsClipboardFormatAvailable(ViewerIgnore) ||
                IsClipboardFormatAvailable(ExcludeFromMonitor) || Disallows(IncludeInHistory) || Disallows(UploadToCloud))
                return (null, true);

            var handle = GetClipboardData(UnicodeText);
            if (handle == 0) return (null, false);
            var pointer = GlobalLock(handle);
            if (pointer == 0) return (null, false);
            try
            {
                var chars = (int)Math.Min((ulong)GlobalSize(handle) / 2, (ulong)ProtocolValidator.MaxClipboardTextLength + 1);
                var text = Marshal.PtrToStringUni(pointer, chars);
                var terminator = text.IndexOf('\0');
                return terminator >= 0 ? (text[..terminator], false) : (null, false);
            }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }

    public bool Write(string text, uint? expectedRevision)
    {
        if (_source is null || text.Contains('\0') || !TryOpenClipboard(_source.Handle)) return false;
        nint value = 0, exclude = 0, cloud = 0;
        try
        {
            if (expectedRevision is uint expected && Revision != expected) return false;
            value = Allocate(System.Text.Encoding.Unicode.GetBytes(text + '\0'));
            exclude = Allocate(BitConverter.GetBytes(1));
            cloud = Allocate(BitConverter.GetBytes(0));
            if (value == 0 || exclude == 0 || cloud == 0 || !EmptyClipboard()) return false;
            if (!Transfer(ExcludeFromMonitor, ref exclude) ||
                !Transfer(UploadToCloud, ref cloud) || !Transfer(UnicodeText, ref value)) return false;

            _ownRevision = Revision;
            return true;
        }
        finally
        {
            if (value != 0) GlobalFree(value);
            if (exclude != 0) GlobalFree(exclude);
            if (cloud != 0) GlobalFree(cloud);
            CloseClipboard();
        }
    }

    private static bool Disallows(uint format)
    {
        if (!IsClipboardFormatAvailable(format)) return false;
        var handle = GetClipboardData(format);
        if (handle == 0 || GlobalSize(handle) < sizeof(int)) return true;
        var data = GlobalLock(handle);
        if (data == 0) return true;
        try { return Marshal.ReadInt32(data) == 0; }
        finally { GlobalUnlock(handle); }
    }

    private static nint Allocate(byte[] bytes)
    {
        var handle = GlobalAlloc(MoveableMemory, (nuint)bytes.Length);
        if (handle == 0) return 0;
        var pointer = GlobalLock(handle);
        if (pointer == 0)
        {
            GlobalFree(handle);
            return 0;
        }
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
        finally { GlobalUnlock(handle); }
        return handle;
    }

    private static bool Transfer(uint format, ref nint handle)
    {
        if (SetClipboardData(format, handle) == 0) return false;
        handle = 0;
        return true;
    }

    public void Dispose()
    {
        SetMonitoring(false);
        _source?.RemoveHook(WindowMessage);
        _source = null;
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);
    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();
    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")]
    private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")]
    private static extern nint SetClipboardData(uint format, nint data);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);
}
