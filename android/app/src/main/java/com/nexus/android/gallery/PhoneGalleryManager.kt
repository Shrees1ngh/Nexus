package com.nexus.android.gallery

import android.Manifest
import android.content.ContentUris
import android.content.ContentResolver
import android.content.Context
import android.database.Cursor
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.CancellationSignal
import android.provider.MediaStore
import android.util.Base64
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.PhoneGalleryAccessRequestPayload
import com.nexus.android.protocol.PhoneGalleryAccessStatusPayload
import com.nexus.android.protocol.PhoneGalleryAlbumPayload
import com.nexus.android.protocol.PhoneGalleryAlbumsRequestPayload
import com.nexus.android.protocol.PhoneGalleryAlbumsResponsePayload
import com.nexus.android.protocol.PhoneGalleryListRequestPayload
import com.nexus.android.protocol.PhoneGalleryListResponsePayload
import com.nexus.android.protocol.PhoneGalleryMediaPayload
import com.nexus.android.protocol.PhoneGalleryProtocolBounds
import com.nexus.android.protocol.PhoneGalleryThumbnailRequestPayload
import com.nexus.android.protocol.PhoneGalleryThumbnailResponsePayload
import com.nexus.android.protocol.PhoneGalleryTransferRequestPayload
import com.nexus.android.protocol.PhoneGalleryTransferResponsePayload
import com.nexus.android.protocol.FileNameSanitizer
import com.nexus.android.protocol.ProtocolJson
import com.nexus.android.transfers.OutgoingEntry
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.util.LinkedHashMap
import java.util.concurrent.Executors

class PhoneGalleryManager(
    context: Context,
    private val sendControlJson: (peerId: String, type: String, payload: JsonElement?) -> Boolean,
    private val enqueueMediaEntries: (peerId: String, entries: List<OutgoingEntry>, batchId: String) -> Int,
    private val onDiagnosticLog: (String) -> Unit = {}
) {
    private val appContext = context.applicationContext
    private val resolver = appContext.contentResolver
    private val executor = Executors.newSingleThreadExecutor { runnable ->
        Thread(runnable, "nexus-phone-gallery").apply { isDaemon = true }
    }
    private val thumbnailCache = object : LinkedHashMap<String, ByteArray>(64, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, ByteArray>?): Boolean =
            size > MAX_CACHED_THUMBNAILS
    }

    fun refreshAccessStatus(peerId: String) {
        executor.execute { sendAccessStatus(peerId) }
    }

    fun handleMessage(peerId: String, type: String, payload: JsonElement?) {
        executor.execute {
            when (type) {
                MessageTypes.PHONE_GALLERY_ACCESS_REQUEST -> sendAccessStatus(peerId)
                MessageTypes.PHONE_GALLERY_LIST_REQUEST -> decode<PhoneGalleryListRequestPayload>(payload)?.let {
                    listMedia(peerId, it)
                }
                MessageTypes.PHONE_GALLERY_ALBUMS_REQUEST -> decode<PhoneGalleryAlbumsRequestPayload>(payload)?.let {
                    listAlbums(peerId, it)
                }
                MessageTypes.PHONE_GALLERY_THUMBNAIL_REQUEST -> decode<PhoneGalleryThumbnailRequestPayload>(payload)?.let {
                    sendThumbnail(peerId, it)
                }
                MessageTypes.PHONE_GALLERY_TRANSFER_REQUEST -> decode<PhoneGalleryTransferRequestPayload>(payload)?.let {
                    queueTransfer(peerId, it)
                }
            }
        }
    }

    private inline fun <reified T> decode(payload: JsonElement?): T? =
        try {
            payload?.let { ProtocolJson.json.decodeFromJsonElement<T>(it) }
        } catch (error: SerializationException) {
            onDiagnosticLog("[PhoneGallery] Rejected malformed request: ${error.message}")
            null
        }

    private fun sendAccessStatus(peerId: String) {
        val access = mediaAccess()
        send(
            peerId,
            MessageTypes.PHONE_GALLERY_ACCESS_STATUS,
            PhoneGalleryAccessStatusPayload(
                granted = access.granted,
                scope = access.scope,
                message = if (access.granted) {
                    if (access.scope == SCOPE_FULL) {
                        "Windows can browse media allowed by Android."
                    } else {
                        "Android granted limited photo/video access. Select more media in Nexus Settings to expand the gallery."
                    }
                } else {
                    "Allow photo and video access in Nexus Settings before opening the phone gallery."
                }
            )
        )
    }

    private fun listMedia(peerId: String, request: PhoneGalleryListRequestPayload) {
        if (!isValidListRequest(request)) {
            sendListError(peerId, request, "The gallery query is invalid.")
            return
        }
        if (!mediaAccess().granted) {
            sendListError(peerId, request, "Photo and video access has not been granted on Android.")
            return
        }

        try {
            val selection = mutableListOf<String>()
            val selectionArgs = mutableListOf<String>()
            val mediaType = MediaStore.Files.FileColumns.MEDIA_TYPE
            when (request.collection) {
                COLLECTION_IMAGES -> {
                    selection += "$mediaType = ?"
                    selectionArgs += MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE.toString()
                }
                COLLECTION_VIDEOS -> {
                    selection += "$mediaType = ?"
                    selectionArgs += MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO.toString()
                }
                COLLECTION_CAMERA -> {
                    selection += "$mediaType = ? AND LOWER($COLUMN_BUCKET_NAME) = ?"
                    selectionArgs += MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE.toString()
                    selectionArgs += CAMERA_BUCKET_NAME
                }
                COLLECTION_SCREENSHOTS -> {
                    selection += "$mediaType = ? AND LOWER($COLUMN_BUCKET_NAME) LIKE ?"
                    selectionArgs += MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE.toString()
                    selectionArgs += "%screenshot%"
                }
                COLLECTION_ALBUM -> {
                    if (request.albumId.isNullOrBlank()) {
                        sendListError(peerId, request, "Choose a valid gallery album.")
                        return
                    }
                    selection += "$mediaType IN (?, ?) AND $COLUMN_BUCKET_ID = ?"
                    selectionArgs += MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE.toString()
                    selectionArgs += MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO.toString()
                    selectionArgs += request.albumId
                }
                else -> {
                    selection += "$mediaType IN (?, ?)"
                    selectionArgs += MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE.toString()
                    selectionArgs += MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO.toString()
                }
            }
            val query = request.searchQuery?.trim()?.takeIf(String::isNotEmpty)
            if (query != null) {
                selection += "$COLUMN_DISPLAY_NAME LIKE ? ESCAPE '\\'"
                selectionArgs += "%${escapeLike(query)}%"
            }
            val rows = queryMediaStore(
                selection = selection.joinToString(" AND "),
                selectionArgs = selectionArgs.toTypedArray(),
                sortOrder = request.sortOrder,
                offset = request.offset,
                limit = request.pageSize + 1
            )
            var page = rows.take(request.pageSize)
            var hasMore = rows.size > page.size
            var response = PhoneGalleryListResponsePayload(
                collection = request.collection,
                albumId = request.albumId,
                items = page,
                requestId = request.requestId,
                offset = request.offset,
                hasMore = hasMore
            )
            while (ProtocolJson.json.encodeToJsonElement(response).toString()
                    .toByteArray(Charsets.UTF_8).size > PhoneGalleryProtocolBounds.MAX_LIST_RESPONSE_PAYLOAD_BYTES &&
                page.isNotEmpty()
            ) {
                page = page.dropLast(1)
                hasMore = true
                response = response.copy(items = page, hasMore = hasMore)
            }
            if (page.isEmpty() && rows.isNotEmpty()) {
                sendListError(peerId, request, "Media metadata exceeds the supported response size.")
                return
            }
            send(
                peerId,
                MessageTypes.PHONE_GALLERY_LIST_RESPONSE,
                response
            )
        } catch (error: SecurityException) {
            onDiagnosticLog("[PhoneGallery] MediaStore access denied: ${error.message}")
            sendListError(peerId, request, "Android denied access to the requested media.")
        } catch (error: IllegalArgumentException) {
            onDiagnosticLog("[PhoneGallery] Invalid MediaStore query: ${error.message}")
            sendListError(peerId, request, "Android could not read this gallery view.")
        } catch (error: IllegalStateException) {
            onDiagnosticLog("[PhoneGallery] MediaStore query failed: ${error.message}")
            sendListError(peerId, request, "Android could not read this gallery view.")
        }
    }

    private fun queryMediaStore(
        selection: String,
        selectionArgs: Array<String>,
        sortOrder: String,
        offset: Int,
        limit: Int
    ): List<PhoneGalleryMediaPayload> {
        val queryArgs = Bundle().apply {
            putString(ContentResolver.QUERY_ARG_SQL_SELECTION, selection)
            putStringArray(ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, selectionArgs)
            applySortOrder(this, sortOrder)
            putInt(ContentResolver.QUERY_ARG_LIMIT, limit)
            putInt(ContentResolver.QUERY_ARG_OFFSET, offset)
        }
        val projection = arrayOf(
            MediaStore.Files.FileColumns._ID,
            MediaStore.Files.FileColumns.MEDIA_TYPE,
            MediaStore.MediaColumns.DISPLAY_NAME,
            MediaStore.MediaColumns.MIME_TYPE,
            MediaStore.MediaColumns.SIZE,
            MediaStore.MediaColumns.DATE_MODIFIED,
            COLUMN_DATE_TAKEN,
            COLUMN_DURATION,
            COLUMN_WIDTH,
            COLUMN_HEIGHT,
            COLUMN_BUCKET_ID,
            COLUMN_BUCKET_NAME
        )
        val cursor = resolver.query(
            MediaStore.Files.getContentUri("external"),
            projection,
            queryArgs,
            CancellationSignal()
        ) ?: throw IllegalStateException("MediaStore returned no gallery cursor.")
        return cursor.use { readMediaRows(it) }
    }

    private fun readMediaRows(cursor: Cursor): List<PhoneGalleryMediaPayload> {
        val rows = ArrayList<PhoneGalleryMediaPayload>(cursor.count)
        while (cursor.moveToNext()) {
            val id = cursor.getLongOrNull(MediaStore.Files.FileColumns._ID) ?: continue
            val mediaType = cursor.getIntOrNull(MediaStore.Files.FileColumns.MEDIA_TYPE) ?: continue
            val type = when (mediaType) {
                MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE -> MEDIA_TYPE_IMAGE
                MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO -> MEDIA_TYPE_VIDEO
                else -> continue
            }
            val name = cursor.getStringOrNull(MediaStore.MediaColumns.DISPLAY_NAME)
                ?.takeIf { it.isNotBlank() && it.none(Char::isISOControl) }
                ?.take(MAX_MEDIA_NAME_LENGTH) ?: continue
            rows += PhoneGalleryMediaPayload(
                itemId = id.toString(),
                displayName = name,
                mediaType = type,
                mimeType = cursor.getStringOrNull(MediaStore.MediaColumns.MIME_TYPE)?.take(MAX_MIME_TYPE_LENGTH),
                sizeBytes = (cursor.getLongOrNull(MediaStore.MediaColumns.SIZE) ?: 0L).coerceAtLeast(0L),
                dateTakenMs = cursor.getLongOrNull(COLUMN_DATE_TAKEN)
                    ?.takeIf { it > 0L }
                    ?: ((cursor.getLongOrNull(MediaStore.MediaColumns.DATE_MODIFIED) ?: 0L) * 1000L),
                durationMs = if (type == MEDIA_TYPE_VIDEO) cursor.getLongOrNull(COLUMN_DURATION) else null,
                width = (cursor.getIntOrNull(COLUMN_WIDTH) ?: 0).coerceAtLeast(0),
                height = (cursor.getIntOrNull(COLUMN_HEIGHT) ?: 0).coerceAtLeast(0),
                albumId = cursor.getStringOrNull(COLUMN_BUCKET_ID)?.take(MAX_ALBUM_ID_LENGTH),
                albumName = cursor.getStringOrNull(COLUMN_BUCKET_NAME)?.take(MAX_ALBUM_NAME_LENGTH)
            )
        }
        return rows
    }

    private fun listAlbums(peerId: String, request: PhoneGalleryAlbumsRequestPayload) {
        if (!isValidRequestId(request.requestId)) {
            sendAlbumsError(peerId, request.requestId, "The gallery album request is invalid.")
            return
        }
        if (!mediaAccess().granted) {
            sendAlbumsError(peerId, request.requestId, "Photo and video access has not been granted on Android.")
            return
        }
        try {
            val queryArgs = Bundle().apply {
                putString(
                    ContentResolver.QUERY_ARG_SQL_SELECTION,
                    "${MediaStore.Files.FileColumns.MEDIA_TYPE} IN (?, ?)"
                )
                putStringArray(
                    ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS,
                    arrayOf(
                        MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE.toString(),
                        MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO.toString()
                    )
                )
                putStringArray(
                    ContentResolver.QUERY_ARG_SORT_COLUMNS,
                    arrayOf(COLUMN_DATE_TAKEN, MediaStore.Files.FileColumns._ID)
                )
                putInt(ContentResolver.QUERY_ARG_SORT_DIRECTION, ContentResolver.QUERY_SORT_DIRECTION_DESCENDING)
            }
            val projection = arrayOf(
                MediaStore.Files.FileColumns._ID,
                MediaStore.Files.FileColumns.MEDIA_TYPE,
                COLUMN_BUCKET_ID,
                COLUMN_BUCKET_NAME
            )
            val cursor = resolver.query(
                MediaStore.Files.getContentUri("external"),
                projection,
                queryArgs,
                CancellationSignal()
            ) ?: throw IllegalStateException("MediaStore returned no album cursor.")
            val albumMap = LinkedHashMap<String, MutableAlbum>()
            cursor.use {
                while (it.moveToNext()) {
                    val id = it.getLongOrNull(MediaStore.Files.FileColumns._ID) ?: continue
                    val bucketId = it.getStringOrNull(COLUMN_BUCKET_ID)?.takeIf(String::isNotBlank) ?: continue
                    val name = it.getStringOrNull(COLUMN_BUCKET_NAME)?.takeIf(String::isNotBlank) ?: "Unknown album"
                    val mediaType = when (it.getIntOrNull(MediaStore.Files.FileColumns.MEDIA_TYPE)) {
                        MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE -> MEDIA_TYPE_IMAGE
                        MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO -> MEDIA_TYPE_VIDEO
                        else -> continue
                    }
                    val album = albumMap.getOrPut(bucketId) {
                        MutableAlbum(bucketId, name, 0, id.toString(), mediaType)
                    }
                    album.count++
                }
            }
            val albums = albumMap.values
                .sortedWith(compareBy(String.CASE_INSENSITIVE_ORDER) { it.name })
                .take(PhoneGalleryProtocolBounds.MAX_ALBUMS)
                .map {
                    PhoneGalleryAlbumPayload(
                        it.id.take(MAX_ALBUM_ID_LENGTH),
                        it.name.take(MAX_ALBUM_NAME_LENGTH),
                        it.count,
                        it.coverItemId,
                        it.coverMediaType
                    )
                }
            send(
                peerId,
                MessageTypes.PHONE_GALLERY_ALBUMS_RESPONSE,
                PhoneGalleryAlbumsResponsePayload(albums, requestId = request.requestId)
            )
        } catch (error: SecurityException) {
            onDiagnosticLog("[PhoneGallery] Album access denied: ${error.message}")
            sendAlbumsError(peerId, request.requestId, "Android denied access to gallery albums.")
        } catch (error: IllegalStateException) {
            onDiagnosticLog("[PhoneGallery] Album query failed: ${error.message}")
            sendAlbumsError(peerId, request.requestId, "Android could not read gallery albums.")
        }
    }

    private fun sendThumbnail(peerId: String, request: PhoneGalleryThumbnailRequestPayload) {
        if (!mediaAccess().granted) {
            sendThumbnailError(peerId, request, "Photo and video access has not been granted on Android.")
            return
        }
        val itemId = request.itemId.toLongOrNull()
        if (itemId == null || itemId <= 0L ||
            request.mediaType !in setOf(MEDIA_TYPE_IMAGE, MEDIA_TYPE_VIDEO) ||
            !isValidRequestId(request.requestId)
        ) {
            sendThumbnailError(peerId, request, "The gallery thumbnail request is invalid.")
            return
        }
        try {
            val cacheKey = "${request.mediaType}:$itemId"
            val encoded = synchronized(thumbnailCache) {
                thumbnailCache[cacheKey]
            } ?: run {
                val uri = mediaUri(itemId, request.mediaType)
                val bitmap = loadThumbnail(uri, request.mediaType)
                    ?: throw IllegalStateException("Android could not create a thumbnail.")
                val bytes = encodeThumbnail(bitmap)
                    ?: throw IllegalStateException("The generated thumbnail exceeds the supported size.")
                synchronized(thumbnailCache) {
                    thumbnailCache[cacheKey] = bytes
                }
                bytes
            }
            send(
                peerId,
                MessageTypes.PHONE_GALLERY_THUMBNAIL_RESPONSE,
                PhoneGalleryThumbnailResponsePayload(
                    itemId = request.itemId,
                    requestId = request.requestId,
                    mimeType = "image/jpeg",
                    width = THUMBNAIL_SIZE,
                    height = THUMBNAIL_SIZE,
                    dataBase64 = Base64.encodeToString(encoded, Base64.NO_WRAP)
                )
            )
        } catch (error: SecurityException) {
            onDiagnosticLog("[PhoneGallery] Thumbnail access denied: ${error.message}")
            sendThumbnailError(peerId, request, "Android denied access to this media thumbnail.")
        } catch (error: IllegalArgumentException) {
            onDiagnosticLog("[PhoneGallery] Invalid thumbnail request: ${error.message}")
            sendThumbnailError(peerId, request, "Android could not create this thumbnail.")
        } catch (error: IOException) {
            onDiagnosticLog("[PhoneGallery] Thumbnail read failed: ${error.message}")
            sendThumbnailError(peerId, request, "Android could not read this media thumbnail.")
        } catch (error: IllegalStateException) {
            onDiagnosticLog("[PhoneGallery] Thumbnail generation failed: ${error.message}")
            sendThumbnailError(peerId, request, "Android could not create this thumbnail.")
        }
    }

    private fun loadThumbnail(uri: Uri, mediaType: String): Bitmap? {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            return resolver.loadThumbnail(uri, android.util.Size(THUMBNAIL_SIZE, THUMBNAIL_SIZE), CancellationSignal())
        }
        if (mediaType == MEDIA_TYPE_VIDEO) {
            @Suppress("DEPRECATION")
            return MediaStore.Video.Thumbnails.getThumbnail(
                resolver,
                ContentUris.parseId(uri),
                MediaStore.Video.Thumbnails.MINI_KIND,
                null
            )
        }
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        resolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it, null, bounds) }
            ?: throw IOException("The image thumbnail stream is unavailable.")
        val sampleSize = maxOf(1, maxOf(bounds.outWidth, bounds.outHeight) / THUMBNAIL_SIZE)
        val options = BitmapFactory.Options().apply { inSampleSize = sampleSize }
        return resolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it, null, options) }
            ?: throw IOException("The image thumbnail stream is unavailable.")
    }

    private fun encodeThumbnail(bitmap: Bitmap): ByteArray? {
        var current = bitmap
        try {
            repeat(4) { attempt ->
                val output = ByteArrayOutputStream()
                current.compress(Bitmap.CompressFormat.JPEG, 70 - (attempt * 10), output)
                val bytes = output.toByteArray()
                if (bytes.size <= PhoneGalleryProtocolBounds.MAX_THUMBNAIL_BYTES) return bytes
                val width = (current.width * 0.75f).toInt().coerceAtLeast(1)
                val height = (current.height * 0.75f).toInt().coerceAtLeast(1)
                if (width == current.width && height == current.height) return null
                val smaller = Bitmap.createScaledBitmap(current, width, height, true)
                if (current !== bitmap) current.recycle()
                current = smaller
            }
            return null
        } finally {
            if (!bitmap.isRecycled) bitmap.recycle()
            if (current !== bitmap && !current.isRecycled) current.recycle()
        }
    }

    private fun queueTransfer(peerId: String, request: PhoneGalleryTransferRequestPayload) {
        val itemIds = request.itemIds.distinct()
        if (!mediaAccess().granted) {
            sendTransferResponse(peerId, request.batchId, false, "Photo and video access has not been granted on Android.", 0)
            return
        }
        if (itemIds.isEmpty() || itemIds.size > PhoneGalleryProtocolBounds.MAX_TRANSFER_ITEMS ||
            !isValidBatchId(request.batchId) ||
            request.purpose !in setOf(PURPOSE_DOWNLOAD, PURPOSE_PREVIEW, PURPOSE_SHARE) ||
            itemIds.any { it.toLongOrNull()?.let { id -> id > 0L } != true }
        ) {
            sendTransferResponse(peerId, request.batchId, false, "The selected gallery transfer is invalid.", 0)
            return
        }

        try {
            val mediaItems = itemIds.map { idString ->
                val id = idString.toLong()
                queryMediaItem(id)
            }
            if (mediaItems.any { it == null }) {
                sendTransferResponse(
                    peerId,
                    request.batchId,
                    false,
                    "A selected gallery item is no longer available.",
                    0,
                    ERROR_ITEM_UNAVAILABLE
                )
                return
            }
            val entries = mediaItems.mapIndexed { index, media ->
                requireNotNull(media)
                OutgoingEntry(
                    uriString = mediaUri(itemIds[index].toLong(), media.mediaType).toString(),
                    relativePath = if (itemIds.size > 1) FileNameSanitizer.sanitize(media.displayName) else null
                )
            }
            val queued = enqueueMediaEntries(peerId, entries, request.batchId)
            if (queued <= 0) {
                sendTransferResponse(peerId, request.batchId, false, "Could not queue the selected media.", 0)
                return
            }
            sendTransferResponse(peerId, request.batchId, true, "Queued $queued media item(s).", queued)
        } catch (error: SecurityException) {
            onDiagnosticLog("[PhoneGallery] Transfer access denied: ${error.message}")
            sendTransferResponse(peerId, request.batchId, false, "Android denied access to the selected media.", 0)
        } catch (error: IllegalArgumentException) {
            onDiagnosticLog("[PhoneGallery] Transfer request rejected: ${error.message}")
            sendTransferResponse(peerId, request.batchId, false, error.message ?: "Could not prepare media transfer.", 0)
        } catch (error: IllegalStateException) {
            onDiagnosticLog("[PhoneGallery] Transfer preparation failed: ${error.message}")
            sendTransferResponse(peerId, request.batchId, false, "Could not prepare the selected media.", 0)
        }
    }

    private fun queryMediaItem(id: Long): PhoneGalleryMediaPayload? {
        val selection = "${MediaStore.Files.FileColumns._ID} = ? AND ${MediaStore.Files.FileColumns.MEDIA_TYPE} IN (?, ?)"
        val args = arrayOf(
            id.toString(),
            MediaStore.Files.FileColumns.MEDIA_TYPE_IMAGE.toString(),
            MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO.toString()
        )
        val cursor = resolver.query(
            MediaStore.Files.getContentUri("external"),
            arrayOf(
                MediaStore.Files.FileColumns._ID,
                MediaStore.Files.FileColumns.MEDIA_TYPE,
                MediaStore.MediaColumns.DISPLAY_NAME,
                MediaStore.MediaColumns.MIME_TYPE,
                MediaStore.MediaColumns.SIZE,
                MediaStore.MediaColumns.DATE_MODIFIED,
                COLUMN_DATE_TAKEN,
                COLUMN_DURATION,
                COLUMN_WIDTH,
                COLUMN_HEIGHT,
                COLUMN_BUCKET_ID,
                COLUMN_BUCKET_NAME
            ),
            selection,
            args,
            null
        ) ?: return null
        return cursor.use { if (it.moveToFirst()) readMediaRows(it).firstOrNull() else null }
    }

    private fun mediaUri(id: Long, mediaType: String): Uri {
        val collection = if (mediaType == MEDIA_TYPE_VIDEO) {
            MediaStore.Video.Media.EXTERNAL_CONTENT_URI
        } else {
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI
        }
        return ContentUris.withAppendedId(collection, id)
    }

    private fun mediaAccess(): MediaAccess {
        fun granted(permission: String) =
            appContext.checkSelfPermission(permission) == android.content.pm.PackageManager.PERMISSION_GRANTED

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && android.os.Environment.isExternalStorageManager()) {
            return MediaAccess(true, SCOPE_FULL)
        }
        return when {
            Build.VERSION.SDK_INT >= 34 -> {
                val images = granted(Manifest.permission.READ_MEDIA_IMAGES)
                val videos = granted(Manifest.permission.READ_MEDIA_VIDEO)
                val selected = granted(Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED)
                when {
                    images && videos -> MediaAccess(true, SCOPE_FULL)
                    images || videos || selected -> MediaAccess(true, SCOPE_PARTIAL)
                    else -> MediaAccess(false, SCOPE_NONE)
                }
            }
            Build.VERSION.SDK_INT >= 33 -> {
                val images = granted(Manifest.permission.READ_MEDIA_IMAGES)
                val videos = granted(Manifest.permission.READ_MEDIA_VIDEO)
                when {
                    images && videos -> MediaAccess(true, SCOPE_FULL)
                    images || videos -> MediaAccess(true, SCOPE_PARTIAL)
                    else -> MediaAccess(false, SCOPE_NONE)
                }
            }
            else -> if (granted(Manifest.permission.READ_EXTERNAL_STORAGE)) {
                MediaAccess(true, SCOPE_FULL)
            } else {
                MediaAccess(false, SCOPE_NONE)
            }
        }
    }

    private fun isValidListRequest(request: PhoneGalleryListRequestPayload): Boolean =
        request.collection in COLLECTIONS &&
            request.searchQuery.orEmpty().length <= PhoneGalleryProtocolBounds.MAX_SEARCH_QUERY_LENGTH &&
            request.sortOrder in SORT_ORDERS &&
            request.offset in 0..PhoneGalleryProtocolBounds.MAX_OFFSET &&
            request.pageSize in 1..PhoneGalleryProtocolBounds.MAX_PAGE_SIZE &&
            isValidRequestId(request.requestId) &&
            (request.albumId == null || request.albumId.length <= MAX_ALBUM_ID_LENGTH)

    private fun applySortOrder(queryArgs: Bundle, sortOrder: String) {
        val descending = sortOrder.endsWith("_desc")
        when (sortOrder.removeSuffix("_desc").removeSuffix("_asc")) {
            "date" -> {
                val sqlOrder = phoneGalleryDateSortOrderSql(sortOrder)
                    ?: throw IllegalArgumentException("Unsupported gallery date sort order.")
                queryArgs.putString(ContentResolver.QUERY_ARG_SQL_SORT_ORDER, sqlOrder)
            }
            "name" -> {
                queryArgs.putStringArray(
                    ContentResolver.QUERY_ARG_SORT_COLUMNS,
                    arrayOf(MediaStore.MediaColumns.DISPLAY_NAME, MediaStore.Files.FileColumns._ID)
                )
                queryArgs.putInt(
                    ContentResolver.QUERY_ARG_SORT_DIRECTION,
                    if (descending) ContentResolver.QUERY_SORT_DIRECTION_DESCENDING
                    else ContentResolver.QUERY_SORT_DIRECTION_ASCENDING
                )
            }
            "size" -> {
                queryArgs.putStringArray(
                    ContentResolver.QUERY_ARG_SORT_COLUMNS,
                    arrayOf(MediaStore.MediaColumns.SIZE, MediaStore.Files.FileColumns._ID)
                )
                queryArgs.putInt(
                    ContentResolver.QUERY_ARG_SORT_DIRECTION,
                    if (descending) ContentResolver.QUERY_SORT_DIRECTION_DESCENDING
                    else ContentResolver.QUERY_SORT_DIRECTION_ASCENDING
                )
            }
            else -> throw IllegalArgumentException("Unsupported gallery sort order.")
        }
    }

    private fun escapeLike(value: String): String =
        value.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")

    private fun isValidRequestId(value: String): Boolean =
        value.length in 1..64 && value.all { it.isLetterOrDigit() || it == '-' || it == '_' }

    private fun isValidBatchId(value: String): Boolean = isValidRequestId(value)

    private fun sendListError(peerId: String, request: PhoneGalleryListRequestPayload, message: String) {
        send(
            peerId,
            MessageTypes.PHONE_GALLERY_LIST_RESPONSE,
            PhoneGalleryListResponsePayload(
                collection = request.collection,
                albumId = request.albumId,
                items = emptyList(),
                success = false,
                error = message,
                requestId = request.requestId,
                offset = request.offset.coerceAtLeast(0),
                hasMore = false
            )
        )
    }

    private fun sendAlbumsError(peerId: String, requestId: String, message: String) =
        send(
            peerId,
            MessageTypes.PHONE_GALLERY_ALBUMS_RESPONSE,
            PhoneGalleryAlbumsResponsePayload(emptyList(), success = false, error = message, requestId = requestId)
        )

    private fun sendThumbnailError(
        peerId: String,
        request: PhoneGalleryThumbnailRequestPayload,
        message: String
    ) = send(
        peerId,
        MessageTypes.PHONE_GALLERY_THUMBNAIL_RESPONSE,
        PhoneGalleryThumbnailResponsePayload(
            itemId = request.itemId.take(64),
            requestId = request.requestId.take(64),
            error = message
        )
    )

    private fun sendTransferResponse(
        peerId: String,
        batchId: String,
        accepted: Boolean,
        message: String,
        queuedCount: Int,
        errorCode: String? = null
    ) = send(
        peerId,
        MessageTypes.PHONE_GALLERY_TRANSFER_RESPONSE,
        PhoneGalleryTransferResponsePayload(accepted, message, batchId, queuedCount, errorCode)
    )

    private fun send(peerId: String, type: String, payload: Any) {
        val json = when (payload) {
            is PhoneGalleryAccessStatusPayload -> ProtocolJson.json.encodeToJsonElement(payload)
            is PhoneGalleryListResponsePayload -> ProtocolJson.json.encodeToJsonElement(payload)
            is PhoneGalleryAlbumsResponsePayload -> ProtocolJson.json.encodeToJsonElement(payload)
            is PhoneGalleryThumbnailResponsePayload -> ProtocolJson.json.encodeToJsonElement(payload)
            is PhoneGalleryTransferResponsePayload -> ProtocolJson.json.encodeToJsonElement(payload)
            else -> return
        }
        if (!sendControlJson(peerId, type, json)) {
            onDiagnosticLog("[PhoneGallery] Could not send $type.")
        }
    }

    private fun Cursor.getStringOrNull(column: String): String? {
        val index = getColumnIndex(column)
        return if (index >= 0 && !isNull(index)) getString(index) else null
    }

    private fun Cursor.getLongOrNull(column: String): Long? {
        val index = getColumnIndex(column)
        return if (index >= 0 && !isNull(index)) getLong(index) else null
    }

    private fun Cursor.getIntOrNull(column: String): Int? {
        val index = getColumnIndex(column)
        return if (index >= 0 && !isNull(index)) getInt(index) else null
    }

    private data class MediaAccess(val granted: Boolean, val scope: String)

    private data class MutableAlbum(
        val id: String,
        val name: String,
        var count: Int,
        val coverItemId: String,
        val coverMediaType: String
    )

    private companion object {
        const val COLLECTION_ALL = "all"
        const val COLLECTION_IMAGES = "images"
        const val COLLECTION_VIDEOS = "videos"
        const val COLLECTION_CAMERA = "camera"
        const val COLLECTION_SCREENSHOTS = "screenshots"
        const val COLLECTION_ALBUM = "album"
        val COLLECTIONS = setOf(
            COLLECTION_ALL,
            COLLECTION_IMAGES,
            COLLECTION_VIDEOS,
            COLLECTION_CAMERA,
            COLLECTION_SCREENSHOTS,
            COLLECTION_ALBUM
        )
        val SORT_ORDERS = setOf("date_desc", "date_asc", "name_asc", "name_desc", "size_asc", "size_desc")
        const val MEDIA_TYPE_IMAGE = "image"
        const val MEDIA_TYPE_VIDEO = "video"
        const val PURPOSE_DOWNLOAD = "download"
        const val PURPOSE_PREVIEW = "preview"
        const val PURPOSE_SHARE = "share"
        const val ERROR_ITEM_UNAVAILABLE = "item_unavailable"
        const val SCOPE_FULL = "full"
        const val SCOPE_PARTIAL = "partial"
        const val SCOPE_NONE = "none"
        const val CAMERA_BUCKET_NAME = "camera"
        const val COLUMN_DATE_TAKEN = "datetaken"
        const val COLUMN_DURATION = "duration"
        const val COLUMN_WIDTH = "width"
        const val COLUMN_HEIGHT = "height"
        const val COLUMN_BUCKET_ID = "bucket_id"
        const val COLUMN_BUCKET_NAME = "bucket_display_name"
        const val COLUMN_DISPLAY_NAME = "display_name"
        const val MAX_ALBUM_ID_LENGTH = 128
        const val MAX_MEDIA_NAME_LENGTH = 180
        const val MAX_MIME_TYPE_LENGTH = 96
        const val MAX_ALBUM_NAME_LENGTH = 96
        const val THUMBNAIL_SIZE = 128
        const val MAX_CACHED_THUMBNAILS = 128
    }
}

internal fun phoneGalleryDateSortOrderSql(sortOrder: String): String? {
    val direction = when (sortOrder) {
        "date_desc" -> "DESC"
        "date_asc" -> "ASC"
        else -> return null
    }
    val dateExpression =
        "COALESCE(NULLIF(datetaken, 0), NULLIF(${MediaStore.MediaColumns.DATE_MODIFIED}, 0) * 1000, 0)"
    return "$dateExpression $direction, ${MediaStore.Files.FileColumns._ID} $direction"
}
