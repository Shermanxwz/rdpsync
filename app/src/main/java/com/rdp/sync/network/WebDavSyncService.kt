package com.rdp.sync.network

import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import okhttp3.Credentials
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okio.Buffer
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.net.URI
import java.util.concurrent.TimeUnit

enum class SyncFile(val fileName: String) {
    PROFILES("rdpsync_profiles.json"), LEGACY_WITH_PASSWORDS("rdpsync_devices.json")
}

object WebDavSyncService {
    private const val MEDIA_TYPE = "application/json; charset=utf-8"
    private const val MAX_SYNC_BYTES = 8L * 1024L * 1024L

    private val client = OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .writeTimeout(30, TimeUnit.SECONDS)
        .followRedirects(false)
        .followSslRedirects(false)
        .build()

    fun syncToCloud(devices: JSONArray, baseUrl: String, username: String, password: String, file: SyncFile = SyncFile.PROFILES): Result<String> =
        safeSync { syncToCloudUnsafe(devices, baseUrl, username, password, file).getOrThrow() }

    private class Snapshot(
        val rows: List<JSONObject>,
        val missing: Boolean,
        val strongTag: String?,
        val originalSize: Int = 0,
        val needsRepair: Boolean = false,
    )

    private class RawFile(val bytes: ByteArray, val strongTag: String?)

    private fun String?.strongEntityTag(): String? = this?.takeIf { tag ->
        tag.length >= 2 && tag.first() == '"' && tag.last() == '"' &&
            tag.substring(1, tag.lastIndex).none { it == '"' || it.isISOControl() || it == ' ' }
    }

    /** Keep the validator and the write in this operation. Explicit Upload retains overwrite semantics. */
    internal fun <T> mergeCloud(
        baseUrl: String, username: String, password: String, file: SyncFile,
        merge: (List<JSONObject>) -> Pair<JSONArray, T>,
    ): Result<T> = safeSync {
        val read = syncFromCloudUnsafe(baseUrl, username, password, file, true).getOrThrow()
        val (payload, result) = merge(read.rows)
        syncToCloudUnsafe(payload, baseUrl, username, password, file, read).getOrThrow()
        result
    }

    private fun syncToCloudUnsafe(
        devices: JSONArray, baseUrl: String, username: String, password: String,
        file: SyncFile, previous: Snapshot? = null,
    ): Result<String> {
        val cleanBaseUrl = normalizeCollectionUrl(baseUrl)
        ensureCollectionExists(cleanBaseUrl, username, password)
        val auth = basicAuth(username, password)
        val targetUrl = buildFileUrl(cleanBaseUrl, file)
        val existingSize = when {
            previous != null -> if (previous.missing) 0 else previous.originalSize
            else -> {
                val existing = readRawFile(targetUrl, auth)
                try {
                    existing?.bytes?.size ?: 0
                } finally {
                    existing?.bytes?.fill(0)
                }
            }
        }
        val payload = JSONObject()
            .put("schema", 1)
            .put("app", "RdpSync")
            .put("updatedAt", System.currentTimeMillis())
            .put("devices", devices)
            .toString(2)
        val rawBytes = payload.toByteArray(Charsets.UTF_8)
        // Some WebDAV backends overwrite in place and retain bytes past the new EOF on shorter PUTs.
        val wireBytes = if (existingSize > rawBytes.size) {
            rawBytes.copyOf(existingSize).also {
                it.fill(' '.code.toByte(), rawBytes.size)
                rawBytes.fill(0)
            }
        } else rawBytes

        return try {
            val request = Request.Builder()
                .url(targetUrl)
                .put(wireBytes.toRequestBody(MEDIA_TYPE.toMediaType()))
                .header("Authorization", auth)
                .header("Content-Type", MEDIA_TYPE)
                .apply {
                    if (previous?.missing == true) header("If-None-Match", "*")
                    else previous?.strongTag?.let { header("If-Match", it) }
                }
                .build()

            val putResult = executeUnit(request, "Synced ${devices.length()} devices")
            if (putResult.isFailure) return putResult

            var verified = false
            for (attempt in 0 until 3) {
                if (attempt > 0) Thread.sleep(250L * attempt)
                val stored = try { readRawFile(targetUrl, auth) } catch (_: Exception) { null }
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
            if (!verified) Result.failure(SyncFailure.unverifiedWrite(file)) else putResult
        } catch (e: Exception) {
            Result.failure(e)
        } finally {
            wireBytes.fill(0)
        }
    }

    fun syncFromCloud(baseUrl: String, username: String, password: String, file: SyncFile = SyncFile.PROFILES, missingIsEmpty: Boolean = false): Result<List<JSONObject>> =
        safeSync { syncFromCloudUnsafe(baseUrl, username, password, file, missingIsEmpty).getOrThrow().rows }

    private fun readRawFile(fileUrl: String, auth: String): RawFile? {
        val request = Request.Builder()
            .url(fileUrl)
            .get()
            .header("Authorization", auth)
            .header("Accept-Encoding", "identity")
            .header("Cache-Control", "no-cache, no-store")
            .build()
        client.newCall(request).execute().use { response ->
            if (response.code == 404) return null
            if (!response.isSuccessful) throw SyncFailure.http(response.code)
            if (response.header("Content-Encoding") != null || response.header("Content-Range") != null)
                throw SyncFailure.invalidFormat()
            val body = response.body ?: throw SyncFailure.invalidFormat()
            if (body.contentLength() > MAX_SYNC_BYTES) throw SyncFailure.invalidFormat()
            val buffer = Buffer()
            while (buffer.size <= MAX_SYNC_BYTES) {
                val count = body.source().read(buffer, MAX_SYNC_BYTES + 1L - buffer.size)
                if (count < 0) break
            }
            if (buffer.size > MAX_SYNC_BYTES) throw SyncFailure.invalidFormat()
            return RawFile(buffer.readByteArray(), response.header("ETag").strongEntityTag())
        }
    }

    private fun decodeDevicesWithRepair(bytes: ByteArray): Pair<List<JSONObject>, Boolean> {
        fun candidate(end: Int): List<JSONObject>? = try {
            val jsonStr = bytes.decodeToString(0, end, throwOnInvalidSequence = true)
            val devicesArray = parseDevicesArray(jsonStr)
            val list = mutableListOf<JSONObject>()
            for (i in 0 until devicesArray.length()) list.add(devicesArray.getJSONObject(i))
            list
        } catch (_: Exception) { null }

        candidate(bytes.size)?.let { return it to false }
        var attempts = 0
        for (len in minOf(64, bytes.size / 2) downTo 1) {
            val end = bytes.size - len
            var last = end - 1
            while (last >= 0 && (bytes[last] == ' '.code.toByte() || bytes[last] == '\n'.code.toByte() ||
                    bytes[last] == '\r'.code.toByte() || bytes[last] == '\t'.code.toByte())) {
                last--
            }
            if (last < 0 || (bytes[last] != '}'.code.toByte() && bytes[last] != ']'.code.toByte())) continue
            if ((0 until len).any { bytes[end + it] != bytes[end - len + it] }) continue
            if (++attempts > 3) break
            candidate(end)?.let { return it to true }
        }
        throw SyncFailure.invalidFormat()
    }

    private fun syncFromCloudUnsafe(baseUrl: String, username: String, password: String, file: SyncFile, missingIsEmpty: Boolean): Result<Snapshot> {
        val cleanBaseUrl = normalizeCollectionUrl(baseUrl)
        ensureCollectionExists(cleanBaseUrl, username, password)
        val auth = basicAuth(username, password)
        return try {
            val raw = readRawFile(buildFileUrl(cleanBaseUrl, file), auth)
                ?: return if (missingIsEmpty) Result.success(Snapshot(emptyList(), true, null))
                else Result.failure(SyncFailure.missing(file))
            try {
                val (devices, repaired) = decodeDevicesWithRepair(raw.bytes)
                Result.success(Snapshot(devices, false, raw.strongTag, raw.bytes.size, repaired))
            } finally {
                raw.bytes.fill(0)
            }
        } catch (e: Exception) {
            Result.failure(e)
        }
    }

    fun testConnection(baseUrl: String, username: String, password: String): Result<String> =
        safeSync { testConnectionUnsafe(baseUrl, username, password).getOrThrow() }

    private fun testConnectionUnsafe(baseUrl: String, username: String, password: String): Result<String> {
        val cleanBaseUrl = normalizeCollectionUrl(baseUrl)
        ensureCollectionExists(cleanBaseUrl, username, password)
        val readWriteResult = verifyReadWrite(cleanBaseUrl, username, password)
        if (readWriteResult.isFailure) return Result.failure(readWriteResult.exceptionOrNull() ?: IOException("WebDAV 读写测试失败"))
        return Result.success("WebDAV 连接正常，目录可读写。")
    }

    private fun basicAuth(username: String, password: String): String {
        require(username.isNotBlank() && username.none { it == ':' || it.isISOControl() })
        return Credentials.basic(username, password, Charsets.UTF_8)
    }

    private fun verifyReadWrite(baseUrl: String, username: String, password: String): Result<Unit> {
        val auth = basicAuth(username, password)
        val testUrl = normalizeCollectionUrl(baseUrl) + ".rdpsync_webdav_test-" + java.util.UUID.randomUUID()
        val marker = java.util.UUID.randomUUID().toString()
        val put = Request.Builder().url(testUrl).header("Authorization", auth)
            .header("If-None-Match", "*")
            .put(marker.toRequestBody("text/plain; charset=utf-8".toMediaType())).build()
        executeUnit(put, "OK").getOrElse { return Result.failure(it) }

        val get = Request.Builder().url(testUrl).header("Authorization", auth).get().build()
        val validator = client.newCall(get).execute().use { response ->
            if (!response.isSuccessful) return Result.failure(SyncFailure.http(response.code))
            // Never remove a resource on a failed write or mismatched read-back.
            if (response.peekBody(marker.length + 1L).string() != marker)
                return Result.failure(SyncFailure.invalidFormat())
            response.header("ETag").strongEntityTag()
        }
        val delete = Request.Builder().url(testUrl).header("Authorization", auth)
            .apply { if (validator != null) header("If-Match", validator) }
            .delete().build()
        return executeUnit(delete, "OK").map { Unit }
    }

    private fun ensureCollectionExists(baseUrl: String, username: String, password: String) {
        val auth = basicAuth(username, password)
        if (collectionExists(baseUrl, auth)) return

        // A missing collection is the only reason to create anything. Preserve escaped
        // separators and the exact base path when deriving the parent collection URLs.
        val uri = URI(baseUrl)
        val path = uri.rawPath
        for (end in path.indices) {
            if (path[end] != '/' || end == 0 || path[end - 1] == '/') continue
            val parent = uri.scheme + "://" + uri.rawAuthority + path.substring(0, end + 1)
            if (!collectionExists(parent, auth)) {
                val mkcol = Request.Builder()
                    .url(parent)
                    .method("MKCOL", "".toRequestBody(null))
                    .header("Authorization", auth)
                    .build()
                client.newCall(mkcol).execute().use { response ->
                    if (!response.isSuccessful && response.code != 405) throw SyncFailure.http(response.code)
                }
            }
        }
        if (!collectionExists(baseUrl, auth)) throw SyncFailure.http(404)
    }

    private fun collectionExists(url: String, auth: String): Boolean {
        val body = """
            <?xml version="1.0" encoding="utf-8" ?>
            <d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/></d:prop></d:propfind>
        """.trimIndent().toRequestBody("application/xml; charset=utf-8".toMediaType())
        val request = Request.Builder()
            .url(url)
            .method("PROPFIND", body)
            .header("Depth", "0")
            .header("Authorization", auth)
            .build()
        return client.newCall(request).execute().use { response ->
            when {
                response.isSuccessful -> true
                response.code == 404 -> false
                else -> throw SyncFailure.http(response.code)
            }
        }
    }

    private fun executeUnit(request: Request, successMessage: String): Result<String> = try {
        client.newCall(request).execute().use { response ->
            if (response.isSuccessful || response.code == 207 || response.code == 201 || response.code == 204) {
                Result.success(successMessage)
            } else {
                Result.failure(SyncFailure.http(response.code))
            }
        }
    } catch (e: Exception) {
        Result.failure(e)
    }

    private fun parseDevicesArray(jsonStr: String): JSONArray = try {
        val trimmed = jsonStr.trim()
        JsonReader(trimmed.reader()).use { reader ->
            reader.strictness = Strictness.STRICT
            val token = reader.peek()
            require(token == JsonToken.BEGIN_OBJECT || token == JsonToken.BEGIN_ARRAY)
            reader.skipValue()
            require(reader.peek() == JsonToken.END_DOCUMENT)
        }
        if (trimmed.startsWith("{")) JSONObject(trimmed).getJSONArray("devices") else JSONArray(trimmed)
    } catch (_: Exception) {
        // org.json messages may quote the entire password-bearing source document.
        throw SyncFailure.invalidFormat()
    }

    internal fun normalizeCollectionUrl(baseUrl: String): String {
        val trimmed = baseUrl.trim().trimEnd('/')
        val suffix = SyncFile.entries.firstOrNull { trimmed.endsWith("/${it.fileName}", ignoreCase = true) }
        val directory = if (suffix == null) trimmed else trimmed.dropLast(suffix.fileName.length + 1)
        val normalized = directory.trimEnd('/') + "/"
        val uri = try { URI(normalized) } catch (_: Exception) { throw SyncFailure.insecureUrl() }
        val host = uri.host?.removeSurrounding("[", "]")?.lowercase(java.util.Locale.ROOT)
        val loopback = host == "localhost" || host == "127.0.0.1" || host == "::1"
        val scheme = uri.scheme?.lowercase(java.util.Locale.ROOT)
        if (host.isNullOrEmpty() || uri.rawUserInfo != null || uri.rawQuery != null || uri.rawFragment != null ||
            (scheme != "https" && !(scheme == "http" && loopback))) throw SyncFailure.insecureUrl()
        return normalized
    }

    internal fun buildFileUrl(baseUrl: String, file: SyncFile): String = normalizeCollectionUrl(baseUrl) + file.fileName

}
