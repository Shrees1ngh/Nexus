package com.nexus.android

import com.nexus.android.sharing.ShareDeliveries
import org.junit.Assert.*
import org.junit.Test

class ShareDeliveryTests {
    @Test fun duplicateDeliveryDuringReviewAndImmediatelyAfterSend() {
        val key = listOf("content://test/1")
        assertTrue(ShareDeliveries.claim(key, 10))
        assertFalse(ShareDeliveries.claim(key, 11))
        ShareDeliveries.finish(key, true, 20)
        assertFalse(ShareDeliveries.claim(key, 21))
        assertTrue(ShareDeliveries.claim(key, 3021))
        ShareDeliveries.finish(key, false, 3030)
        assertTrue(ShareDeliveries.claim(key, 3031))
        ShareDeliveries.finish(key, false, 3032)
    }
}
