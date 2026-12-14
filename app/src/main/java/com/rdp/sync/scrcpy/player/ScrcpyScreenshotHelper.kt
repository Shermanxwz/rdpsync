// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

import android.content.ContentValues
import android.content.Context
import android.graphics.Bitmap
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.view.PixelCopy
import android.view.SurfaceView
import kotlinx.coroutines.suspendCancellableCoroutine
import java.io.File
import java.io.FileOutputStream
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlin.coroutines.resume

/**
 * Captures a lossless PNG screenshot directly from the Scrcpy `SurfaceView` via `PixelCopy`
 * and stores it in `Pictures/RdpSync/` via `MediaStore` (zero `FLAG_SECURE`).
 */
object ScrcpyScreenshotHelper {
    suspend fun captureToGallery(context: Context, surfaceView: SurfaceView): Result<String> {
        val width = surfaceView.width
        val height = surfaceView.height
        if (width <= 0 || height <= 0 || !surfaceView.holder.surface.isValid) {
            return Result.failure(IllegalStateException("Video surface is not ready"))
        }
        val bitmap = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        val copyResult = suspendCancellableCoroutine { cont ->
            PixelCopy.request(
                surfaceView,
                bitmap,
                { code -> if (cont.isActive) cont.resume(code) },
                Handler(Looper.getMainLooper()),
            )
        }
        if (copyResult != PixelCopy.SUCCESS) {
            bitmap.recycle()
            return Result.failure(IllegalStateException("PixelCopy failed with code $copyResult"))
        }
        return try {
            val savedName = savePng(context, bitmap)
            Result.success(savedName)
        } catch (ex: Exception) {
            Result.failure(ex)
        } finally {
            bitmap.recycle()
        }
    }

    private fun savePng(context: Context, bitmap: Bitmap): String {
        val stamp = SimpleDateFormat("yyyyMMdd_HHmmss", Locale.US).format(Date())
        val fileName = "RdpSync_Scrcpy_$stamp.png"
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Images.Media.DISPLAY_NAME, fileName)
                put(MediaStore.Images.Media.MIME_TYPE, "image/png")
                put(MediaStore.Images.Media.RELATIVE_PATH, "${Environment.DIRECTORY_PICTURES}/RdpSync")
                put(MediaStore.Images.Media.IS_PENDING, 1)
            }
            val uri = context.contentResolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values)
                ?: throw IllegalStateException("Unable to create screenshot entry in MediaStore")
            context.contentResolver.openOutputStream(uri)?.use { out ->
                bitmap.compress(Bitmap.CompressFormat.PNG, 100, out)
            } ?: throw IllegalStateException("Unable to open MediaStore output stream")
            val done = ContentValues().apply { put(MediaStore.Images.Media.IS_PENDING, 0) }
            context.contentResolver.update(uri, done, null, null)
        } else {
            @Suppress("DEPRECATION")
            val dir = File(Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES), "RdpSync")
            dir.mkdirs()
            FileOutputStream(File(dir, fileName)).use { out ->
                bitmap.compress(Bitmap.CompressFormat.PNG, 100, out)
            }
        }
        return fileName
    }
}
