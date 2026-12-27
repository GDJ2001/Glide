package dev.glide.data.source

import org.junit.Assert.assertEquals
import org.junit.Test

class LocalMediaRepositoryDedupTest {

    private data class StubMedia(
        val uri: String,
        val displayName: String,
        val sizeBytes: Long,
        val dateModifiedSec: Long,
        val sourceLabel: String
    )

    @Test
    fun `dedupeByMetadata removes duplicate Downloads and Files entries with matching metadata`() {
        val downloadsEntry = StubMedia(
            uri = "content://media/external/downloads/10",
            displayName = "pack-item-10.txt",
            sizeBytes = 91L,
            dateModifiedSec = 1_798_330_000L,
            sourceLabel = "Downloads"
        )
        val filesDuplicate = downloadsEntry.copy(
            uri = "content://media/external/file/10",
            displayName = "Pack-Item-10.txt",
            sourceLabel = "Files"
        )
        val uniqueEntry = downloadsEntry.copy(
            uri = "content://media/external/file/9",
            displayName = "pack-item-09.txt",
            sizeBytes = 90L,
            sourceLabel = "Files"
        )

        val deduped = LocalMediaRepository.dedupeByMetadata(
            entries = listOf(downloadsEntry, filesDuplicate, uniqueEntry),
            uriKeyOf = { it.uri },
            displayNameOf = { it.displayName },
            sizeBytesOf = { it.sizeBytes },
            dateModifiedSecOf = { it.dateModifiedSec }
        )

        assertEquals(2, deduped.size)
        assertEquals("Downloads", deduped[0].sourceLabel)
        assertEquals("pack-item-09.txt", deduped[1].displayName)
    }
}
