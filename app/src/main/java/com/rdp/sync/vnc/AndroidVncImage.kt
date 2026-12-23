// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import android.graphics.Bitmap
import android.graphics.BitmapFactory

internal object AndroidVncImage : RfbImageDecoder {
    override fun decode(data: ByteArray, png: Boolean, width: Int, height: Int): IntArray {
        pixelCount(width, height)
        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(data, 0, data.size, options)
        require(options.outWidth == width && options.outHeight == height)
        require(options.outMimeType == if (png) "image/png" else "image/jpeg")
        options.inJustDecodeBounds = false
        options.inPreferredConfig = Bitmap.Config.ARGB_8888
        val bitmap = requireNotNull(BitmapFactory.decodeByteArray(data, 0, data.size, options))
        return try {
            IntArray(width * height).also { bitmap.getPixels(it, 0, width, 0, 0, width, height) }
        } finally { bitmap.recycle() }
    }
}
