// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyConnectionMode
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoCodec
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import java.util.Locale

data class AdaptiveTier(
    val maxSize: Int,
    val maxFps: Int,
    val videoBitRate: Int,
    val maxControlRttMs: Long,
)

data class ScrcpyDeviceProbe(
    val hardware: String,
    val isQemu: Boolean,
    val cpuCount: Int,
    val videoEncoders: List<String>,
    val rttMs: Long,
    val uhidAvailable: Boolean = false,
    val displayMetrics: DisplayMetricsProbe? = null,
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
    val tierIndex: Int = 0,
    val ladder: List<AdaptiveTier> = emptyList(),
    val probe: ScrcpyDeviceProbe? = null,
    val recentPressure: Boolean = false,
    val provenRate: Int = 0,
)

/**
 * Probes remote Android encoder capabilities, `/dev/uhid` read/write availability,
 * `wm size`/`wm density` state, and live ADB RTT, then resolves multi-tier optimal
 * `scrcpy-server v5.1` parameters for [ScrcpyQualityPreset.AUTO] without mutating the saved profile.
 */
object ScrcpyAdaptivePolicy {
    const val PROBE_SEPARATOR = "__SEP__"
    const val WM_SEPARATOR = "__WM__"

    const val PROBE_COMMAND =
        "getprop ro.hardware; echo \"__SEP__\"; " +
            "getprop ro.kernel.qemu; echo \"__SEP__\"; " +
            "nproc 2>/dev/null || grep -c ^processor /proc/cpuinfo 2>/dev/null || echo 0; echo \"__SEP__\"; " +
            "grep -hoE '(c2|OMX)\\.[A-Za-z0-9._-]+' /vendor/etc/media_codecs*.xml /etc/media_codecs*.xml 2>/dev/null " +
            "| grep -iE 'avc|h264|hevc|h265|enc' | sort -u | head -n 40; echo \"__SEP__\"; " +
            "test -r /dev/uhid -a -w /dev/uhid && echo 1 || echo 0; echo \"__SEP__\"; " +
            "wm size 2>/dev/null; echo \"__WM__\"; wm density 2>/dev/null"

    // WAN-friendly ladders unified with Windows client
    val SW_CONSTRAINED_LADDER: List<AdaptiveTier> = listOf(
        AdaptiveTier(maxSize = 1280, maxFps = 30, videoBitRate = 2_500_000, maxControlRttMs = 160L),
        AdaptiveTier(maxSize = 960, maxFps = 28, videoBitRate = 1_600_000, maxControlRttMs = 280L),
        AdaptiveTier(maxSize = 720, maxFps = 24, videoBitRate = 900_000, maxControlRttMs = 520L),
        AdaptiveTier(maxSize = 544, maxFps = 18, videoBitRate = 500_000, maxControlRttMs = Long.MAX_VALUE),
    )

    val SW_MULTICORE_LADDER: List<AdaptiveTier> = listOf(
        AdaptiveTier(maxSize = 1280, maxFps = 45, videoBitRate = 4_000_000, maxControlRttMs = 120L),
        AdaptiveTier(maxSize = 1280, maxFps = 30, videoBitRate = 2_500_000, maxControlRttMs = 240L),
        AdaptiveTier(maxSize = 960, maxFps = 25, videoBitRate = 1_500_000, maxControlRttMs = 360L),
        AdaptiveTier(maxSize = 720, maxFps = 24, videoBitRate = 900_000, maxControlRttMs = 520L),
        AdaptiveTier(maxSize = 544, maxFps = 18, videoBitRate = 500_000, maxControlRttMs = Long.MAX_VALUE),
    )

    val HW_LADDER: List<AdaptiveTier> = listOf(
        AdaptiveTier(maxSize = 1920, maxFps = 60, videoBitRate = 10_000_000, maxControlRttMs = 40L),
        AdaptiveTier(maxSize = 1920, maxFps = 60, videoBitRate = 6_000_000, maxControlRttMs = 120L),
        AdaptiveTier(maxSize = 1280, maxFps = 45, videoBitRate = 3_500_000, maxControlRttMs = 240L),
        AdaptiveTier(maxSize = 960, maxFps = 30, videoBitRate = 1_800_000, maxControlRttMs = 360L),
        AdaptiveTier(maxSize = 720, maxFps = 24, videoBitRate = 900_000, maxControlRttMs = 520L),
        AdaptiveTier(maxSize = 544, maxFps = 18, videoBitRate = 500_000, maxControlRttMs = Long.MAX_VALUE),
    )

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
            return ScrcpyDeviceProbe("", false, 0, emptyList(), safeRtt, uhidAvailable = false, displayMetrics = null)
        }
        val sections = stdout.split(PROBE_SEPARATOR)
        val hardware = sections.getOrNull(0)?.let(::firstNonEmptyLine).orEmpty()
        val qemuText = sections.getOrNull(1)?.let(::firstNonEmptyLine).orEmpty()
        val cpuText = sections.getOrNull(2)?.let(::firstNonEmptyLine).orEmpty()
        val encodersSection = sections.getOrNull(3).orEmpty()
        val uhidText = sections.getOrNull(4)?.let(::firstNonEmptyLine).orEmpty()
        val wmSection = sections.getOrNull(5).orEmpty()

        val isQemu = qemuText.equals("1", ignoreCase = true) || qemuText.equals("true", ignoreCase = true)
        val cpuCount = cpuText.toIntOrNull()?.takeIf { it > 0 } ?: 0
        val uhidAvailable = uhidText == "1"
        val displayMetrics = ScrcpyResolutionPlanner.parseWmOutput(wmSection)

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
            uhidAvailable = uhidAvailable,
            displayMetrics = displayMetrics,
        )
    }

    fun selectLadder(probe: ScrcpyDeviceProbe): List<AdaptiveTier> = when {
        !probe.isSoftwareOnly -> HW_LADDER
        probe.cpuCount >= 4 -> SW_MULTICORE_LADDER
        else -> SW_CONSTRAINED_LADDER
    }

    fun selectInitialTierIndex(ladder: List<AdaptiveTier>, rttMs: Long): Int {
        if (ladder.isEmpty()) return 0
        for (i in ladder.indices) {
            if (rttMs < ladder[i].maxControlRttMs) return i
        }
        return ladder.lastIndex
    }

    fun resolve(profile: ScrcpyProfile, probeOutput: String?, rttMs: Long): ScrcpyAdaptiveDecision =
        resolve(profile, parseProbeOutput(probeOutput, rttMs))

    fun resolve(profile: ScrcpyProfile, probe: ScrcpyDeviceProbe): ScrcpyAdaptiveDecision {
        if (profile.qualityPreset != ScrcpyQualityPreset.AUTO || profile.videoSource != ScrcpyVideoSource.DISPLAY) {
            return ScrcpyAdaptiveDecision(
                effectiveProfile = profile,
                isAdaptiveApplied = false,
                isSoftwareOnly = probe.isSoftwareOnly,
                rttMs = probe.rttMs,
                summaryLabel = "",
                tierIndex = 0,
                ladder = emptyList(),
                probe = probe,
            )
        }

        val ladder = selectLadder(probe)
        // An SSH open measures latency, not available uplink. Start below the
        // high-throughput tiers on unproven WAN paths and earn them at runtime.
        val initialTier = if (profile.connectionMode == ScrcpyConnectionMode.SSH_TUNNEL &&
            !probe.isSoftwareOnly && probe.rttMs !in 1L..24L
        ) {
            maxOf(selectInitialTierIndex(ladder, probe.rttMs), if (probe.rttMs in 25L..59L) 2 else 3)
        } else selectInitialTierIndex(ladder, probe.rttMs)
        return resolveTier(profile, probe, initialTier, ladder)
    }

    fun resolveTier(
        baseProfile: ScrcpyProfile,
        probe: ScrcpyDeviceProbe,
        tierIndex: Int,
        ladder: List<AdaptiveTier> = selectLadder(probe),
        rttOverrideMs: Long? = null,
        liveBitRate: Int? = null,
        fixedSize: Int? = null,
    ): ScrcpyAdaptiveDecision {
        val safeIdx = tierIndex.coerceIn(0, (ladder.size - 1).coerceAtLeast(0))
        val nominal = ladder[safeIdx]
        val tier = nominal.copy(
            videoBitRate = liveBitRate ?: nominal.videoBitRate,
            maxSize = fixedSize ?: nominal.maxSize,
        )
        val displayRtt = rttOverrideMs ?: probe.rttMs

        val effective = if (probe.isSoftwareOnly) {
            val audioEnabled = if (probe.isRedroid) false else baseProfile.audioEnabled
            baseProfile.copy(
                qualityPreset = ScrcpyQualityPreset.CUSTOM,
                videoCodec = ScrcpyVideoCodec.H264,
                maxSize = tier.maxSize,
                maxFps = tier.maxFps,
                videoBitRate = tier.videoBitRate,
                audioEnabled = audioEnabled,
            )
        } else {
            baseProfile.copy(
                qualityPreset = ScrcpyQualityPreset.CUSTOM,
                maxSize = tier.maxSize,
                maxFps = tier.maxFps,
                videoBitRate = tier.videoBitRate,
            )
        }

        val tag = if (probe.isSoftwareOnly) "SW" else "HW"
        val mbpsText = formatBitRateMbps(tier.videoBitRate)
        val suffix = if (displayRtt > 0L) " (${displayRtt}ms)" else ""
        return ScrcpyAdaptiveDecision(
            effectiveProfile = effective,
            isAdaptiveApplied = true,
            isSoftwareOnly = probe.isSoftwareOnly,
            rttMs = displayRtt,
            summaryLabel = "Auto · $tag ${tier.maxFps}fps · ${mbpsText}M$suffix",
            tierIndex = safeIdx,
            ladder = ladder,
            probe = probe,
        )
    }

    internal fun formatBitRateMbps(bitRate: Int): String {
        val mbps = bitRate / 1_000_000.0
        return if (bitRate % 1_000_000 == 0) {
            (bitRate / 1_000_000).toString()
        } else {
            String.format(Locale.US, "%.1f", mbps)
        }
    }

    private fun stripFilePrefix(text: String): String {
        val idx = text.lastIndexOf(':')
        return if (idx >= 0 && idx + 1 < text.length) text.substring(idx + 1) else text
    }

    private fun firstNonEmptyLine(section: String): String =
        section.lineSequence().map { it.trim() }.firstOrNull { it.isNotEmpty() }.orEmpty()
}
