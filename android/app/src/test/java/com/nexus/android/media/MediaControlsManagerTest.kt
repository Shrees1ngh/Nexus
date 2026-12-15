package com.nexus.android.media

import com.nexus.android.notifications.NexusNotificationListenerService
import com.nexus.android.protocol.MediaArtworkMimeTypes
import com.nexus.android.protocol.MediaArtworkPayload
import com.nexus.android.protocol.MediaCommandAckPayload
import com.nexus.android.protocol.MediaCommandAckStatuses
import com.nexus.android.protocol.MediaCommandPayload
import com.nexus.android.protocol.MediaCommands
import com.nexus.android.protocol.MediaControlsProtocolTest
import com.nexus.android.protocol.MediaControlsProtocolValidator
import com.nexus.android.protocol.MediaPlaybackStates
import com.nexus.android.protocol.MediaRequestPayload
import com.nexus.android.protocol.MediaRequestReasons
import com.nexus.android.protocol.MediaSharingStatuses
import com.nexus.android.protocol.MediaStatePayload
import com.nexus.android.protocol.MediaStatusPayload
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.Base64
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

class MediaControlsManagerTest {

    private class FakeMediaOsGateway : MediaSessionOsGateway {
        var permissionGranted = true
        var listenerBound = true
        var observing = false
        var startObservingCalls = 0
        var stopObservingCalls = 0
        var rebindCalls = 0
        var sessions: List<OsMediaSessionSnapshot> = emptyList()
        var lastDispatched: Triple<Any, String, Pair<Long?, Long?>>? = null
        var nextDispatchResult: ((Any, String, Long?, Long?) -> MediaCommandExecutionResult)? = null
        private var updateCallback: (() -> Unit)? = null

        override fun isPermissionGranted(): Boolean = permissionGranted
        override fun isListenerBound(): Boolean = listenerBound
        override fun requestRebind() { rebindCalls++ }

        override fun startObserving(onSessionsUpdated: () -> Unit): Boolean {
            if (!permissionGranted || !listenerBound) return false
            if (observing) return true
            observing = true
            startObservingCalls++
            updateCallback = onSessionsUpdated
            return true
        }

        override fun stopObserving() {
            if (observing) stopObservingCalls++
            observing = false
            updateCallback = null
        }

        override fun readActiveSessions(includeMetadataAndArtwork: Boolean): List<OsMediaSessionSnapshot> {
            return sessions.map { s ->
                if (includeMetadataAndArtwork) s
                else s.copy(title = null, artist = null, album = null, artwork = null)
            }
        }

        override fun dispatchCommand(
            nativeId: Any,
            command: String,
            positionMs: Long?,
            deltaMs: Long?
        ): MediaCommandExecutionResult {
            lastDispatched = Triple(nativeId, command, positionMs to deltaMs)
            return nextDispatchResult?.invoke(nativeId, command, positionMs, deltaMs)
                ?: MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED)
        }

        fun fireOsChange() {
            updateCallback?.invoke()
        }
    }

    private fun makeArtwork(byteFill: Int): EncodedArtworkData {
        val png = MediaControlsProtocolTest.createSolidPngBytes(24, 24)
        // Produce distinct valid PNG sizes/pixels cleanly by adjusting width 24..31 based on byteFill.
        val dim = 24 + (byteFill % 8)
        val bytes = MediaControlsProtocolTest.createSolidPngBytes(dim, dim)
        return EncodedArtworkData(
            artworkHash = MediaControlsProtocolValidator.computeEncodedArtworkSha256Hex(bytes),
            mimeType = MediaArtworkMimeTypes.PNG,
            width = dim,
            height = dim,
            encodedBytes = bytes,
            dataBase64 = Base64.getEncoder().encodeToString(bytes)
        )
    }

    private val cleanups = mutableListOf<() -> Unit>()

    @After
    fun tearDown() {
        cleanups.forEach { runCatching { it() } }
        cleanups.clear()
    }

    private fun awaitTrue(timeoutMs: Long = 2000L, predicate: () -> Boolean) {
        val deadline = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < deadline) {
            if (predicate()) return
            Thread.sleep(15)
        }
        assertTrue("Condition timed out after ${timeoutMs}ms", predicate())
    }

    @Test
    fun perHostOptInDefaultsToFalseAndOptInEnablesStateBeforeArtwork() {
        val gw = FakeMediaOsGateway()
        val art1 = makeArtwork(1)
        gw.sessions = listOf(
            OsMediaSessionSnapshot(
                nativeId = "tok-spotify",
                packageName = "com.spotify.music",
                appName = "Spotify",
                playbackState = MediaPlaybackStates.PLAYING,
                title = "Song A",
                artist = "Artist A",
                album = "Album A",
                positionMs = 10_000L,
                durationMs = 120_000L,
                playbackSpeed = 1.0,
                positionUpdatedAtUtc = "2026-12-12T10:00:00.000Z",
                supportedCommands = listOf(MediaCommands.PLAY, MediaCommands.PAUSE, MediaCommands.TOGGLE_PLAY_PAUSE, MediaCommands.NEXT),
                artwork = art1
            )
        )
        val enabledMap = mutableMapOf<String, Boolean>()

        val peer = MediaPeer("pc-1", 1L, supported = true)
        var currentPeer: MediaPeer? = peer
        // Re-wire via dedicated manager so activePeer reflects test peer
        val sentEnvs = CopyOnWriteArrayList<ProtocolEnvelope>()
        val exec = Executors.newSingleThreadScheduledExecutor()
        val isolated = MediaControlsManager(
            gateway = gw,
            activePeer = { currentPeer },
            sendSerializedEnvelope = { _, raw ->
                sentEnvs.add(ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw))
                true
            },
            isSharingEnabledForHost = { enabledMap[it] == true },
            isSharingPausedProvider = { false },
            isHideMetadataProvider = { false },
            scheduler = exec
        )
        cleanups.add { isolated.shutdown(); exec.shutdownNow() }

        isolated.onSessionChanged(peer)
        exec.submit {}.get(3, TimeUnit.SECONDS)

        assertEquals(0, gw.startObservingCalls)
        assertFalse(gw.observing)
        assertTrue(sentEnvs.any { it.type == MessageTypes.MEDIA_STATUS })
        val disabledStatus = ProtocolJson.json.decodeFromJsonElement(MediaStatusPayload.serializer(), sentEnvs.last { it.type == MessageTypes.MEDIA_STATUS }.payload!!)
        assertEquals(MediaSharingStatuses.DISABLED, disabledStatus.sharingStatus)
        assertFalse(sentEnvs.any { it.type == MessageTypes.MEDIA_STATE })

        // User opts in for pc-1 -> emits enabled status, media.state BEFORE media.artwork
        sentEnvs.clear()
        enabledMap["pc-1"] = true
        isolated.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)

        assertEquals(1, gw.startObservingCalls)
        val stateIdx = sentEnvs.indexOfFirst { it.type == MessageTypes.MEDIA_STATE }
        val artIdx = sentEnvs.indexOfFirst { it.type == MessageTypes.MEDIA_ARTWORK }
        assertTrue("Expected state & artwork messages sent", stateIdx >= 0 && artIdx > stateIdx)

        val artPayload = ProtocolJson.json.decodeFromJsonElement(MediaArtworkPayload.serializer(), sentEnvs[artIdx].payload!!)
        assertEquals(art1.artworkHash, artPayload.artworkHash)
        assertEquals("ms-1", artPayload.sessionKey)

        // Turning opt-in off stops observation and sends disabled
        sentEnvs.clear()
        enabledMap["pc-1"] = false
        isolated.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertFalse(gw.observing)
        val offStatus = ProtocolJson.json.decodeFromJsonElement(MediaStatusPayload.serializer(), sentEnvs.last { it.type == MessageTypes.MEDIA_STATUS }.payload!!)
        assertEquals(MediaSharingStatuses.DISABLED, offStatus.sharingStatus)
    }

    @Test
    fun observerAttachRaceDuplicateProtectionAndShutdownStopCallbacks() {
        val calls = AtomicInteger(0)
        val lastBound = CopyOnWriteArrayList<Boolean>()
        val obs = NexusNotificationListenerService.MediaListenerObserver { bound ->
            calls.incrementAndGet()
            lastBound.add(bound)
        }
        NexusNotificationListenerService.attachMediaObserver(null)
        NexusNotificationListenerService.attachMediaObserver(obs)
        // Second identical attach must NOT duplicate notification
        NexusNotificationListenerService.attachMediaObserver(obs)
        assertEquals(1, calls.get())
        assertEquals(listOf(false), lastBound)
        NexusNotificationListenerService.attachMediaObserver(null)

        val gw = FakeMediaOsGateway()
        val enabledMap = mutableMapOf("pc-1" to true)
        val sent = CopyOnWriteArrayList<ProtocolEnvelope>()
        val exec = Executors.newSingleThreadScheduledExecutor()
        val peer = MediaPeer("pc-1", 10L, supported = true)
        var active: MediaPeer? = peer
        var detachInvoked = false
        val mgr = MediaControlsManager(
            gateway = gw,
            activePeer = { active },
            sendSerializedEnvelope = { _, raw ->
                sent.add(ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw))
                true
            },
            isSharingEnabledForHost = { enabledMap[it] == true },
            isSharingPausedProvider = { false },
            isHideMetadataProvider = { false },
            onDetachListenerObserver = { detachInvoked = true },
            scheduler = exec
        )
        cleanups.add { mgr.shutdown(); exec.shutdownNow() }

        mgr.onSessionChanged(peer)
        exec.submit {}.get(3, TimeUnit.SECONDS)
        // Repeated connected callbacks must stay idempotent without double startObserving calls
        mgr.onListenerStateChanged(true)
        mgr.onListenerStateChanged(true)
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertEquals(1, gw.startObservingCalls)

        // Revoke permission mid-session -> stops observation & emits permission_denied
        gw.permissionGranted = false
        gw.listenerBound = false
        mgr.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertFalse(gw.observing)
        val revokedStatus = ProtocolJson.json.decodeFromJsonElement(MediaStatusPayload.serializer(), sent.last { it.type == MessageTypes.MEDIA_STATUS }.payload!!)
        assertEquals(MediaSharingStatuses.PERMISSION_DENIED, revokedStatus.sharingStatus)

        // Restore permission -> resumes observation cleanly
        gw.permissionGranted = true
        gw.listenerBound = true
        mgr.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertTrue(gw.observing)

        // Shutdown detaches observer and blocks post-shutdown callbacks
        val countBeforeShutdown = sent.size
        mgr.shutdown()
        assertTrue(detachInvoked)
        assertFalse(gw.observing)
        mgr.onListenerStateChanged(true)
        gw.fireOsChange()
        Thread.sleep(60)
        assertEquals(countBeforeShutdown, sent.size)
    }

    @Test
    fun togglePlayPauseAndSeekCommandsRespectLiveActionSupport() {
        val gw = FakeMediaOsGateway()
        val exec = Executors.newSingleThreadScheduledExecutor()
        val sent = CopyOnWriteArrayList<ProtocolEnvelope>()
        val peer = MediaPeer("pc-1", 2L, supported = true)
        val mgr = MediaControlsManager(
            gateway = gw,
            activePeer = { peer },
            sendSerializedEnvelope = { _, raw ->
                sent.add(ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw))
                true
            },
            isSharingEnabledForHost = { true },
            isSharingPausedProvider = { false },
            isHideMetadataProvider = { false },
            scheduler = exec
        )
        cleanups.add { mgr.shutdown(); exec.shutdownNow() }

        gw.sessions = listOf(
            OsMediaSessionSnapshot(
                nativeId = "tok-1",
                packageName = "com.spotify.music",
                appName = "Spotify",
                playbackState = MediaPlaybackStates.PLAYING,
                title = "Playing",
                artist = "Artist",
                album = null,
                positionMs = 30_000L,
                durationMs = 180_000L,
                playbackSpeed = 1.0,
                positionUpdatedAtUtc = "2026-12-12T10:00:00.000Z",
                supportedCommands = listOf(MediaCommands.PAUSE, MediaCommands.TOGGLE_PLAY_PAUSE, MediaCommands.SEEK_TO, MediaCommands.SEEK_FORWARD, MediaCommands.SEEK_BACKWARD)
            )
        )
        mgr.onSessionChanged(peer)
        exec.submit {}.get(3, TimeUnit.SECONDS)

        gw.nextDispatchResult = { _, cmd, _, _ ->
            if (cmd == MediaCommands.STOP) MediaCommandExecutionResult(MediaCommandAckStatuses.UNSUPPORTED, "Stop unsupported")
            else MediaCommandExecutionResult(MediaCommandAckStatuses.EXECUTED)
        }

        // Send seek_forward(deltaMs=15000) and toggle_play_pause and stop(unsupported)
        mgr.handleIncomingControlMessage(
            peer, MessageTypes.MEDIA_COMMAND, "cmd-sf",
            ProtocolJson.json.encodeToJsonElement(MediaCommandPayload("ms-1", MediaCommands.SEEK_FORWARD, deltaMs = 15_000L))
        )
        mgr.handleIncomingControlMessage(
            peer, MessageTypes.MEDIA_COMMAND, "cmd-tp",
            ProtocolJson.json.encodeToJsonElement(MediaCommandPayload("ms-1", MediaCommands.TOGGLE_PLAY_PAUSE))
        )
        mgr.handleIncomingControlMessage(
            peer, MessageTypes.MEDIA_COMMAND, "cmd-stop",
            ProtocolJson.json.encodeToJsonElement(MediaCommandPayload("ms-1", MediaCommands.STOP))
        )
        mgr.handleIncomingControlMessage(
            peer, MessageTypes.MEDIA_COMMAND, "cmd-gone",
            ProtocolJson.json.encodeToJsonElement(MediaCommandPayload("ms-999", MediaCommands.PLAY))
        )
        exec.submit {}.get(3, TimeUnit.SECONDS)

        val acks = sent.filter { it.type == MessageTypes.MEDIA_COMMAND_ACK }
            .associate { it.replyTo!! to ProtocolJson.json.decodeFromJsonElement(MediaCommandAckPayload.serializer(), it.payload!!) }

        assertEquals(MediaCommandAckStatuses.EXECUTED, acks["cmd-sf"]!!.status)
        assertEquals(MediaCommandAckStatuses.EXECUTED, acks["cmd-tp"]!!.status)
        assertEquals(MediaCommandAckStatuses.UNSUPPORTED, acks["cmd-stop"]!!.status)
        assertEquals(MediaCommandAckStatuses.SESSION_NOT_FOUND, acks["cmd-gone"]!!.status)
    }

    @Test
    fun privacyRedactionRapidSkipsAndSessionDestructionNeverReuseKeys() {
        val gw = FakeMediaOsGateway()
        val art1 = makeArtwork(1)
        val art2 = makeArtwork(2)
        val art3 = makeArtwork(3)
        var hideMeta = false
        var paused = false
        val exec = Executors.newSingleThreadScheduledExecutor()
        val sent = CopyOnWriteArrayList<ProtocolEnvelope>()
        val peer = MediaPeer("pc-1", 3L, supported = true)
        val mgr = MediaControlsManager(
            gateway = gw,
            activePeer = { peer },
            sendSerializedEnvelope = { _, raw ->
                sent.add(ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw))
                true
            },
            isSharingEnabledForHost = { true },
            isSharingPausedProvider = { paused },
            isHideMetadataProvider = { hideMeta },
            scheduler = exec
        )
        cleanups.add { mgr.shutdown(); exec.shutdownNow() }

        gw.sessions = listOf(
            OsMediaSessionSnapshot("tok-A", "com.app.a", "AppA", MediaPlaybackStates.PLAYING, "Track 1", "Art 1", "Alb 1", 0, 10000, 1.0, "2026-12-12T10:00:00.000Z", listOf(MediaCommands.PAUSE), art1)
        )
        mgr.onSessionChanged(peer)
        exec.submit {}.get(3, TimeUnit.SECONDS)

        // Rapid track skips coalesce cleanly to latest H3
        gw.sessions = listOf(gw.sessions[0].copy(title = "Track 2", artwork = art2))
        gw.fireOsChange()
        gw.sessions = listOf(gw.sessions[0].copy(title = "Track 3", artwork = art3))
        gw.fireOsChange()
        awaitTrue {
            sent.any {
                it.type == MessageTypes.MEDIA_ARTWORK &&
                    ProtocolJson.json.decodeFromJsonElement(MediaArtworkPayload.serializer(), it.payload!!).artworkHash == art3.artworkHash
            }
        }

        // Enable Hide Metadata -> clears metadata & stops artwork emission while keeping session control
        sent.clear()
        hideMeta = true
        mgr.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)
        val hiddenState = ProtocolJson.json.decodeFromJsonElement(MediaStatePayload.serializer(), sent.last { it.type == MessageTypes.MEDIA_STATE }.payload!!)
        assertNull(hiddenState.sessions!![0].title)
        assertNull(hiddenState.sessions!![0].artworkHash)
        assertFalse(sent.any { it.type == MessageTypes.MEDIA_ARTWORK })

        // Disable Hide Metadata -> re-transmits live metadata & artwork cleanly
        sent.clear()
        hideMeta = false
        mgr.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)
        val unhiddenState = ProtocolJson.json.decodeFromJsonElement(MediaStatePayload.serializer(), sent.last { it.type == MessageTypes.MEDIA_STATE }.payload!!)
        assertEquals("Track 3", unhiddenState.sessions!![0].title)
        assertEquals(art3.artworkHash, unhiddenState.sessions!![0].artworkHash)
        assertTrue(sent.any { it.type == MessageTypes.MEDIA_ARTWORK })

        // Sharing pause stops observation cleanly; destroying tok-A and creating tok-B allocates ms-2 (never ms-1)
        sent.clear()
        paused = true
        mgr.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)
        val pausedStatus = ProtocolJson.json.decodeFromJsonElement(MediaStatusPayload.serializer(), sent.last { it.type == MessageTypes.MEDIA_STATUS }.payload!!)
        assertEquals(MediaSharingStatuses.SHARING_PAUSED, pausedStatus.sharingStatus)
        assertFalse(gw.observing)

        paused = false
        gw.sessions = listOf(
            OsMediaSessionSnapshot("tok-B", "com.app.b", "AppB", MediaPlaybackStates.PAUSED, "New Track", null, null, 0, 5000, 0.0, "2026-12-12T10:01:00.000Z", listOf(MediaCommands.PLAY), null)
        )
        mgr.refreshEnvironmentAndSettings()
        exec.submit {}.get(3, TimeUnit.SECONDS)
        val nextState = ProtocolJson.json.decodeFromJsonElement(MediaStatePayload.serializer(), sent.last { it.type == MessageTypes.MEDIA_STATE }.payload!!)
        assertEquals("ms-2", nextState.sessions!![0].sessionKey)
        assertEquals(MediaPlaybackStates.PAUSED, nextState.sessions!![0].playbackState)
    }

    @Test
    fun listenerDisconnectionTriggersBoundedRebindAndRecoversOnRebind() {
        val gw = FakeMediaOsGateway().apply { listenerBound = false }
        val exec = Executors.newSingleThreadScheduledExecutor()
        val sent = CopyOnWriteArrayList<ProtocolEnvelope>()
        val peer = MediaPeer("pc-1", 4L, supported = true)
        val mgr = MediaControlsManager(
            gateway = gw,
            activePeer = { peer },
            sendSerializedEnvelope = { _, raw ->
                sent.add(ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw))
                true
            },
            isSharingEnabledForHost = { true },
            isSharingPausedProvider = { false },
            isHideMetadataProvider = { false },
            scheduler = exec
        )
        cleanups.add { mgr.shutdown(); exec.shutdownNow() }

        mgr.onSessionChanged(peer)
        exec.submit {}.get(3, TimeUnit.SECONDS)
        val discStatus = ProtocolJson.json.decodeFromJsonElement(MediaStatusPayload.serializer(), sent.last { it.type == MessageTypes.MEDIA_STATUS }.payload!!)
        assertEquals(MediaSharingStatuses.LISTENER_DISCONNECTED, discStatus.sharingStatus)

        awaitTrue(timeoutMs = 2500L) { gw.rebindCalls >= 1 }
        gw.listenerBound = true
        mgr.onListenerStateChanged(true)
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertTrue(gw.observing)
        val okStatus = ProtocolJson.json.decodeFromJsonElement(MediaStatusPayload.serializer(), sent.last { it.type == MessageTypes.MEDIA_STATUS }.payload!!)
        assertEquals(MediaSharingStatuses.ENABLED, okStatus.sharingStatus)
    }

    @Test
    fun refreshEnvironmentAndSettingsForceResyncReemitsStateWhenUnchanged() {
        val gw = FakeMediaOsGateway().apply {
            listenerBound = true
            sessions = listOf(
                OsMediaSessionSnapshot("tok-R", "com.app.r", "AppR", MediaPlaybackStates.PLAYING, "Track R", "Artist", null, 500, 5000, 1.0, "2026-12-15T08:00:00.000Z", listOf(MediaCommands.PAUSE), null)
            )
        }
        val exec = Executors.newSingleThreadScheduledExecutor()
        val sent = CopyOnWriteArrayList<ProtocolEnvelope>()
        val peer = MediaPeer("pc-1", 1L, supported = true)
        val mgr = MediaControlsManager(
            gateway = gw,
            activePeer = { peer },
            sendSerializedEnvelope = { _, raw ->
                sent.add(ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw))
                true
            },
            isSharingEnabledForHost = { true },
            isSharingPausedProvider = { false },
            isHideMetadataProvider = { false },
            scheduler = exec
        )
        cleanups.add { mgr.shutdown(); exec.shutdownNow() }

        mgr.onSessionChanged(peer)
        exec.submit {}.get(3, TimeUnit.SECONDS)
        val initialStates = sent.count { it.type == MessageTypes.MEDIA_STATE }
        assertEquals(1, initialStates)

        // Normal refresh with unchanged session suppresses duplicate transmission
        mgr.refreshEnvironmentAndSettings(forceSessionResync = false)
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertEquals(1, sent.count { it.type == MessageTypes.MEDIA_STATE })

        // Foreground/resume forceSessionResync re-emits active session state even when unchanged
        mgr.refreshEnvironmentAndSettings(forceSessionResync = true)
        exec.submit {}.get(3, TimeUnit.SECONDS)
        assertEquals(2, sent.count { it.type == MessageTypes.MEDIA_STATE })
    }
}
