package com.nexus.android.protocol

/**
 * Strictly sanitizes untrusted remote filenames into a single safe basename,
 * stripping directory traversal segments, control characters, and reserved characters.
 */
object FileNameSanitizer {
    const val MAX_FILE_NAME_LENGTH = 200
    private val INVALID_CHARS = setOf('<', '>', ':', '"', '/', '\\', '|', '?', '*')
    private val RESERVED_STEMS = setOf(
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    )

    fun sanitize(rawName: String?): String {
        if (rawName.isNullOrBlank()) return "received_file"
        val lastSep = rawName.lastIndexOfAny(charArrayOf('/', '\\'))
        val baseName = (if (lastSep >= 0) rawName.substring(lastSep + 1) else rawName).trim()
        if (baseName == "." || baseName == ".." || baseName.isEmpty()) return "received_file"

        val sb = StringBuilder(minOf(baseName.length, MAX_FILE_NAME_LENGTH))
        for (ch in baseName) {
            if (ch.isISOControl() || ch in INVALID_CHARS) {
                sb.append('_')
            } else {
                sb.append(ch)
            }
        }
        var sanitized = sb.toString().trim().trimEnd('.')
        if (sanitized.isBlank() || sanitized == "." || sanitized == ".." || sanitized.contains("..")) {
            return "received_file"
        }

        val dotIdx = sanitized.lastIndexOf('.')
        val stem = if (dotIdx > 0) sanitized.substring(0, dotIdx) else sanitized
        val ext = if (dotIdx > 0) sanitized.substring(dotIdx) else ""
        if (stem.uppercase() in RESERVED_STEMS) {
            sanitized = "_$sanitized"
        }

        if (sanitized.length > MAX_FILE_NAME_LENGTH) {
            val safeExt = if (ext.length <= 32) ext else ""
            val maxStem = maxOf(1, MAX_FILE_NAME_LENGTH - safeExt.length)
            sanitized = stem.take(maxStem) + safeExt
        }
        return sanitized
    }
}
