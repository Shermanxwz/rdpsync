package com.rdp.sync.ui.rdp

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.Rect
import android.graphics.RectF
import android.os.Build
import android.text.InputType
import android.view.Choreographer
import android.view.HapticFeedbackConstants
import android.view.InputDevice
import android.view.KeyCharacterMap
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.ViewConfiguration
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.ExtractedText
import android.view.inputmethod.ExtractedTextRequest
import android.view.inputmethod.InputConnection
import android.view.inputmethod.InputMethodManager
import androidx.core.view.ViewCompat
import com.rdp.sync.network.RdpConnector
import com.rdp.sync.network.RdpInputDispatcher
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.min
import kotlin.math.roundToInt

/** Alternative desktop sources share the same gesture, IME, viewport and frame pacing logic. */
fun interface DesktopFrameSource {
    fun poll(): Bitmap?
    // No shape means use the local arrow. A shape with a null image explicitly hides it.
    fun cursor(): DesktopCursor? = null
}

class DesktopCursor(val bitmap: Bitmap?, val hotX: Int = 0, val hotY: Int = 0)

/**
 * 120Hz LTPO-ready desktop surface with zero-latency vector cursor, ballistic sub-pixel
 * trackpad acceleration, double-tap-and-drag, density-normalized two-finger scroll/right-click,
 * and full Chinese IME composition.
 */
@SuppressLint("ViewConstructor")
class RdpDesktopView(context: Context, private val input: RdpInputDispatcher,
    private val source: DesktopFrameSource? = null) : View(context), Choreographer.FrameCallback {
    data class ImeDiagnostic(
        val connection: Long,
        val operation: String,
        val argumentLength: Int,
        val composingBefore: Int,
        val composingAfter: Int
    )

    private var imeConnectionSequence = 0L
    private var imeDiagnosticCount = 0
    var imeDiagnosticDropped = 0
        private set
    var imeDiagnosticObserver: ((ImeDiagnostic) -> Unit)? = null
        set(value) {
            field = value
            imeDiagnosticCount = 0
            imeDiagnosticDropped = 0
        }

    private fun traceIme(connection: Long, operation: String, argumentLength: Int, before: Int, after: Int) {
        val observer = imeDiagnosticObserver ?: return
        if (imeDiagnosticCount >= 128) {
            imeDiagnosticDropped++
            return
        }
        imeDiagnosticCount++
        runCatching { observer(ImeDiagnostic(connection, operation, argumentLength, before, after)) }
    }

    private val density = resources.displayMetrics.density.coerceAtLeast(1f)
    private val directScrollScale = (1.6f / density).coerceIn(0.45f, 1.5f)
    private val pointerTwoFingerWheelScale = (3.75f / density).coerceIn(0.8f, 3.75f)
    private val viewport = ViewportTransform()
    private val destination = RectF()
    private val bitmapPaint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val cursorFillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.WHITE
        style = Paint.Style.FILL
    }
    private val cursorOutlinePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.argb(225, 15, 23, 42)
        style = Paint.Style.STROKE
        strokeWidth = 1.6f * density
        strokeJoin = Paint.Join.ROUND
    }
    private val cursorDragDotPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.rgb(45, 212, 191)
        style = Paint.Style.FILL
    }
    private val ripplePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.rgb(125, 219, 201)
        style = Paint.Style.STROKE
        strokeWidth = 2f * density
    }
    private val cursorPath = Path()
    private val cursorBounds = RectF()

    private var bitmap: Bitmap? = null
    private var logicalViewportWidth = 0
    private var logicalViewportHeight = 0
    private var lastInputTarget: ViewportTransform.Point? = null
    private val imePanRunnables = mutableListOf<Runnable>()
    private val framePacer = FramePacer()
    private var panelMaxFps = 60
    private var pendingCopyNanos = 0L
    private var pendingFrame = false
    private var running = false
    private var pointerMode = false
    private var fullscreenGestureExclusion = false
    private var cursorX = 0f
    private var cursorY = 0f
    private var lastMoveEventMs = 0L
    private var rippleX = 0f
    private var rippleY = 0f
    private var rippleStartNanos = 0L

    private var primaryId = -1
    private var activeTouch = false
    private var multiGesture = false
    private var twoFingerTapCandidate = false
    private var twoFingerDownTime = 0L
    private var twoFingerPinching = false
    private var scrollRemainderX = 0f
    private var scrollRemainderY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var downX = 0f
    private var downY = 0f
    private var downTime = 0L
    private var lastPointerTapUpTime = Long.MIN_VALUE
    private var lastPointerTapX = 0f
    private var lastPointerTapY = 0f
    private var pointerDoubleTapDragCandidate = false
    private var moved = false
    private var mouseDragging = false
    private var mouseButtons = 0
    private val unicodeKeys = mutableSetOf<Int>()
    private var deadAccent = 0
    private var previousSpan = 0f
    private var previousCenterX = 0f
    private var previousCenterY = 0f
    private val touchSlop = ViewConfiguration.get(context).scaledTouchSlop.toFloat()

    init {
        isFocusable = true
        isFocusableInTouchMode = true
        contentDescription = "远程桌面，单指触摸，双指缩放和平移"
        setBackgroundColor(Color.rgb(2, 6, 23))
        keepScreenOn = true
    }

    fun setPointerMode(enabled: Boolean) {
        if (pointerMode == enabled) return
        cancelGesture()
        pointerMode = enabled
        contentDescription = if (enabled) "远程桌面，触控板模式" else "远程桌面，直接触摸模式"
        invalidate()
    }

    private var scaleMode = "fit"
    fun setScaleMode(mode: String) {
        if (mode == scaleMode) return
        scaleMode = mode
        viewport.reset()
        updateViewport()
        invalidate()
    }

    fun resetZoom() {
        viewport.reset()
        invalidate()
    }

    fun setFullscreenGestureExclusion(enabled: Boolean) {
        if (fullscreenGestureExclusion == enabled) return
        fullscreenGestureExclusion = enabled
        updateSystemGestureExclusion()
    }

    private fun updateSystemGestureExclusion() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return
        if (!fullscreenGestureExclusion || width <= 0 || height <= 0) {
            ViewCompat.setSystemGestureExclusionRects(this, emptyList())
            return
        }
        // Android caps system gesture exclusion at 200dp per vertical edge.
        // Anchor a 196dp band at the lower left/right edges where taskbar & Start/tray sit.
        val edgeWidthPx = (40f * density).roundToInt().coerceAtMost(width / 4).coerceAtLeast(1)
        val bandHeightPx = (196f * density).roundToInt().coerceAtMost(height).coerceAtLeast(1)
        val top = (height - bandHeightPx).coerceAtLeast(0)
        ViewCompat.setSystemGestureExclusionRects(
            this,
            listOf(
                Rect(0, top, edgeWidthPx, height),
                Rect((width - edgeWidthPx).coerceAtLeast(0), top, width, height)
            )
        )
    }

    fun setLogicalViewport(width: Int, height: Int) {
        if (width <= 0 || height <= 0 || (width == logicalViewportWidth && height == logicalViewportHeight)) return
        logicalViewportWidth = width
        logicalViewportHeight = height
        cancelGesture()
        updateViewport(keepInputTargetVisible = true)
        invalidate()
    }

    fun viewportSnapshot(): ViewportTransform.Snapshot = viewport.snapshot()

    private fun isViewportOccluded(): Boolean {
        val fitWidth = logicalViewportWidth.takeIf { it > 0 } ?: width
        val fitHeight = logicalViewportHeight.takeIf { it > 0 } ?: height
        return height < fitHeight || width < fitWidth
    }

    private fun cancelImePanTimers() {
        imePanRunnables.forEach { removeCallbacks(it) }
        imePanRunnables.clear()
    }

    private fun ensureInputTargetVisibleIfOccluded() {
        if (!isViewportOccluded()) return
        val target = lastInputTarget ?: ViewportTransform.Point(cursorX, cursorY)
        viewport.ensureVisible(target, 16f * density, 56f * density)
        invalidate()
    }

    private fun scheduleImeViewportPan() {
        cancelImePanTimers()
        ensureInputTargetVisibleIfOccluded()
        for (delayMs in longArrayOf(160L, 360L)) {
            val task = Runnable {
                updateViewport(keepInputTargetVisible = true)
                invalidate()
            }
            imePanRunnables += task
            postDelayed(task, delayMs)
        }
    }

    fun showKeyboard() {
        if (lastInputTarget == null) {
            lastInputTarget = ViewportTransform.Point(cursorX, cursorY)
        }
        requestFocus()
        (context.getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager)
            .showSoftInput(this, InputMethodManager.SHOW_IMPLICIT)
        scheduleImeViewportPan()
    }

    fun hideKeyboard() {
        cancelImePanTimers()
        (context.getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager)
            .hideSoftInputFromWindow(windowToken, 0)
    }

    override fun onAttachedToWindow() {
        super.onAttachedToWindow()
        panelMaxFps = (display?.refreshRate?.roundToInt() ?: 60).coerceIn(60, 144)
        running = true
        Choreographer.getInstance().postFrameCallback(this)
    }

    override fun onDetachedFromWindow() {
        running = false
        cancelImePanTimers()
        Choreographer.getInstance().removeFrameCallback(this)
        cancelGesture()
        super.onDetachedFromWindow()
    }

    override fun onWindowFocusChanged(hasWindowFocus: Boolean) {
        super.onWindowFocusChanged(hasWindowFocus)
        if (!hasWindowFocus) cancelGesture()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        cancelGesture()
        updateViewport(keepInputTargetVisible = true)
        updateSystemGestureExclusion()
    }

    private fun updateViewport(keepInputTargetVisible: Boolean = false) {
        val frame = bitmap ?: return
        val fitWidth = logicalViewportWidth.takeIf { it > 0 } ?: width
        val fitHeight = logicalViewportHeight.takeIf { it > 0 } ?: height
        when (scaleMode) {
            "original" -> viewport.update(width, height, frame.width, frame.height, frame.width, frame.height)
            "fill" -> {
                val scale = maxOf(fitWidth.toFloat() / frame.width, fitHeight.toFloat() / frame.height)
                viewport.update(width, height, frame.width, frame.height,
                    (frame.width * scale).roundToInt(), (frame.height * scale).roundToInt())
            }
            else -> viewport.update(width, height, frame.width, frame.height, fitWidth, fitHeight)
        }
        if (keepInputTargetVisible && (height < fitHeight || width < fitWidth)) {
            (lastInputTarget ?: ViewportTransform.Point(cursorX, cursorY))
                .let { viewport.ensureVisible(it, 16f * density, 56f * density) }
        }
        cursorX = cursorX.coerceIn(0f, (frame.width - 1).toFloat())
        cursorY = cursorY.coerceIn(0f, (frame.height - 1).toFloat())
    }

    override fun doFrame(frameTimeNanos: Long) {
        if (!running) return
        if (isShown && windowVisibility == VISIBLE &&
            framePacer.shouldPoll(frameTimeNanos, if (source == null) RdpConnector.targetFrameRate() else 60, panelMaxFps)
        ) {
            val started = System.nanoTime()
            val frame = if (source != null) source.poll() else RdpConnector.pollFrameBitmap()?.bitmap
            if (frame != null) {
                pendingCopyNanos = System.nanoTime() - started
                pendingFrame = true
                val previous = bitmap
                if (previous == null) {
                    cursorX = frame.width / 2f
                    cursorY = frame.height / 2f
                }
                val resized = previous != null &&
                    (previous.width != frame.width || previous.height != frame.height)
                if (resized) {
                    cancelGesture()
                    viewport.reset()
                }
                bitmap = frame
                updateViewport(keepInputTargetVisible = resized)
                invalidate()
            } else if (rippleStartNanos != 0L) {
                invalidate()
            }
        }
        Choreographer.getInstance().postFrameCallback(this)
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val frame = bitmap ?: return
        val started = System.nanoTime()
        destination.set(
            viewport.left,
            viewport.top,
            viewport.left + frame.width * viewport.scale,
            viewport.top + frame.height * viewport.scale
        )
        // Razor-sharp integer pixels at 1:1 scale; smooth bilinear filtering when zoomed/fit-scaled.
        bitmapPaint.isFilterBitmap = abs(viewport.scale - 1f) > 0.01f
        if (source == null) RdpConnector.withFrameLock { canvas.drawBitmap(frame, null, destination, bitmapPaint) }
        else synchronized(source) { canvas.drawBitmap(frame, null, destination, bitmapPaint) }

        if (pointerMode) {
            val scale = viewport.scale
            val tipX = viewport.left + cursorX * scale
            val tipY = viewport.top + cursorY * scale
            val shape = source?.cursor()
            if (shape == null) drawVectorArrowCursor(canvas, tipX, tipY)
            else shape.bitmap?.let { image ->
                val left = tipX - shape.hotX * scale
                val top = tipY - shape.hotY * scale
                cursorBounds.set(left, top, left + image.width * scale, top + image.height * scale)
                val state = canvas.save()
                canvas.clipRect(destination)
                canvas.drawBitmap(image, null, cursorBounds, bitmapPaint)
                canvas.restoreToCount(state)
            }
        }

        if (rippleStartNanos != 0L) {
            val elapsedMs = (System.nanoTime() - rippleStartNanos) / 1_000_000f
            if (elapsedMs in 0f..180f) {
                val progress = elapsedMs / 180f
                ripplePaint.alpha = ((1f - progress) * 185f).roundToInt().coerceIn(0, 255)
                canvas.drawCircle(rippleX, rippleY, (6f + 16f * progress) * density, ripplePaint)
                postInvalidateOnAnimation()
            } else {
                rippleStartNanos = 0L
            }
        }

        if (pendingFrame) {
            if (source == null) RdpConnector.recordRenderedFrame(pendingCopyNanos, System.nanoTime() - started)
            pendingFrame = false
        }
    }

    private fun drawVectorArrowCursor(canvas: Canvas, tipX: Float, tipY: Float) {
        val s = density
        cursorPath.reset()
        cursorPath.moveTo(tipX, tipY)
        cursorPath.lineTo(tipX, tipY + 17.5f * s)
        cursorPath.lineTo(tipX + 4.6f * s, tipY + 13.5f * s)
        cursorPath.lineTo(tipX + 7.8f * s, tipY + 20.5f * s)
        cursorPath.lineTo(tipX + 10.4f * s, tipY + 19.3f * s)
        cursorPath.lineTo(tipX + 7.2f * s, tipY + 12.3f * s)
        cursorPath.lineTo(tipX + 12.8f * s, tipY + 12.3f * s)
        cursorPath.close()
        canvas.drawPath(cursorPath, cursorOutlinePaint)
        canvas.drawPath(cursorPath, cursorFillPaint)
        if (mouseDragging) {
            canvas.drawCircle(tipX + 12f * s, tipY + 4f * s, 3.5f * s, cursorDragDotPaint)
        }
    }

    private fun triggerTapRipple(screenX: Float, screenY: Float) {
        rippleX = screenX
        rippleY = screenY
        rippleStartNanos = System.nanoTime()
        invalidate()
    }

    private fun ballisticGain(dxPx: Float, dyPx: Float, dtMs: Long): Float {
        val speedDpPerMs = (hypot(dxPx, dyPx) / density) / dtMs.coerceAtLeast(4L).toFloat()
        return when {
            speedDpPerMs < 0.35f -> 0.88f
            speedDpPerMs < 1.80f -> 0.88f + (speedDpPerMs - 0.35f) * 0.72f
            else -> min(2.35f, 1.92f + (speedDpPerMs - 1.80f) * 0.25f)
        }
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        framePacer.notifyUserInteraction(System.nanoTime(), panelMaxFps)
        if (isMouseEvent(event)) return handleMouse(event)
        if (bitmap == null) return true
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                requestFocus()
                parent?.requestDisallowInterceptTouchEvent(true)
                primaryId = event.getPointerId(0)
                downX = event.x; downY = event.y; lastX = event.x; lastY = event.y
                downTime = event.eventTime; lastMoveEventMs = event.eventTime
                moved = false; multiGesture = false; mouseDragging = false
                twoFingerTapCandidate = false; twoFingerPinching = false
                val doubleTapRadius = (touchSlop * 3f).coerceAtLeast(24f)
                pointerDoubleTapDragCandidate = pointerMode &&
                    lastPointerTapUpTime != Long.MIN_VALUE &&
                    event.eventTime - lastPointerTapUpTime in 1L..280L &&
                    hypot(event.x - lastPointerTapX, event.y - lastPointerTapY) <= doubleTapRadius
                val remote = viewport.toRemote(event.x, event.y)
                activeTouch = remote != null
                if (!pointerMode && remote != null) direct(event, 0, remote, 0)
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                if (!multiGesture) cancelRemoteTouch(event)
                multiGesture = true
                if (event.pointerCount == 2) {
                    twoFingerTapCandidate = true
                    twoFingerPinching = false
                    twoFingerDownTime = event.eventTime
                    scrollRemainderX = 0f
                    scrollRemainderY = 0f
                    updateMultiOrigin(event)
                } else {
                    twoFingerTapCandidate = false
                }
            }
            MotionEvent.ACTION_MOVE -> {
                if (multiGesture) {
                    if (event.pointerCount >= 2) {
                        val centerX = (event.getX(0) + event.getX(1)) / 2f
                        val centerY = (event.getY(0) + event.getY(1)) / 2f
                        val span = hypot(event.getX(0) - event.getX(1), event.getY(0) - event.getY(1))
                        val dCenterX = centerX - previousCenterX
                        val dCenterY = centerY - previousCenterY
                        val spanDelta = abs(span - previousSpan)
                        if (hypot(dCenterX, dCenterY) > touchSlop * 0.8f || spanDelta > touchSlop) {
                            twoFingerTapCandidate = false
                        }
                        if (pointerMode && !twoFingerPinching && spanDelta < touchSlop * 1.35f) {
                            // Density-normalized 2-finger smooth trackpad scrolling in Pointer mode
                            scrollRemainderX -= dCenterX * pointerTwoFingerWheelScale
                            scrollRemainderY += dCenterY * pointerTwoFingerWheelScale
                            val wx = scrollRemainderX.roundToInt()
                            val wy = scrollRemainderY.roundToInt()
                            scrollRemainderX -= wx
                            scrollRemainderY -= wy
                            if (wx != 0) input.enqueueHWheel(cursorX.toInt(), cursorY.toInt(), wx)
                            if (wy != 0) input.enqueueWheel(cursorX.toInt(), cursorY.toInt(), wy)
                        } else if (previousSpan > 0f) {
                            twoFingerPinching = true
                            val factor = if (previousSpan > touchSlop) span / previousSpan else 1f
                            viewport.transform(factor, dCenterX, dCenterY, previousCenterX, previousCenterY)
                        }
                        updateMultiOrigin(event)
                        invalidate()
                    }
                } else if (activeTouch) {
                    val index = event.findPointerIndex(primaryId)
                    if (index >= 0) {
                        val x = event.getX(index); val y = event.getY(index)
                        val movement = abs(x - downX) > touchSlop || abs(y - downY) > touchSlop
                        if (pointerMode) {
                            if (!moved && movement &&
                                (pointerDoubleTapDragCandidate || event.eventTime - downTime >= ViewConfiguration.getLongPressTimeout())
                            ) {
                                mouseDragging = true
                                pointerDoubleTapDragCandidate = false
                                lastPointerTapUpTime = Long.MIN_VALUE
                                performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
                                input.enqueueMouseButton(cursorX.toInt(), cursorY.toInt(), 1, true)
                            }
                            // Process historical batched samples for silk-smooth 120Hz cursor trajectory
                            val historySize = event.historySize
                            for (h in 0 until historySize) {
                                val hx = event.getHistoricalX(index, h)
                                val hy = event.getHistoricalY(index, h)
                                val ht = event.getHistoricalEventTime(h)
                                val gain = ballisticGain(hx - lastX, hy - lastY, ht - lastMoveEventMs)
                                cursorX = (cursorX + (hx - lastX) * gain / viewport.scale)
                                    .coerceIn(0f, (viewport.remoteWidth - 1).toFloat())
                                cursorY = (cursorY + (hy - lastY) * gain / viewport.scale)
                                    .coerceIn(0f, (viewport.remoteHeight - 1).toFloat())
                                lastX = hx; lastY = hy; lastMoveEventMs = ht
                            }
                            val gain = ballisticGain(x - lastX, y - lastY, event.eventTime - lastMoveEventMs)
                            cursorX = (cursorX + (x - lastX) * gain / viewport.scale)
                                .coerceIn(0f, (viewport.remoteWidth - 1).toFloat())
                            cursorY = (cursorY + (y - lastY) * gain / viewport.scale)
                                .coerceIn(0f, (viewport.remoteHeight - 1).toFloat())
                            lastMoveEventMs = event.eventTime
                            lastInputTarget = ViewportTransform.Point(cursorX, cursorY)
                            input.enqueuePointerMove(cursorX.toInt(), cursorY.toInt())
                            invalidate()
                        } else {
                            viewport.toRemote(x, y, clamp = true)?.let { direct(event, 1, it, index) }
                        }
                        moved = moved || movement
                        lastX = x; lastY = y
                    }
                }
            }
            MotionEvent.ACTION_POINTER_UP -> {
                if (twoFingerTapCandidate && event.eventTime - twoFingerDownTime < 260L) {
                    twoFingerTapCandidate = false
                    if (pointerMode) {
                        triggerTapRipple(
                            viewport.left + cursorX * viewport.scale,
                            viewport.top + cursorY * viewport.scale
                        )
                        input.enqueuePointerClick(cursorX.toInt(), cursorY.toInt(), 2)
                    } else {
                        val remote = viewport.toRemote(previousCenterX, previousCenterY, clamp = true)
                        if (remote != null) {
                            lastInputTarget = remote
                            triggerTapRipple(previousCenterX, previousCenterY)
                            input.enqueuePointerClick(remote.x.toInt(), remote.y.toInt(), 2)
                        }
                    }
                }
                multiGesture = true
                if (event.getPointerId(event.actionIndex) == primaryId) cancelRemoteTouch(event)
                previousSpan = 0f
            }
            MotionEvent.ACTION_UP -> {
                if (activeTouch && !multiGesture) {
                    if (pointerMode) {
                        lastInputTarget = ViewportTransform.Point(cursorX, cursorY)
                        if (mouseDragging) {
                            input.enqueueMouseButton(cursorX.toInt(), cursorY.toInt(), 1, false)
                        } else if (!moved) {
                            val isLongPress = event.eventTime - downTime >= ViewConfiguration.getLongPressTimeout()
                            val btn = if (isLongPress) 2 else 1
                            triggerTapRipple(
                                viewport.left + cursorX * viewport.scale,
                                viewport.top + cursorY * viewport.scale
                            )
                            input.enqueuePointerClick(cursorX.toInt(), cursorY.toInt(), btn)
                            if (!isLongPress) {
                                lastPointerTapUpTime = event.eventTime
                                lastPointerTapX = event.x
                                lastPointerTapY = event.y
                            } else {
                                lastPointerTapUpTime = Long.MIN_VALUE
                            }
                        }
                    } else {
                        if (!moved) triggerTapRipple(event.x, event.y)
                        viewport.toRemote(event.x, event.y, clamp = true)?.let { direct(event, 2, it, 0) }
                    }
                    if (!moved) {
                        performClick()
                        ensureInputTargetVisibleIfOccluded()
                    }
                }
                activeTouch = false; primaryId = -1; multiGesture = false; mouseDragging = false
                pointerDoubleTapDragCandidate = false
                twoFingerTapCandidate = false; twoFingerPinching = false
                parent?.requestDisallowInterceptTouchEvent(false)
            }
            MotionEvent.ACTION_CANCEL -> cancelGesture()
        }
        return true
    }

    override fun performClick(): Boolean {
        super.performClick()
        return true
    }

    private fun direct(event: MotionEvent, type: Int, point: ViewportTransform.Point, index: Int) {
        if (type != 3) lastInputTarget = point
        input.enqueueDirectTouch(
            primaryId,
            type,
            point.x.toInt(),
            point.y.toInt(),
            event.getX(index),
            event.getY(index),
            event.eventTime,
            touchSlop,
            directScrollScale
        )
    }

    private fun updateMultiOrigin(event: MotionEvent) {
        previousCenterX = (event.getX(0) + event.getX(1)) / 2f
        previousCenterY = (event.getY(0) + event.getY(1)) / 2f
        previousSpan = hypot(event.getX(0) - event.getX(1), event.getY(0) - event.getY(1))
    }

    private fun cancelRemoteTouch(event: MotionEvent) {
        if (activeTouch && !pointerMode) {
            val index = event.findPointerIndex(primaryId)
            if (index >= 0) {
                viewport.toRemote(event.getX(index), event.getY(index), clamp = true)?.let { direct(event, 3, it, index) }
            }
        }
        if (mouseDragging) input.enqueueMouseButton(cursorX.toInt(), cursorY.toInt(), 1, false)
        activeTouch = false; mouseDragging = false
    }

    private fun cancelGesture() {
        input.releasePressedInputs()
        activeTouch = false; mouseDragging = false; primaryId = -1; mouseButtons = 0; multiGesture = false
        pointerDoubleTapDragCandidate = false; lastPointerTapUpTime = Long.MIN_VALUE
        twoFingerTapCandidate = false; twoFingerPinching = false
        unicodeKeys.clear(); deadAccent = 0
        parent?.requestDisallowInterceptTouchEvent(false)
    }

    private fun handleMouse(event: MotionEvent): Boolean {
        val remote = viewport.toRemote(event.x, event.y, clamp = mouseButtons != 0) ?: return true
        requestFocus()
        cursorX = remote.x; cursorY = remote.y
        if (event.actionMasked != MotionEvent.ACTION_CANCEL) lastInputTarget = remote
        input.enqueuePointerMove(remote.x.toInt(), remote.y.toInt())
        val current = if (event.actionMasked == MotionEvent.ACTION_UP || event.actionMasked == MotionEvent.ACTION_CANCEL) {
            0
        } else event.buttonState
        listOf(
            MotionEvent.BUTTON_PRIMARY to 1,
            MotionEvent.BUTTON_SECONDARY to 2,
            MotionEvent.BUTTON_TERTIARY to 3
        ).forEach { (mask, button) ->
            if ((current and mask) != (mouseButtons and mask)) {
                input.enqueueMouseButton(remote.x.toInt(), remote.y.toInt(), button, current and mask != 0)
            }
        }
        mouseButtons = current
        if (event.actionMasked == MotionEvent.ACTION_SCROLL) {
            val vScroll = (event.getAxisValue(MotionEvent.AXIS_VSCROLL) * 120).roundToInt()
            val hScroll = (event.getAxisValue(MotionEvent.AXIS_HSCROLL) * 120).roundToInt()
            if (vScroll != 0) input.enqueueWheel(remote.x.toInt(), remote.y.toInt(), vScroll)
            if (hScroll != 0) input.enqueueHWheel(remote.x.toInt(), remote.y.toInt(), hScroll)
        }
        invalidate()
        return true
    }

    private fun isMouseEvent(event: MotionEvent): Boolean =
        event.isFromSource(InputDevice.SOURCE_MOUSE) ||
            (event.pointerCount > 0 && event.getToolType(0) == MotionEvent.TOOL_TYPE_MOUSE)

    override fun onHoverEvent(event: MotionEvent): Boolean =
        if (isMouseEvent(event)) handleMouse(event) else super.onHoverEvent(event)

    override fun onGenericMotionEvent(event: MotionEvent): Boolean =
        if (isMouseEvent(event)) handleMouse(event) else super.onGenericMotionEvent(event)

    override fun onCheckIsTextEditor() = true

    override fun onCreateInputConnection(outAttrs: EditorInfo): InputConnection {
        // Omit TYPE_TEXT_FLAG_NO_SUGGESTIONS so Chinese 9-key/26-key Pinyin, handwriting,
        // and voice IMEs display their full native candidate bar identically to Windows sessions.
        outAttrs.inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE
        outAttrs.imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI or
            EditorInfo.IME_FLAG_NO_FULLSCREEN or
            EditorInfo.IME_ACTION_NONE
        outAttrs.initialSelStart = 0
        outAttrs.initialSelEnd = 0
        val connection = ++imeConnectionSequence
        traceIme(connection, "create", 0, 0, 0)
        return object : BaseInputConnection(this, false) {
            private val buffer = RemoteImeBuffer(input::enqueueText, input::enqueueKeyStroke)

            private inline fun <T> observed(operation: String, argumentLength: Int = 0, block: () -> T): T {
                val before = buffer.composing.length
                try {
                    return block()
                } finally {
                    traceIme(connection, operation, argumentLength, before, buffer.composing.length)
                }
            }

            override fun setComposingText(text: CharSequence?, newCursorPosition: Int): Boolean =
                observed("compose", text?.length ?: -1) {
                    buffer.compose(text?.toString().orEmpty())
                    true
                }

            override fun commitText(text: CharSequence?, newCursorPosition: Int): Boolean =
                observed("commit", text?.length ?: -1) {
                    buffer.commit(text?.toString().orEmpty())
                    true
                }

            override fun finishComposingText(): Boolean =
                observed("finish") {
                    buffer.finish()
                    true
                }

            override fun deleteSurroundingText(beforeLength: Int, afterLength: Int): Boolean =
                observed("delete-code-units", beforeLength) {
                    buffer.deleteCodeUnits(beforeLength, afterLength)
                    true
                }

            override fun deleteSurroundingTextInCodePoints(beforeLength: Int, afterLength: Int): Boolean =
                observed("delete-code-points", beforeLength) {
                    buffer.deleteCodePoints(beforeLength, afterLength)
                    true
                }

            override fun closeConnection() =
                observed("close") {
                    buffer.clear()
                    super.closeConnection()
                }

            override fun performEditorAction(editorAction: Int): Boolean =
                observed("editor-action") {
                    buffer.finish()
                    input.enqueueKeyStroke(0x1C)
                    true
                }

            override fun sendKeyEvent(event: KeyEvent): Boolean =
                observed(
                    when (event.action) {
                        KeyEvent.ACTION_DOWN -> "key-down"
                        KeyEvent.ACTION_UP -> "key-up"
                        else -> "key-other"
                    }
                ) {
                    this@RdpDesktopView.dispatchKeyEvent(event)
                }

            override fun getExtractedText(request: ExtractedTextRequest?, flags: Int): ExtractedText =
                ExtractedText().apply {
                    text = buffer.composing
                    startOffset = 0
                    selectionStart = buffer.composing.length
                    selectionEnd = buffer.composing.length
                }

            override fun getTextBeforeCursor(n: Int, flags: Int): CharSequence =
                buffer.composing.takeLast(n.coerceAtLeast(0))

            override fun getTextAfterCursor(n: Int, flags: Int): CharSequence = ""
            override fun getSelectedText(flags: Int): CharSequence = ""
        }
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        framePacer.notifyUserInteraction(System.nanoTime(), panelMaxFps)
        val unicode = event.unicodeChar
        if ((unicode >= 0x20 || unicode and KeyCharacterMap.COMBINING_ACCENT != 0) &&
            unicode != 0x7F && !event.isCtrlPressed && !event.isAltPressed && !event.isMetaPressed
        ) {
            unicodeKeys.add(keyCode)
            if (unicode and KeyCharacterMap.COMBINING_ACCENT != 0) {
                deadAccent = unicode and KeyCharacterMap.COMBINING_ACCENT_MASK
            } else {
                val combined = if (deadAccent != 0) KeyCharacterMap.getDeadChar(deadAccent, unicode) else unicode
                if (combined != 0) {
                    input.enqueueText(String(Character.toChars(combined)))
                } else {
                    input.enqueueText(String(Character.toChars(deadAccent)))
                    input.enqueueText(String(Character.toChars(unicode)))
                }
                deadAccent = 0
            }
            return true
        }
        val scan = keyScanCode(keyCode)
        if (scan != null) {
            input.enqueueKey(scan, true)
            return true
        }
        return super.onKeyDown(keyCode, event)
    }

    override fun onKeyUp(keyCode: Int, event: KeyEvent): Boolean {
        if (unicodeKeys.remove(keyCode)) return true
        val scan = keyScanCode(keyCode)
        if (scan != null) {
            input.enqueueKey(scan, false)
            return true
        }
        return super.onKeyUp(keyCode, event)
    }

    private fun keyScanCode(key: Int): Int? = when (key) {
        KeyEvent.KEYCODE_ESCAPE -> 0x01
        KeyEvent.KEYCODE_CAPS_LOCK -> 0x3A
        KeyEvent.KEYCODE_NUM_LOCK -> 0x45
        KeyEvent.KEYCODE_SCROLL_LOCK -> 0x46
        KeyEvent.KEYCODE_MENU -> 0xE05D
        KeyEvent.KEYCODE_DEL -> 0x0E
        KeyEvent.KEYCODE_FORWARD_DEL -> 0xE053
        KeyEvent.KEYCODE_TAB -> 0x0F
        KeyEvent.KEYCODE_ENTER -> 0x1C
        KeyEvent.KEYCODE_NUMPAD_ENTER -> 0xE01C
        KeyEvent.KEYCODE_CTRL_LEFT -> 0x1D
        KeyEvent.KEYCODE_CTRL_RIGHT -> 0xE01D
        KeyEvent.KEYCODE_SHIFT_LEFT -> 0x2A
        KeyEvent.KEYCODE_SHIFT_RIGHT -> 0x36
        KeyEvent.KEYCODE_ALT_LEFT -> 0x38
        KeyEvent.KEYCODE_ALT_RIGHT -> 0xE038
        KeyEvent.KEYCODE_META_LEFT -> 0xE05B
        KeyEvent.KEYCODE_META_RIGHT -> 0xE05C
        KeyEvent.KEYCODE_DPAD_UP -> 0xE048
        KeyEvent.KEYCODE_DPAD_DOWN -> 0xE050
        KeyEvent.KEYCODE_DPAD_LEFT -> 0xE04B
        KeyEvent.KEYCODE_DPAD_RIGHT -> 0xE04D
        KeyEvent.KEYCODE_MOVE_HOME -> 0xE047
        KeyEvent.KEYCODE_MOVE_END -> 0xE04F
        KeyEvent.KEYCODE_PAGE_UP -> 0xE049
        KeyEvent.KEYCODE_PAGE_DOWN -> 0xE051
        KeyEvent.KEYCODE_INSERT -> 0xE052
        KeyEvent.KEYCODE_F1 -> 0x3B
        KeyEvent.KEYCODE_F2 -> 0x3C
        KeyEvent.KEYCODE_F3 -> 0x3D
        KeyEvent.KEYCODE_F4 -> 0x3E
        KeyEvent.KEYCODE_F5 -> 0x3F
        KeyEvent.KEYCODE_F6 -> 0x40
        KeyEvent.KEYCODE_F7 -> 0x41
        KeyEvent.KEYCODE_F8 -> 0x42
        KeyEvent.KEYCODE_F9 -> 0x43
        KeyEvent.KEYCODE_F10 -> 0x44
        KeyEvent.KEYCODE_F11 -> 0x57
        KeyEvent.KEYCODE_F12 -> 0x58
        else -> LETTER_SCAN_CODES[key]
    }

    companion object {
        private val LETTER_SCAN_CODES = mapOf(
            KeyEvent.KEYCODE_A to 0x1E, KeyEvent.KEYCODE_B to 0x30, KeyEvent.KEYCODE_C to 0x2E,
            KeyEvent.KEYCODE_D to 0x20, KeyEvent.KEYCODE_E to 0x12, KeyEvent.KEYCODE_F to 0x21,
            KeyEvent.KEYCODE_G to 0x22, KeyEvent.KEYCODE_H to 0x23, KeyEvent.KEYCODE_I to 0x17,
            KeyEvent.KEYCODE_J to 0x24, KeyEvent.KEYCODE_K to 0x25, KeyEvent.KEYCODE_L to 0x26,
            KeyEvent.KEYCODE_M to 0x32, KeyEvent.KEYCODE_N to 0x31, KeyEvent.KEYCODE_O to 0x18,
            KeyEvent.KEYCODE_P to 0x19, KeyEvent.KEYCODE_Q to 0x10, KeyEvent.KEYCODE_R to 0x13,
            KeyEvent.KEYCODE_S to 0x1F, KeyEvent.KEYCODE_T to 0x14, KeyEvent.KEYCODE_U to 0x16,
            KeyEvent.KEYCODE_V to 0x2F, KeyEvent.KEYCODE_W to 0x11, KeyEvent.KEYCODE_X to 0x2D,
            KeyEvent.KEYCODE_Y to 0x15, KeyEvent.KEYCODE_Z to 0x2C,
            KeyEvent.KEYCODE_1 to 0x02, KeyEvent.KEYCODE_2 to 0x03, KeyEvent.KEYCODE_3 to 0x04,
            KeyEvent.KEYCODE_4 to 0x05, KeyEvent.KEYCODE_5 to 0x06, KeyEvent.KEYCODE_6 to 0x07,
            KeyEvent.KEYCODE_7 to 0x08, KeyEvent.KEYCODE_8 to 0x09, KeyEvent.KEYCODE_9 to 0x0A,
            KeyEvent.KEYCODE_0 to 0x0B, KeyEvent.KEYCODE_SPACE to 0x39,
            KeyEvent.KEYCODE_MINUS to 0x0C, KeyEvent.KEYCODE_EQUALS to 0x0D,
            KeyEvent.KEYCODE_LEFT_BRACKET to 0x1A, KeyEvent.KEYCODE_RIGHT_BRACKET to 0x1B,
            KeyEvent.KEYCODE_BACKSLASH to 0x2B, KeyEvent.KEYCODE_SEMICOLON to 0x27,
            KeyEvent.KEYCODE_APOSTROPHE to 0x28, KeyEvent.KEYCODE_GRAVE to 0x29,
            KeyEvent.KEYCODE_COMMA to 0x33, KeyEvent.KEYCODE_PERIOD to 0x34,
            KeyEvent.KEYCODE_SLASH to 0x35
        )
    }
}
