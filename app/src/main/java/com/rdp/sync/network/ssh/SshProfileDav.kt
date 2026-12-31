// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.rdp.sync.network.WebDavSyncService
import okhttp3.Credentials
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okio.Buffer
import java.io.IOException
import java.security.MessageDigest
import java.util.concurrent.TimeUnit

class SshDavConflict : IOException("The SSH profiles changed in WebDAV; reload before saving.")
class SshDavReadOnly : IOException("Could not verify the SSH WebDAV file version. No upload was attempted.")
class SshDavFailure internal constructor() : IOException("SSH profile sync failed")

class SshDavSnapshot internal constructor(
    val profiles: List<SshProfileWire>,
    internal val scope: Any,
    internal val missing: Boolean,
    internal val strongTag: String?,
    internal val passwords: Map<String, String> = emptyMap(),
    internal val bodyHash: ByteArray? = null,
    internal val privateKeys: Map<String, SshPrivateKeyPayload> = emptyMap(),
    internal val originalSize: Int = 0,
    internal val needsRepair: Boolean = false,
) {
    val canUpdate get() = missing || strongTag != null || bodyHash != null
}

/** Shared by the network request and user confirmation so a confirmed URL cannot drift. */
internal fun sshDavDocumentUrl(baseUrl: String, withPasswords: Boolean = false): HttpUrl {
    val trimmed = baseUrl.trim().trimEnd('/')
    val fileName = trimmed.substringAfterLast('/')
    val folder = when (fileName) {
        SshProfileCodec.FILE_NAME, SshDeviceDocument.FILE_NAME -> trimmed.dropLast(fileName.length)
        else -> trimmed
    }
    val target = if (withPasswords) SshDeviceDocument.FILE_NAME else SshProfileCodec.FILE_NAME
    return (WebDavSyncService.normalizeCollectionUrl(folder) + target).toHttpUrl()
}

/** The two SSH files have independent URLs and conditional write tokens. Call off the main thread. */
class SshProfileDav(baseUrl: String, davUsername: String, davPassword: String) {
    private val scope = Any()
    private val target = sshDavDocumentUrl(baseUrl)
    private val deviceScope = Any()
    private val deviceTarget = sshDavDocumentUrl(baseUrl, withPasswords = true)
    internal val ancestorScope = sshDavAncestorScope(target.toString(), davUsername)
    private val authorization: String

    init {
        require(davUsername.isNotBlank() && ':' !in davUsername && davPassword.isNotEmpty())
        authorization = Credentials.basic(davUsername, davPassword, Charsets.UTF_8)
    }

    private class RawRead(
        val bytes: ByteArray,
        val strongTag: String?,
        val comparable: Boolean,
    )

    fun load(replaceDamaged: Boolean = false): SshDavSnapshot = download(false, replaceDamaged)
    internal fun loadDevices(replaceDamaged: Boolean = false): SshDavSnapshot = download(true, replaceDamaged)

    private fun readRaw(devices: Boolean): RawRead? {
        val limit = if (devices) SshDeviceDocument.MAX_BYTES else MaxSize
        client.newCall(request(devices).get().build()).execute().use { res ->
            if (res.code == 404) return null
            if (res.code != 200) throw SshDavFailure()
            if (res.header("Content-Encoding") != null || res.header("Content-Range") != null) throw SshDavFailure()
            val body = res.body ?: throw SshDavFailure()
            if (body.contentLength() > limit) throw SshDavFailure()
            val buffer = Buffer()
            while (buffer.size <= limit) {
                val count = body.source().read(buffer, limit + 1 - buffer.size)
                if (count < 0) break
            }
            if (buffer.size > limit) throw SshDavFailure()
            val tags = res.headers.values("ETag")
            val raw = tags.singleOrNull()
            val tag = raw?.takeIf(::isStrong)
            val comparable = tags.isEmpty() || tag != null ||
                (raw != null && raw.startsWith("W/") && isStrong(raw.substring(2)))
            return RawRead(buffer.readByteArray(), tag, comparable)
        }
    }

    private fun download(devices: Boolean, replaceDamaged: Boolean = false): SshDavSnapshot = safe {
        val owner = if (devices) deviceScope else scope
        val raw = readRaw(devices) ?: return@safe SshDavSnapshot(emptyList(), owner, true, null)
        val bytes = raw.bytes
        try {
            val hash = if (raw.comparable) MessageDigest.getInstance("SHA-256").digest(bytes) else null
            fun tryDecode(end: Int, repaired: Boolean): SshDavSnapshot? = try {
                val payload = bytes.decodeToString(0, end, throwOnInvalidSequence = true)
                if (devices) {
                    val document = SshDeviceDocument.decode(payload)
                    SshDavSnapshot(
                        document.profiles, owner, false, raw.strongTag,
                        document.passwords, hash, document.privateKeys,
                        originalSize = bytes.size, needsRepair = repaired,
                    )
                } else {
                    SshDavSnapshot(
                        SshProfileCodec.decode(payload), owner, false, raw.strongTag,
                        bodyHash = hash, originalSize = bytes.size, needsRepair = repaired,
                    )
                }
            } catch (_: Exception) {
                null
            }

            tryDecode(bytes.size, false)?.let { return@safe it }
            // Only a bounded duplicate suffix of a valid JSON document is auto-repaired.
            var attempts = 0
            for (len in minOf(64, bytes.size / 2) downTo 1) {
                val end = bytes.size - len
                if (bytes[end - 1] != '}'.code.toByte() ||
                    (0 until len).any { bytes[end + it] != bytes[end - len + it] }) continue
                if (++attempts > 3) break
                tryDecode(end, true)?.let { return@safe it }
            }
            if (replaceDamaged) {
                return@safe SshDavSnapshot(
                    emptyList(), owner, false, raw.strongTag,
                    bodyHash = hash, originalSize = bytes.size, needsRepair = true,
                )
            }
            throw SshDavFailure()
        } finally {
            bytes.fill(0)
        }
    }

    fun save(profiles: List<SshProfileWire>, from: SshDavSnapshot) =
        upload(from, false) { SshProfileCodec.encode(profiles) }

    internal fun saveDevices(document: SshDeviceDocument, from: SshDavSnapshot) =
        upload(from, true) { document.encode() }

    private fun upload(from: SshDavSnapshot, devices: Boolean, encode: () -> String) = safe {
        val owner = if (devices) deviceScope else scope
        val limit = if (devices) SshDeviceDocument.MAX_BYTES else MaxSize
        if (from.scope !== owner || !from.canUpdate) throw SshDavReadOnly()
        if (from.originalSize.toLong() > limit) throw SshDavFailure()
        // Some DAV backends overwrite in place and retain bytes past the new EOF.
        val rawBytes = encode().toByteArray(Charsets.UTF_8)
        val wireBytes = if (!from.missing && from.originalSize > rawBytes.size) {
            rawBytes.copyOf(from.originalSize).also {
                it.fill(' '.code.toByte(), rawBytes.size)
                rawBytes.fill(0)
            }
        } else rawBytes
        try {
            val req = request(devices).put(wireBytes.toRequestBody(media))
            when {
                from.missing -> req.header("If-None-Match", "*")
                from.strongTag != null -> req.header("If-Match", from.strongTag)
                else -> {
                    // Compare the entire original file, including credential-only changes. A wildcard
                    // checks existence but cannot guard against edits between this GET and PUT.
                    val current = try {
                        download(devices, replaceDamaged = from.needsRepair)
                    } catch (_: SshDavFailure) {
                        throw SshDavReadOnly()
                    }
                    if (current.missing || current.bodyHash == null || from.bodyHash == null ||
                        !MessageDigest.isEqual(from.bodyHash, current.bodyHash)) throw SshDavConflict()
                    req.header("If-Match", current.strongTag ?: "*")
                }
            }
            client.newCall(req.build()).execute().use { response ->
                when (response.code) {
                    200, 201, 204 -> Unit
                    409, 412, 428 -> throw SshDavConflict()
                    else -> throw SshDavFailure()
                }
            }
            var verified = false
            for (attempt in 0 until 3) {
                if (attempt > 0) Thread.sleep(250L * attempt)
                val stored = try { readRaw(devices) } catch (_: Exception) { null }
                if (stored != null) {
                    try {
                        if (stored.bytes.contentEquals(wireBytes)) {
                            verified = true
                            break
                        }
                    } finally {
                        stored.bytes.fill(0)
                    }
                }
            }
            if (!verified) throw SshDavFailure()
        } finally {
            wireBytes.fill(0)
        }
    }

    private fun request(devices: Boolean) = Request.Builder().url(if (devices) deviceTarget else target).header("Authorization", authorization)
        .header("Accept-Encoding", "identity")
        .header("Cache-Control", "no-cache, no-store")

    private inline fun <T> safe(block: () -> T): T = try { block() }
    catch (e: SshDavConflict) { throw e }
    catch (e: SshDavReadOnly) { throw e }
    catch (_: Exception) { throw SshDavFailure() }

    private companion object {
        const val MaxSize = 1_048_576L
        val media = "application/json; charset=utf-8".toMediaType()
        val etag = Regex("\"[!#-~]{0,128}\"")
        fun isStrong(tag: String) = etag.matches(tag)
        val client = OkHttpClient.Builder()
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(30, TimeUnit.SECONDS)
            .writeTimeout(30, TimeUnit.SECONDS)
            .callTimeout(40, TimeUnit.SECONDS)
            .proxy(java.net.Proxy.NO_PROXY)
            .followRedirects(false).followSslRedirects(false).retryOnConnectionFailure(false)
            .build()
    }
}
