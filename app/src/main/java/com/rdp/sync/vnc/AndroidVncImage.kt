// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import android.graphics.Bitmap
import android.graphics.BitmapFactory

internal object AndroidVncImage : RfbImageDecoder {
    override fun decodeInto(data: ByteArray, png: Boolean, frame: VncFrame, x: Int, y: Int, width: Int, height: Int) {
        frame.checkRect(x, y, width, height)
        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(data, 0, data.size, options)
        require(options.outWidth == width && options.outHeight == height)
        require(options.outMimeType == if (png) "image/png" else "image/jpeg")
        options.inJustDecodeBounds = false
        options.inPreferredConfig = Bitmap.Config.ARGB_8888
        val bitmap = requireNotNull(BitmapFactory.decodeByteArray(data, 0, data.size, options))
        try {
            // Keep the decoded rectangle CPU-readable for subsequent CopyRect sources.
            // Transfer directly into the desktop with its real row stride.
            bitmap.getPixels(frame.pixels, y * frame.width + x, frame.width, 0, 0, width, height)
        } finally { bitmap.recycle() }
    }
}
