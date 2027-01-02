package dev.glide.core.pairing

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test

class GlideHotspotBridgeCodecTest {

    @Test
    fun matchesCSharpGoldenVectorsByteForByte() {
        val laptop = GlideHotspotBridgeCodec.createSessionCredentials("LAPTOP-0DL5ABDM", "7K3M")
        assertEquals("GLIDE-BR1-7K3M-LAPTOP-0DL5ABDM", laptop.ssid)
        assertEquals("KVNiqgGhrigV2Yiq", laptop.passphrase)
        assertEquals("LAPTOP-0DL5ABDM", laptop.hostDisplayName)
        assertEquals("7K3M", laptop.sessionNonce)
        assertEquals(HotspotInvitationCodec.SECURITY_WPA2, laptop.security)

        val longName = GlideHotspotBridgeCodec.createSessionCredentials(
            "My Ultra-Long Workstation Café_2026!! Name",
            "7K3M"
        )
        assertEquals("GLIDE-BR1-7K3M-My-Ultra-Long-Wor", longName.ssid)
        assertEquals("gwTMxA4ASS2RCHH8", longName.passphrase)
        assertEquals("My-Ultra-Long-Wor", longName.hostDisplayName)

        val blankName = GlideHotspotBridgeCodec.createSessionCredentials("   !!!   ", "AB23")
        assertEquals("GLIDE-BR1-AB23-PC", blankName.ssid)
        assertEquals("FQEpx6uVYJ8ZwnvN", blankName.passphrase)
        assertEquals("PC", blankName.hostDisplayName)
    }

    @Test
    fun tryParseBridgeSsidValidatesStrictWireFormat() {
        val valid = GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3M-LAPTOP-0DL5ABDM")
        assertNotNull(valid)
        assertEquals("LAPTOP-0DL5ABDM", valid?.hostDisplayName)
        assertEquals("7K3M", valid?.sessionNonce)

        assertNotNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-2345-A"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-1234"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("LAPTOP-0DL5ABDM 7510"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3-TOO-SHORT-NONCE"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3M-"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3M-THIS-SLUG-IS-WAY-TOO-LONG"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("GLIDE-BR1-7K3M-Bad\nChar"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid(null))
    }

    @Test
    fun deriveBridgePassphraseRejectsNonBridgeSsids() {
        assertThrows(IllegalArgumentException::class.java) {
            GlideHotspotBridgeCodec.deriveBridgePassphrase("LAPTOP-0DL5ABDM 7510")
        }
    }

    @Test
    fun phoneDirectPrefix_validatesFormatAndMatchesCrossPlatformDerivation() {
        val phone = GlideHotspotBridgeCodec.createPhoneDirectSessionCredentials("OPPO Reno7 5G", "8K4P")
        assertEquals("DIRECT-GL-8K4P-OPPO-Reno7-5G", phone.ssid)
        assertEquals("OPPO-Reno7-5G", phone.hostDisplayName)
        assertEquals("8K4P", phone.sessionNonce)
        assertEquals(GlideBridgeHostPlatform.Phone, phone.hostPlatform)
        assertEquals(HotspotInvitationCodec.SECURITY_WPA2, phone.security)
        assertEquals(16, phone.passphrase.length)
        assertEquals(phone.passphrase, GlideHotspotBridgeCodec.deriveBridgePassphrase(phone.ssid))

        val parsed = GlideHotspotBridgeCodec.tryParseBridgeSsid(phone.ssid)
        assertNotNull(parsed)
        assertEquals(GlideBridgeHostPlatform.Phone, parsed?.hostPlatform)
        assertEquals("8K4P", parsed?.sessionNonce)
        assertEquals("OPPO-Reno7-5G", parsed?.hostDisplayName)

        val blankPhone = GlideHotspotBridgeCodec.createPhoneDirectSessionCredentials("   ", "AB23")
        assertEquals("DIRECT-GL-AB23-Phone", blankPhone.ssid)
        assertEquals("Phone", blankPhone.hostDisplayName)

        // Legacy unstructured DIRECT-GL-* SSIDs must NOT match deterministic bridge format.
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("DIRECT-GL-AB"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("DIRECT-GL-123456"))
        assertNull(GlideHotspotBridgeCodec.tryParseBridgeSsid("DIRECT-GL-8K4P-"))
    }
}
