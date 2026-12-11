// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.rdp.sync.network.SyncFile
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
import java.util.concurrent.TimeUnit

class SshDavConflict : IOException("The SSH profiles changed in WebDAV; reload before saving.")
class SshDavReadOnly : IOException("The WebDAV server did not provide a strong ETag; profiles cannot be overwritten safely.")
class SshDavFailure internal constructor() : IOException("SSH profile sync failed")

class SshDavSnapshot internal constructor(
    val profiles: List<SshProfileWire>,
    internal val scope: Any,
    internal val missing: Boolean,
    internal val strongTag: String?,
) {
    val canUpdate get() = missing || strongTag != null
}

/** Shared by the network request and user confirmation so a confirmed URL cannot drift. */
internal fun sshDavDocumentUrl(baseUrl: String): HttpUrl = (
    WebDavSyncService.buildFileUrl(
        baseUrl.trim().trimEnd('/').removeSuffix("/" + SshProfileCodec.FILE_NAME), SyncFile.PROFILES,
    ).removeSuffix(SyncFile.PROFILES.fileName) + SshProfileCodec.FILE_NAME
).toHttpUrl()

/** Metadata-only transport. Call off the main thread. Never takes SSH credentials or touches old RDP files. */
class SshProfileDav(baseUrl: String, davUsername: String, davPassword: String) {
    private val scope = Any()
    private val target = sshDavDocumentUrl(baseUrl)
    internal val ancestorScope = sshDavAncestorScope(target.toString(), davUsername)
    private val authorization: String

    init {
        require(davUsername.isNotBlank() && ':' !in davUsername && davPassword.isNotEmpty())
        authorization = Credentials.basic(davUsername, davPassword, Charsets.UTF_8)
    }

    fun load(): SshDavSnapshot = safe {
        client.newCall(request().get().build()).execute().use { res ->
            if (res.code == 404) return@use SshDavSnapshot(emptyList(), scope, true, null)
            if (res.code != 200) throw SshDavFailure()
            if (res.header("Content-Encoding") != null || res.header("Content-Range") != null) throw SshDavFailure()
            val body = res.body ?: throw SshDavFailure()
            if (body.contentLength() > MaxSize) throw SshDavFailure()
            val buffer = Buffer()
            while (buffer.size <= MaxSize) {
                val count = body.source().read(buffer, MaxSize + 1 - buffer.size)
                if (count < 0) break
            }
            if (buffer.size > MaxSize) throw SshDavFailure()
            val bytes = buffer.readByteArray()
            val chars = Charsets.UTF_8.newDecoder().decode(java.nio.ByteBuffer.wrap(bytes))
            val tag = res.headers.values("ETag").singleOrNull()?.takeIf(::isStrong)
            SshDavSnapshot(SshProfileCodec.decode(chars.toString()), scope, false, tag)
        }
    }

    fun save(profiles: List<SshProfileWire>, from: SshDavSnapshot) = safe {
        if (from.scope !== scope || !from.canUpdate) throw SshDavReadOnly()
        val req = request().put(SshProfileCodec.encode(profiles).toRequestBody(media))
        if (from.missing) req.header("If-None-Match", "*")
        else req.header("If-Match", from.strongTag ?: throw SshDavReadOnly())
        client.newCall(req.build()).execute().use { response ->
            when (response.code) {
                200, 201, 204 -> Unit
                409, 412, 428 -> throw SshDavConflict()
                else -> throw SshDavFailure()
            }
        }
    }

    private fun request() = Request.Builder().url(target).header("Authorization", authorization)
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
