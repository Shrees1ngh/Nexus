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

    public const int MaxRelativePathLength = 512;
    public const int MaxRelativePathDepth = 16;

    /// <summary>
    /// Validates and normalizes a relative path (using '/' separators) for folder transfers.
    /// Rejects drive letters, UNC paths, leading/trailing separators, empty segments, '.' / '..',
    /// control characters, and excessive depth/length.
    /// </summary>
    public static bool TrySanitizeRelativePath(string? rawRelativePath, out string? sanitizedRelativePath)
    {
        sanitizedRelativePath = null;
        if (string.IsNullOrWhiteSpace(rawRelativePath) || rawRelativePath.Length > MaxRelativePathLength)
        {
            return false;
        }

        if (rawRelativePath.StartsWith('/') || rawRelativePath.StartsWith('\\') ||
            rawRelativePath.EndsWith('/') || rawRelativePath.EndsWith('\\'))
        {
            return false;
        }

        if (rawRelativePath.Contains(':'))
        {
            return false;
        }

        foreach (var ch in rawRelativePath)
        {
            if (char.IsControl(ch)) return false;
        }

        var parts = rawRelativePath.Split(['/', '\\']);
        if (parts.Length == 0 || parts.Length > MaxRelativePathDepth)
        {
            return false;
        }

        var sanitizedParts = new string[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            var seg = parts[i].Trim();
            if (string.IsNullOrEmpty(seg) || seg is "." or ".." || seg.Contains(".."))
            {
                return false;
            }
            sanitizedParts[i] = Sanitize(seg);
        }

        sanitizedRelativePath = string.Join('/', sanitizedParts);
        return sanitizedRelativePath.Length <= MaxRelativePathLength;
    }

    public static string EnsureSubdirectorySafe(string rootDirectory, string? relativeDirectory)
    {
        var fullRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(relativeDirectory))
        {
            Directory.CreateDirectory(fullRoot);
            return fullRoot;
        }

        if (!TrySanitizeRelativePath(relativeDirectory, out var safeRel) || safeRel is null)
        {
            throw new InvalidOperationException("Invalid relative directory path.");
        }

        var current = fullRoot;
        foreach (var segment in safeRel.Split('/'))
        {
            current = Path.Combine(current, segment);
            var fullCurrent = Path.GetFullPath(current);
            if (!fullCurrent.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Resolved directory escapes destination root.");
            }
            if (Directory.Exists(fullCurrent))
            {
                var attrs = File.GetAttributes(fullCurrent);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("Destination subdirectory is a symbolic link or reparse point.");
                }
            }
            else
            {
                Directory.CreateDirectory(fullCurrent);
            }
        }
        return current;
    }

    public static string ResolveDestinationPath(
        string rootDirectory,
        string? relativePath,
        string sanitizedFileName,
        FileCollisionPolicy policy,
        out bool shouldSkip)
    {
        shouldSkip = false;
        string? parentRel = null;
        var leafName = sanitizedFileName;

        if (!string.IsNullOrWhiteSpace(relativePath))
        {
            if (!TrySanitizeRelativePath(relativePath, out var safeRel) || safeRel is null)
            {
                throw new InvalidOperationException("Invalid relative path.");
            }
            var slash = safeRel.LastIndexOf('/');
            if (slash >= 0)
            {
                parentRel = safeRel[..slash];
                leafName = safeRel[(slash + 1)..];
            }
            else
            {
                leafName = safeRel;
            }
        }

        var targetDir = EnsureSubdirectorySafe(rootDirectory, parentRel);
        var fullDir = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var safeLeaf = Sanitize(leafName);
        var candidate = Path.GetFullPath(Path.Combine(fullDir, safeLeaf));
        if (!candidate.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Resolved path escapes destination directory.");
        }

        if (!File.Exists(candidate))
        {
            return candidate;
        }

        switch (policy)
        {
            case FileCollisionPolicy.Skip:
                shouldSkip = true;
                return candidate;
            case FileCollisionPolicy.Replace:
                return candidate;
            default:
                return ResolveUniquePath(fullDir, safeLeaf);
        }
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
