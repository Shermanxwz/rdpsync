// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.protocol

import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.scrcpy.ScrcpyVideoCodec
import com.rdp.sync.network.scrcpy.ScrcpyVideoSource
import java.util.Base64

/** Data for a later connection only. An encoder name permits a test, never a codec switch. */
internal object ScrcpyCodecTrial {
    data class Target(val id: String, val hardware: String, val width: Int, val height: Int)
    data class Timing(val medianUs: Int, val tailUs: Int)
    data class Clip(val codec: String, val encode: Timing, val config: ByteArray, val frames: List<ByteArray>)

    fun target(base: ScrcpyProfile, probe: ScrcpyDeviceProbe, launch: ScrcpyProfile): Target? {
        if (base.qualityPreset != ScrcpyQualityPreset.AUTO || base.videoSource != ScrcpyVideoSource.DISPLAY ||
            base.videoCodec != ScrcpyVideoCodec.H264 || base.displayId != 0 || probe.isSoftwareOnly ||
            !probe.videoEncoders.any { ScrcpyAdaptivePolicy.isHardwareVideoEncoderName(it) &&
                (it.contains("hevc", true) || it.contains("h265", true)) }) return null
        val w: Int
        val h: Int
        if (launch.newDisplayEnabled) {
            val parts = launch.newDisplaySpec?.substringBefore('/')?.split('x') ?: return null
            if (parts.size != 2) return null
            w = parts[0].toIntOrNull() ?: return null
            h = parts[1].toIntOrNull() ?: return null
        } else {
            val metrics = probe.displayMetrics ?: return null
            w = metrics.overrideWidth ?: metrics.physicalWidth
            h = metrics.overrideHeight ?: metrics.physicalHeight
        }
        if (w !in 160..16384 || h !in 160..16384) return null
        // Cover the top tier, not just a low-resolution cold start.
        val scale = minOf(1.0, 1920.0 / maxOf(w, h))
        val width = (w * scale).toInt() / 8 * 8
        val height = (h * scale).toInt() / 8 * 8
        if (minOf(width, height) < 160 || width * height > 1920 * 1440) return null
        return Target(base.id, probe.hardware, width, height)
    }

    fun parse(text: String, target: Target): List<Clip>? {
        if (text.length !in 1..70_000) return null
        val rows = text.lineSequence().filter { it.startsWith("RDC1 ") }.toList()
        if (rows.size != 2) return null
        return rows.mapIndexed { i, row ->
            val fields = row.trimEnd().split(' ', limit = 17)
            if (fields.size != 16 || fields[1] != listOf("avc", "hevc")[i] || fields[2] != "1" ||
                fields[3].toIntOrNull() != target.width || fields[4].toIntOrNull() != target.height) return null
            val median = fields[5].toIntOrNull() ?: return null
            val tail = fields[6].toIntOrNull() ?: return null
            if (median !in 1..50_000 || tail !in median..100_000) return null
            val data = try { fields.drop(7).map { Base64.getDecoder().decode(it) } }
                catch (_: IllegalArgumentException) { return null }
            if (data.any { it.isEmpty() } || data.sumOf { it.size } > 24 * 1024) return null
            Clip(fields[1], Timing(median, tail), data[0], data.drop(1))
        }
    }

    fun qualifies(avcEnc: Timing, avcDec: Timing, hevcEnc: Timing, hevcDec: Timing): Boolean {
        if (listOf(avcEnc, avcDec, hevcEnc, hevcDec).any { it.medianUs !in 1..50_000 || it.tailUs !in it.medianUs..100_000 }) return false
        val total = hevcEnc.medianUs + hevcDec.medianUs
        return total <= 16_667 && total <= avcEnc.medianUs + avcDec.medianUs + 1000 &&
            hevcEnc.medianUs <= avcEnc.medianUs + 1500 && hevcDec.medianUs <= avcDec.medianUs + 1500 &&
            hevcEnc.tailUs + hevcDec.tailUs <= 33_333 &&
            hevcEnc.tailUs + hevcDec.tailUs <= avcEnc.tailUs + avcDec.tailUs + 4000
    }

    /** A failed launch invalidates any in-flight sample. No file, WebDAV or credential state. */
    class History {
        private data class Result(val at: Long, val passed: Boolean)
        private val entries = LinkedHashMap<Target, Result>()
        private fun current(key: Target, now: Long) = entries[key]?.takeIf { now - it.at in 0L until 1_800_000 }
        @Synchronized fun approved(key: Target, now: Long) = current(key, now)?.passed == true
        @Synchronized fun reserve(key: Target, now: Long): Boolean {
            if (current(key, now) != null) return false
            reject(key, now)
            return true
        }
        @Synchronized fun accept(key: Target, reservedAt: Long) {
            if (entries[key]?.at == reservedAt) entries[key] = Result(reservedAt, true)
        }
        @Synchronized fun reject(key: Target, now: Long) {
            entries.remove(key)
            if (entries.size >= 32) entries.remove(entries.keys.first())
            entries[key] = Result(now, false)
        }
    }
}
