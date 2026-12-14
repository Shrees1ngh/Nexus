package com.nexus.android.protocol

import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.util.Base64
import java.util.zip.CRC32
import java.util.zip.Deflater

class MediaControlsProtocolTest {

    companion object {
        fun createSolidPngBytes(width: Int, height: Int): ByteArray {
            val out = ByteArrayOutputStream()
            out.write(byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A))

            val ihdr = ByteArray(13)
            writeBe32(ihdr, 0, width)
            writeBe32(ihdr, 4, height)
            ihdr[8] = 8
            ihdr[9] = 6
            writeChunk(out, "IHDR", ihdr)

            val rowBytes = 1 + width * 4
            val raw = ByteArray(rowBytes * height)
            val deflater = Deflater()
            deflater.setInput(raw)
            deflater.finish()
            val compOut = ByteArrayOutputStream()
            val buf = ByteArray(512)
            while (!deflater.finished()) {
                val n = deflater.deflate(buf)
                compOut.write(buf, 0, n)
            }
            deflater.end()
            writeChunk(out, "IDAT", compOut.toByteArray())
            writeChunk(out, "IEND", ByteArray(0))
            return out.toByteArray()
        }

        private fun writeChunk(out: ByteArrayOutputStream, type: String, data: ByteArray) {
            val len = ByteArray(4)
            writeBe32(len, 0, data.size)
            out.write(len)
            val typeBytes = type.toByteArray(Charsets.US_ASCII)
            out.write(typeBytes)
            out.write(data)
            val crc = CRC32()
            crc.update(typeBytes)
            crc.update(data)
            val crcBytes = ByteArray(4)
            writeBe32(crcBytes, 0, crc.value.toInt())
            out.write(crcBytes)
        }

        private fun writeBe32(buf: ByteArray, offset: Int, v: Int) {
            buf[offset] = (v ushr 24).toByte()
            buf[offset + 1] = (v ushr 16).toByte()
            buf[offset + 2] = (v ushr 8).toByte()
            buf[offset + 3] = v.toByte()
        }
    }

    @Test
    fun roundTripSerializationAndSessionCapsValidate() {
        val item = MediaSessionItem(
            sessionKey = "ms-1",
            packageName = "com.spotify.music",
            appName = "Spotify",
            playbackState = MediaPlaybackStates.PLAYING,
            title = "Track One",
            artist = "Artist One",
            album = "Album One",
            positionMs = 15_000L,
            durationMs = 180_000L,
            playbackSpeed = 1.0,
            positionUpdatedAtUtc = "2026-12-12T10:00:00.000Z",
            artworkHash = "a".repeat(64),
            supportedCommands = listOf(
                MediaCommands.PLAY,
                MediaCommands.PAUSE,
                MediaCommands.TOGGLE_PLAY_PAUSE,
                MediaCommands.NEXT,
                MediaCommands.PREVIOUS,
                MediaCommands.SEEK_TO,
                MediaCommands.SEEK_FORWARD,
                MediaCommands.SEEK_BACKWARD
            )
        )
        val payload = MediaStatePayload(
            sequenceNumber = 1L,
            capturedAtUtc = "2026-12-12T10:00:00.000Z",
            activeSessionKey = "ms-1",
            truncated = false,
            sessions = listOf(item)
        )
        val env = ProtocolEnvelope(
            v = 1,
            type = MessageTypes.MEDIA_STATE,
            id = "mc-kt-1",
            timestampUtc = "2026-12-12T10:00:00.000Z",
            payload = ProtocolJson.json.encodeToJsonElement(payload)
        )
        val packed = ProtocolEnvelopeSerializer.serializeAndValidate(env)
        assertTrue(packed.isValid)
        val raw = packed.rawJson!!
        assertTrue(raw.contains("\"sessionKey\":\"ms-1\""))

        val parsed = ProtocolJson.json.decodeFromString(ProtocolEnvelope.serializer(), raw)
        val decodedPayload = ProtocolJson.json.decodeFromJsonElement(MediaStatePayload.serializer(), parsed.payload!!)
        assertTrue(MediaControlsProtocolValidator.validateState(decodedPayload, packed.utf8ByteCount).isValid)

        val tooMany = (1..9).map { item.copy(sessionKey = "ms-$it") }
        assertFalse(MediaControlsProtocolValidator.validateState(payload.copy(sessions = tooMany)).isValid)
    }

    @Test
    fun oversizedMetadataPacksSafelyWithinEnvelopeLimit() {
        val hugeSessions = (1..10).map { idx ->
            MediaSessionItem(
                sessionKey = "ms-$idx",
                packageName = "com.example.player$idx",
                appName = "App $idx",
                playbackState = MediaPlaybackStates.PLAYING,
                title = "Song 😀 " + "x".repeat(500),
                artist = "Artist " + "y".repeat(300),
                album = "Album " + "z".repeat(300),
                supportedCommands = listOf(MediaCommands.PLAY, MediaCommands.PAUSE)
            )
        }
        val packed = MediaControlsProtocolValidator.packAndSerializeState(
            sequenceNumber = 2L,
            capturedAtUtc = "2026-12-12T10:01:00.000Z",
            activeSessionKey = "ms-1",
            initiallyTruncated = false,
            sessions = hugeSessions
        )
        assertTrue(packed.serialized.isValid)
        assertTrue(packed.serialized.utf8ByteCount <= MediaControlsProtocolBounds.MAX_ENVELOPE_BYTES)
        assertTrue(packed.payload.truncated)
        assertTrue((packed.payload.sessions?.size ?: 0) <= MediaControlsProtocolBounds.MAX_SESSIONS_PER_STATE)
        assertTrue(MediaControlsProtocolValidator.validateState(packed.payload, packed.serialized.utf8ByteCount).isValid)
    }

    @Test
    fun statusPrecedenceAndCommandBoundsEnforced() {
        val pausedSharing = MediaStatusPayload(
            sequenceNumber = 2L,
            capturedAtUtc = "2026-12-12T10:01:00.000Z",
            sharingStatus = MediaSharingStatuses.SHARING_PAUSED,
            permissionGranted = true,
            listenerBound = true,
            sharingEnabled = true,
            sharingPaused = true,
            reason = MediaSharingStatusReasons.SESSION_CHANGED
        )
        assertTrue(MediaControlsProtocolValidator.validateStatus(pausedSharing).isValid)
        assertFalse(
            MediaControlsProtocolValidator.validateStatus(
                pausedSharing.copy(
                    sharingStatus = MediaSharingStatuses.PERMISSION_DENIED,
                    permissionGranted = false,
                    listenerBound = true
                )
            ).isValid
        )
        assertFalse(
            MediaControlsProtocolValidator.validateCommand(
                MediaCommandPayload("ms-1", "select_session"),
                "cmd-0"
            ).isValid
        )
        assertTrue(
            MediaControlsProtocolValidator.validateCommand(
                MediaCommandPayload("ms-1", MediaCommands.SEEK_FORWARD, deltaMs = 15_000L),
                "cmd-1"
            ).isValid
        )
        assertFalse(
            MediaControlsProtocolValidator.validateCommand(
                MediaCommandPayload("ms-1", MediaCommands.SEEK_TO, positionMs = 15_000L, deltaMs = 10_000L),
                "cmd-2"
            ).isValid
        )
    }

    @Test
    fun artworkValidatesEncodedSha256AndContainerDimensions() {
        val png = createSolidPngBytes(32, 32)
        val hash = MediaControlsProtocolValidator.computeEncodedArtworkSha256Hex(png)
        val art = MediaArtworkPayload(
            sequenceNumber = 3L,
            capturedAtUtc = "2026-12-12T10:02:00.000Z",
            sessionKey = "ms-1",
            artworkHash = hash,
            mimeType = MediaArtworkMimeTypes.PNG,
            width = 32,
            height = 32,
            dataBase64 = Base64.getEncoder().encodeToString(png)
        )
        val ok = MediaControlsProtocolValidator.validateArtwork(art)
        assertTrue(ok.validation.isValid)
        assertNotNull(ok.encodedBytes)

        assertFalse(MediaControlsProtocolValidator.validateArtwork(art.copy(artworkHash = hash.uppercase())).validation.isValid)
        assertFalse(MediaControlsProtocolValidator.validateArtwork(art.copy(width = 64)).validation.isValid)
        val bomb = createSolidPngBytes(300, 300)
        assertFalse(
            MediaControlsProtocolValidator.validateArtwork(
                art.copy(
                    artworkHash = MediaControlsProtocolValidator.computeEncodedArtworkSha256Hex(bomb),
                    width = 300,
                    height = 300,
                    dataBase64 = Base64.getEncoder().encodeToString(bomb)
                )
            ).validation.isValid
        )
    }

    @Test
    fun requestValidationMatchesArtworkMissingAndManualRefreshRules() {
        assertTrue(MediaControlsProtocolValidator.validateRequest(MediaRequestPayload(MediaRequestReasons.MANUAL_REFRESH), "r1").isValid)
        assertFalse(
            MediaControlsProtocolValidator.validateRequest(
                MediaRequestPayload(MediaRequestReasons.MANUAL_REFRESH, sessionKey = "ms-1"),
                "r2"
            ).isValid
        )
        assertTrue(
            MediaControlsProtocolValidator.validateRequest(
                MediaRequestPayload(MediaRequestReasons.ARTWORK_MISSING, sessionKey = "ms-1", artworkHash = "c".repeat(64)),
                "r3"
            ).isValid
        )
    }
}
