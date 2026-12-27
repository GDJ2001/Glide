package dev.glide.core.pairing

import java.security.SecureRandom
import java.text.Normalizer
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

data class GlideBridgeCredentials(
    val ssid: String,
    val passphrase: String,
    val hostDisplayName: String,
    val sessionNonce: String,
    val security: String
)

data class GlideBridgeBeaconInfo(
    val ssid: String,
    val hostDisplayName: String,
    val sessionNonce: String
)

/**
 * Pure Kotlin JVM protocol codec for Glide Direct Bridge (`GLIDE-BR1-<Nonce4>-<HostSlug>`).
 * Matches `Glide.Core.Pairing.GlideHotspotBridgeCodec` byte-for-byte so Android phones and
 * Windows/Linux laptops can associate over offline hotspots with zero password typing.
 *
 * Security boundary: the derived passphrase only establishes the Layer-2 wireless link
 * (equivalent to plugging in an Ethernet cable). TLS 1.3 SPKI certificate pinning, 6-digit
 * pairing verification, transfer consent, and SHA-256 quarantine verification remain enforced
 * strictly at Layer 4/7.
 */
object GlideHotspotBridgeCodec {
    const val SSID_PREFIX = "GLIDE-BR1-"
    const val MAX_SSID_BYTES = 32
    const val NONCE_LENGTH = 4
    const val DERIVED_PASSPHRASE_LENGTH = 16
    const val MAX_SLUG_LENGTH = 17

    private const val NONCE_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
    private const val PASSPHRASE_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789"
    private const val HMAC_ALGORITHM = "HmacSHA256"

    private val DOMAIN_KEY_BYTES =
        "Glide.DirectBridge.V1.WPA2KeyDerivation".toByteArray(Charsets.UTF_8)
    private val secureRandom = SecureRandom()

    fun sanitizeHostSlug(rawName: String?): String {
        if (rawName.isNullOrBlank()) return "PC"

        val decomposed = Normalizer.normalize(rawName.trim(), Normalizer.Form.NFD)
        val sb = StringBuilder(minOf(MAX_SLUG_LENGTH, decomposed.length))
        var previousHyphen = false

        for (ch in decomposed) {
            when {
                isAsciiLetterOrDigit(ch) -> {
                    sb.append(ch)
                    previousHyphen = false
                    if (sb.length >= MAX_SLUG_LENGTH) break
                }
                ch == ' ' || ch == '-' || ch == '_' -> {
                    if (sb.isNotEmpty() && !previousHyphen) {
                        sb.append('-')
                        previousHyphen = true
                        if (sb.length >= MAX_SLUG_LENGTH) break
                    }
                }
            }
        }

        val slug = sb.toString().trim('-')
        return if (slug.isEmpty()) "PC" else slug
    }

    fun createSessionCredentials(
        hostDeviceName: String?,
        nonceOverride: String? = null
    ): GlideBridgeCredentials {
        val nonce = normalizeOrGenerateNonce(nonceOverride)
        val slug = sanitizeHostSlug(hostDeviceName)
        val ssid = "$SSID_PREFIX$nonce-$slug"
        val passphrase = deriveBridgePassphrase(ssid)
        return GlideBridgeCredentials(
            ssid = ssid,
            passphrase = passphrase,
            hostDisplayName = slug,
            sessionNonce = nonce,
            security = HotspotInvitationCodec.SECURITY_WPA2
        )
    }

    fun tryParseBridgeSsid(ssid: String?): GlideBridgeBeaconInfo? {
        if (ssid.isNullOrEmpty()) return null
        if (ssid.toByteArray(Charsets.UTF_8).size > MAX_SSID_BYTES) return null
        if (ssid.any { it.isISOControl() }) return null
        if (!ssid.startsWith(SSID_PREFIX)) return null

        val minLength = SSID_PREFIX.length + NONCE_LENGTH + 2
        if (ssid.length < minLength) return null

        val nonceStart = SSID_PREFIX.length
        val nonce = ssid.substring(nonceStart, nonceStart + NONCE_LENGTH)
        if (nonce.any { !isAsciiLetterOrDigit(it) }) return null

        if (ssid[nonceStart + NONCE_LENGTH] != '-') return null

        val slug = ssid.substring(nonceStart + NONCE_LENGTH + 1)
        if (slug.length !in 1..MAX_SLUG_LENGTH) return null
        if (slug.any { !isAsciiLetterOrDigit(it) && it != '-' }) return null

        return GlideBridgeBeaconInfo(
            ssid = ssid,
            hostDisplayName = slug,
            sessionNonce = nonce
        )
    }

    fun tryGetSessionTag(ssid: String?): String? =
        tryParseBridgeSsid(ssid)?.sessionNonce

    fun deriveBridgePassphrase(bridgeSsid: String): String {
        require(tryParseBridgeSsid(bridgeSsid) != null) {
            "Invalid Glide Direct Bridge SSID '$bridgeSsid'."
        }

        val mac = Mac.getInstance(HMAC_ALGORITHM)
        mac.init(SecretKeySpec(DOMAIN_KEY_BYTES, HMAC_ALGORITHM))
        val hash = mac.doFinal(bridgeSsid.toByteArray(Charsets.UTF_8))

        val chars = CharArray(DERIVED_PASSPHRASE_LENGTH)
        for (i in chars.indices) {
            // Match C# unsigned byte modulo semantics (0..255).
            val unsignedByte = hash[i].toInt() and 0xFF
            chars[i] = PASSPHRASE_ALPHABET[unsignedByte % PASSPHRASE_ALPHABET.length]
        }
        return String(chars)
    }

    private fun normalizeOrGenerateNonce(nonceOverride: String?): String {
        if (nonceOverride == null) {
            val chars = CharArray(NONCE_LENGTH)
            for (i in chars.indices) {
                chars[i] = NONCE_ALPHABET[secureRandom.nextInt(NONCE_ALPHABET.length)]
            }
            return String(chars)
        }

        val trimmed = nonceOverride.trim().uppercase()
        require(trimmed.length == NONCE_LENGTH && trimmed.all(::isAsciiLetterOrDigit)) {
            "Bridge session nonce must be 4 ASCII letters or digits."
        }
        return trimmed
    }

    private fun isAsciiLetterOrDigit(ch: Char): Boolean =
        ch in 'A'..'Z' || ch in 'a'..'z' || ch in '0'..'9'
}
