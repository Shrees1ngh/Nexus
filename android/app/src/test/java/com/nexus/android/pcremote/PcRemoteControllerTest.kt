package com.nexus.android.pcremote

import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PcRemoteActions
import com.nexus.android.protocol.PcRemoteCommandPayload
import com.nexus.android.protocol.PcRemotePeer
import com.nexus.android.protocol.PcRemoteStatusPayload
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.ui.screens.PcRemoteMode
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PcRemoteControllerTest {
    @Test
    fun `session start updates permission state and disconnect clears it`() {
        var peer: PcRemotePeer? = PcRemotePeer("pc-1", 10L, true)
        val sent = mutableListOf<ProtocolEnvelope>()
        val ctrl = PcRemoteController(
            activePeer = { peer },
            sendSerializedEnvelope = { _, json ->
                sent.add(ProtocolJson.json.decodeFromString(json))
                true
            }
        )

        ctrl.onSessionChanged(peer)
        assertTrue(ctrl.uiState.value.isConnected)
        assertTrue(sent.any { it.type == MessageTypes.PC_REMOTE_REQUEST })

        val status = ProtocolJson.json.encodeToJsonElement(
            PcRemoteStatusPayload(1L, "2026-12-17T00:00:00Z", enabledForDevice = true, reason = "user_enabled")
        )
        ctrl.handleIncomingControlMessage(peer!!, MessageTypes.PC_REMOTE_STATUS, status)
        assertTrue(ctrl.uiState.value.isEnabledOnPc)

        assertTrue(ctrl.lockWorkstationConfirmed())
        val lockEnv = sent.last()
        val lockCmd = ProtocolJson.json.decodeFromJsonElement<PcRemoteCommandPayload>(lockEnv.payload!!)
        assertEquals(PcRemoteActions.LOCK_PC, lockCmd.action)
        assertTrue(lockCmd.confirmed)

        peer = null
        ctrl.onSessionChanged(null)
        assertFalse(ctrl.uiState.value.isConnected)
        assertFalse(ctrl.uiState.value.isEnabledOnPc)
    }

    @Test
    fun `live typing computeDelta handles typing backspace autocorrect and surrogate pairs`() {
        assertEquals(LiveTextDelta(0, "h"), PcRemoteLiveTyping.computeDelta("", "h"))
        assertEquals(LiveTextDelta(0, "ello"), PcRemoteLiveTyping.computeDelta("h", "hello"))
        assertEquals(LiveTextDelta(1, ""), PcRemoteLiveTyping.computeDelta("hello", "hell"))
        assertEquals(LiveTextDelta(2, "he"), PcRemoteLiveTyping.computeDelta("teh", "the"))
        assertEquals(LiveTextDelta(1, "lo"), PcRemoteLiveTyping.computeDelta("helo", "hello"))
        assertTrue(PcRemoteLiveTyping.computeDelta("same", "same").isEmpty)

        // Emoji surrogate pair (length 2 in UTF-16) must delete as 1 code point, never 2.
        assertEquals(LiveTextDelta(1, ""), PcRemoteLiveTyping.computeDelta("hi😀", "hi"))
        // Swapping emojis that share high surrogate \uD83D must not split the surrogate pair.
        assertEquals(LiveTextDelta(1, "😁"), PcRemoteLiveTyping.computeDelta("😀", "😁"))
        assertEquals("hi", PcRemoteLiveTyping.dropLastCodePoint("hi😀"))
        assertEquals("h", PcRemoteLiveTyping.dropLastCodePoint("hi"))
    }

    @Test
    fun `typeText and chunkTextSafely split long strings without breaking surrogate pairs`() {
        val peer = PcRemotePeer("pc-1", 10L, true)
        val sent = mutableListOf<ProtocolEnvelope>()
        val ctrl = PcRemoteController(
            activePeer = { peer },
            sendSerializedEnvelope = { _, json ->
                sent.add(ProtocolJson.json.decodeFromString(json))
                true
            }
        )

        // Place an emoji at UTF-16 indices 255..256 so naive split at 256 would break it.
        val boundaryText = "a".repeat(255) + "😀" + "b".repeat(10)
        val chunks = PcRemoteLiveTyping.chunkTextSafely(boundaryText)
        assertEquals(2, chunks.size)
        assertEquals(255, chunks[0].length)
        assertFalse(chunks[0].last().isHighSurrogate())
        assertTrue(chunks[1].startsWith("😀"))
        assertEquals(boundaryText, chunks.joinToString(""))

        assertFalse(ctrl.typeText(""))
        assertTrue(ctrl.typeText(boundaryText))
        val cmds = sent.map { ProtocolJson.json.decodeFromJsonElement<PcRemoteCommandPayload>(it.payload!!) }
        assertEquals(2, cmds.size)
        assertEquals(PcRemoteActions.TYPE_TEXT, cmds[0].action)
        assertEquals(chunks[0], cmds[0].text)
        assertEquals(chunks[1], cmds[1].text)
    }

    @Test
    fun `pc remote mode route mapping preserves distinct titles and falls back safely`() {
        assertEquals(PcRemoteMode.ALL, PcRemoteMode.fromRouteArg(null))
        assertEquals(PcRemoteMode.ALL, PcRemoteMode.fromRouteArg("unknown"))
        assertEquals(PcRemoteMode.ALL, PcRemoteMode.fromRouteArg("all"))
        assertEquals(PcRemoteMode.KEYBOARD, PcRemoteMode.fromRouteArg("keyboard"))
        assertEquals(PcRemoteMode.TRACKPAD, PcRemoteMode.fromRouteArg("trackpad"))
        assertEquals(PcRemoteMode.PRESENTATION, PcRemoteMode.fromRouteArg("presentation"))
        assertEquals(PcRemoteMode.MEDIA, PcRemoteMode.fromRouteArg("media"))
        assertEquals(PcRemoteMode.LOCK, PcRemoteMode.fromRouteArg("lock"))
    }
}
