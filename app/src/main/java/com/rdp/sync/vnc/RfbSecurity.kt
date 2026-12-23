// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.math.BigInteger
import java.net.Socket
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.crypto.Cipher
import javax.crypto.spec.SecretKeySpec
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

internal class VncLogin(val username: String, val password: String?)
internal class VncLoginRequired(val usernameRequired: Boolean) : IOException("需要 VNC 登录凭据")
internal class VncProtocolError(
    message: String,
    val reason: Reason = Reason.PROTOCOL,
    val serverReason: String? = null,
) : IOException(if (serverReason == null) message else "$message\n$serverReason") {
    enum class Reason { PROTOCOL, LOGIN, TLS, MISSING_SSH, APPLE_FIELD }
}
internal interface VncCertificateVerifier {
    val pinned: Boolean
    fun verify(fingerprint: String)
}

internal class RfbSecurity(private val profile: VncProfile, private val login: VncLogin,
                          private val verifier: VncCertificateVerifier) {
    private lateinit var input: DataInputStream
    private lateinit var output: DataOutputStream
    var name = ""
        private set

    private fun streams(socket: Socket) {
        // No read-ahead on the plaintext streams before the TLS upgrade.
        input = DataInputStream(socket.getInputStream())
        output = DataOutputStream(socket.getOutputStream())
    }

    fun negotiate(socket: Socket): Socket {
        streams(socket)
        val minor = when (ByteArray(12).also(input::readFully).decodeToString()) {
            "RFB 003.003\n" -> 3
            "RFB 003.007\n" -> 7
            "RFB 003.008\n", "RFB 003.889\n" -> 8
            else -> throw VncProtocolError("服务器不支持 RFB 3.3 / 3.7 / 3.8")
        }
        output.writeBytes("RFB 003.00$minor\n")
        val type = if (minor == 3) input.readInt() else {
            val types = List(input.readUnsignedByte()) { input.readUnsignedByte() }
            if (types.isEmpty() && minor == 8) {
                throw VncProtocolError("服务器拒绝连接", serverReason = readReason(socket))
            }
            val order = if (login.username.isEmpty() && 2 in types) listOf(19, 2, 30, 1) else listOf(19, 30, 2, 1)
            order.firstOrNull { it in types } ?: throw VncProtocolError("没有可用的 VNC 认证方式")
        }
        if (type != 19 && verifier.pinned) throw VncProtocolError("此设备已固定 TLS 证书，拒绝降级连接", VncProtocolError.Reason.TLS)
        if (minor != 3) output.writeByte(type)
        name = when (type) { 1 -> "None"; 2 -> "VNC"; 30 -> "Apple ARD"; else -> "VeNCrypt" }
        val transport = when (type) {
            1 -> socket
            2 -> socket.also { classic() }
            30 -> socket.also { apple() }
            19 -> vencrypt(socket)
            else -> throw VncProtocolError("服务器拒绝连接或不支持此认证方式")
        }
        if ((type != 1 || minor == 8) && input.readInt() != 0) {
            throw VncProtocolError("VNC 认证失败，请核对登录信息", VncProtocolError.Reason.LOGIN,
                if (minor == 8) readReason(transport) else null)
        }
        output.writeByte(1) // Shared ClientInit
        return transport
    }

    // RFC 6143 §7.1.2–3. A missing diagnostic must never hide the original rejection.
    private fun readReason(socket: Socket): String? {
        val text = try {
            socket.soTimeout = 1_500
            val length = input.readInt()
            if (length !in 1..1024) return null
            ByteArray(length).also(input::readFully).decodeToString()
        } catch (_: IOException) { return null }

        // Treat the peer's text as untrusted, including echoed login fields and bidi controls.
        val spaces = Regex("""[\p{Cc}\p{Cf}\p{Z}]+""")
        fun clean(value: String) = spaces.replace(value, " ").trim()
        var safe = clean(text)
        val credentials = listOfNotNull(login.password, login.username, profile.username)
            .map(::clean).filter { it.isNotEmpty() }.sortedByDescending { it.length }
        for (value in credentials) safe = safe.replace(value, "…", ignoreCase = true)
        return safe.take(200).trimEnd { it == ' ' || it.isHighSurrogate() }.ifEmpty { null }
    }

    private fun password(username: Boolean): String {
        if (login.password == null || username && login.username.isEmpty()) throw VncLoginRequired(username)
        return login.password
    }

    private fun classic() {
        val secret = password(false).toByteArray()
        val key = ByteArray(8)
        try {
            for (i in 0 until minOf(8, secret.size)) key[i] = (Integer.reverse(secret[i].toInt()) ushr 24).toByte()
            val challenge = ByteArray(16).also(input::readFully)
            val des = Cipher.getInstance("DES/ECB/NoPadding")
            des.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "DES"))
            output.write(des.doFinal(challenge))
        } finally { key.fill(0); secret.fill(0) }
    }

    private fun apple() {
        val secret = password(true)
        val g = BigInteger.valueOf(input.readUnsignedShort().toLong())
        val size = input.readUnsignedShort()
        require(size in 32..512)
        fun number() = BigInteger(1, ByteArray(size).also(input::readFully))
        val prime = number()
        val server = number()
        val upper = prime.subtract(BigInteger.ONE)
        require(prime.bitLength() >= 256 && prime.testBit(0) && g > BigInteger.ONE && g < upper &&
            server > BigInteger.ONE && server < upper && prime.isProbablePrime(48))
        val exponent = BigInteger(256, SecureRandom()).setBit(255)
        fun fixed(value: BigInteger): ByteArray {
            val bytes = value.toByteArray()
            return try {
                ByteArray(size).also { bytes.copyInto(it, (size - bytes.size).coerceAtLeast(0), (bytes.size - size).coerceAtLeast(0)) }
            } finally { bytes.fill(0) }
        }
        val shared = fixed(server.modPow(exponent, prime))
        val key = MessageDigest.getInstance("MD5").digest(shared)
        val block = ByteArray(128)
        try {
            fun field(value: String, offset: Int) {
                val bytes = value.toByteArray()
                try {
                    if (bytes.size > 63 || 0.toByte() in bytes) throw VncProtocolError("Apple 登录字段最多 63 个 UTF-8 字节", VncProtocolError.Reason.APPLE_FIELD)
                    bytes.copyInto(block, offset)
                } finally { bytes.fill(0) }
            }
            field(login.username, 0)
            field(secret, 64)
            val aes = Cipher.getInstance("AES/ECB/NoPadding")
            aes.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"))
            output.write(aes.doFinal(block))
            output.write(fixed(g.modPow(exponent, prime)))
        } finally { shared.fill(0); key.fill(0); block.fill(0) }
    }

    /** Each connection owns a fresh context. A second TLS exchange cannot change the approved peer. */
    private class SessionLeaf : X509TrustManager {
        @Volatile private var presented: ByteArray? = null
        override fun getAcceptedIssuers() = emptyArray<X509Certificate>()
        override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) = throw CertificateException()
        @Synchronized override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
            val leaf = chain.firstOrNull()?.encoded ?: throw CertificateException()
            if (presented == null) presented = leaf
            else if (!leaf.contentEquals(presented)) throw CertificateException()
        }

        fun verify(tls: SSLSocket, verifier: VncCertificateVerifier) {
            // Do not offer TOFU for an unauthenticated chain. Wait for proof of possession,
            // then verify the actual session certificate before any VNC application data.
            val leaf = tls.session.peerCertificates.first().encoded
            if (!leaf.contentEquals(presented)) throw CertificateException()
            val digest = MessageDigest.getInstance("SHA-256").digest(leaf)
            verifier.verify(digest.joinToString("") { "%02x".format(it.toInt() and 255) })
        }
    }

    private fun vencrypt(socket: Socket): Socket {
        if (input.readUnsignedByte() != 0 || input.readUnsignedByte() != 2) throw VncProtocolError("需要 VeNCrypt 0.2", VncProtocolError.Reason.TLS)
        output.writeShort(2)
        require(input.readUnsignedByte() == 0)
        val offered = List(input.readUnsignedByte()) { input.readInt() }
        // Prefer X509 and use the configured username to choose between Plain and VNC.
        // Subtype 256 is unencrypted and must never be selected.
        val order = if (login.username.isEmpty()) listOf(261, 262, 260, 258, 259, 257)
                    else listOf(262, 261, 260, 259, 258, 257)
        val subtype = order.firstOrNull { it in offered }
            ?: throw VncProtocolError("没有支持的 VeNCrypt TLS 类型", VncProtocolError.Reason.TLS)
        output.writeInt(subtype)
        require(input.readUnsignedByte() == 1)
        val trust = SessionLeaf()
        val context = SSLContext.getInstance("TLS").apply { init(null, arrayOf<TrustManager>(trust), null) }
        val tls = context.socketFactory.createSocket(socket, profile.host, profile.port, true) as SSLSocket
        try {
            tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
            tls.startHandshake()
            trust.verify(tls, verifier)
            streams(tls)
            name = "VeNCrypt $subtype / ${tls.session.protocol}"
            authenticateTls(subtype)
            return tls
        } catch (e: Exception) {
            runCatching { tls.close() }
            throw e
        }
    }

    private fun authenticateTls(subtype: Int) {
        when (subtype) {
            257, 260 -> Unit
            258, 261 -> classic()
            259, 262 -> {
                val secret = password(true).toByteArray()
                val user = login.username.toByteArray()
                try {
                    require(secret.size <= 4096 && user.size <= 512)
                    output.writeInt(user.size)
                    output.writeInt(secret.size)
                    output.write(user)
                    output.write(secret)
                } finally { secret.fill(0) }
            }
        }
    }
}
