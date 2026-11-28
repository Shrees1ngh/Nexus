package com.nexus.android.protocol

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.decodeFromJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

class ProtocolFixtureTests {
    private fun fixturesDir(): File {
        val candidates = listOf(
            File("../protocol/fixtures"),
            File("../../protocol/fixtures"),
            File("protocol/fixtures")
        )
        return candidates.firstOrNull { it.exists() && it.isDirectory }
            ?: error("Could not locate protocol/fixtures from ${File(".").absolutePath}")
    }

    @Test
    fun parsesAndValidatesHelloV1Fixture() {
        val raw = File(fixturesDir(), "hello-v1.json").readText()
        val env = ProtocolJson.json.decodeFromString<ProtocolEnvelope>(raw)
        assertTrue(ProtocolValidator.validateEnvelope(env).isValid)
        assertEquals(MessageTypes.HELLO, env.type)

        val hello = ProtocolJson.json.decodeFromJsonElement<HelloPayload>(env.payload!!)
        assertTrue(ProtocolValidator.validateHello(hello).isValid)
        assertEquals("dev-android-01", hello.deviceId)
        assertTrue(hello.capabilities.contains("heartbeat.v1"))
    }

    @Test
    fun parsesAndValidatesWelcomeV1Fixture() {
        val raw = File(fixturesDir(), "welcome-v1.json").readText()
        val env = ProtocolJson.json.decodeFromString<ProtocolEnvelope>(raw)
        assertTrue(ProtocolValidator.validateEnvelope(env).isValid)
        assertEquals("msg-0001", env.replyTo)

        val welcome = ProtocolJson.json.decodeFromJsonElement<WelcomePayload>(env.payload!!)
        assertTrue(ProtocolValidator.validateWelcome(welcome).isValid)
        assertEquals(1, welcome.selectedVersion)
    }

    @Test
    fun parsesAuthChallengeV1Fixture() {
        val raw = File(fixturesDir(), "auth-challenge-v1.json").readText()
        val env = ProtocolJson.json.decodeFromString<ProtocolEnvelope>(raw)
        assertTrue(ProtocolValidator.validateEnvelope(env).isValid)

        val challenge = ProtocolJson.json.decodeFromJsonElement<AuthChallengePayload>(env.payload!!)
        assertEquals("dev-windows-01", challenge.serverDeviceId)
        assertTrue(challenge.nonceBase64.isNotBlank())
    }

    @Test
    fun parsesErrorIncompatibleVersionFixture() {
        val raw = File(fixturesDir(), "error-incompatible-version.json").readText()
        val env = ProtocolJson.json.decodeFromString<ProtocolEnvelope>(raw)
        assertTrue(ProtocolValidator.validateEnvelope(env).isValid)

        val error = ProtocolJson.json.decodeFromJsonElement<ErrorPayload>(env.payload!!)
        assertEquals(ProtocolErrorCodes.INCOMPATIBLE_VERSION, error.code)
        assertFalse(error.retryable)
    }

    @Test
    fun rejectsEnvelopeInvalidMissingTypeFixture() {
        val raw = File(fixturesDir(), "envelope-invalid-missing-type.json").readText()
        val parsed = runCatching { ProtocolJson.json.decodeFromString<ProtocolEnvelope>(raw) }.getOrNull()
        if (parsed != null) {
            assertFalse(ProtocolValidator.validateEnvelope(parsed).isValid)
        }
    }

    @kotlinx.serialization.Serializable
    private data class VersionNegotiationCase(
        val name: String,
        val localProtocolVersion: Int,
        val localMinProtocolVersion: Int,
        val remoteProtocolVersion: Int,
        val remoteMinProtocolVersion: Int,
        val expectedCompatible: Boolean,
        val expectedSelectedVersion: Int? = null
    )

    @Test
    fun executesVersionNegotiationCasesFixture() {
        val raw = File(fixturesDir(), "version-negotiation-cases.json").readText()
        val cases = ProtocolJson.json.decodeFromString<List<VersionNegotiationCase>>(raw)
        assertTrue(cases.isNotEmpty())
        for (c in cases) {
            val result = ProtocolNegotiator.negotiate(
                VersionRange(c.localProtocolVersion, c.localMinProtocolVersion),
                VersionRange(c.remoteProtocolVersion, c.remoteMinProtocolVersion)
            )
            assertEquals("Failed case ${c.name}", c.expectedCompatible, result.isCompatible)
            assertEquals("Failed selectedVersion for ${c.name}", c.expectedSelectedVersion, result.selectedVersion)
        }
    }
}
