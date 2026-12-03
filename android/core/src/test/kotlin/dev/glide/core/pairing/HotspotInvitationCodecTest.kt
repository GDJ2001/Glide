package dev.glide.core.pairing

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Test
import java.time.Instant
import java.util.Base64

class HotspotInvitationCodecTest {
    @Test
    fun wrapsAnOrdinaryPinnedInvitationAndRejectsExpiry() {
        val expiry = Instant.parse("2030-01-01T00:00:00Z")
        val transfer = LanInvitation(
            invitationId = "a116375a-2bc8-40c7-98aa-8799ab2367de",
            presence = "aa".repeat(16),
            name = "Demo peer",
            platform = "android",
            endpoints = listOf(LanEndpoint("192.168.49.1", 42424)),
            spkiSha256 = "4a".repeat(32),
            token = Base64.getUrlEncoder().withoutPadding().encodeToString(ByteArray(32) { 7 }),
            expiresAt = expiry.epochSecond.toString()
        )
        val hotspot = HotspotInvitation("Glide Test", "example-password", transfer)
        val uri = HotspotInvitationCodec.encode(hotspot)
        val decoded = HotspotInvitationCodec.decode(uri, expiry.minusSeconds(1))
        assertEquals(hotspot.ssid, decoded.ssid)
        assertEquals(hotspot.passphrase, decoded.passphrase)
        assertEquals(transfer.spkiSha256, decoded.pairing.spkiSha256)
        assertFalse(decoded.toString().contains(hotspot.passphrase))
        assertFalse(decoded.toString().contains(transfer.token))
        assertThrows(IllegalArgumentException::class.java) { HotspotInvitationCodec.decode(uri, expiry) }
        assertThrows(IllegalArgumentException::class.java) {
            HotspotInvitationCodec.decode("$uri=", expiry.minusSeconds(1))
        }
    }

    @Test
    fun supportsSenderRoleAndSecurityModesPreservingDefaults() {
        val expiry = Instant.parse("2030-01-01T00:00:00Z")
        val transfer = LanInvitation(
            invitationId = "b227486b-3cd9-41d8-a9bb-9800bc3478ef",
            presence = "bb".repeat(16),
            name = "Sender Phone",
            platform = "android",
            endpoints = listOf(LanEndpoint("192.168.49.1", 43434)),
            spkiSha256 = "5b".repeat(32),
            token = Base64.getUrlEncoder().withoutPadding().encodeToString(ByteArray(32) { 9 }),
            expiresAt = expiry.epochSecond.toString()
        )
        val senderHotspot = HotspotInvitation(
            ssid = "DIRECT-GL-123456",
            passphrase = "secret-password-99",
            pairing = transfer,
            hostRole = HotspotInvitationCodec.ROLE_SENDER,
            security = HotspotInvitationCodec.SECURITY_WPA2
        )
        val decodedSender = HotspotInvitationCodec.decode(
            HotspotInvitationCodec.encode(senderHotspot),
            expiry.minusSeconds(1)
        )
        assertEquals(HotspotInvitationCodec.ROLE_SENDER, decodedSender.hostRole)
        assertEquals(HotspotInvitationCodec.SECURITY_WPA2, decodedSender.security)

        val openHotspot = HotspotInvitation(
            ssid = "OpenHotspot",
            passphrase = "",
            pairing = transfer,
            hostRole = HotspotInvitationCodec.ROLE_SENDER,
            security = HotspotInvitationCodec.SECURITY_OPEN
        )
        val decodedOpen = HotspotInvitationCodec.decode(
            HotspotInvitationCodec.encode(openHotspot),
            expiry.minusSeconds(1)
        )
        assertEquals("", decodedOpen.passphrase)
        assertEquals(HotspotInvitationCodec.SECURITY_OPEN, decodedOpen.security)
        assertEquals(HotspotInvitationCodec.ROLE_SENDER, decodedOpen.hostRole)

        assertThrows(IllegalArgumentException::class.java) {
            HotspotInvitation("OpenHotspot", "non-empty", transfer, security = HotspotInvitationCodec.SECURITY_OPEN)
        }
        assertThrows(IllegalArgumentException::class.java) {
            HotspotInvitation("Wpa2Hotspot", "short", transfer, security = HotspotInvitationCodec.SECURITY_WPA2)
        }
    }
}
