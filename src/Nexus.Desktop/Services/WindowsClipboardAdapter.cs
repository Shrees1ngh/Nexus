using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Nexus.Core.Protocol;

namespace Nexus.Desktop.Services;

internal sealed record WindowsClipboardContent(
    string? Text = null,
    string? HtmlText = null,
    bool IsSensitive = false,
    string? ImagePngPath = null,
    string? ImageSha256Hex = null,
    IReadOnlyList<string>? FilePaths = null);

internal sealed class WindowsClipboardAdapter(Action onClipboardChanged) : IDisposable
{
    private const int ClipboardUpdate = 0x031D;
    private const uint CfDib = 8;
    private const uint UnicodeText = 13;
    private const uint CfHDrop = 15;
    private const uint MoveableMemory = 0x0002;
    private static readonly uint ViewerIgnore = RegisterClipboardFormat("Clipboard Viewer Ignore");
    private static readonly uint ExcludeFromMonitor = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint IncludeInHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint UploadToCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");
    private static readonly uint HtmlFormat = RegisterClipboardFormat("HTML Format");
    private static readonly uint PngFormat = RegisterClipboardFormat("PNG");

    private HwndSource? _source;
    private bool _monitoring;
    private uint _lastRevision;
    private uint? _ownRevision;

    public bool IncludeReceivedInHistory { get; set; }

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
        var content = ReadRich();
        return (content.Text, content.IsSensitive);
    }

    public WindowsClipboardContent ReadRich()
    {
        bool hasImage = false;
        bool hasFiles = false;
        if (!TryOpenClipboard(0)) return new WindowsClipboardContent();
        try
        {
            if (Revision == _ownRevision || IsClipboardFormatAvailable(ViewerIgnore) ||
                IsClipboardFormatAvailable(ExcludeFromMonitor) || Disallows(IncludeInHistory) || Disallows(UploadToCloud))
                return new WindowsClipboardContent(IsSensitive: true);

            var handle = GetClipboardData(UnicodeText);
            if (handle != 0)
            {
                var pointer = GlobalLock(handle);
                if (pointer != 0)
                {
                    try
                    {
                        var chars = (int)Math.Min((ulong)GlobalSize(handle) / 2, (ulong)ProtocolValidator.MaxClipboardTextLength + 1);
                        var text = Marshal.PtrToStringUni(pointer, chars);
                        var terminator = text.IndexOf('\0');
                        var plain = terminator >= 0 ? text[..terminator] : null;
                        var html = plain is not null ? ReadHtmlFragmentLocked() : null;
                        return new WindowsClipboardContent(Text: plain, HtmlText: html);
                    }
                    finally { GlobalUnlock(handle); }
                }
            }

            hasImage = IsClipboardFormatAvailable(CfDib) || IsClipboardFormatAvailable(PngFormat);
            hasFiles = !hasImage && IsClipboardFormatAvailable(CfHDrop);
        }
        finally { CloseClipboard(); }

        if (hasImage)
        {
            var (imagePath, imageHash) = TrySaveClipboardPng();
            if (imagePath is not null) return new WindowsClipboardContent(ImagePngPath: imagePath, ImageSha256Hex: imageHash);
        }
        if (hasFiles)
        {
            try
            {
                var list = System.Windows.Clipboard.GetFileDropList();
                var paths = new List<string>();
                for (var i = 0; i < list.Count && paths.Count < 32; i++)
                {
                    var p = list[i];
                    if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) paths.Add(p);
                }
                if (paths.Count > 0) return new WindowsClipboardContent(FilePaths: paths);
            }
            catch { }
        }
        return new WindowsClipboardContent();
    }

    private static string? ReadHtmlFragmentLocked()
    {
        if (!IsClipboardFormatAvailable(HtmlFormat)) return null;
        var handle = GetClipboardData(HtmlFormat);
        if (handle == 0) return null;
        var size = (int)Math.Min(GlobalSize(handle), (nuint)ProtocolValidator.MaxClipboardUtf8Bytes);
        if (size <= 0) return null;
        var pointer = GlobalLock(handle);
        if (pointer == 0) return null;
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, size);
            var raw = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
            var startFrag = raw.IndexOf("<!--StartFragment-->", StringComparison.OrdinalIgnoreCase);
            var endFrag = raw.IndexOf("<!--EndFragment-->", StringComparison.OrdinalIgnoreCase);
            if (startFrag >= 0 && endFrag > startFrag)
            {
                startFrag += "<!--StartFragment-->".Length;
                return raw[startFrag..endFrag].Trim();
            }
            return raw.Length <= ProtocolValidator.MaxClipboardTextLength ? raw : null;
        }
        finally { GlobalUnlock(handle); }
    }

    public static void CleanupTempClipboardCache()
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "NexusClipboard");
            if (!Directory.Exists(dir)) return;
            var cutoff = DateTime.UtcNow.AddMinutes(-30);
            var files = new DirectoryInfo(dir).GetFiles().ToList();
            foreach (var f in files.ToList())
            {
                if (f.LastWriteTimeUtc < cutoff)
                {
                    try { f.Delete(); files.Remove(f); } catch { }
                }
            }
            const long maxCacheBytes = 64L * 1024L * 1024L;
            var total = files.Sum(f => f.Length);
            foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= maxCacheBytes) break;
                var len = f.Length;
                try { f.Delete(); total -= len; } catch { }
            }
        }
        catch { }
    }

    private static (string? Path, string? Sha256Hex) TrySaveClipboardPng()
    {
        try
        {
            var img = System.Windows.Clipboard.GetImage();
            if (img is null) return (null, null);
            var dir = Path.Combine(Path.GetTempPath(), "NexusClipboard");
            Directory.CreateDirectory(dir);
            CleanupTempClipboardCache();
            var outPath = Path.Combine(dir, $"win-clip-{Guid.NewGuid():N}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(img));
            using (var ms = new MemoryStream())
            {
                encoder.Save(ms);
                if (ms.Length <= 0 || ms.Length > Nexus.Host.Transfers.FileTransferEngine.MaxClipboardImageBytes)
                {
                    return (null, null);
                }
                var bytes = ms.ToArray();
                File.WriteAllBytes(outPath, bytes);
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                return (outPath, hash);
            }
        }
        catch { return (null, null); }
    }

    public bool Write(string text, uint? expectedRevision, string? htmlText = null)
    {
        if (_source is null || text.Contains('\0') || !TryOpenClipboard(_source.Handle)) return false;
        nint value = 0, exclude = 0, history = 0, cloud = 0, html = 0;
        try
        {
            if (expectedRevision is uint expected && Revision != expected) return false;
            value = Allocate(Encoding.Unicode.GetBytes(text + '\0'));
            history = Allocate(BitConverter.GetBytes(IncludeReceivedInHistory ? 1 : 0));
            cloud = Allocate(BitConverter.GetBytes(0));
            if (value == 0 || history == 0 || cloud == 0 || !EmptyClipboard()) return false;
            if (!IncludeReceivedInHistory)
            {
                exclude = Allocate(BitConverter.GetBytes(1));
                if (exclude == 0 || !Transfer(ExcludeFromMonitor, ref exclude)) return false;
            }
            if (!Transfer(IncludeInHistory, ref history) ||
                !Transfer(UploadToCloud, ref cloud) || !Transfer(UnicodeText, ref value)) return false;

            if (!string.IsNullOrWhiteSpace(htmlText))
            {
                var cfHtml = BuildCfHtmlPayload(htmlText);
                html = Allocate(Encoding.UTF8.GetBytes(cfHtml + '\0'));
                if (html != 0) Transfer(HtmlFormat, ref html);
            }

            _ownRevision = Revision;
            return true;
        }
        finally
        {
            if (value != 0) GlobalFree(value);
            if (exclude != 0) GlobalFree(exclude);
            if (history != 0) GlobalFree(history);
            if (cloud != 0) GlobalFree(cloud);
            if (html != 0) GlobalFree(html);
            CloseClipboard();
        }
    }

    public bool WriteFiles(IReadOnlyList<string> filePaths)
    {
        if (_source is null || filePaths.Count == 0) return false;
        try
        {
            var list = new System.Collections.Specialized.StringCollection();
            foreach (var p in filePaths)
            {
                if (File.Exists(p)) list.Add(p);
            }
            if (list.Count == 0) return false;
            var data = new System.Windows.DataObject();
            data.SetFileDropList(list);
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", 1);
            data.SetData("CanUploadToCloudClipboard", 0);
            System.Windows.Clipboard.SetDataObject(data, copy: true);
            _ownRevision = Revision;
            return true;
        }
        catch { return false; }
    }

    private static string BuildCfHtmlPayload(string fragment)
    {
        const string headerTemplate =
            "Version:0.9\r\nStartHTML:{0:D8}\r\nEndHTML:{1:D8}\r\nStartFragment:{2:D8}\r\nEndFragment:{3:D8}\r\n";
        const string prefix = "<html><body>\r\n<!--StartFragment-->";
        const string suffix = "<!--EndFragment-->\r\n</body></html>";
        var sampleHeader = string.Format(headerTemplate, 0, 0, 0, 0);
        var startHtml = Encoding.UTF8.GetByteCount(sampleHeader);
        var startFrag = startHtml + Encoding.UTF8.GetByteCount(prefix);
        var endFrag = startFrag + Encoding.UTF8.GetByteCount(fragment);
        var endHtml = endFrag + Encoding.UTF8.GetByteCount(suffix);
        return string.Format(headerTemplate, startHtml, endHtml, startFrag, endFrag) + prefix + fragment + suffix;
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
