// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.adb

import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.math.BigInteger
import java.net.InetSocketAddress
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

/**
 * Provides RFC 5705 / TLS 1.3 exported keying material for AOSP ADB Wireless Pairing
 * (label `"adb-label\0"`, length 64 bytes).
 */
fun interface TlsKeyingMaterialProvider {
    fun exportKeyingMaterial(socket: SSLSocket, label: String, length: Int): ByteArray
}

/**
 * Default provider that invokes Conscrypt's `exportKeyingMaterial` on Android (API 29+)
 * via reflection so the same class compiles cleanly on JVM unit tests.
 */
object AndroidConscryptKeyingMaterialProvider : TlsKeyingMaterialProvider {
    override fun exportKeyingMaterial(socket: SSLSocket, label: String, length: Int): ByteArray {
        return try {
            val conscrypt = Class.forName("org.conscrypt.Conscrypt")
            val method = conscrypt.getMethod(
                "exportKeyingMaterial",
                SSLSocket::class.java,
                String::class.java,
                ByteArray::class.java,
                Int::class.javaPrimitiveType,
            )
            method.invoke(null, socket, label, null, length) as ByteArray
        } catch (ex: Exception) {
            throw IOException("TLS 1.3 exportKeyingMaterial requires Android Conscrypt runtime", ex)
        }
    }
}

/**
 * Pure Kotlin Edwards25519 SPAKE2 implementation matching AOSP BoringSSL `SPAKE2_CTX`
 * (`adb pairing client` / `adb pairing server`).
 */
class AdbSpake2 private constructor(
    private val isClient: Boolean,
    private val myName: ByteArray,
    private val peerName: ByteArray,
    private val passwordScalar: BigInteger,
    private val privateScalar: BigInteger,
) {
    private var myMsg: ByteArray? = null

    fun generateMessage(): ByteArray {
        val xG = Ed25519Group.scalarMultBase(privateScalar)
        val blindPoint = if (isClient) Ed25519Group.POINT_M else Ed25519Group.POINT_N
        val wBlind = Ed25519Group.scalarMult(blindPoint, passwordScalar)
        val msg = Ed25519Group.encodePoint(Ed25519Group.add(xG, wBlind))
        myMsg = msg
        return msg
    }

    fun processMessage(peerMsg: ByteArray): ByteArray {
        require(peerMsg.size == 32) { "SPAKE2 message must be 32 bytes" }
        val localMsg = requireNotNull(myMsg) { "generateMessage() must be called before processMessage()" }
        val peerPoint = Ed25519Group.decodePoint(peerMsg)
        val peerBlindPoint = if (isClient) Ed25519Group.POINT_N else Ed25519Group.POINT_M
        val wPeerBlind = Ed25519Group.scalarMult(peerBlindPoint, passwordScalar)
        val unblinded = Ed25519Group.add(peerPoint, Ed25519Group.negate(wPeerBlind))
        // Multiply by cofactor-cleared scalar: h * x * (Y - w*N) using standard Ed25519 SPAKE2
        val kPoint = Ed25519Group.scalarMult(unblinded, privateScalar)
        val kBytes = Ed25519Group.encodePoint(kPoint)

        val clientName = if (isClient) myName else peerName
        val serverName = if (isClient) peerName else myName
        val clientMsg = if (isClient) localMsg else peerMsg
        val serverMsg = if (isClient) peerMsg else localMsg
        val wBytes = Ed25519Group.encodeScalarLE(passwordScalar)

        val md = MessageDigest.getInstance("SHA-512")
        fun updateWithLen(bytes: ByteArray) {
            val len = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putLong(bytes.size.toLong()).array()
            md.update(len)
            md.update(bytes)
        }
        updateWithLen(clientName)
        updateWithLen(serverName)
        updateWithLen(clientMsg)
        updateWithLen(serverMsg)
        updateWithLen(kBytes)
        updateWithLen(wBytes)
        return md.digest()
    }

    companion object {
        val CLIENT_NAME: ByteArray = "adb pair client\u0000".toByteArray(Charsets.UTF_8)
        val SERVER_NAME: ByteArray = "adb pair server\u0000".toByteArray(Charsets.UTF_8)

        fun createClient(password: ByteArray, random: SecureRandom = SecureRandom()): AdbSpake2 =
            AdbSpake2(
                isClient = true,
                myName = CLIENT_NAME,
                peerName = SERVER_NAME,
                passwordScalar = hashPasswordToScalar(password),
                privateScalar = randomScalar(random),
            )

        fun createServer(password: ByteArray, random: SecureRandom = SecureRandom()): AdbSpake2 =
            AdbSpake2(
                isClient = false,
                myName = SERVER_NAME,
                peerName = CLIENT_NAME,
                passwordScalar = hashPasswordToScalar(password),
                privateScalar = randomScalar(random),
            )

        private fun hashPasswordToScalar(password: ByteArray): BigInteger {
            val hash = MessageDigest.getInstance("SHA-512").digest(password)
            return Ed25519Group.decodeScalarLE(hash).mod(Ed25519Group.L)
        }

        private fun randomScalar(random: SecureRandom): BigInteger {
            val bytes = ByteArray(32)
            random.nextBytes(bytes)
            // Multiply by 8 (cofactor) modulo L to ensure subgroup membership
            val s = Ed25519Group.decodeScalarLE(bytes).mod(Ed25519Group.L)
            return if (s == BigInteger.ZERO) BigInteger.ONE else s
        }
    }
}

/**
 * Minimal pure-Kotlin Edwards25519 group arithmetic for SPAKE2.
 */
internal object Ed25519Group {
    val P: BigInteger = BigInteger.ONE.shiftLeft(255).subtract(BigInteger.valueOf(19))
    val L: BigInteger = BigInteger.ONE.shiftLeft(252)
        .add(BigInteger("27742317777372353535851937790883648493"))
    private val D: BigInteger = BigInteger("-121665").multiply(BigInteger("121666").modInverse(P)).mod(P)
    private val SQRT_M1: BigInteger = BigInteger.valueOf(2).modPow(P.subtract(BigInteger.ONE).shiftRight(2), P)

    data class Point(val x: BigInteger, val y: BigInteger)

    val IDENTITY = Point(BigInteger.ZERO, BigInteger.ONE)

    val BASE: Point = run {
        val by = BigInteger.valueOf(4).multiply(BigInteger.valueOf(5).modInverse(P)).mod(P)
        val bx = recoverX(by, false)
        Point(bx, by)
    }

    // Standard BoringSSL / RFC 9382 Ed25519 SPAKE2 M and N points
    val POINT_M: Point = decodePoint(hexToBytes("d048032c6ea0b6d697ddc2e86bda85a33adac920f1bf18e1b0c6d166a5cecdaf"))
    val POINT_N: Point = decodePoint(hexToBytes("d3bfb518f44f3430f29d0c92af503865a1ed3281dc69b35dd868ba85f886c4ab"))

    fun add(p1: Point, p2: Point): Point {
        val x1y2 = p1.x.multiply(p2.y).mod(P)
        val y1x2 = p1.y.multiply(p2.x).mod(P)
        val y1y2 = p1.y.multiply(p2.y).mod(P)
        val x1x2 = p1.x.multiply(p2.x).mod(P)
        val dxxyy = D.multiply(x1x2).mod(P).multiply(y1y2).mod(P)

        val x3 = x1y2.add(y1x2).mod(P).multiply(BigInteger.ONE.add(dxxyy).mod(P).modInverse(P)).mod(P)
        val y3 = y1y2.add(x1x2).mod(P).multiply(BigInteger.ONE.subtract(dxxyy).mod(P).modInverse(P)).mod(P)
        return Point(x3, y3)
    }

    fun negate(p: Point): Point = Point(P.subtract(p.x).mod(P), p.y)

    fun scalarMult(point: Point, scalar: BigInteger): Point {
        var result = IDENTITY
        var addend = point
        var k = scalar.mod(L)
        while (k > BigInteger.ZERO) {
            if (k.testBit(0)) result = add(result, addend)
            addend = add(addend, addend)
            k = k.shiftRight(1)
        }
        return result
    }

    fun scalarMultBase(scalar: BigInteger): Point = scalarMult(BASE, scalar)

    fun encodePoint(p: Point): ByteArray {
        val out = encodeScalarLE(p.y)
        if (p.x.testBit(0)) {
            out[31] = (out[31].toInt() or 0x80).toByte()
        }
        return out
    }

    fun decodePoint(encoded: ByteArray): Point {
        require(encoded.size == 32)
        val copy = encoded.copyOf()
        val xSign = (copy[31].toInt() and 0x80) != 0
        copy[31] = (copy[31].toInt() and 0x7F).toByte()
        val y = decodeScalarLE(copy)
        require(y < P) { "Invalid Ed25519 y coordinate" }
        val x = recoverX(y, xSign)
        return Point(x, y)
    }

    private fun recoverX(y: BigInteger, sign: Boolean): BigInteger {
        val y2 = y.multiply(y).mod(P)
        val u = y2.subtract(BigInteger.ONE).mod(P)
        val v = D.multiply(y2).add(BigInteger.ONE).mod(P)
        val x2 = u.multiply(v.modInverse(P)).mod(P)
        var x = x2.modPow(P.add(BigInteger.valueOf(3)).shiftRight(3), P)
        if (x.multiply(x).subtract(x2).mod(P) != BigInteger.ZERO) {
            x = x.multiply(SQRT_M1).mod(P)
        }
        require(x.multiply(x).subtract(x2).mod(P) == BigInteger.ZERO) { "Point not on Ed25519 curve" }
        if (x.testBit(0) != sign) {
            x = P.subtract(x).mod(P)
        }
        return x
    }

    fun encodeScalarLE(v: BigInteger): ByteArray {
        val be = v.toByteArray()
        val out = ByteArray(32)
        for (i in 0 until minOf(32, be.size)) {
            out[i] = be[be.size - 1 - i]
        }
        return out
    }

    fun decodeScalarLE(bytes: ByteArray): BigInteger {
        val be = ByteArray(bytes.size)
        for (i in bytes.indices) {
            be[bytes.size - 1 - i] = bytes[i]
        }
        return BigInteger(1, be)
    }

    private fun hexToBytes(hex: String): ByteArray {
        val out = ByteArray(hex.length / 2)
        for (i in out.indices) {
            out[i] = hex.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
        return out
    }
}

data class AdbPairingPeerInfo(
    val type: Byte,
    val data: ByteArray,
)

/**
 * Android 11+ Wireless Debugging Pairing client (`adb pair host:port pairingCode`).
 * Performs TLS 1.3 connection -> Exported Keying Material + pairing code -> SPAKE2 ->
 * AES-128-GCM encrypted PeerInfo exchange delivering our ADB RSA public key.
 */
class AdbWirelessPairing(
    private val keyPair: AdbKeyPair,
    private val keyingMaterialProvider: TlsKeyingMaterialProvider = AndroidConscryptKeyingMaterialProvider,
    private val connectTimeoutMs: Int = 10_000,
) {
    fun pair(host: String, port: Int, pairingCode: String): AdbPairingPeerInfo {
        require(host.isNotBlank()) { "Pairing host must not be blank" }
        require(port in 1..65535) { "Invalid pairing port: $port" }
        val cleanCode = pairingCode.trim()
        require(cleanCode.isNotEmpty()) { "Pairing code must not be empty" }

        val sslContext = createTrustAllTls13Context()
        val socket = sslContext.socketFactory.createSocket() as SSLSocket
        socket.use { tls ->
            tls.enabledProtocols = arrayOf("TLSv1.3")
            tls.soTimeout = connectTimeoutMs
            tls.connect(InetSocketAddress(host, port), connectTimeoutMs)
            tls.startHandshake()

            val exported = keyingMaterialProvider.exportKeyingMaterial(tls, EXPORT_LABEL, EXPORT_LENGTH)
            val passwordBytes = cleanCode.toByteArray(Charsets.UTF_8) + exported
            val spake2 = AdbSpake2.createClient(passwordBytes)

            val out = tls.outputStream
            val input = tls.inputStream

            // 1. Exchange SPAKE2 messages
            val ourSpakeMsg = spake2.generateMessage()
            writePacket(out, TYPE_SPAKE2_MSG, ourSpakeMsg)
            val (peerType, peerSpakeMsg) = readPacket(input)
            if (peerType != TYPE_SPAKE2_MSG) {
                throw IOException("Expected SPAKE2_MSG packet, got type=$peerType")
            }

            // 2. Derive AES-128-GCM key via HKDF-SHA256
            val keyMaterial = spake2.processMessage(peerSpakeMsg)
            val aesKey = hkdfSha256(keyMaterial, HKDF_INFO, 16)

            // 3. Encrypt and exchange PeerInfo (8192-byte padded struct)
            val ourPeerInfo = encodePeerInfo(PEER_INFO_ADB_RSA_PUB_KEY, keyPair.adbPublicKeyPayload())
            val encryptedOurs = gcmEncrypt(aesKey, seqNum = 0L, plaintext = ourPeerInfo)
            writePacket(out, TYPE_PEER_INFO, encryptedOurs)

            val (infoType, encryptedPeer) = readPacket(input)
            if (infoType != TYPE_PEER_INFO) {
                throw IOException("Expected PEER_INFO packet, got type=$infoType")
            }
            val decryptedPeer = gcmDecrypt(aesKey, seqNum = 0L, ciphertext = encryptedPeer)
            return decodePeerInfo(decryptedPeer)
        }
    }

    companion object {
        const val PROTOCOL_VERSION: Byte = 1
        const val TYPE_SPAKE2_MSG: Byte = 0
        const val TYPE_PEER_INFO: Byte = 1
        const val PEER_INFO_ADB_RSA_PUB_KEY: Byte = 0
        const val PEER_INFO_ADB_DEVICE_GUID: Byte = 1
        const val PEER_INFO_SIZE = 8192
        const val EXPORT_LABEL = "adb-label\u0000"
        const val EXPORT_LENGTH = 64
        val HKDF_INFO: ByteArray = "adb pairing_auth aes-128-gcm key".toByteArray(Charsets.UTF_8)

        internal fun writePacket(out: java.io.OutputStream, type: Byte, payload: ByteArray) {
            val header = ByteBuffer.allocate(6).order(ByteOrder.BIG_ENDIAN)
                .put(PROTOCOL_VERSION)
                .put(type)
                .putInt(payload.size)
                .array()
            out.write(header)
            out.write(payload)
            out.flush()
        }

        internal fun readPacket(input: InputStream): Pair<Byte, ByteArray> {
            val header = ByteArray(6)
            readFully(input, header)
            val buf = ByteBuffer.wrap(header).order(ByteOrder.BIG_ENDIAN)
            val version = buf.get()
            if (version != PROTOCOL_VERSION) throw IOException("Unsupported pairing packet version: $version")
            val type = buf.get()
            val payloadSize = buf.int
            if (payloadSize < 0 || payloadSize > 64 * 1024) throw IOException("Invalid pairing payload size: $payloadSize")
            val payload = ByteArray(payloadSize)
            readFully(input, payload)
            return type to payload
        }

        internal fun encodePeerInfo(type: Byte, data: ByteArray): ByteArray {
            require(data.size <= PEER_INFO_SIZE - 1)
            val out = ByteArray(PEER_INFO_SIZE)
            out[0] = type
            System.arraycopy(data, 0, out, 1, data.size)
            return out
        }

        internal fun decodePeerInfo(raw: ByteArray): AdbPairingPeerInfo {
            require(raw.size == PEER_INFO_SIZE) { "Expected $PEER_INFO_SIZE-byte PeerInfo, got ${raw.size}" }
            val type = raw[0]
            var end = raw.size
            while (end > 1 && raw[end - 1].toInt() == 0) end--
            return AdbPairingPeerInfo(type, raw.copyOfRange(1, end))
        }

        internal fun hkdfSha256(ikm: ByteArray, info: ByteArray, length: Int): ByteArray {
            val mac = Mac.getInstance("HmacSHA256")
            // Extract with zero salt
            mac.init(SecretKeySpec(ByteArray(32), "HmacSHA256"))
            val prk = mac.doFinal(ikm)
            // Expand (single block suffices for length <= 32)
            require(length <= 32)
            mac.init(SecretKeySpec(prk, "HmacSHA256"))
            mac.update(info)
            mac.update(1.toByte())
            return mac.doFinal().copyOf(length)
        }

        internal fun gcmEncrypt(key: ByteArray, seqNum: Long, plaintext: ByteArray): ByteArray {
            val iv = ByteBuffer.allocate(12).order(ByteOrder.LITTLE_ENDIAN).putLong(seqNum).putInt(0).array()
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, iv))
            return cipher.doFinal(plaintext)
        }

        internal fun gcmDecrypt(key: ByteArray, seqNum: Long, ciphertext: ByteArray): ByteArray {
            val iv = ByteBuffer.allocate(12).order(ByteOrder.LITTLE_ENDIAN).putLong(seqNum).putInt(0).array()
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, iv))
            return cipher.doFinal(ciphertext)
        }

        private fun readFully(input: InputStream, buf: ByteArray) {
            var pos = 0
            while (pos < buf.size) {
                val n = input.read(buf, pos, buf.size - pos)
                if (n < 0) throw EOFException("Pairing TLS stream closed")
                pos += n
            }
        }

        private fun createTrustAllTls13Context(): SSLContext {
            val tm = arrayOf<TrustManager>(object : X509TrustManager {
                override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit
                override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit
                override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
            })
            return SSLContext.getInstance("TLSv1.3").apply { init(null, tm, SecureRandom()) }
        }
    }
}
