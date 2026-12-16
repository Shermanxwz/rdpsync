// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import com.rdp.sync.scrcpy.adb.AdbClient
import com.rdp.sync.scrcpy.adb.AdbSyncClient
import java.io.ByteArrayInputStream
import java.security.SecureRandom

object ScrcpyServerOptions {
    const val SERVER_VERSION = "5.1"
    const val SERVER_SHA256 = "7adb82c9634e015df3b34d7eef44a2a0fde4cd2a5d302a886e438e47f15c1739"
    const val SERVER_SIZE = 734514L
    const val REMOTE_SERVER_PATH = "/data/local/tmp/scrcpy-server.jar"
    const val ASSET_PATH = "scrcpy/scrcpy-server.jar"

    internal data class ServerAsset(val assetPath: String, val remotePath: String, val sha256: String, val size: Long)

    internal val codecProbe = ServerAsset(
        "scrcpy/rdpsync-codec-v1.jar", "/data/local/tmp/rdpsync-codec-v1.jar",
        "c39398f787aed76b08a4ad6ca3dc3b21121464d5bc1c42309c70c189d438022f", 5272L,
    )

    private val stock = ServerAsset(ASSET_PATH, REMOTE_SERVER_PATH, SERVER_SHA256, SERVER_SIZE)
    private val adaptive = ServerAsset(
        "scrcpy/rdpsync-video-5.1-v1.jar", "/data/local/tmp/rdpsync-video-5.1-v1.jar",
        "85edc0315270b7210769a81aa8306a33067492044401a347357497c29fb591f3", 221228L,
    )

    // Select before tier resolution converts Auto into a concrete encoder configuration.
    internal fun serverFor(profile: ScrcpyProfile): ServerAsset =
        if (profile.qualityPreset == ScrcpyQualityPreset.AUTO && profile.videoSource == ScrcpyVideoSource.DISPLAY)
            adaptive else stock

    fun generateScid(random: SecureRandom = SecureRandom()): String {
        val value = random.nextInt() and 0x7FFFFFFF
        return "%08x".format(value)
    }

    fun effectiveMaxSize(profile: ScrcpyProfile): Int = when (profile.qualityPreset) {
        ScrcpyQualityPreset.AUTO -> 1920
        ScrcpyQualityPreset.FAST_720P -> 1280
        ScrcpyQualityPreset.BALANCED_1080P -> 1920
        ScrcpyQualityPreset.ORIGINAL -> 0
        ScrcpyQualityPreset.CUSTOM -> profile.maxSize
    }

    fun effectiveVideoBitRate(profile: ScrcpyProfile): Int = when (profile.qualityPreset) {
        ScrcpyQualityPreset.AUTO -> 8_000_000
        ScrcpyQualityPreset.FAST_720P -> 4_000_000
        ScrcpyQualityPreset.BALANCED_1080P -> 8_000_000
        ScrcpyQualityPreset.ORIGINAL -> 16_000_000
        ScrcpyQualityPreset.CUSTOM -> profile.videoBitRate
    }

    fun buildLaunchCommand(
        profile: ScrcpyProfile,
        scid: String,
        controlEnabled: Boolean = true,
        serverPath: String = REMOTE_SERVER_PATH,
    ): String {
        require(Regex("[0-9a-f]{8}").matches(scid)) { "scid must be 8 lowercase hex characters" }
        val args = mutableListOf(
            "CLASSPATH=$serverPath",
            "app_process",
            "/",
            "com.genymobile.scrcpy.Server",
            SERVER_VERSION,
            "scid=$scid",
            "log_level=info",
            "tunnel_forward=true",
            "cleanup=false",
            "send_dummy_byte=true",
            "send_device_meta=true",
            "send_frame_meta=true",
            "video=true",
            "video_source=${profile.videoSource.wire}",
            "video_codec=${profile.videoCodec.wire}",
            "video_bit_rate=${effectiveVideoBitRate(profile)}",
        )
        val maxSize = effectiveMaxSize(profile)
        if (maxSize > 0) args.add("max_size=$maxSize")
        if (profile.maxFps > 0) args.add("max_fps=${profile.maxFps}")

        if (profile.videoSource == ScrcpyVideoSource.DISPLAY) {
            args.add("downsize_on_error=true")
            args.add("video_codec_options=i-frame-interval=2")
            if (profile.newDisplayEnabled) {
                val spec = profile.newDisplaySpec.orEmpty()
                args.add("new_display=$spec")
                args.add("flex_display=true")
                args.add("display_ime_policy=local")
            } else if (profile.displayId != 0) {
                args.add("display_id=${profile.displayId}")
            }
        } else {
            if (!profile.cameraId.isNullOrBlank()) {
                args.add("camera_id=${profile.cameraId}")
            } else {
                args.add("camera_facing=${profile.cameraFacing.wire}")
            }
            profile.cameraSize?.takeIf { it.isNotBlank() }?.let { args.add("camera_size=$it") }
            profile.cameraFps?.let { args.add("camera_fps=$it") }
            if (profile.cameraHighSpeed) args.add("camera_high_speed=true")
        }

        args.add("audio=${profile.audioEnabled}")
        if (profile.audioEnabled) {
            args.add("audio_codec=${profile.audioCodec.wire}")
            args.add("audio_source=${profile.audioSource.wire}")
            args.add("audio_bit_rate=${profile.audioBitRate}")
            if (profile.audioDup) args.add("audio_dup=true")
        }

        // Control channel is supported in BOTH DISPLAY and CAMERA modes (for torch/zoom in camera mode).
        args.add("control=$controlEnabled")
        if (controlEnabled && profile.videoSource == ScrcpyVideoSource.DISPLAY) {
            args.add("clipboard_autosync=${profile.clipboardAutosync}")
            args.add("stay_awake=${profile.stayAwake}")
            args.add("power_off_on_close=${profile.powerOffOnClose}")
            args.add("show_touches=${profile.showTouches}")
        }
        return args.joinToString(" ")
    }

    fun buildQueryCommand(queryFlag: String, serverPath: String = REMOTE_SERVER_PATH): String {
        require(queryFlag in setOf("list_cameras", "list_displays", "list_apps", "list_encoders")) {
            "Unsupported scrcpy query flag: $queryFlag"
        }
        return "CLASSPATH=$serverPath app_process / com.genymobile.scrcpy.Server $SERVER_VERSION cleanup=false $queryFlag=true"
    }

    /**
     * Verify the selected server by length and SHA-256 before deciding whether to transfer it.
     */
    fun ensureServerDeployed(
        adbClient: AdbClient,
        syncClient: AdbSyncClient,
        loadServerBytes: () -> ByteArray,
        expectedSha256: String = SERVER_SHA256,
        expectedSize: Long = SERVER_SIZE,
        remotePath: String = REMOTE_SERVER_PATH,
    ): Boolean {
        val stat = runCatching { syncClient.stat(remotePath) }.getOrNull()
        if (stat != null && stat.exists && stat.size == expectedSize) {
            val hashOut = runCatching {
                adbClient.execShell("sha256sum $remotePath 2>/dev/null || toybox sha256sum $remotePath 2>/dev/null")
            }.getOrDefault("")
            if (hashOut.trim().lowercase().startsWith(expectedSha256.lowercase())) {
                return false // Already up to date
            }
        }
        val bytes = loadServerBytes()
        val hash = java.security.MessageDigest.getInstance("SHA-256").digest(bytes)
            .joinToString("") { "%02x".format(it) }
        check(bytes.size.toLong() == expectedSize && hash.equals(expectedSha256, ignoreCase = true)) {
            "Unexpected RdpSync server asset"
        }
        syncClient.push(
            remotePath = remotePath,
            mode = 0b110_100_100, // 0644
            input = ByteArrayInputStream(bytes),
            totalBytes = bytes.size.toLong(),
        )
        return true
    }
}
