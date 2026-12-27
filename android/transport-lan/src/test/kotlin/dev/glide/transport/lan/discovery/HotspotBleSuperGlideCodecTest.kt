package dev.glide.transport.lan.discovery

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.nio.charset.StandardCharsets

class HotspotBleSuperGlideCodecTest {

    @Test
    fun decodeSuperGlideSsidBeacon_roundTripsCompactWindowsGoldenVectors() {
        assertEquals(
            "GLIDE-BR1-7K3M-LAPTOP-0DL5ABDM",
            HotspotBleSignaler.decodeSuperGlideSsidBeacon("G17K3MLAPTOP-0DL5ABDM".toByteArray(StandardCharsets.US_ASCII))
        )
        // Maximum 32-char SSID (17-char slug) fits in 23 bytes.
        val maxPayload = "G17K3MMy-Ultra-Long-Wor".toByteArray(StandardCharsets.US_ASCII)
        assertEquals(23, maxPayload.size)
        assertEquals(
            "GLIDE-BR1-7K3M-My-Ultra-Long-Wor",
            HotspotBleSignaler.decodeSuperGlideSsidBeacon(maxPayload)
        )
        assertEquals(
            "GLIDE-BR1-AB23-PC",
            HotspotBleSignaler.decodeSuperGlideSsidBeacon("G1AB23PC".toByteArray(StandardCharsets.US_ASCII))
        )
    }

    @Test
    fun decodeSuperGlideSsidBeacon_rejectsInvalidAndOversizedPayloads() {
        assertNull(HotspotBleSignaler.decodeSuperGlideSsidBeacon(byteArrayOf()))
        assertNull(HotspotBleSignaler.decodeSuperGlideSsidBeacon("GLB1GLIDE-BR1-7K3M-PC".toByteArray(StandardCharsets.US_ASCII)))
        assertNull(HotspotBleSignaler.decodeSuperGlideSsidBeacon("G17K3M".toByteArray(StandardCharsets.US_ASCII)))
        assertNull(HotspotBleSignaler.decodeSuperGlideSsidBeacon("G17K3MToo-Long-Slug-12345".toByteArray(StandardCharsets.US_ASCII)))
        assertNull(HotspotBleSignaler.decodeSuperGlideSsidBeacon("G17K3MBad_Slug".toByteArray(StandardCharsets.US_ASCII)))
    }
}
