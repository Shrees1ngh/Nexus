package com.nexus.android.security

import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test
import java.security.cert.CertificateException

class PinnedTlsTests {
    @Test
    fun parseSha256HexValidatesExact64HexCharacters() {
        assertNull(PinnedTlsFactory.parseSha256Hex(null))
        assertNull(PinnedTlsFactory.parseSha256Hex(""))
        assertNull(PinnedTlsFactory.parseSha256Hex("ABCD"))
        assertNull(PinnedTlsFactory.parseSha256Hex("Z".repeat(64)))
        assertNotNull(PinnedTlsFactory.parseSha256Hex("A".repeat(64)))
    }

    @Test
    fun verifyLeafCertificateRejectsNullCertAndInvalidPin() {
        assertThrows(CertificateException::class.java) {
            PinnedTlsFactory.verifyLeafCertificate(null, "A".repeat(64))
        }
        assertThrows(CertificateException::class.java) {
            PinnedTlsFactory.verifyLeafCertificate(null, "invalid-pin")
        }
    }
}
