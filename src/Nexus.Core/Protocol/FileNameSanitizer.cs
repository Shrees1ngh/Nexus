namespace Nexus.Core.Protocol;

/// <summary>
/// Strictly sanitizes untrusted remote filenames into a safe single-segment basename
/// and resolves non-overwriting destination file paths.
/// </summary>
public static class FileNameSanitizer
{
    public const int MaxFileNameLength = 200;
    private static readonly HashSet<char> InvalidChars =
    [
        '<', '>', ':', '"', '/', '\\', '|', '?', '*'
    ];

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static bool HasTraversalOrPathSeparator(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (raw.Contains('/') || raw.Contains('\\')) return true;
        var trimmed = raw.Trim();
        return trimmed == "." || trimmed == ".." || trimmed.Contains("..");
    }

    public static string Sanitize(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "received_file";
        }

        // Take only the last path segment if a malicious sender included separators
        var lastSep = rawName.LastIndexOfAny(['/', '\\']);
        var baseName = lastSep >= 0 ? rawName[(lastSep + 1)..] : rawName;
        baseName = baseName.Trim();

        if (baseName is "." or ".." or "")
        {
            return "received_file";
        }

        var sb = new System.Text.StringBuilder(Math.Min(baseName.Length, MaxFileNameLength));
        foreach (var ch in baseName)
        {
            if (char.IsControl(ch) || InvalidChars.Contains(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var sanitized = sb.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or ".." || sanitized.Contains(".."))
        {
            return "received_file";
        }

        var stem = Path.GetFileNameWithoutExtension(sanitized);
        var ext = Path.GetExtension(sanitized);
        if (WindowsReservedNames.Contains(stem))
        {
            sanitized = "_" + sanitized;
        }

        if (sanitized.Length > MaxFileNameLength)
        {
            var safeExt = ext.Length <= 32 ? ext : string.Empty;
            var maxStem = Math.Max(1, MaxFileNameLength - safeExt.Length);
            sanitized = stem[..Math.Min(stem.Length, maxStem)] + safeExt;
        }

        return sanitized;
    }

    public static string ResolveUniquePath(string directory, string sanitizedFileName)
    {
        var safeName = Sanitize(sanitizedFileName);
        var fullDir = Path.GetFullPath(directory);
        var candidate = Path.GetFullPath(Path.Combine(fullDir, safeName));
        if (!candidate.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Resolved path escapes destination directory.");
        }
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        for (var i = 1; i <= 10_000; i++)
        {
            var numbered = $"{stem} ({i}){ext}";
            var next = Path.GetFullPath(Path.Combine(fullDir, numbered));
            if (!File.Exists(next))
            {
                return next;
            }
        }
        return Path.Combine(fullDir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }
}
