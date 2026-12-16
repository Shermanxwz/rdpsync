// SPDX-License-Identifier: MIT
package com.rdp.sync.display

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build

/** Check the actual default decoder used by createDecoderByType, not any entry in the codec list. */
internal object HardwareVideoSupport {
    // AVD can advertise a host-backed codec as hardware even after its GPU
    // initialization failed. An emulator result cannot qualify a physical device.
    internal fun virtualDecoder(hardware: String, name: String): Boolean =
        hardware.contains("ranchu", true) || hardware.contains("goldfish", true) ||
            hardware.contains("cutf", true) || hardware.contains("cuttlefish", true) || name.startsWith("c2.goldfish.", true) ||
            name.startsWith("OMX.goldfish.", true)

    fun supportsAvc(width: Int, height: Int): Boolean = try {
        val decoder = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        try {
            // Before Q the user can still opt in. Do not infer acceleration from a vendor name.
            supports(decoder, MediaFormat.MIMETYPE_VIDEO_AVC, width, height, allowLegacy = true)
        } finally {
            decoder.release()
        }
    } catch (_: Exception) {
        false
    }

    fun supports(decoder: MediaCodec, mime: String, width: Int, height: Int, allowLegacy: Boolean = false): Boolean {
        val info = decoder.codecInfo
        if (virtualDecoder(Build.HARDWARE, info.name)) return false
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            if (!info.isHardwareAccelerated || info.isSoftwareOnly) return false
        } else if (!allowLegacy) return false
        return info.getCapabilitiesForType(mime).videoCapabilities?.isSizeSupported(width, height) == true
    }
}
