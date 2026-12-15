// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import com.google.gson.Strictness
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

enum class ScrcpyConnectionMode(val wire: String) {
    SSH_TUNNEL("ssh_tunnel"),
    TCP("tcp"),
    USB("usb");

    companion object {
        fun fromWire(value: String): ScrcpyConnectionMode =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported connectionMode: $value")
    }
}

enum class ScrcpySshAuthMethod(val wire: String) {
    PASSWORD("password"),
    PRIVATE_KEY("private_key");

    companion object {
        fun fromWire(value: String): ScrcpySshAuthMethod =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported sshAuthMethod: $value")
    }
}

enum class ScrcpyVideoSource(val wire: String) {
    DISPLAY("display"),
    CAMERA("camera");

    companion object {
        fun fromWire(value: String): ScrcpyVideoSource =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported videoSource: $value")
    }
}

enum class ScrcpyQualityPreset(val wire: String) {
    AUTO("auto"),
    FAST_720P("fast_720p"),
    BALANCED_1080P("balanced_1080p"),
    ORIGINAL("original"),
    CUSTOM("custom");

    companion object {
        fun fromWire(value: String): ScrcpyQualityPreset =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported qualityPreset: $value")
    }
}

enum class ScrcpyVideoCodec(val wire: String) {
    H264("h264"),
    H265("h265"),
    AV1("av1");

    companion object {
        fun fromWire(value: String): ScrcpyVideoCodec =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported videoCodec: $value")
    }
}

enum class ScrcpyCameraFacing(val wire: String) {
    BACK("back"),
    FRONT("front"),
    EXTERNAL("external");

    companion object {
        fun fromWire(value: String): ScrcpyCameraFacing =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported cameraFacing: $value")
    }
}

enum class ScrcpyAudioCodec(val wire: String) {
    OPUS("opus"),
    AAC("aac"),
    RAW("raw");

    companion object {
        fun fromWire(value: String): ScrcpyAudioCodec =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported audioCodec: $value")
    }
}

enum class ScrcpyAudioSource(val wire: String) {
    OUTPUT("output"),
    PLAYBACK("playback"),
    MIC("mic"),
    MIC_UNPROCESSED("mic_unprocessed"),
    MIC_VOICE_COMMUNICATION("mic_voice_communication"),
    VOICE_CALL("voice_call");

    companion object {
        fun fromWire(value: String): ScrcpyAudioSource =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported audioSource: $value")
    }
}

enum class ScrcpyInputMode(val wire: String) {
    INJECT("inject"),
    UHID("uhid");

    companion object {
        fun fromWire(value: String): ScrcpyInputMode =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported inputMode: $value")
    }
}

enum class ScrcpyDisplayScaleMode(val wire: String) {
    FIT("fit"),
    FILL("fill");

    companion object {
        fun fromWire(value: String): ScrcpyDisplayScaleMode =
            entries.firstOrNull { it.wire == value } ?: throw IllegalArgumentException("Unsupported displayScaleMode: $value")
    }
}

/**
 * Cross-platform Scrcpy device profile (Schema v1).
 * Never carries raw passwords, SSH private keys, or ADB RSA keys.
 */
data class ScrcpyProfile(
    val id: String = UUID.randomUUID().toString(),
    val name: String,
    val sortOrder: Int = 0,
    val connectionMode: ScrcpyConnectionMode = ScrcpyConnectionMode.SSH_TUNNEL,
    val adbHost: String = "127.0.0.1",
    val adbPort: Int = 5555,
    val usbSerial: String? = null,
    val linkedSshProfileId: String? = null,
    val sshHost: String? = null,
    val sshPort: Int = 22,
    val sshUsername: String? = null,
    val sshAuthMethod: ScrcpySshAuthMethod = ScrcpySshAuthMethod.PASSWORD,
    // Video & camera
    val videoSource: ScrcpyVideoSource = ScrcpyVideoSource.DISPLAY,
    val qualityPreset: ScrcpyQualityPreset = ScrcpyQualityPreset.AUTO,
    val videoCodec: ScrcpyVideoCodec = ScrcpyVideoCodec.H264,
    val maxSize: Int = 1920,
    val videoBitRate: Int = 8_000_000,
    val maxFps: Int = 60,
    val displayId: Int = 0,
    val newDisplayEnabled: Boolean = false,
    val newDisplaySpec: String? = null,
    val adaptiveResolution: Boolean = false,
    val cameraFacing: ScrcpyCameraFacing = ScrcpyCameraFacing.BACK,
    val cameraId: String? = null,
    val cameraSize: String? = null,
    val cameraFps: Int? = null,
    val cameraHighSpeed: Boolean = false,
    // Audio
    val audioEnabled: Boolean = true,
    val audioCodec: ScrcpyAudioCodec = ScrcpyAudioCodec.OPUS,
    val audioSource: ScrcpyAudioSource = ScrcpyAudioSource.OUTPUT,
    val audioDup: Boolean = false,
    val audioBitRate: Int = 128_000,
    // Control & UX
    val clipboardAutosync: Boolean = true,
    val stayAwake: Boolean = true,
    val turnScreenOff: Boolean = false,
    val powerOffOnClose: Boolean = false,
    val showTouches: Boolean = false,
    val inputMode: ScrcpyInputMode = ScrcpyInputMode.INJECT,
    val localImeTakeover: Boolean = true,
    val displayScaleMode: ScrcpyDisplayScaleMode = ScrcpyDisplayScaleMode.FIT,
    val remembered: Boolean = false,
)

object ScrcpyProfileCodec {
    const val FILE_NAME = "rdpsync_scrcpy_profiles.json"
    const val PROTOCOL = "rdpsync-scrcpy-profiles"
    const val SCHEMA_VERSION = 1
    const val MAX_PROFILES = 500
    const val MAX_BYTES = 2 * 1024 * 1024

    private val uuidRegex = Regex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
    private val hostRegex = Regex("[A-Za-z0-9:.\\-]{1,253}")
    private val displaySpecRegex = Regex("[0-9]{2,4}x[0-9]{2,4}(?:/[0-9]{2,4})?")
    private val cameraSizeRegex = Regex("[0-9]{2,5}x[0-9]{2,5}")

    fun validDisplaySpec(spec: String): Boolean = spec.isEmpty() || displaySpecRegex.matches(spec)

    fun validate(profile: ScrcpyProfile) {
        require(uuidRegex.matches(profile.id)) { "Invalid profile id" }
        require(profile.name.isNotBlank() && profile.name.length <= 128 && profile.name.none { it.isISOControl() }) {
            "Invalid profile name"
        }
        require(profile.sortOrder in 0..1_000_000) { "Invalid sortOrder" }
        require(hostRegex.matches(profile.adbHost)) { "Invalid adbHost" }
        require(profile.adbPort in 1..65535) { "Invalid adbPort" }
        profile.usbSerial?.let {
            require(it.isNotBlank() && it.length <= 128 && it.none { c -> c.isISOControl() }) { "Invalid usbSerial" }
        }
        profile.linkedSshProfileId?.let {
            require(uuidRegex.matches(it)) { "Invalid linkedSshProfileId" }
        }
        profile.sshHost?.let {
            require(hostRegex.matches(it)) { "Invalid sshHost" }
        }
        require(profile.sshPort in 1..65535) { "Invalid sshPort" }
        profile.sshUsername?.let {
            require(it.isNotBlank() && it.length <= 128 && it.none { c -> c.isISOControl() }) { "Invalid sshUsername" }
        }
        require(profile.maxSize in 0..8192) { "Invalid maxSize" }
        require(profile.videoBitRate in 100_000..100_000_000) { "Invalid videoBitRate" }
        require(profile.maxFps in 0..240) { "Invalid maxFps" }
        require(profile.displayId in 0..64) { "Invalid displayId" }
        profile.newDisplaySpec?.let {
            require(validDisplaySpec(it)) { "Invalid newDisplaySpec" }
        }
        profile.cameraId?.let {
            require(it.isNotBlank() && it.length <= 64 && it.none { c -> c.isISOControl() }) { "Invalid cameraId" }
        }
        profile.cameraSize?.let {
            require(cameraSizeRegex.matches(it)) { "Invalid cameraSize" }
        }
        profile.cameraFps?.let {
            require(it in 1..480) { "Invalid cameraFps" }
        }
        require(profile.audioBitRate in 16_000..1_536_000) { "Invalid audioBitRate" }
    }

    fun encode(profiles: List<ScrcpyProfile>): String {
        require(profiles.size <= MAX_PROFILES)
        val seen = hashSetOf<String>()
        val array = JSONArray()
        profiles.sortedWith(compareBy({ it.sortOrder }, { it.id })).forEach { p ->
            validate(p)
            require(seen.add(p.id)) { "Duplicate scrcpy profile id: ${p.id}" }
            array.put(toJson(p))
        }
        return JSONObject()
            .put("format", PROTOCOL)
            .put("schema", SCHEMA_VERSION)
            .put("profiles", array)
            .toString()
            .also { require(it.toByteArray(Charsets.UTF_8).size <= MAX_BYTES) }
    }

    fun decode(payload: String): List<ScrcpyProfile> {
        require(payload.toByteArray(Charsets.UTF_8).size <= MAX_BYTES)
        verifyNoDuplicateKeys(payload)
        val root = JSONObject(payload)
        require(root.get("format") == PROTOCOL) { "Unexpected scrcpy profiles format" }
        require(root.get("schema") == SCHEMA_VERSION) { "Unsupported scrcpy profiles schema" }
        val arr = root.getJSONArray("profiles")
        require(arr.length() <= MAX_PROFILES)
        val seen = hashSetOf<String>()
        val result = ArrayList<ScrcpyProfile>(arr.length())
        for (i in 0 until arr.length()) {
            val row = fromJson(arr.getJSONObject(i))
            validate(row)
            require(seen.add(row.id)) { "Duplicate scrcpy profile id" }
            result.add(row)
        }
        return result.sortedWith(compareBy({ it.sortOrder }, { it.id }))
    }

    internal fun verifyNoDuplicateKeys(payload: String) {
        JsonReader(payload.reader()).use { reader ->
            reader.strictness = Strictness.STRICT
            checkKeys(reader, 0)
            require(reader.peek() == JsonToken.END_DOCUMENT)
        }
    }

    private fun checkKeys(reader: JsonReader, depth: Int) {
        require(depth <= 8)
        when (reader.peek()) {
            JsonToken.BEGIN_OBJECT -> {
                reader.beginObject()
                val seen = hashSetOf<String>()
                while (reader.hasNext()) {
                    require(seen.add(reader.nextName()) && seen.size <= 600)
                    checkKeys(reader, depth + 1)
                }
                reader.endObject()
            }
            JsonToken.BEGIN_ARRAY -> {
                reader.beginArray()
                while (reader.hasNext()) checkKeys(reader, depth + 1)
                reader.endArray()
            }
            else -> reader.skipValue()
        }
    }

    internal fun toJson(p: ScrcpyProfile): JSONObject {
        val obj = JSONObject()
        obj.put("id", p.id)
        obj.put("name", p.name)
        obj.put("sortOrder", p.sortOrder)
        obj.put("connectionMode", p.connectionMode.wire)
        obj.put("adbHost", p.adbHost)
        obj.put("adbPort", p.adbPort)
        p.usbSerial?.let { obj.put("usbSerial", it) }
        p.linkedSshProfileId?.let { obj.put("linkedSshProfileId", it) }
        p.sshHost?.let { obj.put("sshHost", it) }
        obj.put("sshPort", p.sshPort)
        p.sshUsername?.let { obj.put("sshUsername", it) }
        obj.put("sshAuthMethod", p.sshAuthMethod.wire)
        obj.put("videoSource", p.videoSource.wire)
        obj.put("qualityPreset", p.qualityPreset.wire)
        obj.put("videoCodec", p.videoCodec.wire)
        obj.put("maxSize", p.maxSize)
        obj.put("videoBitRate", p.videoBitRate)
        obj.put("maxFps", p.maxFps)
        obj.put("displayId", p.displayId)
        obj.put("newDisplayEnabled", p.newDisplayEnabled)
        p.newDisplaySpec?.let { obj.put("newDisplaySpec", it) }
        obj.put("adaptiveResolution", p.adaptiveResolution)
        obj.put("cameraFacing", p.cameraFacing.wire)
        p.cameraId?.let { obj.put("cameraId", it) }
        p.cameraSize?.let { obj.put("cameraSize", it) }
        p.cameraFps?.let { obj.put("cameraFps", it) }
        obj.put("cameraHighSpeed", p.cameraHighSpeed)
        obj.put("audioEnabled", p.audioEnabled)
        obj.put("audioCodec", p.audioCodec.wire)
        obj.put("audioSource", p.audioSource.wire)
        obj.put("audioDup", p.audioDup)
        obj.put("audioBitRate", p.audioBitRate)
        obj.put("clipboardAutosync", p.clipboardAutosync)
        obj.put("stayAwake", p.stayAwake)
        obj.put("turnScreenOff", p.turnScreenOff)
        obj.put("powerOffOnClose", p.powerOffOnClose)
        obj.put("showTouches", p.showTouches)
        obj.put("inputMode", p.inputMode.wire)
        obj.put("localImeTakeover", p.localImeTakeover)
        obj.put("displayScaleMode", p.displayScaleMode.wire)
        obj.put("remembered", p.remembered)
        return obj
    }

    internal fun fromJson(obj: JSONObject): ScrcpyProfile {
        fun optStringOrNull(key: String): String? =
            if (!obj.has(key) || obj.isNull(key)) null else obj.getString(key)

        fun optIntOrNull(key: String): Int? =
            if (!obj.has(key) || obj.isNull(key)) null else obj.getInt(key)

        return ScrcpyProfile(
            id = obj.getString("id"),
            name = obj.getString("name"),
            sortOrder = obj.optInt("sortOrder", 0),
            connectionMode = ScrcpyConnectionMode.fromWire(obj.optString("connectionMode", ScrcpyConnectionMode.SSH_TUNNEL.wire)),
            adbHost = obj.optString("adbHost", "127.0.0.1"),
            adbPort = obj.optInt("adbPort", 5555),
            usbSerial = optStringOrNull("usbSerial"),
            linkedSshProfileId = optStringOrNull("linkedSshProfileId"),
            sshHost = optStringOrNull("sshHost"),
            sshPort = obj.optInt("sshPort", 22),
            sshUsername = optStringOrNull("sshUsername"),
            sshAuthMethod = ScrcpySshAuthMethod.fromWire(obj.optString("sshAuthMethod", ScrcpySshAuthMethod.PASSWORD.wire)),
            videoSource = ScrcpyVideoSource.fromWire(obj.optString("videoSource", ScrcpyVideoSource.DISPLAY.wire)),
            qualityPreset = ScrcpyQualityPreset.fromWire(obj.optString("qualityPreset", ScrcpyQualityPreset.BALANCED_1080P.wire)),
            videoCodec = ScrcpyVideoCodec.fromWire(obj.optString("videoCodec", ScrcpyVideoCodec.H264.wire)),
            maxSize = obj.optInt("maxSize", 1920),
            videoBitRate = obj.optInt("videoBitRate", 8_000_000),
            maxFps = obj.optInt("maxFps", 60),
            displayId = obj.optInt("displayId", 0),
            newDisplayEnabled = obj.optBoolean("newDisplayEnabled", false),
            newDisplaySpec = optStringOrNull("newDisplaySpec"),
            adaptiveResolution = obj.optBoolean("adaptiveResolution", false),
            cameraFacing = ScrcpyCameraFacing.fromWire(obj.optString("cameraFacing", ScrcpyCameraFacing.BACK.wire)),
            cameraId = optStringOrNull("cameraId"),
            cameraSize = optStringOrNull("cameraSize"),
            cameraFps = optIntOrNull("cameraFps"),
            cameraHighSpeed = obj.optBoolean("cameraHighSpeed", false),
            audioEnabled = obj.optBoolean("audioEnabled", true),
            audioCodec = ScrcpyAudioCodec.fromWire(obj.optString("audioCodec", ScrcpyAudioCodec.OPUS.wire)),
            audioSource = ScrcpyAudioSource.fromWire(obj.optString("audioSource", ScrcpyAudioSource.OUTPUT.wire)),
            audioDup = obj.optBoolean("audioDup", false),
            audioBitRate = obj.optInt("audioBitRate", 128_000),
            clipboardAutosync = obj.optBoolean("clipboardAutosync", true),
            stayAwake = obj.optBoolean("stayAwake", true),
            turnScreenOff = obj.optBoolean("turnScreenOff", false),
            powerOffOnClose = obj.optBoolean("powerOffOnClose", false),
            showTouches = obj.optBoolean("showTouches", false),
            inputMode = ScrcpyInputMode.fromWire(obj.optString("inputMode", ScrcpyInputMode.INJECT.wire)),
            localImeTakeover = obj.optBoolean("localImeTakeover", true),
            displayScaleMode = ScrcpyDisplayScaleMode.fromWire(obj.optString("displayScaleMode", ScrcpyDisplayScaleMode.FIT.wire)),
            remembered = obj.optBoolean("remembered", false),
        )
    }
}
