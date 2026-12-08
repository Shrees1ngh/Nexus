using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nexus.Core.Protocol;

namespace Nexus.Host.Clipboard;

public sealed record ClipboardHistoryEntry(
    string Id,
    string Text,
    string Direction,
    string PeerDeviceId,
    DateTimeOffset CreatedAtUtc,
    string? HtmlText = null,
    string? DetectedKind = null,
    string? DetectedValue = null);

/// <summary>
/// Optional, DPAPI-encrypted local clipboard history store (disabled by default).
/// Bounded to 50 entries, 7-day retention, and 512 KiB plaintext budget.
/// Never stores sensitive items and wipes stored data when disabled.
/// </summary>
public sealed class EncryptedClipboardHistoryStore
{
    public const int MaxEntries = 50;
    public const int MaxTotalBytes = 512 * 1024;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("Nexus.ClipboardHistory.v1");

    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EmailRegex = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
    private static readonly Regex PhoneRegex = new(@"(?:\+?\d[\d\s\-()]{6,18}\d)", RegexOptions.Compiled);

    private readonly string _filePath;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _lock = new();
    private bool _enabled;
    private List<ClipboardHistoryEntry> _entries = [];

    public EncryptedClipboardHistoryStore(string? dataDir = null, Func<DateTimeOffset>? utcNow = null)
    {
        var baseDir = dataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nexus");
        _filePath = Path.Combine(baseDir, "clipboard-history.dat");
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public bool IsEnabled
    {
        get { lock (_lock) return _enabled; }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            _enabled = enabled;
            if (!enabled)
            {
                _entries.Clear();
                TryDeleteFile();
            }
            else
            {
                LoadLocked();
                PruneLocked();
            }
        }
    }

    public IReadOnlyList<ClipboardHistoryEntry> GetEntries()
    {
        lock (_lock)
        {
            if (!_enabled) return Array.Empty<ClipboardHistoryEntry>();
            if (PruneLocked()) SaveLocked();
            return _entries.ToList();
        }
    }

    public void AddIfEnabled(string text, string direction, string peerDeviceId, bool isSensitive = false, string? htmlText = null)
    {
        if (isSensitive || string.IsNullOrEmpty(text)) return;
        lock (_lock)
        {
            if (!_enabled) return;
            var now = _utcNow();
            _entries.RemoveAll(e => string.Equals(e.Text, text, StringComparison.Ordinal));
            var (kind, value) = DetectContextAction(text);
            _entries.Insert(0, new ClipboardHistoryEntry(
                Guid.NewGuid().ToString("N"),
                text,
                direction,
                peerDeviceId,
                now,
                htmlText,
                kind,
                value));
            PruneLocked();
            SaveLocked();
        }
    }

    public bool Delete(string id)
    {
        lock (_lock)
        {
            if (!_enabled) return false;
            var removed = _entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.Ordinal)) > 0;
            if (removed) SaveLocked();
            return removed;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            TryDeleteFile();
        }
    }

    public static (string? Kind, string? Value) DetectContextAction(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2048) return (null, null);
        var url = UrlRegex.Match(text);
        if (url.Success && Uri.TryCreate(url.Value, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return ("url", uri.ToString());
        }
        var email = EmailRegex.Match(text);
        if (email.Success) return ("email", email.Value);
        var phone = PhoneRegex.Match(text);
        if (phone.Success)
        {
            var digits = new string(phone.Value.Where(char.IsDigit).ToArray());
            if (digits.Length is >= 7 and <= 15) return ("phone", phone.Value.Trim());
        }
        return (null, null);
    }

    private bool PruneLocked()
    {
        var cutoff = _utcNow() - Retention;
        var before = _entries.Count;
        _entries.RemoveAll(e => e.CreatedAtUtc < cutoff);
        if (_entries.Count > MaxEntries)
        {
            _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
        }
        var totalBytes = _entries.Sum(e => Encoding.UTF8.GetByteCount(e.Text) + (e.HtmlText is null ? 0 : Encoding.UTF8.GetByteCount(e.HtmlText)));
        while (totalBytes > MaxTotalBytes && _entries.Count > 0)
        {
            var last = _entries[^1];
            totalBytes -= Encoding.UTF8.GetByteCount(last.Text) + (last.HtmlText is null ? 0 : Encoding.UTF8.GetByteCount(last.HtmlText));
            _entries.RemoveAt(_entries.Count - 1);
        }
        return _entries.Count != before;
    }

    private void LoadLocked()
    {
        if (!File.Exists(_filePath))
        {
            _entries = [];
            return;
        }
        try
        {
            var encrypted = File.ReadAllBytes(_filePath);
            var plain = ProtectedData.Unprotect(encrypted, DpapiEntropy, DataProtectionScope.CurrentUser);
            _entries = JsonSerializer.Deserialize<List<ClipboardHistoryEntry>>(plain, ProtocolJson.Options) ?? [];
        }
        catch
        {
            _entries = [];
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath)!;
            Directory.CreateDirectory(dir);
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(_entries, ProtocolJson.Options);
            var protectedBytes = ProtectedData.Protect(jsonBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
            var tmp = Path.Combine(dir, $"clipboard-history.{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(tmp, protectedBytes);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch { }
    }

    private void TryDeleteFile()
    {
        try { if (File.Exists(_filePath)) File.Delete(_filePath); }
        catch { }
    }
}
