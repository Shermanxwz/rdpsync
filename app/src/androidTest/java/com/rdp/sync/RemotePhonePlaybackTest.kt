// SPDX-License-Identifier: MIT
package com.rdp.sync

import android.graphics.Bitmap
import android.graphics.Color
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.os.SystemClock
import android.util.Log
import android.view.InputDevice
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.PixelCopy
import android.view.SurfaceHolder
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
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performTextReplacement
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.rdp.sync.network.scrcpy.LocalScrcpyCredentialStore
import com.rdp.sync.network.scrcpy.LocalScrcpyProfiles
import com.rdp.sync.network.scrcpy.ScrcpyProfile
import com.rdp.sync.network.scrcpy.ScrcpyQualityPreset
import com.rdp.sync.network.ssh.LocalSshHostPins
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshEndpoint
import com.rdp.sync.scrcpy.player.ScrcpyVideoDecoder
import com.rdp.sync.scrcpy.protocol.ScrcpyCodecIds
import com.rdp.sync.scrcpy.protocol.ScrcpyControlDispatcher
import com.rdp.sync.scrcpy.protocol.ScrcpyControlWriter
import com.rdp.sync.scrcpy.protocol.ScrcpyPacket
import com.rdp.sync.scrcpy.protocol.ScrcpyPacketReader
import com.rdp.sync.ui.MainActivity
import com.rdp.sync.ui.scrcpy.ScrcpyDetailRoute
import com.rdp.sync.ui.scrcpy.ScrcpyEditRoute
import com.rdp.sync.ui.scrcpy.ScrcpyDetailScreen
import com.rdp.sync.scrcpy.player.ScrcpyEditorFocus
import com.rdp.sync.ui.scrcpy.ScrcpyDirectImeView
import com.rdp.sync.ui.scrcpy.ScrcpySessionRoute
import com.rdp.sync.ui.theme.RdpSyncTheme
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

    @Test fun missingDeviceKeepsDetailsEditorAndSessionNavigable() {
        requireFixture()
        val context = instrumentation.targetContext
        val missing = java.util.UUID.randomUUID().toString()
        val page = mutableStateOf(0)
        val back = { page.value += 1 }
        val unexpected: () -> Unit = { error("Missing device must not start a session or save a new device") }
        compose.runOnUiThread {
            compose.activity.setContent {
                RdpSyncTheme {
                    when (page.value) {
                        0 -> ScrcpyDetailRoute(missing, onBack = back, onEdit = unexpected, onConnect = unexpected)
                        1 -> ScrcpyEditRoute(missing, onBack = back, onSaved = unexpected, onDeleted = unexpected)
                        2 -> ScrcpySessionRoute(missing, onExit = back)
                        else -> Unit
                    }
                }
            }
        }
        val message = context.getString(R.string.scrcpy_profile_missing)
        repeat(3) { index ->
            compose.waitUntil(5_000) { compose.onAllNodesWithText(message).fetchSemanticsNodes().size == 1 }
            compose.onNodeWithText(context.getString(R.string.back)).performClick()
            compose.runOnIdle { assertEquals(index + 1, page.value) }
        }
        assertEquals(null, LocalScrcpyProfiles(context).getById(missing))
    }

    @Test fun customQualityStaysOnDetailsAndKeepsExactRates() {
        requireFixture()
        val context = instrumentation.targetContext
        val initial = ScrcpyProfile(name = "Test phone", qualityPreset = ScrcpyQualityPreset.CUSTOM,
            maxFps = 30, videoBitRate = 2_500_001)
        val profile = mutableStateOf(initial)
        compose.runOnUiThread {
            compose.activity.setContent {
                RdpSyncTheme {
                    ScrcpyDetailScreen(profile.value, onBack = {}, onEdit = { error("Unexpected navigation") },
                        onConnect = {}, onUpdateProfile = { profile.value = it })
                }
            }
        }
        fun tapChoice(label: Int) {
            compose.onNodeWithText(context.getString(label)).performScrollTo().performClick()
            compose.waitForIdle()
        }
        tapChoice(R.string.scrcpy_label_quality)
        tapChoice(R.string.scrcpy_quality_manual)
        compose.onNodeWithText("2.500001").performScrollTo().performTextReplacement("1.75")
        compose.onNodeWithText(context.getString(R.string.cancel)).performClick()
        compose.runOnIdle { assertEquals(initial, profile.value) }
        tapChoice(R.string.scrcpy_quality_manual)
        compose.onNodeWithText("2.500001").performScrollTo().performTextReplacement("2,5")
        compose.onNodeWithText(context.getString(R.string.save)).performClick()
        compose.runOnIdle { assertEquals(initial.copy(videoBitRate = 2_500_000), profile.value) }
        compose.onNodeWithText(context.getString(R.string.scrcpy_connect_phone)).assertExists()
    }

    @android.annotation.TargetApi(31)
    private fun runImeScript(script: String): String {
        val pipes = instrumentation.uiAutomation.executeShellCommandRw("sh")
        ParcelFileDescriptor.AutoCloseOutputStream(pipes[1]).use { it.write((script + "\n").toByteArray()) }
        return ParcelFileDescriptor.AutoCloseInputStream(pipes[0]).bufferedReader().use { it.readText() }
    }

    @android.annotation.TargetApi(31)
    private fun verifyKeyboardLease(field: android.widget.EditText, control: java.io.OutputStream) {
        fun takeOver(enabled: Boolean) {
            control.write(ScrcpyControlWriter.encodeKeyboardPolicy(enabled))
            control.flush()
        }
        fun tapEditor() {
            val xy = IntArray(2)
            compose.runOnUiThread { field.getLocationOnScreen(xy) }
            val metrics = field.resources.displayMetrics
            for (action in listOf(MotionEvent.ACTION_DOWN, MotionEvent.ACTION_UP)) {
                control.write(ScrcpyControlWriter.encodeTouchEvent(
                    action, 0L, xy[0] + field.width / 2, xy[1] + field.height / 2,
                    metrics.widthPixels, metrics.heightPixels, if (action == MotionEvent.ACTION_DOWN) 1f else 0f,
                ))
                control.flush()
                SystemClock.sleep(45)
            }
        }
        fun script(name: String) = instrumentation.targetContext.assets.open("phone-input/$name.sh")
            .bufferedReader().use { it.readText() }
        fun attached() = android.view.InputDevice.getDeviceIds().any { id ->
            val device = android.view.InputDevice.getDevice(id)
            device?.name?.startsWith("RdpSync-Keyboard-") == true &&
                device.keyboardType == android.view.InputDevice.KEYBOARD_TYPE_ALPHABETIC
        }
        val keyboard = "secure show_ime_with_hard_keyboard"
        val before = shell("settings get $keyboard")
        assertEquals("1", before)
        try {
            val command = "exec sh -c '" + script("lease").replace("'", "'\\''") + "'\n"
            for (clean in listOf(true, false)) {
                takeOver(true)
                val pipes = instrumentation.uiAutomation.executeShellCommandRw("sh")
                ParcelFileDescriptor.AutoCloseInputStream(pipes[0]).use { input ->
                    fun reply(): Int {
                        val poll = android.system.StructPollfd().apply {
                            fd = input.fd
                            events = android.system.OsConstants.POLLIN.toShort()
                        }
                        check(android.system.Os.poll(arrayOf(poll), 8_000) > 0) {
                            "Keyboard helper stopped responding (attached=" + attached() + ")"
                        }
                        return input.read()
                    }
                    ParcelFileDescriptor.AutoCloseOutputStream(pipes[1]).use { output ->
                        output.write(command.toByteArray())
                        assertEquals("Lease start", 'R'.code, reply())
                        assertEquals("0", shell("settings get $keyboard"))
                        compose.waitUntil(3_000) { attached() }
                        output.write("verify\n".toByteArray())
                        assertEquals("InputReader confirmation", 'R'.code, reply())
                        val config = shell("am get-config").substringBefore('\n')
                        Log.i("RemotePhoneProof", "Keyboard config " + config.substringAfter("finger-").take(42))
                        val previous = ScrcpyEditorFocus.sample(runImeScript(ScrcpyEditorFocus.QUERY), 3_000)
                        tapEditor()
                        SystemClock.sleep(650)
                        val sample = ScrcpyEditorFocus.sample(runImeScript(ScrcpyEditorFocus.QUERY), 3_000)
                        val visible = ViewCompat.getRootWindowInsets(field)?.isVisible(WindowInsetsCompat.Type.ime())
                        val bottom = ViewCompat.getRootWindowInsets(field)?.getInsets(WindowInsetsCompat.Type.ime())?.bottom
                        Log.i("RemotePhoneProof", "Editor transition $previous -> $sample, visible=$visible, imeBottom=$bottom")
                        assertTrue("Remote IME appeared under takeover ($sample, visible=$visible, bottom=$bottom)",
                            sample.inputViewVisible != true && visible == false && bottom == 0)
                        assertEquals("Numeric editor lost during takeover", field.inputType, sample.inputType)
                        assertTrue(sample.canTakeOver(true))
                        assertTrue("Cannot open local keyboard for tapped field",
                            sample.shouldOpen(previous, previous.requestId, true))
                        Log.i("RemotePhoneProof", "InputReader verified and remote soft keyboard hidden, stop=$clean")
                        output.write("keep\n".toByteArray())
                        assertEquals("Heartbeat", 'R'.code, reply())
                        if (clean) {
                            takeOver(false)
                            output.write("stop\n".toByteArray())
                        }
                    }
                    assertEquals("Lease release", 'D'.code, reply())
                }
                assertEquals(before, shell("settings get $keyboard"))
                compose.waitUntil(3_000) { !attached() }
                if (clean) {
                    tapEditor()
                    compose.waitUntil(5_000) {
                        ViewCompat.getRootWindowInsets(field)?.isVisible(WindowInsetsCompat.Type.ime()) == true
                    }
                    Log.i("RemotePhoneProof", "Remote keyboard available after explicit handoff")
                }
            }
            shell("settings put secure show_ime_with_hard_keyboard 0")
            assertEquals("OK", runImeScript(script("show")).trim())
            assertEquals("0", shell("settings get secure show_ime_with_hard_keyboard"))
            Log.i("RemotePhoneProof", "Remote keyboard request and lease release on stop and EOF verified")
        } finally {
            if (before == "null") shell("settings delete $keyboard") else shell("settings put $keyboard $before")
        }
    }

    @android.annotation.TargetApi(31)
    private fun verifyRemoteEditor(): android.widget.EditText {
        // Use a stock target EditText, independent of the controller's IME bridge.
        lateinit var field: android.widget.EditText
        compose.runOnUiThread {
            field = android.widget.EditText(compose.activity).apply {
                inputType = android.text.InputType.TYPE_CLASS_NUMBER or android.text.InputType.TYPE_NUMBER_FLAG_DECIMAL
            }
            compose.activity.setContentView(field)
        }
        compose.waitUntil(5_000) { field.hasWindowFocus() && field.width > 0 }
        val location = IntArray(2)
        compose.runOnUiThread { field.getLocationOnScreen(location) }
        shell("input -d 0 tap " + (location[0] + field.width / 2) + " " + (location[1] + field.height / 2))
        compose.waitUntil(8_000) {
            ViewCompat.getRootWindowInsets(field)?.isVisible(WindowInsetsCompat.Type.ime()) == true
        }
        val fields = runImeScript(ScrcpyEditorFocus.QUERY)
        val result = ScrcpyEditorFocus.sample(fields, 5_000L)
        assertTrue("Native keyboard request missing: $result " + fields.take(165) + fields.takeLast(570),
            result.shouldOpen(null, null, false) && result.inputType == field.inputType)
        Log.i("RemotePhoneProof", "Stock EditText tap recognized, numeric IME requested")
        compose.runOnUiThread {
            field.context.getSystemService(android.view.inputmethod.InputMethodManager::class.java)
                ?.hideSoftInputFromWindow(field.windowToken, 0)
        }
        return field
    }

    @Test fun keyboardKeepsVideoSizeAndPansOnlyCoveredTarget() {
        requireFixture()
        val old = shell("settings get secure show_ime_with_hard_keyboard")
        val sizes = CopyOnWriteArrayList<Pair<Int, Int>>()
        val typing = mutableStateOf(false)
        val focus = mutableStateOf<Float?>(null)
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
            val commits = mutableListOf<String>()
            compose.runOnUiThread {
                editor.useEditorType(android.text.InputType.TYPE_CLASS_NUMBER or android.text.InputType.TYPE_NUMBER_FLAG_DECIMAL)
                assertFalse(editor.onCheckIsTextEditor())
                assertNull(editor.onCreateInputConnection(android.view.inputmethod.EditorInfo()))
                editor.onCommitText = { commits.add(it) }
                editor.showSoftKeyboard()
                val numeric = android.view.inputmethod.EditorInfo()
                val replaced = requireNotNull(editor.onCreateInputConnection(numeric))
                assertEquals(android.text.InputType.TYPE_CLASS_NUMBER or android.text.InputType.TYPE_NUMBER_FLAG_DECIMAL, numeric.inputType)
                editor.useEditorType(null)
                assertFalse(replaced.commitText("stale", 1))
                val ic = requireNotNull(editor.onCreateInputConnection(android.view.inputmethod.EditorInfo()))
                assertTrue(ic.setComposingText("ni🙂", 1))
                assertTrue(ic.deleteSurroundingTextInCodePoints(1, 0))
                assertTrue(commits.isEmpty())
                assertTrue(ic.commitText("你好🙂", 1))
                assertTrue(ic.finishComposingText())
                assertTrue(ic.setComposingText("pending", 1))
                editor.hideSoftKeyboard()
                assertFalse(ic.finishComposingText())
                assertFalse(ic.commitText("stale", 1))
                assertFalse(editor.onCheckIsTextEditor())
                assertEquals(listOf("你好🙂"), commits)
            }
            compose.waitForIdle()
            val originalTop = top.get()
            val originalHeight = surfaceHeight.get()
            val initialCount = sizes.size
            repeat(3) {
                compose.runOnUiThread {
                    focus.value = null // Toolbar keyboard without any confirmed remote editor
                    typing.value = true
                    editor.showSoftKeyboard()
                }
                compose.waitUntil(10_000) { inset.get() > 120 }
                SystemClock.sleep(400)
                assertEquals("Manual keyboard moved the screen", originalTop, top.get())
                assertEquals(originalHeight, surfaceHeight.get())
                compose.runOnUiThread { focus.value = .08f }
                compose.waitForIdle()
                assertEquals("Visible target moved", originalTop, top.get())
                assertEquals(originalHeight, surfaceHeight.get())
                compose.runOnUiThread { focus.value = .96f }
                compose.waitUntil(5_000) { top.get() < originalTop - 10 }
                assertEquals(originalHeight, surfaceHeight.get())
                compose.runOnUiThread { focus.value = .08f }
                compose.waitUntil(5_000) { top.get() == originalTop }
                assertTrue("Keyboard closed during field change", inset.get() > 120)
                compose.runOnUiThread {
                    editor.hideSoftKeyboard()
                    typing.value = false
                }
                compose.waitUntil(5_000) { inset.get() == 0 && top.get() == originalTop }
            }
            assertEquals("IME caused remote viewport changes: $sizes", initialCount, sizes.size)
            Log.i("RemotePhoneProof", "IME cycles=3 unchanged viewport=$sizes covered target panned")
            if (android.os.Build.VERSION.SDK_INT >= 31) {
                val field = verifyRemoteEditor()
                val (server, logs) = startServer(AtomicInteger(), controlOnly = true)
                try {
                    waitForVideo().use { control -> verifyKeyboardLease(field, control.getOutputStream()) }
                } finally {
                    logs.join(2_000)
                    server.close()
                }
            }
        } finally {
            if (old == "null") shell("settings delete secure show_ime_with_hard_keyboard")
            else if (old in listOf("0", "1")) shell("settings put secure show_ime_with_hard_keyboard $old")
        }
    }

    private fun connectSocket() = Socket().apply {
        soTimeout = 10_000
        tcpNoDelay = true
        connect(InetSocketAddress(FIXTURE_HOST_LOOPBACK, fixturePort("phoneServerPort")), 2_000)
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

    private fun checkColor(view: SurfaceView, expected: Int, verify: () -> Unit) {
        val end = SystemClock.elapsedRealtime() + 8_000L
        var color = Color.BLACK
        while (SystemClock.elapsedRealtime() < end) {
            verify()
            color = centerColor(view)
            if (Color.red(color) / 160 == Color.red(expected) / 160 &&
                Color.green(color) / 160 == Color.green(expected) / 160 &&
                Color.blue(color) / 160 == Color.blue(expected) / 160) return
            SystemClock.sleep(60)
        }
        fail("Expected $expected, saw $color")
    }

    private fun startServer(display: AtomicInteger, tuning: MutableList<String>? = null,
                            controlOnly: Boolean = false): Pair<ParcelFileDescriptor, Thread> {
        val prefix = "env CLASSPATH=/data/local/tmp/rdpsync-ci.jar app_process / com.genymobile.scrcpy.Server 5.1 " +
            "scid=06416400 tunnel_forward=true cleanup=false send_dummy_byte=true "
        val command = if (controlOnly) prefix + "log_level=debug send_device_meta=false video=false " +
            "audio=false control=true clipboard_autosync=false power_on=false" else prefix + "log_level=info " +
            "send_device_meta=true send_frame_meta=true video=true video_codec=h264 video_bit_rate=2000000 " +
            "max_fps=30 new_display=480x960/200 flex_display=true display_ime_policy=local " +
            "audio=false control=true clipboard_autosync=false stay_awake=false power_off_on_close=false"
        val server = instrumentation.uiAutomation.executeShellCommand(command)
        val logs = thread(isDaemon = true, name = "fixture-server") {
            ParcelFileDescriptor.AutoCloseInputStream(server).bufferedReader().useLines { lines ->
                lines.forEach { line ->
                    Log.i("RemotePhoneProof", line)
                    if ("RdpSync " in line) tuning?.add(line)
                    Regex("New display:.*id=([0-9]+)").find(line)?.let { display.set(it.groupValues[1].toInt()) }
                }
            }
        }
        return server to logs
    }

    private fun findVideo(node: View): SurfaceView? {
        if (node is SurfaceView && node.width > 0 && node.holder.surface.isValid) return node
        if (node is ViewGroup) {
            for (i in 0 until node.childCount) findVideo(node.getChildAt(i))?.let { return it }
        }
        return null
    }

    private fun sendGesture(view: SurfaceView, from: Float, to: Float) {
        // dispatchTouchEvent and PixelCopy use real time. Keep the Compose test
        // clock running too, so state changes can be applied between gestures.
        compose.mainClock.advanceTimeByFrame()
        val activity = compose.activity
        val position = IntArray(2)
        var down = 0
        var up = 0
        instrumentation.runOnMainSync {
            view.setOnTouchListener { _, event ->
                when (event.actionMasked) {
                    MotionEvent.ACTION_DOWN -> down++
                    MotionEvent.ACTION_UP -> up++
                    MotionEvent.ACTION_CANCEL -> Log.i("RemotePhoneProof", "Surface gesture cancelled")
                }
                false // Observe delivery without consuming the production SurfaceView event.
            }
        }
        val started = SystemClock.uptimeMillis()
        fun send(action: Int, y: Float) = instrumentation.runOnMainSync {
            view.getLocationInWindow(position)
            val event = MotionEvent.obtain(started, SystemClock.uptimeMillis(), action,
                position[0] + view.width / 2f, position[1] + view.height * y, 0)
            try {
                event.source = InputDevice.SOURCE_TOUCHSCREEN
                check(activity.dispatchTouchEvent(event)) { "Gesture did not reach activity: $action" }
            } finally {
                event.recycle()
            }
        }
        send(MotionEvent.ACTION_DOWN, from)
        if (from != to) repeat(18) {
            SystemClock.sleep(16)
            send(MotionEvent.ACTION_MOVE, from + (to - from) * (it + 1) / 18)
        }
        SystemClock.sleep(32)
        send(MotionEvent.ACTION_UP, to)
        assertEquals("No surface DOWN from=$from to=$to pos=" + position.toList() +
            " dimensions=" + view.width + "x" + view.height, 1, down)
        assertEquals("No surface UP from=$from to=$to", 1, up)
        instrumentation.runOnMainSync { view.setOnTouchListener(null) }
    }

    private fun exerciseTunnel(profile: ScrcpyProfile, peer: HostedPhonePeer, display: AtomicInteger) {
        val context = instrumentation.targetContext
        val active = mutableStateOf(false)
        val activity = compose.activity
        compose.runOnUiThread {
            activity.setContent {
                RdpSyncTheme {
                    if (active.value) ScrcpySessionRoute(profile.id, onExit = { active.value = false })
                    else ScrcpyDetailRoute(profile.id, onBack = {}, onEdit = {}, onConnect = { active.value = true })
                }
            }
        }
        val connect = context.getString(R.string.scrcpy_connect_phone)
        compose.waitUntil(10_000) { compose.onAllNodesWithText(connect).fetchSemanticsNodes().isNotEmpty() }
        compose.onNodeWithText(connect).performClick()
        var surface: SurfaceView? = null
        compose.waitUntil(20_000) {
            peer.assertHealthy()
            instrumentation.runOnMainSync { surface = findVideo(activity.window.decorView) }
            display.get() > 0 && surface != null
        }
        val view = checkNotNull(surface)
        val pkg = instrumentation.context.packageName
        shell("am start -W --display " + display.get() + " -n $pkg/com.rdp.sync.RemoteTouchTarget")
        fun expect(rgb: Int) {
            try {
                checkColor(view, rgb, peer::assertHealthy)
            } catch (mismatch: AssertionError) {
                // This is diagnostics only. The original mismatch always fails the test.
                if (!peer.pause) runCatching {
                    peer.diagnosticRefresh()
                    SystemClock.sleep(1_000L)
                    Log.i("RemotePhoneProof", "After forced video refresh: " + Integer.toHexString(centerColor(view)))
                }
                throw mismatch
            } finally {
                Log.i("RemotePhoneProof", "client expecting " + Integer.toHexString(rgb) +
                    ", completed gestures=" + peer.gestures + ", video reads=" + peer.videoReads)
            }
        }
        expect(Color.RED)
        // A Surface can already contain the correct pixels behind the connection
        // card. Wait for Compose to commit the real video aspect and retire that
        // card before touching the exact center of the device.
        val cancel = context.getString(R.string.scrcpy_cancel)
        compose.waitUntil(10_000) {
            peer.assertHealthy()
            val uncovered = compose.onAllNodesWithText(cancel).fetchSemanticsNodes().isEmpty()
            var sized = false
            instrumentation.runOnMainSync {
                sized = view.isShown && view.height > 0 && kotlin.math.abs(view.width * 2 - view.height) <= 2
            }
            uncovered && sized
        }
        compose.waitForIdle()
        Log.i("RemotePhoneProof", "Connection overlay gone, viewport=" + view.width + "x" + view.height)
        sendGesture(view, .75f, .25f)
        expect(Color.GREEN)
        sendGesture(view, .25f, .75f)
        expect(Color.BLUE)
        // Withhold only video. A second gesture must still reach the peer while stale
        // pixels remain on screen. Resume the same stream without reconnecting.
        peer.pause = true
        sendGesture(view, .5f, .5f)
        assertTrue("Expected a held video frame", peer.videoPaused.await(5, TimeUnit.SECONDS))
        sendGesture(view, .75f, .25f)
        assertTrue("Touch blocked by video", peer.controlDuringPause.await(3, TimeUnit.SECONDS))
        expect(Color.BLUE)
        peer.pause = false
        peer.videoResume.countDown()
        expect(Color.GREEN)
        repeat(4) {
            sendGesture(view, .25f, .75f)
            expect(Color.BLUE)
            sendGesture(view, .75f, .25f)
            expect(Color.GREEN)
        }
        sendGesture(view, .5f, .5f)
        expect(Color.RED)
        peer.assertHealthy()
        assertEquals(13, peer.gestures)
        // Cross repeated 6 s adaptation windows, including the period when the
        // prior implementation used to recreate the remote display. Each gesture
        // changes the expected pixel, so an old decoded frame cannot pass.
        val start = SystemClock.elapsedRealtime()
        val rounds = 30
        val delays = ArrayList<Long>()
        fun verifyResponse(color: Int) {
            val releasedAt = SystemClock.elapsedRealtime()
            expect(color)
            delays.add(SystemClock.elapsedRealtime() - releasedAt)
        }
        repeat(rounds) { index ->
            peer.ackDelayMs = if (index % 3 == 1) 105L else 80L
            sendGesture(view, .75f, .25f)
            verifyResponse(Color.GREEN)
            sendGesture(view, .25f, .75f)
            verifyResponse(Color.BLUE)
            sendGesture(view, .5f, .5f)
            verifyResponse(Color.RED)
            peer.assertHealthy()
            assertEquals(13 + (index + 1) * 3, peer.gestures)
        }
        delays.sort()
        val p95 = delays[(delays.size * 95 + 99) / 100 - 1]
        Log.i("RemotePhoneProof", "SSH release to expected PixelCopy (ms): " +
            "count=" + delays.size + " median=" + delays[delays.size / 2] + " p95=$p95 max=" + delays.last())
        assertTrue("Frequent slow UI responses, p95=$p95 ms", p95 < 2_000L)
        Log.i("RemotePhoneProof", "SSH detail to live display: 71 drags, 32 taps, input during paused video, " +
            "recovered without reconnect. Touch packets=" + peer.touches +
            ", delayed ACK soak (ms)=" + (SystemClock.elapsedRealtime() - start))
        // Only taps may query. Drags and the full navigation sequence must not open the IME.
        assertTrue("Unexpected focus polling", peer.focusQueries <= 32)
        assertTrue(peer.keyboardAttached)
        assertEquals(0, peer.imePreference)
        liveKeyboard(view, peer)
    }

    // Drive the production dock during live video too. A layout-only test
    // would miss Surface destruction, a new server session, or a lost key-up.
    private fun liveKeyboard(view: SurfaceView, peer: HostedPhonePeer) {
        val ctx = instrumentation.targetContext
        val previousSetting = shell("settings get secure show_ime_with_hard_keyboard")
        val width = view.width
        val height = view.height
        val before = IntArray(2)
        val changed = AtomicInteger()
        val destroyed = AtomicInteger()
        val resetsBefore = peer.resets
        val listener = View.OnLayoutChangeListener { _, l, t, r, b, _, _, _, _ ->
            if (r - l != width || b - t != height) changed.incrementAndGet()
        }
        val callback = object : SurfaceHolder.Callback {
            override fun surfaceCreated(holder: SurfaceHolder) = Unit
            override fun surfaceChanged(holder: SurfaceHolder, format: Int, w: Int, h: Int) {
                if (w != width || h != height) changed.incrementAndGet()
            }
            override fun surfaceDestroyed(holder: SurfaceHolder) { destroyed.incrementAndGet() }
        }
        fun tapField() {
            val point = IntArray(2)
            instrumentation.runOnMainSync {
                view.getLocationOnScreen(point)
                point[0] += view.width / 2
                point[1] += view.height / 4
            }
            check(shell("input -d 0 tap " + point[0] + " " + point[1]).isEmpty())
        }
        fun tapDock(label: Int) {
            // The remote activity runs on another display of this same emulator.
            // A semantics-only click cannot return system window focus from that
            // display. Inject a real touch at the production control on display 0.
            val node = compose.onNodeWithContentDescription(ctx.getString(label)).fetchSemanticsNode()
            val center = node.boundsInWindow.center
            val origin = IntArray(2)
            instrumentation.runOnMainSync {
                check(view.display?.displayId == 0 && view.isShown)
                view.rootView.getLocationOnScreen(origin)
            }
            val x = origin[0] + center.x.toInt()
            val y = origin[1] + center.y.toInt()
            Log.i("RemotePhoneProof", "Dock tap ($x,$y) window focus=" + view.hasWindowFocus())
            val result = shell("input -d 0 tap $x $y")
            check(result.isEmpty()) { "Could not tap the primary display: $result" }
            compose.waitForIdle()
            instrumentation.runOnMainSync {
                val focus = view.rootView.findFocus()?.javaClass?.simpleName
                Log.i("RemotePhoneProof", "Dock touched. Focus=" + view.hasWindowFocus() + " editor=" + focus)
            }
        }
        fun waitForIme(show: Boolean) {
            var since = 0L
            compose.waitUntil(10_000) {
                peer.assertHealthy()
                var matches = false
                instrumentation.runOnMainSync {
                    matches = ViewCompat.getRootWindowInsets(view)?.isVisible(WindowInsetsCompat.Type.ime()) == show
                }
                val now = SystemClock.elapsedRealtime()
                if (!matches) since = 0L else if (since == 0L) since = now
                matches && now - since > 400
            }
            compose.waitForIdle()
            Log.i("RemotePhoneProof", "IME visible=$show window focus=" + view.hasWindowFocus())
            compose.runOnIdle {
                val at = IntArray(2)
                view.getLocationInWindow(at)
                assertTrue("Toolbar IME moved the video", before.contentEquals(at))
                assertTrue(view.isShown && view.holder.surface.isValid)
                assertEquals(width, view.width)
                assertEquals(height, view.height)
            }
        }
        try {
            shell("settings put secure show_ime_with_hard_keyboard 1")
            instrumentation.runOnMainSync {
                view.getLocationInWindow(before)
                view.addOnLayoutChangeListener(listener)
                view.holder.addCallback(callback)
            }
            waitForIme(false)
            repeat(3) { index ->
                if (index == 0) {
                    peer.showNumber++
                    peer.editorTapped = true
                    tapField()
                } else tapDock(R.string.scrcpy_hud_keyboard)
                waitForIme(true)
                tapDock(R.string.scrcpy_ime_enter)
                checkColor(view, if (index % 2 == 0) Color.MAGENTA else Color.CYAN, peer::assertHealthy)
                assertEquals((index + 1) * 2, peer.keyEvents)
                assertTrue(peer.keyboardAttached)
                assertEquals(0, peer.imePreference)
                if (index == 0) {
                    tapDock(R.string.scrcpy_ime_switch_remote)
                    compose.waitUntil(5_000) { !peer.keyboardAttached && peer.imePreference == 1 && peer.requestedRemote == 1 }
                } else {
                    tapDock(R.string.scrcpy_ime_hide)
                }
                waitForIme(false)
            }
            val queried = peer.focusQueries
            tapField()
            compose.waitUntil(5_000) { peer.focusQueries > queried }
            SystemClock.sleep(400)
            waitForIme(false) // The previous editor's show request must not replay.
            peer.servedOnHiddenDisplay = true
            tapField()
            waitForIme(true)
            tapDock(R.string.scrcpy_ime_hide)
            waitForIme(false)
            val servedQueries = peer.focusQueries
            tapField()
            compose.waitUntil(5_000) { peer.focusQueries > servedQueries }
            waitForIme(false)
            peer.servedOnHiddenDisplay = false
            Log.i("RemotePhoneProof", "Hidden virtual editor opened once without a visibility history")
            // Simulate an OEM keyboard ignoring the hardware preference.
            peer.remoteKeyboardVisible = true
            peer.showNumber++
            val queries = peer.focusQueries
            tapField()
            compose.waitUntil(5_000) { peer.focusQueries >= queries + 2 }
            waitForIme(false)
            // A new tap or navigation cancels any pending handoff retry.
            peer.editorTapped = false
            tapField()
            compose.waitUntil(5_000) { peer.focusQueries >= queries + 3 }
            peer.remoteKeyboardVisible = false
            waitForIme(false)
            assertEquals(listOf(0x71, 0x72, 0x71), peer.keyboardPolicies.toList())
            assertEquals("Only attach, manual handoff and reclaim", 3, peer.keyboardTransitions)
            assertEquals(0, changed.get())
            assertEquals(0, destroyed.get())
            assertEquals(resetsBefore, peer.resets)
            Log.i("RemotePhoneProof", "Live SSH IME: 3 opens, Enter round trips and closes, no resize, loss or reset")
        } finally {
            instrumentation.runOnMainSync {
                view.holder.removeCallback(callback)
                view.removeOnLayoutChangeListener(listener)
            }
            if (previousSetting == "null") shell("settings delete secure show_ime_with_hard_keyboard")
            else if (previousSetting in listOf("0", "1")) shell("settings put secure show_ime_with_hard_keyboard $previousSetting")
        }
    }

    /** Real remote app on a separate display. No mock editor metadata on this path. */
    private fun verifyHiddenVirtualEditor(
        display: Int, pkg: String, dispatcher: ScrcpyControlDispatcher, size: Pair<Int, Int>,
    ) {
        if (android.os.Build.VERSION.SDK_INT < 35) return
        dispatcher.enqueueBarrier(ScrcpyControlWriter.encodeKeyboardPolicy(true))
        SystemClock.sleep(300)
        shell("am start -W --display $display -f 0x18000000 -n $pkg/com.rdp.sync.RemoteTouchTarget --ez editor true")
        SystemClock.sleep(900)
        fun status() = ScrcpyEditorFocus.sample(runImeScript(ScrcpyEditorFocus.VIRTUAL_QUERY), 2_500, true)
        var previous = status()
        val (width, height) = size
        repeat(2) {
            dispatcher.enqueueTouch(MotionEvent.ACTION_DOWN, 0, width / 2, height / 2, width, height, 1f)
            SystemClock.sleep(60)
            dispatcher.enqueueTouch(MotionEvent.ACTION_UP, 0, width / 2, height / 2, width, height, 0f)
            SystemClock.sleep(375)
            val sample = status()
            Log.i("RemotePhoneProof", "Virtual editor #$it on $display $previous -> $sample")
            assertTrue("Virtual numeric field was not detected: $sample",
                sample.inputType?.and(15) == android.text.InputType.TYPE_CLASS_NUMBER)
            assertTrue("A virtual field tap must map to exactly one local keyboard action",
                sample.canTakeOver(true) && sample.shouldOpen(previous, previous.requestId, true) &&
                    !sample.shouldOpen(sample, sample.requestId, true))
            previous = sample
        }
        dispatcher.enqueueBarrier(ScrcpyControlWriter.encodeKeyboardPolicy(false))
    }

    @Test fun sshDetailToLiveSessionSurvivesVideoPause() {
        requireFixture()
        val context = instrumentation.targetContext
        val endpoint = SshEndpoint.of(FIXTURE_HOST_LOOPBACK, fixturePort("phoneSshPort"))
        val pins = LocalSshHostPins(context)
        val profiles = LocalScrcpyProfiles(context)
        val credentials = LocalScrcpyCredentialStore(context)
        val port = fixturePort("phoneForwardPort")
        val profile = ScrcpyProfile(
            name = "Hosted phone", adbPort = port,
            sshHost = endpoint.host, sshPort = endpoint.port, sshUsername = "phone",
            newDisplayEnabled = true, newDisplaySpec = "480x960/200", localImeTakeover = true,
            audioEnabled = false, clipboardAutosync = false, stayAwake = false,
            qualityPreset = ScrcpyQualityPreset.AUTO,
        )
        val (pin, login) = Socket().use { socket ->
            socket.soTimeout = 5_000
            socket.connect(InetSocketAddress(FIXTURE_HOST_LOOPBACK, fixturePort("loginTestPort")), 5_000)
            DataInputStream(socket.getInputStream()).use { it.readUTF() to it.readUTF().toByteArray() }
        }
        try {
            check(pins.compareAndSet(endpoint, null, pin))
            profiles.saveProfile(profile, standaloneAuth = SshAuth.Password(login), credentials = credentials)
        } finally {
            login.fill(0)
        }
        val display = AtomicInteger(-1)
        val (server, logs) = startServer(display)
        try {
            HostedPhonePeer(waitForVideo(), connectSocket()).use { peer ->
                try {
                    exerciseTunnel(profile, peer, display)
                } finally {
                    compose.runOnUiThread { compose.activity.setContent {} }
                    compose.waitForIdle()
                }
            }
        } finally {
            profiles.removeProfile(profile.id, credentials)
            logs.join(2_000)
            server.close()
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
        val display = AtomicInteger(-1)
        val outputs = AtomicInteger()
        val errors = AtomicReference<Throwable?>(null)
        val sessions = CopyOnWriteArrayList<Pair<Int, Int>>()
        val tuning = CopyOnWriteArrayList<String>()
        val (server, logs) = startServer(display, tuning)
        val decoder = ScrcpyVideoDecoder(ScrcpyCodecIds.H264,
            onFrameRendered = { _, _, _ -> outputs.incrementAndGet() },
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
                        fun expectColor(expected: Int) = checkColor(view, expected) {
                        errors.get()?.let { throw it }
                    }
                    fun gesture(up: Boolean, tap: Boolean = false, holdMs: Long = 0, bitrate: Int = 0) {
                            val (w, h) = sessions.last()
                            val y0 = if (holdMs > 0) h / 2 else if (up) h * 3 / 4 else h / 4
                            val y1 = h - y0
                            fun touch(action: Int, y: Int) {
                                dispatcher.enqueueTouch(action, 0, w / 2, y, w, h,
                                    if (action == MotionEvent.ACTION_UP) 0f else 1f)
                            }
                            touch(MotionEvent.ACTION_DOWN, y0)
                            if (holdMs > 0) SystemClock.sleep(holdMs)
                        if (!tap) repeat(24) {
                                if (it == 8 && bitrate > 0) {
                                    dispatcher.enqueueBarrier(ScrcpyControlWriter.encodeVideoTune(bitrate))
                                }
                                touch(MotionEvent.ACTION_MOVE, y0 + (y1 - y0) * (it + 1) / 24)
                                SystemClock.sleep(12)
                            }
                            touch(MotionEvent.ACTION_UP, if (tap) y0 else y1)
                            expectColor(if (tap) Color.RED else if (up) Color.GREEN else Color.BLUE)
                        }
                        expectColor(Color.RED)
                        val displayId = display.get()
                        val firstSession = sessions.size
                        gesture(true, bitrate = 950_000)
                        compose.waitUntil(5_000) { tuning.any { "bitrate 950000" in it } }
                        gesture(false, bitrate = 1_800_000)
                        compose.waitUntil(5_000) { tuning.any { "bitrate 1800000" in it } }
                        if (tuning.none { "configure bitrate" in it }) {
                            assertEquals("Live bitrate must not reset video", firstSession, sessions.size)
                        }
                        val beforeTune = sessions.size
                        dispatcher.enqueueBarrier(ScrcpyControlWriter.encodeVideoTune(1_200_000, 960, 24))
                        compose.waitUntil(10_000) { sessions.size > beforeTune && tuning.any { "video limits 960 24" in it } }
                        repeat(6) { gesture(it % 2 == 0) }
                        assertEquals("Tuning must retain the virtual display", displayId, display.get())
                        Log.i("RemotePhoneProof", "In-gesture tune $tuning, sessions $firstSession -> $beforeTune -> " + sessions.size)

                        gesture(true, tap = true)
                        val beforeRefresh = sessions.size
                        dispatcher.enqueueResetVideo()
                        compose.waitUntil(10_000) { sessions.size > beforeRefresh }
                        gesture(true)
                        gesture(true, tap = true, holdMs = 32)
                        dispatcher.enqueueResizeDisplay(960, 480)
                        compose.waitUntil(10_000) { sessions.last() == (960 to 480) }
                        expectColor(Color.CYAN)
                        repeat(4) { gesture(it % 2 == 0) }
                        gesture(false, tap = true)
                        assertTrue(outputs.get() >= 16)
                        assertNull(errors.get())
                        Log.i("RemotePhoneProof", "13 drags, 3 taps, refresh, rotation: $sessions outputs=" + outputs.get())
                        verifyHiddenVirtualEditor(display.get(), pkg, dispatcher, sessions.last())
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
