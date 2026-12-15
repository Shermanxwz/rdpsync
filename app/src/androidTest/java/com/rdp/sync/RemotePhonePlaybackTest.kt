// SPDX-License-Identifier: MIT
package com.rdp.sync

import android.graphics.Bitmap
import android.graphics.Color
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.os.SystemClock
import android.util.Log
import android.view.MotionEvent
import android.view.PixelCopy
import android.view.SurfaceView
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.ime
import androidx.compose.foundation.layout.size
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInRoot
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.rdp.sync.scrcpy.player.ScrcpyVideoDecoder
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecIds
import com.rdp.sync.scrcpy.protocol.ScrcpyControlDispatcher
import com.rdp.sync.scrcpy.protocol.ScrcpyControlWriter
import com.rdp.sync.scrcpy.protocol.ScrcpyPacket
import com.rdp.sync.scrcpy.protocol.ScrcpyPacketReader
import com.rdp.sync.ui.MainActivity
import com.rdp.sync.ui.scrcpy.ScrcpyDirectImeView
import com.rdp.sync.ui.scrcpy.ScrcpySessionFrame
import java.io.DataInputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import kotlin.concurrent.thread
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/** Only selected on the disposable GitHub-hosted emulator with a loopback ADB forward. */
@RunWith(AndroidJUnit4::class)
class RemotePhonePlaybackTest {
    @get:Rule val compose = createAndroidComposeRule<MainActivity>()
    private val instrumentation = InstrumentationRegistry.getInstrumentation()

    private fun shell(command: String): String =
        ParcelFileDescriptor.AutoCloseInputStream(instrumentation.uiAutomation.executeShellCommand(command))
            .bufferedReader().use { it.readText().trim() }

    private fun requireFixture() {
        check(InstrumentationRegistry.getArguments().getString("disposableRemotePhone") == "true")
        check(shell("getprop ro.kernel.qemu") == "1")
    }

    @Test fun keyboardKeepsVideoSizeAndPansOnlyCoveredTarget() {
        requireFixture()
        val old = shell("settings get secure show_ime_with_hard_keyboard")
        val sizes = CopyOnWriteArrayList<Pair<Int, Int>>()
        val typing = mutableStateOf(false)
        val focus = mutableStateOf(.08f)
        val top = AtomicInteger(Int.MIN_VALUE)
        val surfaceHeight = AtomicInteger()
        val inset = AtomicInteger()
        lateinit var editor: ScrcpyDirectImeView
        try {
            shell("settings put secure show_ime_with_hard_keyboard 1")
            compose.runOnUiThread {
                compose.activity.setContent {
                    inset.set(WindowInsets.ime.getBottom(LocalDensity.current))
                    ScrcpySessionFrame(typing.value, focus.value,
                        onViewport = { w, h -> sizes.add(w to h) }, dock = {}) { pan ->
                        Box(Modifier.fillMaxSize().then(pan).onGloballyPositioned {
                            top.set(it.positionInRoot().y.toInt())
                            surfaceHeight.set(it.size.height)
                        })
                        AndroidView(
                            factory = { ctx -> ScrcpyDirectImeView(ctx).also { editor = it } },
                            modifier = Modifier.size(1.dp),
                        )
                    }
                }
            }
            compose.waitUntil(10_000) { sizes.isNotEmpty() && surfaceHeight.get() > 0 }
            compose.waitForIdle()
            val originalTop = top.get()
            val originalHeight = surfaceHeight.get()
            val initialCount = sizes.size
            repeat(3) {
                compose.runOnUiThread {
                    focus.value = .08f
                    typing.value = true
                    editor.showSoftKeyboard()
                }
                compose.waitUntil(10_000) { inset.get() > 120 }
                SystemClock.sleep(400)
                assertEquals("Visible target moved", originalTop, top.get())
                assertEquals(originalHeight, surfaceHeight.get())
                compose.runOnUiThread { focus.value = .96f }
                compose.waitUntil(5_000) { top.get() < originalTop - 10 }
                assertEquals(originalHeight, surfaceHeight.get())
                compose.runOnUiThread {
                    editor.hideSoftKeyboard()
                    typing.value = false
                }
                compose.waitUntil(5_000) { inset.get() == 0 && top.get() == originalTop }
            }
            assertEquals("IME caused remote viewport changes: $sizes", initialCount, sizes.size)
            Log.i("RemotePhoneProof", "IME cycles=3 unchanged viewport=$sizes covered target panned")
        } finally {
            if (old == "null") shell("settings delete secure show_ime_with_hard_keyboard")
            else if (old in listOf("0", "1")) shell("settings put secure show_ime_with_hard_keyboard $old")
        }
    }

    private fun connectSocket() = Socket().apply {
        soTimeout = 10_000
        tcpNoDelay = true
        connect(InetSocketAddress("127.0.0.1", 27184), 2_000)
    }

    private fun waitForVideo(): Socket {
        repeat(60) {
            val candidate = connectSocket()
            try {
                candidate.soTimeout = 1_500
                if (candidate.getInputStream().read() == 0) return candidate.apply { soTimeout = 0 }
            } catch (_: java.io.IOException) { }
            candidate.close()
            SystemClock.sleep(120)
        }
        error("Server did not open its video socket")
    }

    private fun centerColor(view: SurfaceView): Int {
        val bitmap = Bitmap.createBitmap(48, 48, Bitmap.Config.ARGB_8888)
        val ready = CountDownLatch(1)
        var result = PixelCopy.ERROR_UNKNOWN
        try {
            PixelCopy.request(view, bitmap, {
                result = it
                ready.countDown()
            }, Handler(Looper.getMainLooper()))
            check(ready.await(3, TimeUnit.SECONDS))
            return if (result == PixelCopy.SUCCESS) bitmap.getPixel(24, 24) else Color.BLACK
        } finally {
            bitmap.recycle()
        }
    }

    @Test fun realH264DragTapRefreshAndRotate() {
        requireFixture()
        lateinit var view: SurfaceView
        compose.runOnUiThread {
            compose.activity.setContent {
                AndroidView(factory = { ctx -> SurfaceView(ctx).also { view = it } }, modifier = Modifier.fillMaxSize())
            }
        }
        compose.waitForIdle()
        compose.waitUntil(5_000) { view.holder.surface.isValid && view.width > 0 }
        val command = "env CLASSPATH=/data/local/tmp/rdpsync-ci.jar app_process / com.genymobile.scrcpy.Server 5.1 " +
            "scid=06416400 log_level=info tunnel_forward=true cleanup=false send_dummy_byte=true " +
            "send_device_meta=true send_frame_meta=true video=true video_codec=h264 video_bit_rate=2000000 " +
            "max_fps=30 new_display=480x960/200 flex_display=true display_ime_policy=local " +
            "audio=false control=true clipboard_autosync=false stay_awake=false power_off_on_close=false"
        val server = instrumentation.uiAutomation.executeShellCommand(command)
        val display = AtomicInteger(-1)
        val outputs = AtomicInteger()
        val errors = AtomicReference<Throwable?>(null)
        val sessions = CopyOnWriteArrayList<Pair<Int, Int>>()
        val logs = thread(isDaemon = true, name = "fixture-server") {
            ParcelFileDescriptor.AutoCloseInputStream(server).bufferedReader().useLines { lines ->
                lines.forEach { line ->
                    Log.i("RemotePhoneProof", line)
                    Regex("New display:.*id=([0-9]+)").find(line)?.let { display.set(it.groupValues[1].toInt()) }
                }
            }
        }
        val decoder = ScrcpyVideoDecoder(ScrcpyCodecIds.H264,
            onFrameRendered = { outputs.incrementAndGet() },
            onReferencesLost = { errors.compareAndSet(null, AssertionError("Lost H.264 references")) })
        decoder.attachSurface(view.holder.surface)
        try {
            waitForVideo().use { video ->
                connectSocket().use { control ->
                    video.soTimeout = 15_000
                    val input = DataInputStream(video.getInputStream())
                    input.readFully(ByteArray(64))
                    assertEquals(ScrcpyCodecIds.H264, input.readInt())
                    video.soTimeout = 0
                    val reader = ScrcpyPacketReader(input)
                    val consumer = thread(isDaemon = true, name = "fixture-reader") {
                        try {
                            while (!video.isClosed) {
                                val packet = reader.readNext() ?: break
                                if (packet is ScrcpyPacket.Session) sessions.add(packet.width to packet.height)
                                decoder.onPacket(packet)
                            }
                        } catch (ex: Exception) {
                            if (!video.isClosed) errors.compareAndSet(null, ex)
                        }
                    }
                    val dispatcher = ScrcpyControlDispatcher(ScrcpyControlWriter(control.getOutputStream()),
                        onError = { errors.compareAndSet(null, it) })
                    try {
                        compose.waitUntil(15_000) { display.get() > 0 && sessions.isNotEmpty() }
                        val pkg = instrumentation.context.packageName
                        val start = shell("am start -W --display " + display.get() + " -n $pkg/com.rdp.sync.RemoteTouchTarget")
                        Log.i("RemotePhoneProof", "target $start")
                        fun expectColor(expected: Int) {
                            val end = SystemClock.elapsedRealtime() + 8_000L
                            var color = Color.BLACK
                            while (SystemClock.elapsedRealtime() < end) {
                                errors.get()?.let { throw it }
                                if (outputs.get() > 0) color = centerColor(view)
                                if (Color.red(color) / 160 == Color.red(expected) / 160 &&
                                    Color.green(color) / 160 == Color.green(expected) / 160 &&
                                    Color.blue(color) / 160 == Color.blue(expected) / 160) return
                                SystemClock.sleep(60)
                            }
                            fail("Expected $expected, saw $color, sessions=$sessions, outputs=" + outputs.get())
                        }
                        fun gesture(up: Boolean, tap: Boolean = false) {
                            val (w, h) = sessions.last()
                            val y0 = if (up) h * 3 / 4 else h / 4
                            val y1 = h - y0
                            fun touch(action: Int, y: Int) {
                                dispatcher.enqueueTouch(action, 0, w / 2, y, w, h,
                                    if (action == MotionEvent.ACTION_UP) 0f else 1f)
                            }
                            touch(MotionEvent.ACTION_DOWN, y0)
                            if (!tap) repeat(24) {
                                touch(MotionEvent.ACTION_MOVE, y0 + (y1 - y0) * (it + 1) / 24)
                                SystemClock.sleep(12)
                            }
                            touch(MotionEvent.ACTION_UP, if (tap) y0 else y1)
                            expectColor(if (tap) Color.RED else if (up) Color.GREEN else Color.BLUE)
                        }
                        expectColor(Color.RED)
                        repeat(8) { gesture(it % 2 == 0) }
                        gesture(true, tap = true)
                        val beforeRefresh = sessions.size
                        dispatcher.enqueueResetVideo()
                        compose.waitUntil(10_000) { sessions.size > beforeRefresh }
                        gesture(true)
                        dispatcher.enqueueResizeDisplay(960, 480)
                        compose.waitUntil(10_000) { sessions.last() == (960 to 480) }
                        expectColor(Color.RED)
                        repeat(4) { gesture(it % 2 == 0) }
                        gesture(false, tap = true)
                        assertTrue(outputs.get() >= 16)
                        assertNull(errors.get())
                        Log.i("RemotePhoneProof", "13 drags, 2 taps, refresh, rotation: $sessions outputs=" + outputs.get())
                    } finally {
                        dispatcher.close()
                        video.close()
                        consumer.join(2_000)
                    }
                }
            }
        } finally {
            decoder.close()
            logs.join(2_000)
            server.close()
        }
    }
}
