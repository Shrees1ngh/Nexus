package com.nexus.android.ui.state

/**
 * Sanitizes and bounds diagnostic log entries so pairing secrets, signatures,
 * or private-key-like blobs are never retained or exported in diagnostics.
 */
object DiagnosticLogSanitizer {
    const val MAX_LOG_ENTRIES = 200
    private const val MAX_ENTRY_LENGTH = 280

    private val sensitiveFieldRegex = Regex(
        """(?i)"?(secret|signatureBase64|privateKey|hmac|token)"?\s*[:=]\s*"?[A-Za-z0-9+/=_-]{8,}"?"""
    )
    private val longTokenRegex = Regex("""[A-Za-z0-9+/=_-]{44,}""")

    fun sanitize(raw: String): String {
        val singleLine = raw.replace('\r', ' ').replace('\n', ' ').trim()
        val redactedFields = sensitiveFieldRegex.replace(singleLine) { match ->
            val key = match.groupValues.getOrNull(1).orEmpty().ifBlank { "secret" }
            "$key=[REDACTED]"
        }
        val redactedTokens = longTokenRegex.replace(redactedFields) { m ->
            val v = m.value
            if (v.startsWith("wss://", ignoreCase = true) || v.startsWith("sha256", ignoreCase = true)) {
                v
            } else {
                "${v.take(8)}...[REDACTED]"
            }
        }
        return if (redactedTokens.length > MAX_ENTRY_LENGTH) {
            redactedTokens.take(MAX_ENTRY_LENGTH - 3) + "..."
        } else {
            redactedTokens
        }
    }

    fun appendBounded(current: List<String>, newEntry: String): List<String> {
        val clean = sanitize(newEntry)
        if (clean.isEmpty()) return current
        return (listOf(clean) + current).take(MAX_LOG_ENTRIES)
    }
}
