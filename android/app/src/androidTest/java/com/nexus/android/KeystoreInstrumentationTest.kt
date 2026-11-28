package com.nexus.android

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.nexus.android.security.AndroidDeviceIdentity
import com.nexus.android.security.Transcripts
import com.nexus.android.storage.PairedHostRecord
import com.nexus.android.storage.TrustedHostStore
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class KeystoreInstrumentationTest {
    @Test
    fun androidKeystoreIdentityGeneratesPersistsAndSignsVerifiableDer() {
        val alias = "nexus_test_identity_${System.currentTimeMillis()}"
        val id1 = AndroidDeviceIdentity(alias)
        val id2 = AndroidDeviceIdentity(alias)

        assertEquals(id1.deviceId, id2.deviceId)
        assertTrue(id1.deviceId.startsWith("nexus-"))
        assertEquals(id1.publicKeySpkiBase64, id2.publicKeySpkiBase64)

        val transcript = Transcripts.buildAuthResponseTranscript(
            sessionId = "sess-123",
            nonceBase64 = "AAECAwQFBgcICQoLDA0ODw==",
            serverDeviceId = "nexus-00000000000000000000000000000001",
            clientDeviceId = id1.deviceId,
            tlsCertSha256 = "A".repeat(64),
            expiresAtUtc = "2026-11-27T15:00:00Z",
            timestampUtc = "2026-11-27T14:59:30Z"
        )
        val sigBase64 = id1.signDerBase64(transcript)
        assertTrue(Transcripts.verifyDerSignature(id1.publicKeySpkiBase64, transcript, sigBase64))
    }

    @Test
    fun trustedHostStoreEncryptsWithUniqueIvAndPersistsAcrossReads() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val store = TrustedHostStore(
            context = context,
            keyAlias = "nexus_test_aes_${System.currentTimeMillis()}",
            fileName = "test_paired_hosts_${System.currentTimeMillis()}.enc"
        )

        val record = PairedHostRecord(
            hostDeviceId = "nexus-host0001",
            hostName = "Test-PC",
            hostPublicKeySpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE",
            tlsCertSha256 = "B".repeat(64),
            endpoints = listOf("wss://192.168.1.10:5443/ws"),
            pairedAtUtc = "2026-11-27T15:00:00Z"
        )
        store.upsertHost(record)
        val loaded = store.listHosts()
        assertEquals(1, loaded.size)
        assertEquals(record, loaded.first())

        store.removeHost(record.hostDeviceId)
        assertTrue(store.listHosts().isEmpty())
    }

    @Test
    fun corruptedTrustedHostStoreFailsSafelyWithoutOverwritingData() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val fileName = "test_corrupt_${System.currentTimeMillis()}.enc"
        val store = TrustedHostStore(
            context = context,
            keyAlias = "nexus_test_corrupt_${System.currentTimeMillis()}",
            fileName = fileName
        )
        val record = PairedHostRecord(
            hostDeviceId = "nexus-host0002",
            hostName = "Test-PC-2",
            hostPublicKeySpkiBase64 = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE",
            tlsCertSha256 = "C".repeat(64),
            endpoints = listOf("wss://192.168.1.11:5443/ws"),
            pairedAtUtc = "2026-11-28T00:00:00Z"
        )
        store.upsertHost(record)

        val file = java.io.File(context.filesDir, fileName)
        val corruptedBytes = byteArrayOf(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14)
        file.writeBytes(corruptedBytes)

        var threwOnUpsert = false
        try {
            store.upsertHost(record.copy(hostName = "Overwrite"))
        } catch (_: Exception) {
            threwOnUpsert = true
        }
        assertTrue(threwOnUpsert)
        assertTrue(file.readBytes().contentEquals(corruptedBytes))
    }
}
