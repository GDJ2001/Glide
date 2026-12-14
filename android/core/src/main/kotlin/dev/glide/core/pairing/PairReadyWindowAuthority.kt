package dev.glide.core.pairing

import java.io.Closeable
import java.nio.charset.StandardCharsets
import java.security.SecureRandom
import java.util.Base64
import java.util.UUID

/**
 * Pure Kotlin JVM authority governing one 120-second Ready-to-pair window for Profile 2
 * (`spake2-pin-v1` and `qr-token-v2`), matching Desktop's `PairReadyWindowAuthority`.
 */
class PairReadyWindowAuthority(
    val presenceId: String,
    deviceName: String,
    platform: String,
    endpoints: List<LanEndpoint>,
    serverSpkiSha256Hex: String,
    ttlSeconds: Int = MAX_WINDOW_SECONDS,
    fixedPinForTest: String? = null,
    private val nowMsProvider: () -> Long = { System.currentTimeMillis() }
) : Closeable {

    private val lock = Any()
    private var pinAsciiBytes: ByteArray
    private var failedAttempts = 0
    private var consumed = false
    private var cancelled = false

    val formattedPinDisplay: String
    val qrInvitation: LanPairV2Invitation
    val qrInvitationUri: String
    val expiresAtEpochMs: Long

    init {
        val clampedTtl = ttlSeconds.coerceIn(1, MAX_WINDOW_SECONDS)
        val nowMs = nowMsProvider()
        expiresAtEpochMs = nowMs + clampedTtl * 1_000L

        val rawPin = fixedPinForTest ?: "%06d".format(secureRandom.nextInt(1_000_000))
        require(rawPin.length == 6 && rawPin.all { it in '0'..'9' }) {
            "Pairing PIN must be exactly 6 ASCII digits."
        }
        pinAsciiBytes = rawPin.toByteArray(StandardCharsets.US_ASCII)
        formattedPinDisplay = "${rawPin.substring(0, 3)} ${rawPin.substring(3, 6)}"

        val tokenBytes = ByteArray(32).also { secureRandom.nextBytes(it) }
        val tokenBase64Url = Base64.getUrlEncoder().withoutPadding().encodeToString(tokenBytes)
        tokenBytes.fill(0)

        val expiresAtSec = ((nowMs / 1_000L) + clampedTtl).toString()
        val draft = LanPairV2Invitation(
            invitationId = UUID.randomUUID().toString().lowercase(),
            presence = presenceId,
            name = deviceName.trim().ifEmpty { "Glide Device" },
            platform = platform,
            endpoints = endpoints,
            spkiSha256 = serverSpkiSha256Hex.lowercase(),
            token = tokenBase64Url,
            expiresAt = expiresAtSec,
            ttlSeconds = clampedTtl
        )
        val encoded = InvitationCodec.encodePairV2(draft)
        qrInvitationUri = encoded
        qrInvitation = InvitationCodec.decodePairV2(encoded)
    }

    fun isActive(): Boolean = synchronized(lock) {
        !cancelled && !consumed && failedAttempts < MAX_PIN_ATTEMPTS_PER_WINDOW &&
            nowMsProvider() <= expiresAtEpochMs
    }

    fun remainingSeconds(): Int = synchronized(lock) {
        if (cancelled || consumed || failedAttempts >= MAX_PIN_ATTEMPTS_PER_WINDOW) return 0
        val diffMs = expiresAtEpochMs - nowMsProvider()
        if (diffMs <= 0L) 0 else ((diffMs + 999L) / 1_000L).toInt()
    }

    fun currentFailedAttempts(): Int = synchronized(lock) { failedAttempts }

    fun copyPinBytes(): ByteArray? = synchronized(lock) {
        if (!isActive() || pinAsciiBytes.isEmpty()) null else pinAsciiBytes.copyOf()
    }

    /**
     * Records a failed PIN attempt and invalidates the window upon reaching [MAX_PIN_ATTEMPTS_PER_WINDOW].
     * Returns true if the window was just invalidated.
     */
    fun recordFailedPinAttempt(): Boolean = synchronized(lock) {
        failedAttempts++
        if (failedAttempts >= MAX_PIN_ATTEMPTS_PER_WINDOW) {
            zeroPinLocked()
            true
        } else {
            false
        }
    }

    fun tryConsumeSuccess(): Boolean = synchronized(lock) {
        if (!isActive()) return false
        consumed = true
        zeroPinLocked()
        true
    }

    fun cancel() {
        synchronized(lock) {
            cancelled = true
            zeroPinLocked()
        }
    }

    override fun close() {
        cancel()
    }

    private fun zeroPinLocked() {
        if (pinAsciiBytes.isNotEmpty()) {
            pinAsciiBytes.fill(0)
        }
    }

    companion object {
        const val MAX_WINDOW_SECONDS = LanPairV2Invitation.MAX_TTL_SECONDS
        const val MAX_PIN_ATTEMPTS_PER_WINDOW = 3
        private val secureRandom = SecureRandom()
    }
}
