// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoCodec
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource

data class ScrcpyDeviceProbe(
    val hardware: String,
    val isQemu: Boolean,
    val cpuCount: Int,
    val videoEncoders: List<String>,
    val rttMs: Long,
) {
    val isRedroid: Boolean
        get() = hardware.contains("redroid", ignoreCase = true)

    val hasHardwareVideoEncoder: Boolean
        get() = videoEncoders.any { ScrcpyAdaptivePolicy.isHardwareVideoEncoderName(it) }

    val isSoftwareOnly: Boolean
        get() = isRedroid ||
            isQemu ||
            hardware.contains("ranchu", ignoreCase = true) ||
            hardware.contains("goldfish", ignoreCase = true) ||
            hardware.contains("cutf", ignoreCase = true) ||
            (videoEncoders.isNotEmpty() && !hasHardwareVideoEncoder)
}

data class ScrcpyAdaptiveDecision(
    val effectiveProfile: ScrcpyProfile,
    val isAdaptiveApplied: Boolean,
    val isSoftwareOnly: Boolean,
    val rttMs: Long,
    val summaryLabel: String,
)

/**
 * Probes remote Android encoder capabilities and live ADB tunnel RTT in one lightweight shell call,
 * then resolves optimal `scrcpy-server v5.1` parameters for [ScrcpyQualityPreset.AUTO] without
 * mutating the saved user profile.
 */
object ScrcpyAdaptivePolicy {
    const val PROBE_SEPARATOR = "__SEP__"

    const val PROBE_COMMAND =
        "getprop ro.hardware; echo \"__SEP__\"; " +
            "getprop ro.kernel.qemu; echo \"__SEP__\"; " +
            "nproc 2>/dev/null || grep -c ^processor /proc/cpuinfo 2>/dev/null || echo 0; echo \"__SEP__\"; " +
            "grep -hoE '(c2|OMX)\\.[A-Za-z0-9._-]+' /vendor/etc/media_codecs*.xml /etc/media_codecs*.xml 2>/dev/null " +
            "| grep -iE 'avc|h264|hevc|h265|enc' | sort -u | head -n 40"

    private val softwareEncoderPrefixes = listOf(
        "omx.google.",
        "c2.android.",
        "omx.redroid.",
        "c2.redroid.",
        "c2.goldfish.",
        "omx.ffmpeg.",
    )

    private val audioCodecMarkers = listOf(
        ".aac", ".amr", ".flac", ".opus", ".vorbis", ".mp3", ".raw", ".g711", ".audio",
    )

    fun isVideoEncoderName(rawName: String): Boolean {
        if (rawName.isBlank()) return false
        val name = stripFilePrefix(rawName).trim().lowercase()
        if (!name.startsWith("omx.") && !name.startsWith("c2.")) return false
        if (name.contains("dec")) return false
        if (!name.contains("enc")) return false
        if (audioCodecMarkers.any { name.contains(it) }) return false
        return name.contains("avc") ||
            name.contains("h264") ||
            name.contains("hevc") ||
            name.contains("h265") ||
            name.contains("vp8") ||
            name.contains("vp9") ||
            name.contains("av1") ||
            name.contains("video")
    }

    fun isHardwareVideoEncoderName(rawName: String): Boolean {
        if (!isVideoEncoderName(rawName)) return false
        val name = stripFilePrefix(rawName).trim().lowercase()
        return softwareEncoderPrefixes.none { name.startsWith(it) }
    }

    fun parseProbeOutput(stdout: String?, rttMs: Long): ScrcpyDeviceProbe {
        val safeRtt = rttMs.coerceAtLeast(0L)
        if (stdout.isNullOrBlank()) {
            return ScrcpyDeviceProbe("", false, 0, emptyList(), safeRtt)
        }
        val sections = stdout.split(PROBE_SEPARATOR)
        val hardware = sections.getOrNull(0)?.let(::firstNonEmptyLine).orEmpty()
        val qemuText = sections.getOrNull(1)?.let(::firstNonEmptyLine).orEmpty()
        val cpuText = sections.getOrNull(2)?.let(::firstNonEmptyLine).orEmpty()
        val encodersSection = sections.getOrNull(3).orEmpty()

        val isQemu = qemuText.equals("1", ignoreCase = true) || qemuText.equals("true", ignoreCase = true)
        val cpuCount = cpuText.toIntOrNull()?.takeIf { it > 0 } ?: 0

        val seen = linkedSetOf<String>()
        encodersSection.lineSequence().forEach { line ->
            val cleaned = stripFilePrefix(line).trim()
            if (isVideoEncoderName(cleaned) && seen.none { it.equals(cleaned, ignoreCase = true) }) {
                seen.add(cleaned)
            }
        }
        return ScrcpyDeviceProbe(
            hardware = hardware,
            isQemu = isQemu,
            cpuCount = cpuCount,
            videoEncoders = seen.toList(),
            rttMs = safeRtt,
        )
    }

    fun resolve(profile: ScrcpyProfile, probeOutput: String?, rttMs: Long): ScrcpyAdaptiveDecision =
        resolve(profile, parseProbeOutput(probeOutput, rttMs))

    fun resolve(profile: ScrcpyProfile, probe: ScrcpyDeviceProbe): ScrcpyAdaptiveDecision {
        if (profile.qualityPreset != ScrcpyQualityPreset.AUTO || profile.videoSource != ScrcpyVideoSource.DISPLAY) {
            return ScrcpyAdaptiveDecision(
                effectiveProfile = profile,
                isAdaptiveApplied = false,
                isSoftwareOnly = false,
                rttMs = probe.rttMs,
                summaryLabel = "",
            )
        }

        if (probe.isSoftwareOnly) {
            val constrained = (probe.cpuCount in 1..2) || probe.rttMs >= 70L
            val maxSize = 1280
            val maxFps = if (constrained) 30 else 45
            val bitRate = if (constrained) 3_000_000 else 4_000_000
            val audioEnabled = if (probe.isRedroid) false else profile.audioEnabled

            val effective = profile.copy(
                qualityPreset = ScrcpyQualityPreset.CUSTOM,
                videoCodec = ScrcpyVideoCodec.H264,
                maxSize = maxSize,
                maxFps = maxFps,
                videoBitRate = bitRate,
                audioEnabled = audioEnabled,
            )
            val suffix = if (probe.rttMs > 0L) " (${probe.rttMs}ms)" else ""
            return ScrcpyAdaptiveDecision(
                effectiveProfile = effective,
                isAdaptiveApplied = true,
                isSoftwareOnly = true,
                rttMs = probe.rttMs,
                summaryLabel = "Auto · SW ${maxFps}fps · ${bitRate / 1_000_000}M$suffix",
            )
        }

        val (hwMaxSize, hwMaxFps, hwBitRate) = when {
            probe.rttMs < 25L -> Triple(1920, 60, 10_000_000)
            probe.rttMs < 80L -> Triple(1920, 60, 6_000_000)
            else -> Triple(1280, 30, 3_000_000)
        }
        val effective = profile.copy(
            qualityPreset = ScrcpyQualityPreset.CUSTOM,
            maxSize = hwMaxSize,
            maxFps = hwMaxFps,
            videoBitRate = hwBitRate,
        )
        val suffix = if (probe.rttMs > 0L) " (${probe.rttMs}ms)" else ""
        return ScrcpyAdaptiveDecision(
            effectiveProfile = effective,
            isAdaptiveApplied = true,
            isSoftwareOnly = false,
            rttMs = probe.rttMs,
            summaryLabel = "Auto · HW ${hwMaxFps}fps · ${hwBitRate / 1_000_000}M$suffix",
        )
    }

    private fun stripFilePrefix(text: String): String {
        val idx = text.lastIndexOf(':')
        return if (idx >= 0 && idx + 1 < text.length) text.substring(idx + 1) else text
    }

    private fun firstNonEmptyLine(section: String): String =
        section.lineSequence().map { it.trim() }.firstOrNull { it.isNotEmpty() }.orEmpty()
}
