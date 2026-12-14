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
import java.util.concurrent.TimeUnit

class ScrcpyDavSnapshot(
    val profiles: List<ScrcpyProfile>,
    val etag: String?,
    val missing: Boolean,
) {
    val canUpdate: Boolean get() = missing || !etag.isNullOrBlank()
}

class ScrcpyDeviceDavSnapshot(
    val profiles: List<ScrcpyProfile>,
    val passwords: Map<String, String>,
    val etag: String?,
    val missing: Boolean,
) {
    val canUpdate: Boolean get() = missing || !etag.isNullOrBlank()
}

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

    fun loadProfiles(): ScrcpyDavSnapshot {
        val request = Request.Builder()
            .url(profilesUrl())
            .header("Authorization", authHeader)
            .get()
            .build()
        client.newCall(request).execute().use { response ->
            if (response.code == 404) {
                return ScrcpyDavSnapshot(emptyList(), null, missing = true)
            }
            if (response.code == 401 || response.code == 403) throw ScrcpyDavAuthFailed()
            if (!response.isSuccessful) throw ScrcpyDavFailure("WebDAV GET failed (${response.code})")
            val body = response.body?.string() ?: throw ScrcpyDavFailure("Empty WebDAV response")
            val rows = ScrcpyProfileCodec.decode(body)
            return ScrcpyDavSnapshot(rows, response.header("ETag"), missing = false)
        }
    }

    fun saveProfiles(profiles: List<ScrcpyProfile>, base: ScrcpyDavSnapshot): String? {
        if (!base.canUpdate) throw ScrcpyDavReadOnly()
        val payload = ScrcpyProfileCodec.encode(profiles)
        return putConditional(profilesUrl(), payload, base.missing, base.etag)
    }

    fun loadDevices(): ScrcpyDeviceDavSnapshot {
        val request = Request.Builder()
            .url(devicesUrl())
            .header("Authorization", authHeader)
            .get()
            .build()
        client.newCall(request).execute().use { response ->
            if (response.code == 404) {
                return ScrcpyDeviceDavSnapshot(emptyList(), emptyMap(), null, missing = true)
            }
            if (response.code == 401 || response.code == 403) throw ScrcpyDavAuthFailed()
            if (!response.isSuccessful) throw ScrcpyDavFailure("WebDAV GET failed (${response.code})")
            val body = response.body?.string() ?: throw ScrcpyDavFailure("Empty WebDAV response")
            val doc = ScrcpyDeviceDocument.decode(body)
            return ScrcpyDeviceDavSnapshot(doc.profiles, doc.passwords, response.header("ETag"), missing = false)
        }
    }

    fun saveDevices(document: ScrcpyDeviceDocument, base: ScrcpyDeviceDavSnapshot): String? {
        if (!base.canUpdate) throw ScrcpyDavReadOnly()
        val payload = document.encode()
        return putConditional(devicesUrl(), payload, base.missing, base.etag)
    }

    private fun putConditional(url: HttpUrl, payload: String, missing: Boolean, etag: String?): String? {
        val builder = Request.Builder()
            .url(url)
            .header("Authorization", authHeader)
            .put(payload.toRequestBody(JSON_MEDIA_TYPE))
        if (missing) {
            builder.header("If-None-Match", "*")
        } else {
            builder.header("If-Match", requireNotNull(etag))
        }
        client.newCall(builder.build()).execute().use { response ->
            if (response.code == 412 || response.code == 409) throw ScrcpyDavConflict()
            if (response.code == 401 || response.code == 403) throw ScrcpyDavAuthFailed()
            if (!response.isSuccessful) throw ScrcpyDavFailure("WebDAV PUT failed (${response.code})")
            return response.header("ETag")
        }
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
