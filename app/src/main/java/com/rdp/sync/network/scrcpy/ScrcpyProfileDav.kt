// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import okhttp3.Credentials
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import java.io.IOException
import java.security.MessageDigest
import java.util.concurrent.TimeUnit

class ScrcpyDavSnapshot(
    val profiles: List<ScrcpyProfile>,
    val etag: String?,
    val missing: Boolean,
    val version: ScrcpyDavVersion? = null,
) {
    val canUpdate: Boolean get() = missing || !etag.isNullOrBlank() || version != null
}

class ScrcpyDeviceDavSnapshot(
    val profiles: List<ScrcpyProfile>,
    val passwords: Map<String, String>,
    val etag: String?,
    val missing: Boolean,
    val version: ScrcpyDavVersion? = null,
) {
    val canUpdate: Boolean get() = missing || !etag.isNullOrBlank() || version != null
}

class ScrcpyDavVersion internal constructor(
    internal val size: Int,
    internal val hash: ByteArray,
    val needsRepair: Boolean,
)

class ScrcpyDamagedDocument : IOException("The remote phone file is damaged.")
class ScrcpyUnverifiedUpload : IOException("The remote phone file did not match the uploaded data.")

open class ScrcpyDavFailure(message: String) : IOException(message)
class ScrcpyDavConflict : ScrcpyDavFailure("Remote Scrcpy profile file changed concurrently; please retry sync.")
class ScrcpyDavReadOnly : ScrcpyDavFailure("Remote WebDAV server did not return an ETag; refusing blind overwrite.")
class ScrcpyDavAuthFailed : ScrcpyDavFailure("WebDAV authentication failed.")

/**
 * WebDAV transport for `rdpsync_scrcpy_profiles.json` and `rdpsync_scrcpy_devices.json`.
 * Uses conditional `If-Match` / `If-None-Match` headers for optimistic concurrency control.
 */
class ScrcpyProfileDav(
    baseUrl: String,
    username: String,
    password: String,
    private val client: OkHttpClient = defaultClient(),
) {
    private val baseHttpUrl: HttpUrl = normalizeBaseUrl(baseUrl)
    private val authHeader: String = Credentials.basic(username, password, Charsets.UTF_8)

    fun profilesUrl(): HttpUrl = baseHttpUrl.newBuilder().addPathSegment(ScrcpyProfileCodec.FILE_NAME).build()
    fun devicesUrl(): HttpUrl = baseHttpUrl.newBuilder().addPathSegment(ScrcpyDeviceDocument.FILE_NAME).build()

    private class Raw(val bytes: ByteArray, val etag: String?) {
        fun version(repair: Boolean) =
            ScrcpyDavVersion(bytes.size, MessageDigest.getInstance("SHA-256").digest(bytes), repair)
    }

    private fun read(url: HttpUrl, limit: Long): Raw? {
        val request = Request.Builder().url(url).header("Authorization", authHeader)
            .header("Cache-Control", "no-cache").get().build()
        client.newCall(request).execute().use { response ->
            if (response.code == 404) return null
            if (response.code == 401 || response.code == 403) throw ScrcpyDavAuthFailed()
            if (response.code != 200) throw ScrcpyDavFailure("WebDAV GET failed (${response.code})")
            val source = response.body?.source() ?: throw ScrcpyDavFailure("Empty WebDAV response")
            if (source.request(limit + 1)) throw ScrcpyDamagedDocument()
            return Raw(source.readByteArray(), response.header("ETag")?.takeIf { it.startsWith('"') })
        }
    }

    // Only a repeated suffix of a separately validated document is recoverable.
    // Never cut at the last brace or join multiple documents.
    private fun <T> parse(raw: Raw, replaceDamaged: Boolean, decode: (String) -> T): Pair<T?, ScrcpyDavVersion> {
        val body = raw.bytes
        fun candidate(end: Int): T? = try {
            decode(body.decodeToString(0, end, throwOnInvalidSequence = true))
        } catch (_: Exception) { null }
        candidate(body.size)?.let { return it to raw.version(false) }
        var attempts = 0
        for (len in minOf(64, body.size / 2) downTo 1) {
            val end = body.size - len
            if (body[end - 1] != '}'.code.toByte() ||
                (0 until len).any { body[end + it] != body[end - len + it] }) continue
            if (++attempts > 3) break
            candidate(end)?.let { return it to raw.version(true) }
        }
        if (replaceDamaged) return null to raw.version(true)
        throw ScrcpyDamagedDocument()
    }

    fun loadProfiles(replaceDamaged: Boolean = false): ScrcpyDavSnapshot {
        val raw = read(profilesUrl(), ScrcpyProfileCodec.MAX_BYTES.toLong())
            ?: return ScrcpyDavSnapshot(emptyList(), null, missing = true)
        val (rows, version) = parse(raw, replaceDamaged, ScrcpyProfileCodec::decode)
        return ScrcpyDavSnapshot(rows.orEmpty(), raw.etag, false, version)
    }

    fun saveProfiles(profiles: List<ScrcpyProfile>, base: ScrcpyDavSnapshot): String? {
        if (!base.canUpdate) throw ScrcpyDavReadOnly()
        return putConditional(profilesUrl(), ScrcpyProfileCodec.encode(profiles), base.missing,
            base.etag, base.version, ScrcpyProfileCodec.MAX_BYTES.toLong())
    }

    fun loadDevices(replaceDamaged: Boolean = false): ScrcpyDeviceDavSnapshot {
        val raw = read(devicesUrl(), ScrcpyDeviceDocument.MAX_BYTES)
            ?: return ScrcpyDeviceDavSnapshot(emptyList(), emptyMap(), null, missing = true)
        val (doc, version) = parse(raw, replaceDamaged) { ScrcpyDeviceDocument.decode(it) }
        return ScrcpyDeviceDavSnapshot(doc?.profiles.orEmpty(), doc?.passwords.orEmpty(), raw.etag, false, version)
    }

    fun saveDevices(document: ScrcpyDeviceDocument, base: ScrcpyDeviceDavSnapshot): String? {
        if (!base.canUpdate) throw ScrcpyDavReadOnly()
        return putConditional(devicesUrl(), document.encode(), base.missing,
            base.etag, base.version, ScrcpyDeviceDocument.MAX_BYTES)
    }

    private fun putConditional(url: HttpUrl, payload: String, missing: Boolean, etag: String?,
                               version: ScrcpyDavVersion?, limit: Long): String? {
        // Some DAV backends overwrite in place and retain bytes past the new EOF.
        // JSON permits trailing spaces. Measure bytes, including multibyte names.
        val encoded = payload.toByteArray(Charsets.UTF_8)
        val bytes = if (version != null && version.size > encoded.size)
            encoded.copyOf(version.size).also { it.fill(32, encoded.size) } else encoded
        val builder = Request.Builder().url(url)
            .header("Authorization", authHeader).put(bytes.toRequestBody(JSON_MEDIA_TYPE))
        when {
            missing -> builder.header("If-None-Match", "*")
            !etag.isNullOrBlank() -> builder.header("If-Match", etag)
            else -> {
                val current = read(url, limit) ?: throw ScrcpyDavConflict()
                if (version == null || !MessageDigest.isEqual(version.hash, current.version(false).hash))
                    throw ScrcpyDavConflict()
                builder.header("If-Match", "*")
            }
        }
        client.newCall(builder.build()).execute().use { response ->
            if (response.code == 412 || response.code == 409) throw ScrcpyDavConflict()
            if (response.code == 401 || response.code == 403) throw ScrcpyDavAuthFailed()
            if (!response.isSuccessful) throw ScrcpyDavFailure("WebDAV PUT failed (${response.code})")
        }
        repeat(3) { attempt ->
            if (attempt != 0) Thread.sleep(250L * attempt)
            val stored = try { read(url, limit) } catch (_: IOException) { null }
            if (stored != null && stored.bytes.contentEquals(bytes)) return stored.etag
        }
        throw ScrcpyUnverifiedUpload()
    }

    companion object {
        private val JSON_MEDIA_TYPE = "application/json; charset=utf-8".toMediaType()

        private fun normalizeBaseUrl(raw: String): HttpUrl {
            val trimmed = raw.trim().trimEnd('/') + "/"
            val parsed = trimmed.toHttpUrl()
            require(parsed.scheme == "https" || parsed.scheme == "http") { "Unsupported WebDAV scheme" }
            return parsed
        }

        private fun defaultClient(): OkHttpClient = OkHttpClient.Builder()
            .connectTimeout(15, TimeUnit.SECONDS)
            .readTimeout(20, TimeUnit.SECONDS)
            .writeTimeout(20, TimeUnit.SECONDS)
            .followRedirects(false)
            .followSslRedirects(false)
            .build()
    }
}
