package com.nexus.android

import android.content.ClipData
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.provider.MediaStore
import androidx.test.core.app.ActivityScenario
import androidx.test.core.app.ApplicationProvider
import androidx.test.filters.SdkSuppress
import com.nexus.android.sharing.ShareActivity
import com.nexus.android.sharing.ShareStaging
import com.nexus.android.sharing.StagedFile
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.util.UUID

@SdkSuppress(minSdkVersion = 29)
class ExternalShareTest {
    private val context: Context get() = ApplicationProvider.getApplicationContext()
    private val read = Intent.FLAG_GRANT_READ_URI_PERMISSION
    private fun sample(): Uri {
        val uri = context.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, "Nexus test é ${UUID.randomUUID()}.txt")
            put(MediaStore.MediaColumns.MIME_TYPE, "text/plain")
        })!!
        context.contentResolver.openOutputStream(uri)!!.use { it.write("share fixture".toByteArray()) }
        context.grantUriPermission(context.packageName, uri, read)
        return uri
    }

    @Test fun temporaryGrantsMultipleSourcesAndCleanup() = runBlocking {
        val first = sample()
        val second = sample()
        val files = mutableListOf<StagedFile>()
        try {
            val share = Intent(Intent.ACTION_SEND_MULTIPLE).putParcelableArrayListExtra(Intent.EXTRA_STREAM, arrayListOf(first, second))
            share.clipData = ClipData.newRawUri("fixture", first)
            val uris = ShareStaging.readIntent(share)
            assertEquals(listOf(first, second), uris)
            ShareStaging.prepare(context, uris, files)
            uris.forEach { context.revokeUriPermission(it, read) }
            for (item in files) {
                val copy = ShareStaging.resolve(context, item.source)!!
                assertEquals("share fixture", copy.readText())
                ShareStaging.release(context, item.source)
                assertFalse(copy.exists())
            }
            assertEquals("share fixture", context.contentResolver.openInputStream(first)!!.bufferedReader().use { it.readText() })
        } finally {
            files.forEach { ShareStaging.release(context, it.source) }
            listOf(first, second).forEach { context.contentResolver.delete(it, null, null) }
        }
    }

    @Test fun deniedUriCannotEnterQueue() = runBlocking {
        val copies = mutableListOf<StagedFile>()
        val failure = runCatching { ShareStaging.prepare(context, listOf(Uri.parse("content://no.such.provider/test")), copies) }
        assertTrue(failure.isFailure)
        assertTrue(copies.isEmpty())
    }

    @Test fun recreationKeepsOnePrivateCopyAndCancelRemovesIt() {
        val uri = sample()
        val root = File(context.filesDir, "external-share")
        val before = root.list().orEmpty().toSet()
        try {
            val intent = Intent(context, ShareActivity::class.java).setAction(Intent.ACTION_SEND)
                .putExtra(Intent.EXTRA_STREAM, uri).addFlags(read or Intent.FLAG_ACTIVITY_NEW_TASK)
            assertEquals(listOf(uri), ShareStaging.readIntent(intent))
            ActivityScenario.launch<ShareActivity>(intent).use { scenario ->
                val until = android.os.SystemClock.elapsedRealtime() + 6000
                while (root.list().orEmpty().toSet() == before && android.os.SystemClock.elapsedRealtime() < until)
                    Thread.sleep(50)
                val staged = root.list().orEmpty().toSet() - before
                assertEquals(1, staged.size)
                scenario.recreate()
                assertEquals(staged, root.list().orEmpty().toSet() - before)
            }
            assertEquals(before, root.list().orEmpty().toSet())
        } finally { context.contentResolver.delete(uri, null, null) }
    }
}
