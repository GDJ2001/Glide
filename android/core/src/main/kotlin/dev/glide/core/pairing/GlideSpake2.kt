package dev.glide.core.pairing

import java.io.Closeable
import java.math.BigInteger
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.security.MessageDigest
import java.security.SecureRandom

enum class Spake2Role {
    ALICE,
    BOB
}

/**
 * Pure Kotlin JVM implementation of BoringSSL's SPAKE2 over twisted Edwards Curve25519
 * (pinned BoringSSL commit `3fed4f207543470b3d639db6ed40737e30308b51`), bit-for-bit compatible
 * with Desktop's `GlideSpake2Session` and `spake25519.cc`.
 *
 * Strictly zero Android, GMS, or JNI dependencies (`:transfer-core` pure JVM boundary).
 */
class GlideSpake2Session(
    val role: Spake2Role,
    myName: ByteArray,
    theirName: ByteArray
) : Closeable {

    private val myNameCopy = myName.copyOf()
    private val theirNameCopy = theirName.copyOf()
    private var privateScalar = BigInteger.ZERO
    private var passwordScalar = BigInteger.ZERO
    private var passwordHash: ByteArray? = null
    private var myMsg: ByteArray? = null
    private var state = State.INIT
    private var closed = false

    private enum class State {
        INIT,
        MSG_GENERATED,
        KEY_GENERATED
    }

    fun generateMessage(password: ByteArray): ByteArray =
        generateMessageInternal(password, entropy64 = null)

    fun generateMessageDeterministicForTest(password: ByteArray, entropy64: ByteArray): ByteArray {
        require(entropy64.size == 64) { "Deterministic test entropy must be 64 bytes." }
        return generateMessageInternal(password, entropy64)
    }

    private fun generateMessageInternal(password: ByteArray, entropy64: ByteArray?): ByteArray {
        check(!closed) { "SPAKE2 session is closed" }
        check(state == State.INIT) { "SPAKE2 message already generated" }
        require(password.isNotEmpty()) { "SPAKE2 password must not be empty." }

        val random64 = entropy64?.copyOf() ?: ByteArray(64).also { secureRandom.nextBytes(it) }
        val pwHash = sha512(password)
        try {
            // BoringSSL: x25519_sc_reduce(private_tmp); left_shift_3(private_tmp);
            val reducedPriv = littleEndianToBigInteger(random64).mod(CURVE_ORDER)
            privateScalar = reducedPriv.shiftLeft(3)

            // BoringSSL: SHA512(password) -> x25519_sc_reduce -> cofactor-clearing additions
            var pwScalar = littleEndianToBigInteger(pwHash).mod(CURVE_ORDER)
            if (pwScalar.testBit(0)) pwScalar = pwScalar.add(CURVE_ORDER)
            if (pwScalar.testBit(1)) pwScalar = pwScalar.add(CURVE_ORDER_2)
            if (pwScalar.testBit(2)) pwScalar = pwScalar.add(CURVE_ORDER_4)
            passwordScalar = pwScalar
            passwordHash = pwHash

            val basePart = scalarMul(BASE_POINT, privateScalar)
            val blindBase = if (role == Spake2Role.ALICE) POINT_M else POINT_N
            val maskPart = scalarMul(blindBase, passwordScalar)
            val pStar = addPoints(basePart, maskPart)

            val encoded = encodePoint(pStar)
            myMsg = encoded
            state = State.MSG_GENERATED
            return encoded.copyOf()
        } finally {
            random64.fill(0)
        }
    }

    fun processPeerMessage(theirMsg: ByteArray): ByteArray {
        check(!closed) { "SPAKE2 session is closed" }
        check(state == State.MSG_GENERATED) { "SPAKE2 generateMessage must be called before processPeerMessage" }
        require(theirMsg.size == MESSAGE_SIZE) { "SPAKE2 peer message must be $MESSAGE_SIZE bytes." }

        val qStar = decodePoint(theirMsg)
            ?: throw IllegalArgumentException("SPAKE2 rejected off-curve peer point.")

        val peerBlindBase = if (role == Spake2Role.ALICE) POINT_N else POINT_M
        val peerMask = scalarMul(peerBlindBase, passwordScalar)
        val q = addPoints(qStar, negatePoint(peerMask))
        val dhShared = encodePoint(scalarMul(q, privateScalar))

        val aliceName = if (role == Spake2Role.ALICE) myNameCopy else theirNameCopy
        val bobName = if (role == Spake2Role.ALICE) theirNameCopy else myNameCopy
        val myEncoded = checkNotNull(myMsg)
        val aliceMsg = if (role == Spake2Role.ALICE) myEncoded else theirMsg
        val bobMsg = if (role == Spake2Role.ALICE) theirMsg else myEncoded
        val pwHash = checkNotNull(passwordHash)

        val digest = MessageDigest.getInstance("SHA-512")
        fun updateWithLengthPrefix(bytes: ByteArray) {
            val lenLe = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putLong(bytes.size.toLong()).array()
            digest.update(lenLe)
            digest.update(bytes)
        }

        updateWithLengthPrefix(aliceName)
        updateWithLengthPrefix(bobName)
        updateWithLengthPrefix(aliceMsg)
        updateWithLengthPrefix(bobMsg)
        updateWithLengthPrefix(dhShared)
        updateWithLengthPrefix(pwHash)

        dhShared.fill(0)
        state = State.KEY_GENERATED
        return digest.digest()
    }

    override fun close() {
        if (closed) return
        closed = true
        privateScalar = BigInteger.ZERO
        passwordScalar = BigInteger.ZERO
        passwordHash?.fill(0)
        passwordHash = null
        myMsg?.fill(0)
        myMsg = null
        myNameCopy.fill(0)
        theirNameCopy.fill(0)
    }

    private data class ExtPoint(
        val x: BigInteger,
        val y: BigInteger,
        val z: BigInteger,
        val t: BigInteger
    )

    companion object {
        const val MESSAGE_SIZE = 32
        const val SHARED_SECRET_SIZE = 64

        private val secureRandom = SecureRandom()

        private val P = BigInteger.ONE.shiftLeft(255).subtract(BigInteger.valueOf(19))
        private val CURVE_ORDER = BigInteger.ONE.shiftLeft(252)
            .add(BigInteger("27742317777372353535851937790883648493"))
        private val CURVE_ORDER_2 = CURVE_ORDER.shiftLeft(1)
        private val CURVE_ORDER_4 = CURVE_ORDER.shiftLeft(2)

        private val D = BigInteger.valueOf(-121665)
            .multiply(BigInteger.valueOf(121666).modInverse(P))
            .mod(P)
        private val TWO_D = D.shiftLeft(1).mod(P)
        private val SQRT_M1 = BigInteger.valueOf(2).modPow(
            P.subtract(BigInteger.ONE).shiftRight(2),
            P
        )
        private val P_MINUS_5_DIV_8 = P.subtract(BigInteger.valueOf(5)).shiftRight(3)

        private val IDENTITY = ExtPoint(BigInteger.ZERO, BigInteger.ONE, BigInteger.ONE, BigInteger.ZERO)

        private val BASE_POINT = makeAffinePoint(
            x = BigInteger("15112221349535400772501151409588531511454012693041857206046113283949847762202"),
            y = BigInteger.valueOf(4).multiply(BigInteger.valueOf(5).modInverse(P)).mod(P)
        )

        // Exact BoringSSL M & N points from spake25519.cc lines 38-50
        private val POINT_M = makeAffinePoint(
            x = BigInteger("31406539342727633121250288103050113562375374900226415211311216773867585644232"),
            y = BigInteger("21177308356423958466833845032658859666296341766942662650232962324899758529114")
        )

        private val POINT_N = makeAffinePoint(
            x = BigInteger("49918732221787544735331783592030787422991506689877079631459872391322455579424"),
            y = BigInteger("54629554431565467720832445949441049581317094546788069926228343916274969994000")
        )

        fun buildRoleIdentifiers(
            sessionId: String,
            initiatorNonce32: ByteArray,
            responderNonce32: ByteArray
        ): Pair<ByteArray, ByteArray> {
            require(initiatorNonce32.size == 32) { "Initiator nonce must be 32 bytes" }
            require(responderNonce32.size == 32) { "Responder nonce must be 32 bytes" }
            val sid = sessionId.lowercase()
            val prefixI = "glide-pair-v2:initiator:$sid:".toByteArray(StandardCharsets.US_ASCII)
            val prefixR = "glide-pair-v2:responder:$sid:".toByteArray(StandardCharsets.US_ASCII)
            return Pair(prefixI + initiatorNonce32, prefixR + responderNonce32)
        }

        private fun makeAffinePoint(x: BigInteger, y: BigInteger): ExtPoint {
            val xm = x.mod(P)
            val ym = y.mod(P)
            return ExtPoint(xm, ym, BigInteger.ONE, xm.multiply(ym).mod(P))
        }

        private fun addPoints(p1: ExtPoint, p2: ExtPoint): ExtPoint {
            val a = p1.y.subtract(p1.x).multiply(p2.y.subtract(p2.x)).mod(P)
            val b = p1.y.add(p1.x).multiply(p2.y.add(p2.x)).mod(P)
            val c = p1.t.multiply(TWO_D).mod(P).multiply(p2.t).mod(P)
            val d = p1.z.multiply(BigInteger.TWO).mod(P).multiply(p2.z).mod(P)
            val e = b.subtract(a).mod(P)
            val f = d.subtract(c).mod(P)
            val g = d.add(c).mod(P)
            val h = b.add(a).mod(P)
            return ExtPoint(
                x = e.multiply(f).mod(P),
                y = g.multiply(h).mod(P),
                z = f.multiply(g).mod(P),
                t = e.multiply(h).mod(P)
            )
        }

        private fun negatePoint(pt: ExtPoint): ExtPoint =
            ExtPoint(
                x = P.subtract(pt.x).mod(P),
                y = pt.y,
                z = pt.z,
                t = P.subtract(pt.t).mod(P)
            )

        private fun scalarMul(point: ExtPoint, scalar: BigInteger): ExtPoint {
            var res = IDENTITY
            var cur = point
            val bitLen = scalar.bitLength()
            for (i in 0 until bitLen) {
                if (scalar.testBit(i)) {
                    res = addPoints(res, cur)
                }
                if (i + 1 < bitLen) {
                    cur = addPoints(cur, cur)
                }
            }
            return res
        }

        private fun encodePoint(pt: ExtPoint): ByteArray {
            val zInv = pt.z.modInverse(P)
            val x = pt.x.multiply(zInv).mod(P)
            val y = pt.y.multiply(zInv).mod(P)
            val out = bigIntegerToLittleEndian32(y)
            if (x.testBit(0)) {
                out[31] = (out[31].toInt() or 0x80).toByte()
            }
            return out
        }

        private fun decodePoint(bytes: ByteArray): ExtPoint? {
            if (bytes.size != 32) return null
            val signBit = (bytes[31].toInt() ushr 7) and 1
            val yBytes = bytes.copyOf()
            yBytes[31] = (yBytes[31].toInt() and 0x7F).toByte()
            val y = littleEndianToBigInteger(yBytes)
            if (y >= P) return null

            val y2 = y.multiply(y).mod(P)
            val u = y2.subtract(BigInteger.ONE).mod(P)
            val v = D.multiply(y2).add(BigInteger.ONE).mod(P)
            if (v.signum() == 0) return null

            val v3 = v.multiply(v).mod(P).multiply(v).mod(P)
            val v7 = v3.multiply(v3).mod(P).multiply(v).mod(P)
            var x = u.multiply(v3).mod(P)
                .multiply(u.multiply(v7).mod(P).modPow(P_MINUS_5_DIV_8, P))
                .mod(P)

            val vx2 = v.multiply(x).mod(P).multiply(x).mod(P)
            if (vx2 != u) {
                val negU = P.subtract(u).mod(P)
                if (vx2 == negU) {
                    x = x.multiply(SQRT_M1).mod(P)
                } else {
                    return null
                }
            }

            if (x.signum() == 0 && signBit == 1) {
                return null
            }
            val actualSign = if (x.testBit(0)) 1 else 0
            if (actualSign != signBit) {
                x = P.subtract(x).mod(P)
            }

            // Confirm point equation -x^2 + y^2 == 1 + d * x^2 * y^2 (mod P)
            val x2 = x.multiply(x).mod(P)
            val lhs = y2.subtract(x2).mod(P)
            val rhs = BigInteger.ONE.add(D.multiply(x2).mod(P).multiply(y2)).mod(P)
            if (lhs != rhs) return null

            return makeAffinePoint(x, y)
        }

        private fun littleEndianToBigInteger(bytes: ByteArray): BigInteger {
            val be = ByteArray(bytes.size)
            for (i in bytes.indices) {
                be[bytes.size - 1 - i] = bytes[i]
            }
            return BigInteger(1, be)
        }

        private fun bigIntegerToLittleEndian32(value: BigInteger): ByteArray {
            val rawBe = value.toByteArray()
            val out = ByteArray(32)
            for (i in 0 until 32) {
                val beIdx = rawBe.size - 1 - i
                if (beIdx >= 0) {
                    out[i] = rawBe[beIdx]
                }
            }
            return out
        }

        private fun sha512(data: ByteArray): ByteArray =
            MessageDigest.getInstance("SHA-512").digest(data)
    }
}
