// SPDX-License-Identifier: MIT
package com.rdp.sync.ui.scrcpy

import android.content.Context
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.ViewConfiguration
import com.rdp.sync.scrcpy.player.ScrcpyConnectionPhase
import com.rdp.sync.scrcpy.player.ScrcpySessionController
import kotlin.math.hypot

/** Keep touch ownership and coordinates on the same native view as the decoded image. */
internal fun createScrcpyVideoSurface(
    context: Context,
    controller: ScrcpySessionController,
): SurfaceView = object : SurfaceView(context), SurfaceHolder.Callback {
    private val slop = ViewConfiguration.get(context).scaledTouchSlop
    private val last = HashMap<Long, Long>()
    private var startX = 0f
    private var startY = 0f
    private var tap = false

    init {
        isFocusable = true
        isFocusableInTouchMode = true
        holder.addCallback(this)
        setOnKeyListener { _, code, event ->
            if (code == KeyEvent.KEYCODE_BACK) return@setOnKeyListener false
            controller.sendKeycode(event.action, code, event.repeatCount, event.metaState)
            true
        }
    }

    override fun surfaceCreated(holder: SurfaceHolder) = controller.attachSurface(holder.surface)
    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) =
        controller.attachSurface(holder.surface)

    override fun onWindowFocusChanged(hasWindowFocus: Boolean) {
        super.onWindowFocusChanged(hasWindowFocus)
        if (!hasWindowFocus) controller.releaseHardwareKeys()
    }

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        controller.releaseHardwareKeys()
        releaseTouches()
        controller.attachSurface(null)
    }

    private fun releaseTouches() {
        val state = controller.uiState.value
        val w = state.videoWidth.coerceAtLeast(1)
        val h = state.videoHeight.coerceAtLeast(1)
        for ((id, packed) in last) {
            controller.sendTouch(MotionEvent.ACTION_UP, id, (packed ushr 32).toInt().coerceIn(0, w - 1),
                packed.toInt().coerceIn(0, h - 1), w, h, 0f)
        }
        last.clear()
        tap = false
        parent?.requestDisallowInterceptTouchEvent(false)
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        val state = controller.uiState.value
        // Ignore taps through the connection card before the first image is ready.
        if (event.actionMasked == MotionEvent.ACTION_DOWN &&
            (state.phase != ScrcpyConnectionPhase.CONNECTED || !state.hasVideo)) return false
        val w = state.videoWidth.takeIf { it > 0 } ?: width.coerceAtLeast(1)
        val h = state.videoHeight.takeIf { it > 0 } ?: height.coerceAtLeast(1)
        val sx = w.toFloat() / width.coerceAtLeast(1)
        val sy = h.toFloat() / height.coerceAtLeast(1)
        fun emit(index: Int, action: Int) {
            val id = event.getPointerId(index).toLong()
            val x = (event.getX(index) * sx).toInt().coerceIn(0, w - 1)
            val y = (event.getY(index) * sy).toInt().coerceIn(0, h - 1)
            val packed = (x.toLong() shl 32) or (y.toLong() and 0xFFFFFFFFL)
            if (action == MotionEvent.ACTION_MOVE && (id !in last || last[id] == packed)) return
            if (action == MotionEvent.ACTION_UP) {
                if (last.remove(id) == null) return
            } else last[id] = packed
            val pressure = if (action == MotionEvent.ACTION_UP) 0f else event.getPressure(index).coerceIn(.01f, 1f)
            controller.sendTouch(action, id, x, y, w, h, pressure)
        }
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                if (last.isNotEmpty()) releaseTouches()
                parent?.requestDisallowInterceptTouchEvent(true)
                controller.clearTapPosition()
                tap = true
                startX = event.x
                startY = event.y
                emit(0, MotionEvent.ACTION_DOWN)
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                tap = false
                emit(event.actionIndex, MotionEvent.ACTION_DOWN)
            }
            MotionEvent.ACTION_MOVE -> {
                if (tap && hypot(event.x - startX, event.y - startY) > slop) tap = false
                for (i in 0 until event.pointerCount) emit(i, MotionEvent.ACTION_MOVE)
            }
            MotionEvent.ACTION_POINTER_UP -> emit(event.actionIndex, MotionEvent.ACTION_UP)
            MotionEvent.ACTION_UP -> {
                emit(event.actionIndex, MotionEvent.ACTION_UP)
                if (tap && event.eventTime - event.downTime <= 380L &&
                    hypot(event.x - startX, event.y - startY) <= slop) {
                    performClick()
                    controller.rememberTapPosition((event.y / height.coerceAtLeast(1)).coerceIn(0f, 1f))
                }
                releaseTouches()
            }
            MotionEvent.ACTION_CANCEL -> releaseTouches()
            else -> return super.onTouchEvent(event)
        }
        return true
    }

    override fun performClick(): Boolean = super.performClick()

    override fun onGenericMotionEvent(event: MotionEvent): Boolean {
        if (event.actionMasked != MotionEvent.ACTION_SCROLL) return super.onGenericMotionEvent(event)
        val state = controller.uiState.value
        val w = state.videoWidth.coerceAtLeast(1)
        val h = state.videoHeight.coerceAtLeast(1)
        val x = (event.x * w / width.coerceAtLeast(1)).toInt().coerceIn(0, w - 1)
        val y = (event.y * h / height.coerceAtLeast(1)).toInt().coerceIn(0, h - 1)
        controller.sendScroll(x, y, w, h, event.getAxisValue(MotionEvent.AXIS_HSCROLL),
            event.getAxisValue(MotionEvent.AXIS_VSCROLL))
        return true
    }
}
