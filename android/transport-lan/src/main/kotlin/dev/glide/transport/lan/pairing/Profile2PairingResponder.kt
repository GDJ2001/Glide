package dev.glide.transport.lan.pairing

import dev.glide.core.identity.IdentityProofVerifier
import dev.glide.core.identity.PeerEnrollmentResult
import dev.glide.core.identity.PersistentTrustManager
import dev.glide.core.identity.VerifiedPeerIdentity
import dev.glide.core.pairing.GlideSpake2Session
import dev.glide.core.pairing.PairReadyWindowAuthority
import dev.glide.core.pairing.Profile2Constants
import dev.glide.core.pairing.Profile2Crypto
import dev.glide.core.pairing.Profile2Message
import dev.glide.core.pairing.Profile2WireCodec
import dev.glide.core.pairing.Spake2Role
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.InputStream
import java.io.OutputStream
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import javax.net.ssl.SSLSocket

/**
 * Handles an incoming Profile 2 `PAIR_ONLY` session (`spake2-pin-v1` or `qr-token-v2`) on Android,
 * enabling Phone <-> Phone and PC -> Phone pairing without requiring QR scanning on Android.
 * Never exchanges or authorizes file transfer records.
 */
object Profile2PairingResponder {

    private val secureRandom = SecureRandom()
    private const val HUMAN_APPROVAL_TIMEOUT_MS = 120_000L

    suspend fun handleSessionAsync(
        socket: SSLSocket,
        input: InputStream,
        output: OutputStream,
        open: Profile2Message.SessionOpen,
        activeWindow: PairReadyWindowAuthority?,
        serverTlsSpkiSha256Hex: String,
        isBusy: Boolean,
        localDeviceName: String,
        trustManager: PersistentTrustManager?,
        approvePeer: suspend (VerifiedPeerIdentity) -> Boolean,
        onVerifying: (() -> Unit)? = null
    ): Profile2AndroidPairOutcome = withContext(Dispatchers.IO) {
        if (open.purpose != Profile2Constants.PURPOSE_PAIR_ONLY) {
            runCatching {
                Profile2WireCodec.writeMessage(
                    output,
                    Profile2Message.SessionOpenAck(
                        sessionId = open.sessionId,
                        accepted = false,
                        errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                        message = "Invalid session purpose for PAIR_ONLY handler",
                        responderDeviceName = localDeviceName
                    )
                )
            }
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                userMessage = "Pairing failed"
            )
        }

        if (isBusy || trustManager == null) {
            runCatching {
                Profile2WireCodec.writeMessage(
                    output,
                    Profile2Message.SessionOpenAck(
                        sessionId = open.sessionId,
                        accepted = false,
                        errorCode = Profile2Constants.ERROR_BUSY,
                        message = "This device is busy — try again",
                        responderDeviceName = localDeviceName
                    )
                )
            }
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = Profile2Constants.ERROR_BUSY,
                userMessage = "This device is busy — try again"
            )
        }

        if (activeWindow == null || !activeWindow.isActive()) {
            runCatching {
                Profile2WireCodec.writeMessage(
                    output,
                    Profile2Message.SessionOpenAck(
                        sessionId = open.sessionId,
                        accepted = false,
                        errorCode = Profile2Constants.ERROR_EXPIRED,
                        message = "Code expired — get a new code",
                        responderDeviceName = localDeviceName
                    )
                )
            }
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = Profile2Constants.ERROR_EXPIRED,
                userMessage = "Code expired — get a new code"
            )
        }

        if (!open.expectedPresenceId.isNullOrEmpty() &&
            !open.expectedPresenceId.equals(activeWindow.presenceId, ignoreCase = true)
        ) {
            runCatching {
                Profile2WireCodec.writeMessage(
                    output,
                    Profile2Message.SessionOpenAck(
                        sessionId = open.sessionId,
                        accepted = false,
                        errorCode = Profile2Constants.ERROR_EXPIRED,
                        message = "Code expired — get a new code",
                        responderDeviceName = localDeviceName
                    )
                )
            }
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = Profile2Constants.ERROR_EXPIRED,
                userMessage = "Code expired — get a new code"
            )
        }

        val initiatorNonce = runCatching { Base64.getUrlDecoder().decode(open.initiatorNonce) }.getOrNull()
        val initiatorSpki = runCatching { Base64.getUrlDecoder().decode(open.initiatorIdentityPublicKey) }.getOrNull()
        if (initiatorNonce == null || initiatorNonce.size != 32 || initiatorSpki == null || initiatorSpki.isEmpty()) {
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                userMessage = "Pairing failed"
            )
        }

        val responderNonce = ByteArray(32).also { secureRandom.nextBytes(it) }
        val responderSpki = trustManager.localPublicKeyDer()

        try {
            socket.soTimeout = 15_000
            Profile2WireCodec.writeMessage(
                output,
                Profile2Message.SessionOpenAck(
                    sessionId = open.sessionId,
                    accepted = true,
                    responderNonce = toBase64Url(responderNonce),
                    responderDeviceName = localDeviceName,
                    responderPlatform = "android",
                    responderIdentityPublicKey = toBase64Url(responderSpki),
                    advertisedPresenceId = activeWindow.presenceId
                )
            )

            val initiatorPairMsg = Profile2WireCodec.readMessage(input) as? Profile2Message.PairMsg
                ?: return@withContext Profile2AndroidPairOutcome(
                    succeeded = false,
                    errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                    userMessage = "Pairing failed"
                )

            val sharedSecret: ByteArray = when (open.authMethod) {
                Profile2Constants.AUTH_METHOD_SPAKE2_PIN_V1 -> {
                    val pinBytes = activeWindow.copyPinBytes() ?: run {
                        Profile2WireCodec.writeMessage(
                            output,
                            Profile2Message.PairResult(
                                sessionId = open.sessionId,
                                paired = false,
                                errorCode = Profile2Constants.ERROR_EXPIRED,
                                message = "Code expired — get a new code"
                            )
                        )
                        return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = Profile2Constants.ERROR_EXPIRED,
                            userMessage = "Code expired — get a new code"
                        )
                    }

                    try {
                        val (aliceName, bobName) = GlideSpake2Session.buildRoleIdentifiers(
                            sessionId = open.sessionId,
                            initiatorNonce32 = initiatorNonce,
                            responderNonce32 = responderNonce
                        )
                        val peerShare = runCatching {
                            Base64.getUrlDecoder().decode(initiatorPairMsg.spakePublicValue ?: "")
                        }.getOrNull()

                        if (peerShare == null || peerShare.size != GlideSpake2Session.MESSAGE_SIZE) {
                            Profile2WireCodec.writeMessage(
                                output,
                                Profile2Message.PairResult(
                                    sessionId = open.sessionId,
                                    paired = false,
                                    errorCode = Profile2Constants.ERROR_AUTH_FAILED,
                                    message = "Incorrect code — check the other screen and try again"
                                )
                            )
                            return@withContext Profile2AndroidPairOutcome(
                                succeeded = false,
                                errorCode = Profile2Constants.ERROR_AUTH_FAILED,
                                userMessage = "Incorrect code — check the other screen and try again"
                            )
                        }

                        GlideSpake2Session(Spake2Role.BOB, bobName, aliceName).use { spake ->
                            val bobMsg = spake.generateMessage(pinBytes)
                            val secret = spake.processPeerMessage(peerShare)
                            Profile2WireCodec.writeMessage(
                                output,
                                Profile2Message.PairMsg(
                                    sessionId = open.sessionId,
                                    role = Profile2Constants.ROLE_RESPONDER,
                                    spakePublicValue = toBase64Url(bobMsg)
                                )
                            )
                            secret
                        }
                    } finally {
                        pinBytes.fill(0)
                    }
                }

                Profile2Constants.AUTH_METHOD_QR_TOKEN_V2 -> {
                    if (open.invitationId != activeWindow.qrInvitation.invitationId ||
                        initiatorPairMsg.invitationHash != activeWindow.qrInvitation.invitationHash
                    ) {
                        Profile2WireCodec.writeMessage(
                            output,
                            Profile2Message.PairResult(
                                sessionId = open.sessionId,
                                paired = false,
                                errorCode = Profile2Constants.ERROR_EXPIRED,
                                message = "Code expired — get a new code"
                            )
                        )
                        return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = Profile2Constants.ERROR_EXPIRED,
                            userMessage = "Code expired — get a new code"
                        )
                    }

                    val secret = Profile2Crypto.deriveQrSharedSecret(
                        activeWindow.qrInvitation.token,
                        activeWindow.qrInvitation.invitationHash
                    )
                    Profile2WireCodec.writeMessage(
                        output,
                        Profile2Message.PairMsg(
                            sessionId = open.sessionId,
                            role = Profile2Constants.ROLE_RESPONDER,
                            invitationHash = activeWindow.qrInvitation.invitationHash
                        )
                    )
                    secret
                }

                else -> {
                    Profile2WireCodec.writeMessage(
                        output,
                        Profile2Message.PairResult(
                            sessionId = open.sessionId,
                            paired = false,
                            errorCode = Profile2Constants.ERROR_UNSUPPORTED_VERSION,
                            message = "Update Glide to pair this device"
                        )
                    )
                    return@withContext Profile2AndroidPairOutcome(
                        succeeded = false,
                        errorCode = Profile2Constants.ERROR_UNSUPPORTED_VERSION,
                        userMessage = "Update Glide to pair this device"
                    )
                }
            }

            try {
                onVerifying?.invoke()

                val transcriptBytes = Profile2Crypto.buildPairV2TranscriptBytes(
                    sessionId = open.sessionId,
                    initiatorNonce32 = initiatorNonce,
                    responderNonce32 = responderNonce,
                    initiatorIdentitySpki = initiatorSpki,
                    responderIdentitySpki = responderSpki,
                    advertisedPresenceIdHex = activeWindow.presenceId,
                    serverTlsSpkiSha256Hex = serverTlsSpkiSha256Hex,
                    purpose = Profile2Constants.PURPOSE_PAIR_ONLY,
                    method = open.authMethod
                )
                val transcriptHash = Profile2Crypto.sha256(transcriptBytes)
                val (confirmI2RKey, confirmR2IKey) = Profile2Crypto.deriveConfirmationKeys(sharedSecret, transcriptHash)

                try {
                    val initiatorConfirm = Profile2WireCodec.readMessage(input) as? Profile2Message.PairConfirm
                        ?: return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                            userMessage = "Pairing failed"
                        )

                    val initiatorMac = Base64.getUrlDecoder().decode(initiatorConfirm.keyConfirmationMac)
                    val expectedInitiatorMac = Profile2Crypto.computeConfirmationMac(confirmI2RKey, transcriptHash)
                    val macMatches = MessageDigest.isEqual(initiatorMac, expectedInitiatorMac)

                    val initiatorSig = Base64.getUrlDecoder().decode(initiatorConfirm.identitySignature)
                    val verifiedPeer = runCatching {
                        IdentityProofVerifier.verifyPairV2Signature(
                            publicKeyDer = initiatorSpki,
                            transcript = transcriptBytes,
                            signatureBytes = initiatorSig,
                            displayName = open.initiatorDeviceName
                        )
                    }.getOrNull()

                    if (!macMatches || verifiedPeer == null) {
                        val windowInvalidated = open.authMethod == Profile2Constants.AUTH_METHOD_SPAKE2_PIN_V1 &&
                            activeWindow.recordFailedPinAttempt()
                        val failCode = if (windowInvalidated) Profile2Constants.ERROR_EXPIRED else Profile2Constants.ERROR_AUTH_FAILED
                        val failMsg = if (windowInvalidated) {
                            "Code expired — get a new code"
                        } else {
                            "Incorrect code — check the other screen and try again"
                        }
                        Profile2WireCodec.writeMessage(
                            output,
                            Profile2Message.PairResult(open.sessionId, paired = false, errorCode = failCode, message = failMsg)
                        )
                        return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = failCode,
                            userMessage = failMsg
                        )
                    }

                    val myMac = Profile2Crypto.computeConfirmationMac(confirmR2IKey, transcriptHash)
                    val mySig = trustManager.signTranscript(transcriptBytes)
                    Profile2WireCodec.writeMessage(
                        output,
                        Profile2Message.PairConfirm(
                            sessionId = open.sessionId,
                            role = Profile2Constants.ROLE_RESPONDER,
                            keyConfirmationMac = toBase64Url(myMac),
                            identitySignature = toBase64Url(mySig)
                        )
                    )

                    socket.soTimeout = 125_000
                    val responderApproved = withTimeoutOrNull(HUMAN_APPROVAL_TIMEOUT_MS) {
                        approvePeer(verifiedPeer)
                    } ?: false

                    val initiatorApproval = Profile2WireCodec.readMessage(input) as? Profile2Message.PairApproval
                        ?: return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                            userMessage = "Pairing failed"
                        )

                    socket.soTimeout = 15_000
                    Profile2WireCodec.writeMessage(
                        output,
                        Profile2Message.PairApproval(
                            sessionId = open.sessionId,
                            role = Profile2Constants.ROLE_RESPONDER,
                            approved = responderApproved,
                            reason = if (responderApproved) null else Profile2Constants.ERROR_DECLINED
                        )
                    )

                    if (!initiatorApproval.approved || !responderApproved) {
                        val declineMsg = "${open.initiatorDeviceName} declined pairing"
                        Profile2WireCodec.writeMessage(
                            output,
                            Profile2Message.PairResult(
                                sessionId = open.sessionId,
                                paired = false,
                                errorCode = Profile2Constants.ERROR_DECLINED,
                                message = declineMsg
                            )
                        )
                        return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = Profile2Constants.ERROR_DECLINED,
                            userMessage = if (responderApproved) declineMsg else "Pairing declined"
                        )
                    }

                    if (!activeWindow.tryConsumeSuccess()) {
                        Profile2WireCodec.writeMessage(
                            output,
                            Profile2Message.PairResult(
                                sessionId = open.sessionId,
                                paired = false,
                                errorCode = Profile2Constants.ERROR_EXPIRED,
                                message = "Code expired — get a new code"
                            )
                        )
                        return@withContext Profile2AndroidPairOutcome(
                            succeeded = false,
                            errorCode = Profile2Constants.ERROR_EXPIRED,
                            userMessage = "Code expired — get a new code"
                        )
                    }

                    val enrolled = when (val result = trustManager.enrollVerifiedPeer(verifiedPeer, userApproved = true)) {
                        is PeerEnrollmentResult.Enrolled -> result.peer
                        is PeerEnrollmentResult.AlreadyEnrolled -> result.peer
                        PeerEnrollmentResult.Declined -> {
                            Profile2WireCodec.writeMessage(
                                output,
                                Profile2Message.PairResult(
                                    sessionId = open.sessionId,
                                    paired = false,
                                    errorCode = Profile2Constants.ERROR_DECLINED,
                                    message = "Pairing declined"
                                )
                            )
                            return@withContext Profile2AndroidPairOutcome(
                                succeeded = false,
                                errorCode = Profile2Constants.ERROR_DECLINED,
                                userMessage = "Pairing declined"
                            )
                        }
                    }

                    Profile2WireCodec.writeMessage(
                        output,
                        Profile2Message.PairResult(
                            sessionId = open.sessionId,
                            paired = true,
                            errorCode = null,
                            message = "Paired with $localDeviceName"
                        )
                    )

                    return@withContext Profile2AndroidPairOutcome(
                        succeeded = true,
                        peer = enrolled,
                        userMessage = "Paired with ${enrolled.displayName}"
                    )
                } finally {
                    confirmI2RKey.fill(0)
                    confirmR2IKey.fill(0)
                }
            } finally {
                sharedSecret.fill(0)
            }
        } catch (_: Exception) {
            return@withContext Profile2AndroidPairOutcome(
                succeeded = false,
                errorCode = Profile2Constants.ERROR_PROTOCOL_ORDER,
                userMessage = "Pairing failed"
            )
        }
    }

    private fun toBase64Url(bytes: ByteArray): String =
        Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
}
