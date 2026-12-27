package dev.glide.core.pairing

import dev.glide.core.protocol.StrictJsonParser
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.put
import java.time.Instant
import java.util.Base64

class HotspotInvitation private constructor(
    val ssid: String,
    val passphrase: String,
    val transferPairing: LanInvitation?,
    val pairOnlyPairing: LanPairV2Invitation?,
    val hostRole: String,
    val security: String
) {
    constructor(
        ssid: String,
        passphrase: String,
        pairing: LanInvitation,
        hostRole: String = HotspotInvitationCodec.ROLE_RECEIVER,
        security: String = HotspotInvitationCodec.SECURITY_WPA2
    ) : this(
        ssid = ssid,
        passphrase = passphrase,
        transferPairing = pairing,
        pairOnlyPairing = null,
        hostRole = hostRole,
        security = security
    ) {
        require(hostRole == HotspotInvitationCodec.ROLE_SENDER || hostRole == HotspotInvitationCodec.ROLE_RECEIVER)
    }

    init {
        require((transferPairing == null) != (pairOnlyPairing == null))
        require(ssid.isNotBlank() && ssid.none(Char::isISOControl) &&
            ssid.encodeToByteArray(throwOnInvalidSequence = true).size <= 32)
        require(
            hostRole == HotspotInvitationCodec.ROLE_SENDER ||
                hostRole == HotspotInvitationCodec.ROLE_RECEIVER ||
                hostRole == HotspotInvitationCodec.ROLE_PAIR_ONLY
        )
        require(
            security == HotspotInvitationCodec.SECURITY_WPA2 ||
                security == HotspotInvitationCodec.SECURITY_WPA3 ||
                security == HotspotInvitationCodec.SECURITY_OPEN
        )
        if (security == HotspotInvitationCodec.SECURITY_OPEN) {
            require(passphrase.isEmpty())
        } else {
            require(passphrase.length in 8..63 && passphrase.all { it in ' '..'~' })
        }
    }

    val isPairOnly: Boolean
        get() = pairOnlyPairing != null

    val pairing: LanInvitation
        get() = transferPairing
            ?: throw IllegalStateException("Pair-only hotspot invitation carries pairOnlyPairing (glide://pair/v2), not LanInvitation.")

    val invitationId: String
        get() = pairOnlyPairing?.invitationId ?: transferPairing!!.invitationId

    val peerDisplayName: String
        get() = pairOnlyPairing?.name ?: transferPairing!!.name

    val expiresAt: String
        get() = pairOnlyPairing?.expiresAt ?: transferPairing!!.expiresAt

    val spkiSha256: String
        get() = pairOnlyPairing?.spkiSha256 ?: transferPairing!!.spkiSha256

    val targetEndpoints: List<LanEndpoint>
        get() = pairOnlyPairing?.endpoints ?: transferPairing!!.endpoints

    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is HotspotInvitation) return false
        return ssid == other.ssid &&
            passphrase == other.passphrase &&
            transferPairing == other.transferPairing &&
            pairOnlyPairing == other.pairOnlyPairing &&
            hostRole == other.hostRole &&
            security == other.security
    }

    override fun hashCode(): Int {
        var result = ssid.hashCode()
        result = 31 * result + passphrase.hashCode()
        result = 31 * result + (transferPairing?.hashCode() ?: 0)
        result = 31 * result + (pairOnlyPairing?.hashCode() ?: 0)
        result = 31 * result + hostRole.hashCode()
        result = 31 * result + security.hashCode()
        return result
    }

    override fun toString(): String = "HotspotInvitation(credentials=redacted, pairing=redacted)"

    companion object {
        fun forPairOnly(
            ssid: String,
            passphrase: String,
            pairOnlyPairing: LanPairV2Invitation,
            security: String = HotspotInvitationCodec.SECURITY_WPA2
        ): HotspotInvitation = HotspotInvitation(
            ssid = ssid,
            passphrase = passphrase,
            transferPairing = null,
            pairOnlyPairing = pairOnlyPairing,
            hostRole = HotspotInvitationCodec.ROLE_PAIR_ONLY,
            security = security
        )
    }
}

object HotspotInvitationCodec {
    const val PREFIX = "glide://hotspot/v1#"
    const val ROLE_SENDER = "sender"
    const val ROLE_RECEIVER = "receiver"
    const val ROLE_PAIR_ONLY = "pair"
    const val SECURITY_WPA2 = "wpa2"
    const val SECURITY_WPA3 = "wpa3"
    const val SECURITY_OPEN = "open"
    private const val MAX_BYTES = 2048
    private val encoding = Base64.getUrlEncoder().withoutPadding()
    private val tokenPattern = Regex("[A-Za-z0-9_-]+")
    private val requiredKeys = setOf("v", "ssid", "psk", "pair")
    private val allowedKeys = setOf("v", "ssid", "psk", "pair", "role", "sec")

    fun encode(invitation: HotspotInvitation): String {
        val encodedPair = if (invitation.isPairOnly) {
            InvitationCodec.encodePairV2(invitation.pairOnlyPairing!!)
        } else {
            InvitationCodec.encode(invitation.transferPairing!!)
        }
        val json = buildJsonObject {
            put("v", 1)
            put("ssid", invitation.ssid)
            put("psk", invitation.passphrase)
            put("pair", encodedPair)
            if (invitation.hostRole != ROLE_RECEIVER) {
                put("role", invitation.hostRole)
            }
            if (invitation.security != SECURITY_WPA2) {
                put("sec", invitation.security)
            }
        }.toString().encodeToByteArray(throwOnInvalidSequence = true)
        require(json.size <= MAX_BYTES)
        return PREFIX + encoding.encodeToString(json)
    }

    fun decode(value: String, now: Instant = Instant.now(), clockSkewGraceSeconds: Long = 0L): HotspotInvitation {
        require(value.startsWith(PREFIX) && value.length <= PREFIX.length + (MAX_BYTES * 4 + 2) / 3)
        val token = value.removePrefix(PREFIX)
        require(tokenPattern.matches(token))
        val bytes = Base64.getUrlDecoder().decode(token)
        require(bytes.size <= MAX_BYTES && encoding.encodeToString(bytes) == token)
        val json = StrictJsonParser(bytes.decodeToString(throwOnInvalidSequence = true), maxDepth = 2).parse()
        require(requiredKeys.all { it in json.keys } && json.keys.all { it in allowedKeys })
        val version = json["v"] as? JsonPrimitive
        require(version != null && !version.isString && version.intOrNull == 1)
        fun field(key: String): String {
            val primitive = json[key] as? JsonPrimitive
            require(primitive != null && primitive.isString)
            return primitive.content
        }
        fun optionalField(key: String): String? {
            if (key !in json.keys) return null
            val primitive = json[key] as? JsonPrimitive
            require(primitive != null && primitive.isString)
            return primitive.content
        }
        val pairRaw = field("pair")
        val ssid = field("ssid")
        val psk = field("psk")
        val rawRole = optionalField("role")
        val sec = optionalField("sec") ?: if (psk.isEmpty()) SECURITY_OPEN else SECURITY_WPA2

        if (pairRaw.startsWith(InvitationCodec.URI_PREFIX_V2)) {
            require(rawRole == null || rawRole == ROLE_PAIR_ONLY)
            val pairV2 = InvitationCodec.decodePairV2(pairRaw)
            require(pairV2.expiresAt.toLongOrNull()?.let { it + clockSkewGraceSeconds > now.epochSecond } == true)
            return HotspotInvitation.forPairOnly(
                ssid = ssid,
                passphrase = psk,
                pairOnlyPairing = pairV2,
                security = sec
            )
        }

        val pairing = InvitationCodec.decode(pairRaw)
        require(pairing.expiresAt.toLongOrNull()?.let { it + clockSkewGraceSeconds > now.epochSecond } == true)
        val role = rawRole ?: ROLE_RECEIVER
        return HotspotInvitation(
            ssid = ssid,
            passphrase = psk,
            pairing = pairing,
            hostRole = role,
            security = sec
        )
    }
}
