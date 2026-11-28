package com.nexus.android

import com.nexus.android.protocol.ConnectionState
import com.nexus.android.service.NexusNotificationHelper
import com.nexus.android.transport.SessionSnapshot
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Test

class NexusNotificationHelperTests {
    @Test
    fun notificationContentMapsActualStatesWithoutExposingSecretsOrIps() {
        val connected = NexusNotificationHelper.buildContent(
            snapshot = SessionSnapshot(
                state = ConnectionState.PairedReady,
                activeHostDeviceId = "secret-id",
                activeHostName = "Workstation",
                activeEndpoint = "wss://192.168.1.55:5443/ws"
            ),
            isDiscovering = false,
            preferredHostName = "Workstation"
        )
        assertEquals("Connected to Workstation", connected.title)
        assertFalse(connected.text.contains("192.168.1.55"))
        assertFalse(connected.text.contains("secret-id"))

        val searching = NexusNotificationHelper.buildContent(
            snapshot = SessionSnapshot(state = ConnectionState.Disconnected),
            isDiscovering = true,
            preferredHostName = "Workstation"
        )
        assertEquals("Searching for trusted PC", searching.title)

        val reconnecting = NexusNotificationHelper.buildContent(
            snapshot = SessionSnapshot(state = ConnectionState.Reconnecting),
            isDiscovering = true,
            preferredHostName = "Workstation"
        )
        assertEquals("Reconnecting", reconnecting.title)

        val unavailable = NexusNotificationHelper.buildContent(
            snapshot = SessionSnapshot(state = ConnectionState.Disconnected),
            isDiscovering = false,
            preferredHostName = "Workstation"
        )
        assertEquals("Network unavailable", unavailable.title)
    }
}
