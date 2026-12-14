// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

data class ScrcpyCameraInfo(
    val id: String,
    val facing: String,
    val size: String,
    val fps: List<Int>,
)

data class ScrcpyDisplayInfo(
    val id: Int,
    val width: Int,
    val height: Int,
)

data class ScrcpyAppInfo(
    val isSystem: Boolean,
    val name: String,
    val packageName: String,
)

data class ScrcpyEncoderInfo(
    val mediaType: String, // "video" or "audio"
    val codec: String,
    val encoderName: String,
    val attributes: String,
)

/**
 * Parsers for `scrcpy-server v5.1` query mode outputs (`list_cameras`, `list_displays`, `list_apps`, `list_encoders`).
 */
object ScrcpyInfoParsers {
    private val cameraRegex = Regex(
        """--camera-id=(\S+)\s+\((\w+),\s*(\d+x\d+),\s*fps=\[([^\]]*)\]\)"""
    )
    private val displayRegex = Regex(
        """--display-id=(\d+)\s+\((\d+)x(\d+)\)"""
    )
    private val appRegex = Regex(
        """^\s*([*-])\s+(.+?)\s{2,}([A-Za-z0-9_.]+)\s*$"""
    )
    private val encoderRegex = Regex(
        """--(video|audio)-codec=([a-z0-9_]+)\s+--(video|audio)-encoder='?([^'\s]+)'?\s*(?:\(([^)]*)\))?"""
    )

    fun parseCameras(output: String): List<ScrcpyCameraInfo> =
        output.lineSequence().mapNotNull { line ->
            val m = cameraRegex.find(line) ?: return@mapNotNull null
            val fpsList = m.groupValues[4]
                .split(',')
                .mapNotNull { it.trim().toIntOrNull() }
            ScrcpyCameraInfo(
                id = m.groupValues[1],
                facing = m.groupValues[2],
                size = m.groupValues[3],
                fps = fpsList,
            )
        }.toList()

    fun parseDisplays(output: String): List<ScrcpyDisplayInfo> =
        output.lineSequence().mapNotNull { line ->
            val m = displayRegex.find(line) ?: return@mapNotNull null
            ScrcpyDisplayInfo(
                id = m.groupValues[1].toInt(),
                width = m.groupValues[2].toInt(),
                height = m.groupValues[3].toInt(),
            )
        }.toList()

    fun parseApps(output: String): List<ScrcpyAppInfo> =
        output.lineSequence().mapNotNull { line ->
            val m = appRegex.find(line) ?: return@mapNotNull null
            ScrcpyAppInfo(
                isSystem = m.groupValues[1] == "*",
                name = m.groupValues[2].trim(),
                packageName = m.groupValues[3].trim(),
            )
        }.toList()

    fun parseEncoders(output: String): List<ScrcpyEncoderInfo> =
        output.lineSequence().mapNotNull { line ->
            val m = encoderRegex.find(line) ?: return@mapNotNull null
            ScrcpyEncoderInfo(
                mediaType = m.groupValues[1],
                codec = m.groupValues[2],
                encoderName = m.groupValues[4],
                attributes = m.groupValues[5].trim(),
            )
        }.toList()
}
