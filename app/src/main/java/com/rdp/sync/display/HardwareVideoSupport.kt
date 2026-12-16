// SPDX-License-Identifier: MIT
package com.rdp.sync.display

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build

/** Check the actual default decoder used by createDecoderByType, not any entry in the codec list. */
internal object HardwareVideoSupport {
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
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            if (!info.isHardwareAccelerated || info.isSoftwareOnly) return false
        } else if (!allowLegacy) return false
        return info.getCapabilitiesForType(mime).videoCapabilities?.isSizeSupported(width, height) == true
    }
}
