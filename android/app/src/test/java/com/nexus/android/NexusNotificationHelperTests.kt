package com.nexus.android

import com.nexus.android.protocol.ConnectionState
import com.nexus.android.service.NexusNotificationActionReceiver
import com.nexus.android.service.NexusNotificationHelper
import com.nexus.android.transport.SessionSnapshot
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Test

class NexusNotificationHelperTests {
    @Test
    fun notificationContentMapsSmartConnectStyleStatesWithoutSecretsOrIps() {
        val connected = NexusNotificationHelper.buildContent(
            snapshot = SessionSnapshot(
                state = ConnectionState.PairedReady,
                activeHostDeviceId = "secret-id",
                activeHostName = "ASPIRE7",
                activeEndpoint = "wss://192.168.43.10:5443/ws"
            ),
            isDiscovering = false,
            preferredHostName = "ASPIRE7"
        )
        assertEquals("Nexus", connected.title)
        assertEquals("ASPIRE7 is online", connected.text)
        assertFalse(connected.text.contains("192.168.43.10"))
        assertFalse(connected.text.contains("secret-id"))

        val waiting = NexusNotificationHelper.buildContent(
            snapshot = SessionSnapshot(state = ConnectionState.Disconnected),
            isDiscovering = true,
            preferredHostName = "ASPIRE7"
        )
        assertEquals("Nexus", waiting.title)
        assertEquals("Waiting for ASPIRE7", waiting.text)

        val reconnecting = NexusNotificationHelper.buildContent(
            snapshot = SessionSnapshot(state = ConnectionState.Reconnecting),
            isDiscovering = true,
            preferredHostName = "ASPIRE7"
        )
        assertEquals("Nexus", reconnecting.title)
        assertEquals("Waiting for ASPIRE7", reconnecting.text)

        val hostStopped = NexusNotificationHelper.buildContent(
            snapshot = SessionSnapshot(
                state = ConnectionState.Disconnected,
                hostIntentionallyStopped = true
            ),
            isDiscovering = false,
            preferredHostName = "ASPIRE7"
        )
        assertEquals("Nexus", hostStopped.title)
        assertEquals("ASPIRE7 is offline", hostStopped.text)
    }

    @Test
    fun notificationActionConstantsAndRequestCodesAreDistinct() {
        assertNotEquals(
            NexusNotificationHelper.REQUEST_CODE_OPEN,
            NexusNotificationHelper.REQUEST_CODE_DISCONNECT
        )
        assertEquals(
            "com.nexus.android.action.NOTIFICATION_DISCONNECT",
            NexusNotificationActionReceiver.ACTION_NOTIFICATION_DISCONNECT
        )
    }
}
