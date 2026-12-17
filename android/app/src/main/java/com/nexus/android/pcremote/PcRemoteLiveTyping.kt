package com.nexus.android.pcremote

import com.nexus.android.protocol.PcRemoteProtocolBounds

data class LiveTextDelta(
    val backspaceCount: Int,
    val appendText: String
) {
    val isEmpty: Boolean
        get() = backspaceCount == 0 && appendText.isEmpty()
}

object PcRemoteLiveTyping {
    const val MAX_BATCH_TEXT_CHARS = 4096

    /**
     * Computes the minimal backspace count (in Unicode code points) followed by
     * replacement/appended text needed to transform [previous] into [next].
     */
    fun computeDelta(previous: String, next: String): LiveTextDelta {
        if (previous == next) return LiveTextDelta(backspaceCount = 0, appendText = "")

        val minLen = minOf(previous.length, next.length)
        var prefixLen = 0
        while (prefixLen < minLen && previous[prefixLen] == next[prefixLen]) {
            prefixLen++
        }

        // Never split a UTF-16 surrogate pair across the common-prefix boundary.
        if (prefixLen > 0 && previous[prefixLen - 1].isHighSurrogate()) {
            val prevSplitsPair = prefixLen < previous.length && previous[prefixLen].isLowSurrogate()
            val nextSplitsPair = prefixLen < next.length && next[prefixLen].isLowSurrogate()
            if (prevSplitsPair || nextSplitsPair) {
                prefixLen--
            }
        }

        val backspaceCount = if (prefixLen < previous.length) {
            Character.codePointCount(previous, prefixLen, previous.length)
        } else {
            0
        }
        val appendText = if (prefixLen < next.length) {
            next.substring(prefixLen)
        } else {
            ""
        }
        return LiveTextDelta(backspaceCount = backspaceCount, appendText = appendText)
    }

    /**
     * Splits [text] into protocol-bounded chunks (default <= 256 UTF-16 chars)
     * without splitting surrogate pairs across chunk boundaries.
     */
    fun chunkTextSafely(
        text: String,
        maxChunkLength: Int = PcRemoteProtocolBounds.MAX_TEXT_LENGTH,
        maxTotalLength: Int = MAX_BATCH_TEXT_CHARS
    ): List<String> {
        if (text.isEmpty() || maxChunkLength <= 0 || maxTotalLength <= 0) return emptyList()

        val totalLimit = minOf(text.length, maxTotalLength)
        var safeLimit = totalLimit
        if (safeLimit < text.length && safeLimit > 0 &&
            text[safeLimit - 1].isHighSurrogate() && text[safeLimit].isLowSurrogate()
        ) {
            safeLimit--
        }
        if (safeLimit <= 0) return emptyList()

        val chunks = mutableListOf<String>()
        var start = 0
        while (start < safeLimit) {
            var end = minOf(start + maxChunkLength, safeLimit)
            if (end < safeLimit && end > start + 1 &&
                text[end - 1].isHighSurrogate() && text[end].isLowSurrogate()
            ) {
                end--
            }
            chunks.add(text.substring(start, end))
            start = end
        }
        return chunks
    }

    fun dropLastCodePoint(text: String): String {
        if (text.isEmpty()) return text
        val lastIdx = text.offsetByCodePoints(text.length, -1)
        return text.substring(0, lastIdx)
    }
}
