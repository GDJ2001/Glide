package dev.glide.transport.lan.pairing

import android.os.Build
import androidx.annotation.RequiresApi
import dev.glide.core.domain.TrustedPeerRecord
import dev.glide.core.identity.IdentityProofVerifier
import dev.glide.core.identity.PeerEnrollmentResult
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.identity.VerifiedPeerIdentity
import dev.glide.core.pairing.GlideSpake2Session
import dev.glide.core.pairing.LanPairV2Invitation
import dev.glide.core.pairing.Profile2Constants
import dev.glide.core.pairing.Profile2Crypto
import dev.glide.core.pairing.Profile2Message
import dev.glide.core.pairing.Profile2WireCodec
import dev.glide.core.pairing.Spake2Role
import dev.glide.transport.lan.tls.PinnedTlsConnector
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import java.util.Base64
import java.util.UUID
import javax.net.ssl.SSLSocket

data class Profile2AndroidPairOutcome(
    val succeeded: Boolean,
    val peer: TrustedPeerRecord? = null,
    val errorCode: String? = null,
    val userMessage: String
)

/**
 * Executes Profile 2 pair-only handshakes from Android (`qr-token-v2` and QR-less `spake2-pin-v1`).
 * Never sends or accepts file offers on a `PAIR_ONLY` session.
 */
@RequiresApi(Build.VERSION_CODES.O)
class Profile2PairingClient(
    private val connector: PinnedTlsConnector,
    private val perEndpointConnectTimeoutMs: Int = 3_500
) {
    private val secureRandom = SecureRandom()

    suspend fun runPairOnlyWithQrAsync(
        invitation: LanPairV2Invitation,
        localDeviceName: String,
        trustManager: PersistentTrustManager,
        approvePeer: suspend (VerifiedPeerIdentity) -> Boolean,
        onVerifying: (() -> Unit)? = null
    ): Profile2AndroidPairOutcome = withContext(Dispatchers.IO) {
        val nowSeconds = System.currentTimeMillis() / 1000L
        val expiresAtSeconds = invitation.expiresAt.toLongOrNull() ?: 0L
        if (nowSeconds > expiresAtSeconds + CLIENT_CLOCK_SKEW_GRACE_SECONDS) {
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = Profile2Constants.ERROR_EXPIRED,
                userMessage = "Code expired — get a new code"
            )
        }

        if (invitation.endpoints.isEmpty()) {
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = "INVALID_ENDPOINT",
                userMessage = "Couldn’t reach this device — check the local network"
            )
        }

        val orderedEndpoints = connector.orderEndpointsByActiveSubnets(invitation.endpoints)
        var sslSocket: SSLSocket? = null
        for (endpoint in orderedEndpoints) {
            try {
                val address = InetAddress.getByName(endpoint.address)
                sslSocket = connector.connect(
                    address = address,
                    port = endpoint.port,
                    expectedSpkiSha256Hex = invitation.spkiSha256,
                    connectTimeoutOverrideMs = perEndpointConnectTimeoutMs
                )
                break
            } catch (_: Exception) {
                // Continue trying remaining candidate endpoints
            }
        }

        val connectedSocket = sslSocket
            ?: return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = "UNREACHABLE",
                userMessage = "Couldn’t reach this device — check the local network"
            )

        connectedSocket.use { socket ->
            socket.soTimeout = 30_000
            val input = socket.inputStream
            val output = socket.outputStream

            try {
                output.write(Profile2Constants.GLD2_MAGIC_BYTES)
                output.flush()

                val sessionId = UUID.randomUUID().toString().lowercase()
                val initiatorNonce = ByteArray(32).also { secureRandom.nextBytes(it) }
                val initiatorSpki = trustManager.localPublicKeyDer()

                val open = Profile2Message.SessionOpen(
                    sessionId = sessionId,
                    purpose = Profile2Constants.PURPOSE_PAIR_ONLY,
                    authMethod = Profile2Constants.AUTH_METHOD_QR_TOKEN_V2,
                    initiatorNonce = toBase64Url(initiatorNonce),
                    initiatorDeviceName = localDeviceName,
                    initiatorPlatform = "android",
                    initiatorIdentityPublicKey = toBase64Url(initiatorSpki),
                    expectedPresenceId = invitation.presence,
                    invitationId = invitation.invitationId
                )
                Profile2WireCodec.writeMessage(output, open)

                val ack = Profile2WireCodec.readMessage(input) as? Profile2Message.SessionOpenAck
                    ?: return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                        userMessage = "Pairing failed"
                    )

                if (!ack.accepted) {
                    return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = ack.errorCode ?: Profile2Constants.ERROR_AUTH_FAILED,
                        userMessage = mapErrorToUserCopy(ack.errorCode, ack.responderDeviceName ?: invitation.name, ack.message)
                    )
                }

                val responderNonce = fromBase64Url(ack.responderNonce ?: "")
                val responderSpki = fromBase64Url(ack.responderIdentityPublicKey ?: "")
                val responderName = ack.responderDeviceName ?: invitation.name
                val advertisedPresenceId = ack.advertisedPresenceId ?: invitation.presence

                Profile2WireCodec.writeMessage(
                    output,
                    Profile2Message.PairMsg(
                        sessionId = sessionId,
                        role = Profile2Constants.ROLE_INITIATOR,
                        invitationHash = invitation.invitationHash
                    )
                )

                val peerMsgRaw = Profile2WireCodec.readMessage(input)
                if (peerMsgRaw is Profile2Message.PairResult) {
                    return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = peerMsgRaw.errorCode ?: Profile2Constants.ERROR_AUTH_FAILED,
                        userMessage = mapErrorToUserCopy(peerMsgRaw.errorCode, responderName, peerMsgRaw.message)
                    )
                }

                val peerPairMsg = peerMsgRaw as? Profile2Message.PairMsg
                if (peerPairMsg == null || peerPairMsg.invitationHash != invitation.invitationHash) {
                    return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = Profile2Constants.ERROR_EXPIRED,
                        userMessage = "Code expired — get a new code"
                    )
                }

                val qrSecret = Profile2Crypto.deriveQrSharedSecret(invitation.token, invitation.invitationHash)
                try {
                    return@withContext completeInitiatorHandshakeAsync(
                        input = input,
                        output = output,
                        socket = socket,
                        sessionId = sessionId,
                        authMethod = Profile2Constants.AUTH_METHOD_QR_TOKEN_V2,
                        initiatorNonce = initiatorNonce,
                        responderNonce = responderNonce,
                        initiatorSpki = initiatorSpki,
                        responderSpki = responderSpki,
                        responderName = responderName,
                        advertisedPresenceId = advertisedPresenceId,
                        serverTlsSpkiSha256Hex = invitation.spkiSha256,
                        sharedSecret64 = qrSecret,
                        trustManager = trustManager,
                        approvePeer = approvePeer,
                        onVerifying = onVerifying
                    )
                } finally {
                    qrSecret.fill(0)
                }
            } catch (_: Exception) {
                return@withContext Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = "UNREACHABLE",
                    userMessage = "Couldn’t reach this device — check the local network"
                )
            }
        }
    }

    /**
     * Executes a QR-less 6-digit PIN `spake2-pin-v1` pairing session from Android to another
     * Android phone or Desktop peer over TLS 1.3 (`GLD2` `PURPOSE_PAIR_ONLY`).
     */
    suspend fun runPairOnlyWithPinAsync(
        host: String,
        port: Int,
        expectedPresenceId: String?,
        sixDigitPin: String,
        localDeviceName: String,
        trustManager: PersistentTrustManager,
        approvePeer: suspend (VerifiedPeerIdentity) -> Boolean,
        onVerifying: (() -> Unit)? = null
    ): Profile2AndroidPairOutcome = withContext(Dispatchers.IO) {
        val normalizedPin = sixDigitPin.filter { it in '0'..'9' }
        if (normalizedPin.length != 6) {
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = Profile2Constants.ERROR_AUTH_FAILED,
                userMessage = "Incorrect code — check the other screen and try again"
            )
        }

        val connectedSocket = try {
            val address = InetAddress.getByName(host)
            connector.connect(
                address = address,
                port = port,
                expectedSpkiSha256Hex = null,
                connectTimeoutOverrideMs = perEndpointConnectTimeoutMs
            )
        } catch (_: Exception) {
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = "UNREACHABLE",
                userMessage = "Couldn’t reach this device — check the local network"
            )
        }

        connectedSocket.use { socket ->
            socket.soTimeout = 30_000
            val input = socket.inputStream
            val output = socket.outputStream
            val pinBytes = normalizedPin.toByteArray(StandardCharsets.US_ASCII)

            try {
                val peerCert = socket.session.peerCertificates.firstOrNull() as? X509Certificate
                    ?: return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = Profile2Constants.ERROR_AUTH_FAILED,
                        userMessage = "Couldn’t verify secure channel"
                    )
                val serverTlsSpkiHex = Profile2Crypto.sha256Hex(peerCert.publicKey.encoded)

                output.write(Profile2Constants.GLD2_MAGIC_BYTES)
                output.flush()

                val sessionId = UUID.randomUUID().toString().lowercase()
                val initiatorNonce = ByteArray(32).also { secureRandom.nextBytes(it) }
                val initiatorSpki = trustManager.localPublicKeyDer()

                val open = Profile2Message.SessionOpen(
                    sessionId = sessionId,
                    purpose = Profile2Constants.PURPOSE_PAIR_ONLY,
                    authMethod = Profile2Constants.AUTH_METHOD_SPAKE2_PIN_V1,
                    initiatorNonce = toBase64Url(initiatorNonce),
                    initiatorDeviceName = localDeviceName,
                    initiatorPlatform = "android",
                    initiatorIdentityPublicKey = toBase64Url(initiatorSpki),
                    expectedPresenceId = expectedPresenceId
                )
                Profile2WireCodec.writeMessage(output, open)

                val ack = Profile2WireCodec.readMessage(input) as? Profile2Message.SessionOpenAck
                    ?: return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                        userMessage = "Pairing failed"
                    )

                if (!ack.accepted) {
                    return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = ack.errorCode ?: Profile2Constants.ERROR_AUTH_FAILED,
                        userMessage = mapErrorToUserCopy(ack.errorCode, ack.responderDeviceName, ack.message)
                    )
                }

                val responderNonce = fromBase64Url(ack.responderNonce ?: "")
                val responderSpki = fromBase64Url(ack.responderIdentityPublicKey ?: "")
                if (responderNonce.size != 32 || responderSpki.isEmpty()) {
                    return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                        userMessage = "Pairing failed"
                    )
                }
                val responderName = ack.responderDeviceName ?: host
                val advertisedPresenceId = ack.advertisedPresenceId ?: expectedPresenceId.orEmpty()

                val (aliceName, bobName) = GlideSpake2Session.buildRoleIdentifiers(
                    sessionId = sessionId,
                    initiatorNonce32 = initiatorNonce,
                    responderNonce32 = responderNonce
                )

                val sharedSecret = GlideSpake2Session(Spake2Role.ALICE, aliceName, bobName).use { spake ->
                    val aliceMsg = spake.generateMessage(pinBytes)
                    Profile2WireCodec.writeMessage(
                        output,
                        Profile2Message.PairMsg(
                            sessionId = sessionId,
                            role = Profile2Constants.ROLE_INITIATOR,
                            spakePublicValue = toBase64Url(aliceMsg)
                        )
                    )

                    val peerMsgRaw = Profile2WireCodec.readMessage(input)
                    if (peerMsgRaw is Profile2Message.PairResult) {
                        return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = peerMsgRaw.errorCode ?: Profile2Constants.ERROR_AUTH_FAILED,
                            userMessage = mapErrorToUserCopy(peerMsgRaw.errorCode, responderName, peerMsgRaw.message)
                        )
                    }
                    val peerPairMsg = peerMsgRaw as? Profile2Message.PairMsg
                    val bobShare = peerPairMsg?.spakePublicValue?.let(::fromBase64Url)
                    if (bobShare == null || bobShare.size != GlideSpake2Session.MESSAGE_SIZE) {
                        return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = Profile2Constants.ERROR_AUTH_FAILED,
                            userMessage = "Incorrect code — check the other screen and try again"
                        )
                    }
                    spake.processPeerMessage(bobShare)
                }

                try {
                    return@withContext completeInitiatorHandshakeAsync(
                        input = input,
                        output = output,
                        socket = socket,
                        sessionId = sessionId,
                        authMethod = Profile2Constants.AUTH_METHOD_SPAKE2_PIN_V1,
                        initiatorNonce = initiatorNonce,
                        responderNonce = responderNonce,
                        initiatorSpki = initiatorSpki,
                        responderSpki = responderSpki,
                        responderName = responderName,
                        advertisedPresenceId = advertisedPresenceId,
                        serverTlsSpkiSha256Hex = serverTlsSpkiHex,
                        sharedSecret64 = sharedSecret,
                        trustManager = trustManager,
                        approvePeer = approvePeer,
                        onVerifying = onVerifying
                    )
                } finally {
                    sharedSecret.fill(0)
                }
            } catch (_: Exception) {
                return@withContext Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = "UNREACHABLE",
                    userMessage = "Couldn’t reach this device — check the local network"
                )
            } finally {
                pinBytes.fill(0)
            }
        }
    }

    private suspend fun completeInitiatorHandshakeAsync(
        input: InputStream,
        output: OutputStream,
        socket: SSLSocket,
        sessionId: String,
        authMethod: String,
        initiatorNonce: ByteArray,
        responderNonce: ByteArray,
        initiatorSpki: ByteArray,
        responderSpki: ByteArray,
        responderName: String,
        advertisedPresenceId: String,
        serverTlsSpkiSha256Hex: String,
        sharedSecret64: ByteArray,
        trustManager: PersistentTrustManager,
        approvePeer: suspend (VerifiedPeerIdentity) -> Boolean,
        onVerifying: (() -> Unit)?
    ): Profile2AndroidPairOutcome {
        onVerifying?.invoke()

        val transcriptBytes = Profile2Crypto.buildPairV2TranscriptBytes(
            sessionId = sessionId,
            initiatorNonce32 = initiatorNonce,
            responderNonce32 = responderNonce,
            initiatorIdentitySpki = initiatorSpki,
            responderIdentitySpki = responderSpki,
            advertisedPresenceIdHex = advertisedPresenceId,
            serverTlsSpkiSha256Hex = serverTlsSpkiSha256Hex,
            purpose = Profile2Constants.PURPOSE_PAIR_ONLY,
            method = authMethod
        )
        val transcriptHash = Profile2Crypto.sha256(transcriptBytes)
        val (confirmI2RKey, confirmR2IKey) = Profile2Crypto.deriveConfirmationKeys(sharedSecret64, transcriptHash)

        try {
            val myMac = Profile2Crypto.computeConfirmationMac(confirmI2RKey, transcriptHash)
            val mySig = trustManager.signTranscript(transcriptBytes)

            Profile2WireCodec.writeMessage(
                output,
                Profile2Message.PairConfirm(
                    sessionId = sessionId,
                    role = Profile2Constants.ROLE_INITIATOR,
                    keyConfirmationMac = toBase64Url(myMac),
                    identitySignature = toBase64Url(mySig)
                )
            )

            val nextMsg = Profile2WireCodec.readMessage(input)
            if (nextMsg is Profile2Message.PairResult) {
                return Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = nextMsg.errorCode ?: Profile2Constants.ERROR_AUTH_FAILED,
                    userMessage = mapErrorToUserCopy(nextMsg.errorCode, responderName, nextMsg.message)
                )
            }

            val peerConfirm = nextMsg as? Profile2Message.PairConfirm
                ?: return Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                    userMessage = "Pairing failed"
                )

            val peerMac = fromBase64Url(peerConfirm.keyConfirmationMac)
            val expectedPeerMac = Profile2Crypto.computeConfirmationMac(confirmR2IKey, transcriptHash)
            if (!MessageDigest.isEqual(peerMac, expectedPeerMac)) {
                return Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = Profile2Constants.ERROR_AUTH_FAILED,
                    userMessage = "Incorrect code — check the other screen and try again"
                )
            }

            val peerSig = fromBase64Url(peerConfirm.identitySignature)
            val verifiedPeer = try {
                IdentityProofVerifier.verifyPairV2Signature(
                    publicKeyDer = responderSpki,
                    transcript = transcriptBytes,
                    signatureBytes = peerSig,
                    displayName = responderName
                )
            } catch (_: Exception) {
                return Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = Profile2Constants.ERROR_AUTH_FAILED,
                    userMessage = "Identity changed — pair again"
                )
            }

            socket.soTimeout = 125_000
            val approved = approvePeer(verifiedPeer)
            Profile2WireCodec.writeMessage(
                output,
                Profile2Message.PairApproval(
                    sessionId = sessionId,
                    role = Profile2Constants.ROLE_INITIATOR,
                    approved = approved,
                    reason = if (approved) null else Profile2Constants.ERROR_DECLINED
                )
            )

            val respApprovalMsg = Profile2WireCodec.readMessage(input)
            if (respApprovalMsg is Profile2Message.PairResult) {
                return Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = respApprovalMsg.errorCode ?: Profile2Constants.ERROR_DECLINED,
                    userMessage = mapErrorToUserCopy(respApprovalMsg.errorCode, responderName, respApprovalMsg.message)
                )
            }
            val respApproval = respApprovalMsg as? Profile2Message.PairApproval
                ?: return Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                    userMessage = "Pairing failed"
                )

            socket.soTimeout = 15_000
            val finalResult = Profile2WireCodec.readMessage(input) as? Profile2Message.PairResult
            if (finalResult == null || !finalResult.paired || !approved || !respApproval.approved) {
                val code = finalResult?.errorCode ?: Profile2Constants.ERROR_DECLINED
                return Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = code,
                    userMessage = mapErrorToUserCopy(code, responderName, finalResult?.message)
                )
            }

            return when (val enrollment = trustManager.enrollVerifiedPeer(verifiedPeer, userApproved = true)) {
                is PeerEnrollmentResult.Enrolled -> Profile2AndroidPairOutcome(
                    succeeded = true,
                    peer = enrollment.peer,
                    userMessage = "Paired with ${enrollment.peer.displayName}"
                )
                is PeerEnrollmentResult.AlreadyEnrolled -> Profile2AndroidPairOutcome(
                    succeeded = true,
                    peer = enrollment.peer,
                    userMessage = "Paired with ${enrollment.peer.displayName}"
                )
                PeerEnrollmentResult.Declined -> Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = Profile2Constants.ERROR_DECLINED,
                    userMessage = "Pairing declined"
                )
            }
        } finally {
            confirmI2RKey.fill(0)
            confirmR2IKey.fill(0)
        }
    }

    companion object {
        const val CLIENT_CLOCK_SKEW_GRACE_SECONDS: Long = 300L

        fun mapErrorToUserCopy(errorCode: String?, peerName: String? = null, fallback: String? = null): String {
            return when (errorCode) {
                Profile2Constants.ERROR_EXPIRED -> "Code expired — get a new code"
                Profile2Constants.ERROR_AUTH_FAILED -> "Incorrect code — check the other screen and try again"
                Profile2Constants.ERROR_BUSY -> "This device is busy — try again"
                Profile2Constants.ERROR_IDENTITY_CHANGED -> "Identity changed — pair again"
                Profile2Constants.ERROR_UNTRUSTED_PEER -> "Identity changed — pair again"
                Profile2Constants.ERROR_UNSUPPORTED_VERSION -> "Update Glide to pair this device"
                Profile2Constants.ERROR_DECLINED -> if (peerName.isNullOrBlank()) "Pairing declined" else "$peerName declined pairing"
                else -> fallback?.takeIf { it.isNotBlank() } ?: "Couldn’t reach this device — check the local network"
            }
        }

        private fun toBase64Url(bytes: ByteArray): String =
            Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)

        private fun fromBase64Url(value: String): ByteArray =
            Base64.getUrlDecoder().decode(value)
    }
}
