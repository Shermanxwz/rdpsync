// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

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

class VncDavConflict : IOException("The VNC profiles changed in WebDAV; reload before saving.")
class VncDavReadOnly : IOException("Could not verify the VNC WebDAV file version. No upload was attempted.")
class VncDavFailure internal constructor() : IOException("VNC profile sync failed")

class VncDavSnapshot internal constructor(
    val profiles: List<VncProfile>,
    internal val scope: Any,
    internal val missing: Boolean,
    internal val strongTag: String?,
    internal val passwords: Map<String, String> = emptyMap(),
    internal val bodyHash: ByteArray? = null,
) {
    val canUpdate get() = missing || strongTag != null || bodyHash != null
}

/** Shared by the network request and user confirmation so a confirmed URL cannot drift. */
internal fun vncDavDocumentUrl(baseUrl: String, withPasswords: Boolean = false): HttpUrl {
    val trimmed = baseUrl.trim().trimEnd('/')
    val fileName = trimmed.substringAfterLast('/')
    val folder = when (fileName) {
        VncProfileCodec.FILE_NAME, VncDeviceDocument.FILE_NAME -> trimmed.dropLast(fileName.length)
        else -> trimmed
    }
    val target = if (withPasswords) VncDeviceDocument.FILE_NAME else VncProfileCodec.FILE_NAME
    return (WebDavSyncService.normalizeCollectionUrl(folder) + target).toHttpUrl()
}

/** The two VNC files have independent URLs and conditional write tokens. Call off the main thread. */
class VncProfileDav(baseUrl: String, davUsername: String, davPassword: String) {
    private val scope = Any()
    private val target = vncDavDocumentUrl(baseUrl)
    private val deviceScope = Any()
    private val deviceTarget = vncDavDocumentUrl(baseUrl, withPasswords = true)
    internal fun scope(devices: Boolean) = vncScope((if (devices) deviceTarget else target).toString(), account)
    private val account = davUsername
    private val authorization: String

    init {
        require(davUsername.isNotBlank() && ':' !in davUsername && davPassword.isNotEmpty())
        authorization = Credentials.basic(davUsername, davPassword, Charsets.UTF_8)
    }

    fun load(): VncDavSnapshot = download(false)
    internal fun loadDevices(): VncDavSnapshot = download(true)

    private fun download(devices: Boolean): VncDavSnapshot = safe {
        val owner = if (devices) deviceScope else scope
        val limit = if (devices) VncDeviceDocument.MAX_BYTES else MaxSize
        client.newCall(request(devices).get().build()).execute().use { res ->
            if (res.code == 404) return@use VncDavSnapshot(emptyList(), owner, true, null)
            if (res.code != 200) throw VncDavFailure()
            if (res.header("Content-Encoding") != null || res.header("Content-Range") != null) throw VncDavFailure()
            val body = res.body ?: throw VncDavFailure()
            if (body.contentLength() > limit) throw VncDavFailure()
            val buffer = Buffer()
            while (buffer.size <= limit) {
                val count = body.source().read(buffer, limit + 1 - buffer.size)
                if (count < 0) break
            }
            if (buffer.size > limit) throw VncDavFailure()
            val bytes = buffer.readByteArray()
            try {
                val tags = res.headers.values("ETag")
                val raw = tags.singleOrNull()
                val tag = raw?.takeIf(::isStrong)
                val comparable = tags.isEmpty() || tag != null ||
                    (raw != null && raw.startsWith("W/") && isStrong(raw.substring(2)))
                val hash = if (comparable) MessageDigest.getInstance("SHA-256").digest(bytes) else null
                val payload = bytes.decodeToString(throwOnInvalidSequence = true)
                if (devices) {
                    val document = VncDeviceDocument.decode(payload)
                    VncDavSnapshot(document.profiles, owner, false, tag, document.passwords, hash)
                } else VncDavSnapshot(VncProfileCodec.decode(payload), owner, false, tag, bodyHash = hash)
            } finally { bytes.fill(0) }
        }
    }

    fun save(profiles: List<VncProfile>, from: VncDavSnapshot) =
        upload(from, false) { VncProfileCodec.encode(profiles) }

    internal fun saveDevices(document: VncDeviceDocument, from: VncDavSnapshot) =
        upload(from, true) { document.encode() }

    private fun upload(from: VncDavSnapshot, devices: Boolean, encode: () -> String) = safe {
        val owner = if (devices) deviceScope else scope
        if (from.scope !== owner || !from.canUpdate) throw VncDavReadOnly()
        val req = request(devices).put(encode().toRequestBody(media))
        when {
            from.missing -> req.header("If-None-Match", "*")
            from.strongTag != null -> req.header("If-Match", from.strongTag)
            else -> {
                // Compare the entire original file, including password-only changes. A wildcard
                // checks existence but cannot guard against edits between this GET and PUT.
                val current = try { download(devices) } catch (_: VncDavFailure) { throw VncDavReadOnly() }
                if (current.missing || current.bodyHash == null || from.bodyHash == null ||
                    !MessageDigest.isEqual(from.bodyHash, current.bodyHash)) throw VncDavConflict()
                req.header("If-Match", current.strongTag ?: "*")
            }
        }
        client.newCall(req.build()).execute().use { response ->
            when (response.code) {
                200, 201, 204 -> Unit
                409, 412, 428 -> throw VncDavConflict()
                else -> throw VncDavFailure()
            }
        }
    }

    private fun request(devices: Boolean) = Request.Builder().url(if (devices) deviceTarget else target).header("Authorization", authorization)
        .header("Accept-Encoding", "identity")
        .header("Cache-Control", "no-cache, no-store")

    private inline fun <T> safe(block: () -> T): T = try { block() }
    catch (e: VncDavConflict) { throw e }
    catch (e: VncDavReadOnly) { throw e }
    catch (_: Exception) { throw VncDavFailure() }

    private companion object {
        const val MaxSize = VncProfileCodec.MAX_BYTES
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
