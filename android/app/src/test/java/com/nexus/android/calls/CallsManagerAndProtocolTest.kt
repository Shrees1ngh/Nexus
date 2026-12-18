package com.nexus.android.calls

import com.nexus.android.protocol.CallEntryDto
import com.nexus.android.protocol.CallEntryTypes
import com.nexus.android.protocol.CallsAckStatuses
import com.nexus.android.protocol.CallsActions
import com.nexus.android.protocol.CallSimAccountDto
import com.nexus.android.protocol.CallsCommandAckPayload
import com.nexus.android.protocol.CallsCommandPayload
import com.nexus.android.protocol.CallsLiveStates
import com.nexus.android.protocol.CallsPeer
import com.nexus.android.protocol.CallsProtocolBounds
import com.nexus.android.protocol.CallsProtocolValidator
import com.nexus.android.protocol.CallsProviders
import com.nexus.android.protocol.CallsSnapshotPayload
import com.nexus.android.protocol.ContactEntryDto
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

private class FakeCallsGateway : CallsPlatformGateway {
    var perms = CallsPermissionSnapshot(
        hasCallLog = true,
        hasContacts = true,
        hasCallPhone = true,
        hasPhoneState = true,
        hasAnswerCalls = true,
        hasTelephony = true
    )
    var recents: List<CallEntryDto> = emptyList()
    var contacts: List<ContactEntryDto> = emptyList()
    var simAccounts: List<CallSimAccountDto> = listOf(CallSimAccountDto("sim-1", "SIM 1 · Test Carrier", "Test Carrier", 1))
    var hasWhatsApp: Boolean = true
    val placedCalls = mutableListOf<String>()
    val openedSms = mutableListOf<Pair<String, String>>()
    var observersStoppedCount = 0

    override fun checkPermissions(): CallsPermissionSnapshot = perms
    override fun queryRecentCalls(limit: Int): List<CallEntryDto> = recents.take(limit)
    override fun queryContacts(limit: Int): List<ContactEntryDto> = contacts.take(limit)
    override fun querySimAccounts(): List<CallSimAccountDto> = simAccounts
    override fun hasWhatsAppInstalled(): Boolean = hasWhatsApp
    override fun lookupContactName(phoneNumber: String): String? =
        contacts.firstOrNull { it.number == phoneNumber }?.displayName
    override fun currentCallState(): Pair<String, String?> = CallsLiveStates.IDLE to null
    override fun placeCall(sanitizedNumber: String, provider: String, simId: String?): CallActionResult {
        if (!perms.hasCallPhone) return CallActionResult(CallsAckStatuses.PERMISSION_REQUIRED, "Missing CALL_PHONE")
        placedCalls.add(sanitizedNumber)
        return CallActionResult(CallsAckStatuses.EXECUTED, "Calling $sanitizedNumber")
    }
    override fun openSms(sanitizedNumber: String, provider: String): CallActionResult {
        openedSms.add(sanitizedNumber to provider)
        return CallActionResult(CallsAckStatuses.EXECUTED, "Opening chat for $sanitizedNumber")
    }
    override fun answerCall(): CallActionResult = CallActionResult(CallsAckStatuses.EXECUTED, "Answered")
    override fun endCall(): CallActionResult = CallActionResult(CallsAckStatuses.EXECUTED, "Ended")
    override fun startObservers(
        observePhoneState: Boolean,
        observeCallLog: Boolean,
        onPhoneStateChanged: (String, String?) -> Unit,
        onCallLogChanged: () -> Unit
    ) {}
    override fun stopObservers() { observersStoppedCount++ }
}

class CallsManagerAndProtocolTest {
    @Test
    fun `calls protocol validator enforces dialable number sanitization and chunk limits`() {
        assertEquals("+91 98765-43210", CallsProtocolValidator.sanitizeDialableNumber(" +91 98765-43210 "))
        assertEquals("*#06#", CallsProtocolValidator.sanitizeDialableNumber("*#06#"))
        assertNull(CallsProtocolValidator.sanitizeDialableNumber("tel://1234"))
        assertNull(CallsProtocolValidator.sanitizeDialableNumber("abc"))
        assertNull(CallsProtocolValidator.sanitizeDialableNumber("   "))

        assertTrue(
            CallsProtocolValidator.validateCommand(
                CallsCommandPayload("cmd-1", CallsActions.DIAL, "+1 555 0100", provider = CallsProviders.SIM, simId = "sim-1"),
                serializedEnvelopeBytes = 256
            ).isValid
        )
        assertTrue(
            CallsProtocolValidator.validateCommand(
                CallsCommandPayload("cmd-1b", CallsActions.OPEN_SMS, "+1 555 0100", provider = CallsProviders.WHATSAPP),
                serializedEnvelopeBytes = 256
            ).isValid
        )
        assertFalse(
            CallsProtocolValidator.validateCommand(
                CallsCommandPayload("cmd-2", CallsActions.DIAL, "javascript:alert(1)"),
                serializedEnvelopeBytes = 256
            ).isValid
        )
        assertFalse(
            CallsProtocolValidator.validateCommand(
                CallsCommandPayload("cmd-2b", CallsActions.OPEN_SMS, "   "),
                serializedEnvelopeBytes = 256
            ).isValid
        )
    }

    @Test
    fun `calls manager enforces host opt-in permission check chunk budget and replyTo ack correlation`() {
        val gateway = FakeCallsGateway().apply {
            recents = listOf(
                CallEntryDto("r1", "+919800011122", "Asha", CallEntryTypes.INCOMING, Instant.now().toString(), 42)
            )
            contacts = (1..60).map { idx ->
                ContactEntryDto("c$idx", "Contact Name With Padding Number $idx", "+9198000${10000 + idx}", "Mobile")
            }
        }

        var enabled = false
        val peer = CallsPeer("pc-1", 100L, true)
        val sent = mutableListOf<Pair<ProtocolEnvelope, Int>>()
        val manager = CallsManager(
            gateway = gateway,
            activePeer = { peer },
            sendSerializedEnvelope = { _, raw ->
                val env = ProtocolJson.json.decodeFromString<ProtocolEnvelope>(raw)
                sent.add(env to raw.toByteArray(Charsets.UTF_8).size)
                true
            },
            isEnabledForHost = { enabled }
        )

        manager.onSessionChanged(peer)
        Thread.sleep(150)

        // Disabled by default -> dial command returns DISABLED
        manager.handleIncomingControlMessage(
            peer,
            MessageTypes.CALLS_COMMAND,
            "env-dial-1",
            ProtocolJson.json.encodeToJsonElement(CallsCommandPayload("cmd-1", CallsActions.DIAL, "+919800011122"))
        )
        Thread.sleep(150)
        val disabledAckEnv = sent.last().first
        assertEquals("env-dial-1", disabledAckEnv.replyTo)
        val disabledAck = ProtocolJson.json.decodeFromJsonElement<CallsCommandAckPayload>(disabledAckEnv.payload!!)
        assertEquals(CallsAckStatuses.DISABLED, disabledAck.status)
        assertTrue(gateway.placedCalls.isEmpty())

        // Enable + sync chunks -> verify every envelope stays under MAX_ENVELOPE_BYTES and chunks stay well within SAFE_CHUNK_BUDGET_BYTES
        enabled = true
        sent.clear()
        manager.refreshEnvironmentAndSettings(forceSync = true)
        Thread.sleep(200)

        assertTrue(sent.all { (_, size) -> size <= CallsProtocolBounds.MAX_ENVELOPE_BYTES })
        val contactSnapshots = sent.mapNotNull { (env, _) ->
            if (env.type == MessageTypes.CALLS_SNAPSHOT) {
                ProtocolJson.json.decodeFromJsonElement<CallsSnapshotPayload>(env.payload!!)
                    .takeIf { it.kind == "contacts" }
            } else null
        }
        assertTrue(contactSnapshots.size >= 3) // 60 contacts with max 25/chunk -> at least 3 chunks
        assertEquals(60, contactSnapshots.sumOf { it.contacts?.size ?: 0 })

        // Missing CALL_PHONE permission -> PERMISSION_REQUIRED
        gateway.perms = gateway.perms.copy(hasCallPhone = false)
        manager.handleIncomingControlMessage(
            peer,
            MessageTypes.CALLS_COMMAND,
            "env-dial-2",
            ProtocolJson.json.encodeToJsonElement(CallsCommandPayload("cmd-2", CallsActions.DIAL, "+919800011122"))
        )
        Thread.sleep(150)
        val permAck = ProtocolJson.json.decodeFromJsonElement<CallsCommandAckPayload>(sent.last().first.payload!!)
        assertEquals(CallsAckStatuses.PERMISSION_REQUIRED, permAck.status)

        // Granted -> EXECUTED and places call with provider + SIM slot
        gateway.perms = gateway.perms.copy(hasCallPhone = true)
        manager.handleIncomingControlMessage(
            peer,
            MessageTypes.CALLS_COMMAND,
            "env-dial-3",
            ProtocolJson.json.encodeToJsonElement(CallsCommandPayload("cmd-3", CallsActions.DIAL, "+919800011122", provider = CallsProviders.SIM, simId = "sim-1"))
        )
        Thread.sleep(150)
        val execAckEnv = sent.last().first
        assertEquals("env-dial-3", execAckEnv.replyTo)
        val execAck = ProtocolJson.json.decodeFromJsonElement<CallsCommandAckPayload>(execAckEnv.payload!!)
        assertEquals(CallsAckStatuses.EXECUTED, execAck.status)
        assertEquals(listOf("+919800011122"), gateway.placedCalls)

        // OPEN_SMS returns EXECUTED
        manager.handleIncomingControlMessage(
            peer,
            MessageTypes.CALLS_COMMAND,
            "env-sms-1",
            ProtocolJson.json.encodeToJsonElement(CallsCommandPayload("cmd-4", CallsActions.OPEN_SMS, "+919800011122", provider = CallsProviders.WHATSAPP))
        )
        Thread.sleep(150)
        val smsAckEnv = sent.last().first
        assertEquals("env-sms-1", smsAckEnv.replyTo)
        val smsAck = ProtocolJson.json.decodeFromJsonElement<CallsCommandAckPayload>(smsAckEnv.payload!!)
        assertEquals(CallsAckStatuses.EXECUTED, smsAck.status)
        assertEquals(listOf("+919800011122" to CallsProviders.WHATSAPP), gateway.openedSms)

        manager.onSessionChanged(null)
        Thread.sleep(150)
        assertTrue(gateway.observersStoppedCount > 0)
        assertFalse(manager.uiState.value.isConnected)
    }
}
