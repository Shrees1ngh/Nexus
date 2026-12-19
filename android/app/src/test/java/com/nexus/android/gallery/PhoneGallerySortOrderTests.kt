package com.nexus.android.gallery

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class PhoneGallerySortOrderTests {
    @Test
    fun newestAndOldestSortUseTakenTimeWithModifiedTimeFallback() {
        assertEquals(
            "COALESCE(NULLIF(datetaken, 0), NULLIF(date_modified, 0) * 1000, 0) DESC, _id DESC",
            phoneGalleryDateSortOrderSql("date_desc")
        )
        assertEquals(
            "COALESCE(NULLIF(datetaken, 0), NULLIF(date_modified, 0) * 1000, 0) ASC, _id ASC",
            phoneGalleryDateSortOrderSql("date_asc")
        )
        assertNull(phoneGalleryDateSortOrderSql("name_asc"))
    }
}
