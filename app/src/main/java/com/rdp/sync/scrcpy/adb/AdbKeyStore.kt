// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.adb

import android.content.Context
import java.io.File
import java.math.BigInteger
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.interfaces.RSAPublicKey
import java.security.spec.PKCS8EncodedKeySpec
import java.security.spec.X509EncodedKeySpec
import java.util.Base64
import javax.crypto.Cipher

/**
 * Local-only per-device ADB RSA-2048 keypair.
 * Never uploaded to WebDAV or exported.
 */
class AdbKeyPair(val keyPair: KeyPair, val identity: String = DEFAULT_IDENTITY) {
    val rsaPublicKey: RSAPublicKey = keyPair.public as RSAPublicKey

    /**
     * Encodes the RSA-2048 public key into AOSP's 524-byte `RSAPublicKey` wire structure,
     * Base64-encodes it, and appends `" <identity>\0"`.
     */
    fun adbPublicKeyPayload(): ByteArray {
        val binary = encodeAospPublicKey(rsaPublicKey)
        val b64 = Base64.getEncoder().encodeToString(binary)
        return "$b64 $identity\u0000".toByteArray(Charsets.UTF_8)
    }

    /**
     * Signs an ADB AUTH_TOKEN (20 bytes) using AOSP's PKCS#1 v1.5 SHA-1 DigestInfo signature
     * over the raw token (adbd calls RSA_sign(NID_sha1, token, 20, ...) without re-hashing).
     */
    fun signAuthToken(token: ByteArray): ByteArray {
        require(token.size == 20) { "ADB AUTH token must be 20 bytes, got ${token.size}" }
        val digestInfo = ByteArray(SHA1_ASN1_PREFIX.size + token.size)
        System.arraycopy(SHA1_ASN1_PREFIX, 0, digestInfo, 0, SHA1_ASN1_PREFIX.size)
        System.arraycopy(token, 0, digestInfo, SHA1_ASN1_PREFIX.size, token.size)
        val cipher = Cipher.getInstance("RSA/ECB/PKCS1Padding")
        cipher.init(Cipher.ENCRYPT_MODE, keyPair.private)
        return cipher.doFinal(digestInfo)
    }

    companion object {
        const val DEFAULT_IDENTITY = "user@rdpsync"
        const val AOSP_RSA_KEY_BYTES = 524
        private const val KEY_LENGTH_WORDS = 64 // 2048 / 32

        private val SHA1_ASN1_PREFIX = byteArrayOf(
            0x30, 0x21, 0x30, 0x09, 0x06, 0x05, 0x2b, 0x0e,
            0x03, 0x02, 0x1a, 0x05, 0x00, 0x04, 0x14,
        )

        fun generate(identity: String = DEFAULT_IDENTITY): AdbKeyPair {
            val generator = KeyPairGenerator.getInstance("RSA")
            generator.initialize(2048)
            return AdbKeyPair(generator.generateKeyPair(), identity)
        }

        /**
         * Encodes an RSA-2048 public key into AOSP's 524-byte little-endian `RSAPublicKey` struct:
         * - uint32 len (64)
         * - uint32 n0inv (-n^-1 mod 2^32)
         * - uint32 n[64]
         * - uint32 rr[64] (2^4096 mod n)
         * - uint32 exponent
         */
        fun encodeAospPublicKey(publicKey: RSAPublicKey): ByteArray {
            val modulus = publicKey.modulus
            require(modulus.bitLength() == 2048) { "ADB requires RSA-2048 key, got ${modulus.bitLength()} bits" }
            val r32 = BigInteger.ONE.shiftLeft(32)
            val r = BigInteger.ONE.shiftLeft(2048)
            val rr = r.multiply(r).mod(modulus)
            val n0inv = r32.subtract(modulus.mod(r32).modInverse(r32)).mod(r32)

            val buf = ByteBuffer.allocate(AOSP_RSA_KEY_BYTES).order(ByteOrder.LITTLE_ENDIAN)
            buf.putInt(KEY_LENGTH_WORDS)
            buf.putInt(n0inv.toInt())

            var nRem = modulus
            for (i in 0 until KEY_LENGTH_WORDS) {
                val divRem = nRem.divideAndRemainder(r32)
                buf.putInt(divRem[1].toInt())
                nRem = divRem[0]
            }

            var rrRem = rr
            for (i in 0 until KEY_LENGTH_WORDS) {
                val divRem = rrRem.divideAndRemainder(r32)
                buf.putInt(divRem[1].toInt())
                rrRem = divRem[0]
            }

            buf.putInt(publicKey.publicExponent.toInt())
            return buf.array()
        }
    }
}

/**
 * Persists a per-device local ADB RSA-2048 keypair under `noBackupFilesDir/adb-keys/` (or custom dir for tests).
 */
class AdbKeyStore(private val directory: File) {
    constructor(context: Context) : this(File(context.applicationContext.noBackupFilesDir, "adb-keys"))

    private val privateFile = File(directory, "adbkey.pkcs8")
    private val publicFile = File(directory, "adbkey.x509")

    @Synchronized
    fun getOrCreate(identity: String = AdbKeyPair.DEFAULT_IDENTITY): AdbKeyPair {
        if (privateFile.isFile && publicFile.isFile) {
            return loadExisting(identity)
        }
        if (!directory.exists() && !directory.mkdirs() && !directory.isDirectory) {
            throw IllegalStateException("Cannot create ADB key directory")
        }
        val created = AdbKeyPair.generate(identity)
        privateFile.writeBytes(created.keyPair.private.encoded)
        publicFile.writeBytes(created.keyPair.public.encoded)
        privateFile.setReadable(false, false)
        privateFile.setReadable(true, true)
        privateFile.setWritable(false, false)
        privateFile.setWritable(true, true)
        return created
    }

    private fun loadExisting(identity: String): AdbKeyPair {
        val kf = KeyFactory.getInstance("RSA")
        val priv = kf.generatePrivate(PKCS8EncodedKeySpec(privateFile.readBytes()))
        val pub = kf.generatePublic(X509EncodedKeySpec(publicFile.readBytes()))
        return AdbKeyPair(KeyPair(pub, priv), identity)
    }
}
