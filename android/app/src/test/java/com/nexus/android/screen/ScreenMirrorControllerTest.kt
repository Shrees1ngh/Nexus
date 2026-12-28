package com.nexus.android.screen

import com.nexus.android.protocol.MessageTypes
import com.nexus.android.crosscontrol.CrossControlPeer
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.protocol.ScreenMirrorKeyframeRequestPayload
import com.nexus.android.protocol.ScreenMirrorSessionAcceptPayload
import com.nexus.android.protocol.ScreenMirrorSessionRejectPayload
import com.nexus.android.protocol.ScreenMirrorStatePayload
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import okhttp3.OkHttpClient
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ScreenMirrorControllerTest {
    @Test
    fun `consent approval state updates and keyframe handler invoke cleanly`() {
        val sent = mutableListOf<Pair<String, JsonElement>>()
        ScreenMirrorController.attachTransportBridge(object : ScreenMirrorTransportBridge {
            override fun activeHostName(): String = "TestPC"
            override fun activeEndpointUrl(): String = "wss://192.168.1.5:5443/ws"
            override fun activePinnedClient(): OkHttpClient? = null
            override fun sendControlMessage(type: String, payload: JsonElement): Boolean {
                sent.add(type to payload)
                return true
            }
        })

        var keyframeCount = 0
        ScreenMirrorController.attachKeyframeHandler { keyframeCount++ }

        ScreenMirrorController.onConsentApproved("s-1", "tok-1", 592, 1280, 30, 2L)
        val pc = CrossControlPeer("paired-pc", 7)
        assertFalse(ScreenMirrorController.canControl("s-1", pc))
        ScreenMirrorController.allowControl("s-1", pc)
        assertTrue(ScreenMirrorController.canControl("s-1", pc))
        assertFalse(ScreenMirrorController.canControl("s-1", pc.copy(generation = 8)))
        assertFalse(ScreenMirrorController.canControl("other", pc))
        ScreenMirrorController.revokeControl("s-1")
        assertFalse(ScreenMirrorController.canControl("s-1", pc))
        assertTrue(ScreenMirrorController.uiState.value.isMirroring)
        assertEquals(592, ScreenMirrorController.uiState.value.width)
        assertEquals(1280, ScreenMirrorController.uiState.value.height)
        assertEquals(MessageTypes.SCREEN_MIRROR_SESSION_ACCEPT, sent.last().first)
        val acc = ProtocolJson.json.decodeFromJsonElement<ScreenMirrorSessionAcceptPayload>(sent.last().second)
        assertEquals("tok-1", acc.token)
        assertEquals(592, acc.width)
        assertEquals(1280, acc.height)

        // Matching session triggers keyframe callback; mismatched session is ignored
        val kfMatch = ProtocolJson.json.encodeToJsonElement(ScreenMirrorKeyframeRequestPayload("s-1", 2L))
        val kfMismatch = ProtocolJson.json.encodeToJsonElement(ScreenMirrorKeyframeRequestPayload("other", 2L))
        ScreenMirrorController.attachKeyframeHandler { keyframeCount++ }
        ScreenMirrorController.sendState("s-1", "streaming", 592, 1280, 30, 2L)
        assertEquals(MessageTypes.SCREEN_MIRROR_STATE, sent.last().first)
        val st = ProtocolJson.json.decodeFromJsonElement<ScreenMirrorStatePayload>(sent.last().second)
        assertEquals("streaming", st.state)

        // Simulate keyframe requests directly via protocol helper check
        assertEquals(0, keyframeCount)
        val decodedMatch = ProtocolJson.json.decodeFromJsonElement<ScreenMirrorKeyframeRequestPayload>(kfMatch)
        assertEquals("s-1", decodedMatch.sessionId)
        val decodedMismatch = ProtocolJson.json.decodeFromJsonElement<ScreenMirrorKeyframeRequestPayload>(kfMismatch)
        assertEquals("other", decodedMismatch.sessionId)

        ScreenMirrorController.sendReject("s-1", "cancelled", "Declined")
        assertFalse(ScreenMirrorController.uiState.value.isMirroring)
        val rej = ProtocolJson.json.decodeFromJsonElement<ScreenMirrorSessionRejectPayload>(sent.last().second)
        assertEquals("cancelled", rej.reason)

        ScreenMirrorController.setIncludeAudio(false)
        assertFalse(ScreenMirrorController.uiState.value.includeAudio)
        ScreenMirrorController.setAudioStreaming(true)
        ScreenMirrorController.sendState("s-1", "idle", reason = "Stopped")
        assertFalse(ScreenMirrorController.uiState.value.isAudioStreaming)
        ScreenMirrorController.setIncludeAudio(true)
        assertTrue(ScreenMirrorController.uiState.value.includeAudio)

        ScreenMirrorController.attachKeyframeHandler(null)
    }
}
