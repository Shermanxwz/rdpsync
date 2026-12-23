// SPDX-License-Identifier: MIT
package com.rdp.sync

import android.graphics.Bitmap
import androidx.compose.ui.test.onNodeWithTag
import com.rdp.sync.vnc.AndroidVncImage
import com.rdp.sync.vnc.LocalVncProfiles
import com.rdp.sync.vnc.VncFrame
import com.rdp.sync.vnc.VncProfile
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.doubleClick
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.rdp.sync.data.Device
import com.rdp.sync.database.DeviceDatabase
import com.rdp.sync.repository.DeviceRepository
import com.rdp.sync.ui.MainActivity
import java.util.UUID
import kotlinx.coroutines.runBlocking
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class AppNavigationTest {
    @get:Rule val compose = createAndroidComposeRule<MainActivity>()

    private fun button(label: Int) = compose.onNodeWithContentDescription(compose.activity.getString(label))

    private fun backAction(label: Int) =
        requireNotNull(button(label).fetchSemanticsNode().config[SemanticsActions.OnClick].action)

    @Test fun vncCatalogNavigationAndNativeTightImages() {
        val store = LocalVncProfiles(compose.activity.applicationContext)
        ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).use { listener ->
            listener.soTimeout = 30_000
            val row = VncProfile(name = "Screen-" + UUID.randomUUID(), host = "127.0.0.1", port = listener.localPort, inputMode = "trackpad")
            val secret = UUID.randomUUID().toString()
            store.edit(store.snapshot().profiles) { it.upsert(row, secret) }
            try {
                check(store.snapshot().passwords[row.id] == secret)
                val accepted = CompletableFuture.runAsync {
                    listener.accept().use { socket ->
                        socket.soTimeout = 15_000
                        val input = DataInputStream(socket.getInputStream())
                        val output = DataOutputStream(socket.getOutputStream())
                        output.writeBytes("RFB 003.008\n")
                        input.readFully(ByteArray(12))
                        output.writeShort(257)
                        check(input.readUnsignedByte() == 1)
                        output.writeInt(0)
                        check(input.readUnsignedByte() == 1)
                        output.writeShort(8); output.writeShort(8); output.write(ByteArray(20))
                        input.readFully(ByteArray(22))
                        val encodings = List(input.readUnsignedShort()) { input.readInt() }
                        check(-239 in encodings && -308 in encodings)
                        input.readFully(ByteArray(10))
                        val bitmap = Bitmap.createBitmap(8, 8, Bitmap.Config.ARGB_8888)
                        bitmap.eraseColor(0xff112233.toInt())
                        for (png in listOf(false, true)) {
                            val bytes = ByteArrayOutputStream()
                            check(bitmap.compress(if (png) Bitmap.CompressFormat.PNG else Bitmap.CompressFormat.JPEG, 90, bytes))
                            val frame = VncFrame(13, 11)
                            AndroidVncImage.decodeInto(bytes.toByteArray(), png, frame, 3, 1, 8, 8)
                            frame.pixels.forEachIndexed { index, pixel ->
                                if (index % 13 in 3..10 && index / 13 in 1..8) {
                                    check(pixel ushr 24 == 255)
                                    if (png) check(pixel == 0xff112233.toInt())
                                } else check(pixel == 0)
                            }
                            output.writeInt(1); output.writeInt(0); output.writeShort(8); output.writeShort(8)
                            output.writeInt(if (png) -260 else 7); output.writeByte(if (png) 0xa0 else 0x90)
                            val size = bytes.size()
                            if (size < 128) output.writeByte(size) else {
                                output.writeByte(size or 128); output.writeByte(size ushr 7)
                            }
                            output.write(bytes.toByteArray())
                            check(input.readUnsignedShort() == 0x0301)
                            input.readFully(ByteArray(8))
                        }
                        bitmap.recycle()
                        // Advertise resize only after the image checks. Send a cursor with its own mask.
                        output.writeInt(2)
                        output.writeInt(0); output.writeShort(8); output.writeShort(8); output.writeInt(-308)
                        output.writeInt(1 shl 24); output.writeInt(42); output.writeInt(0)
                        output.writeShort(8); output.writeShort(8); output.writeInt(17)
                        output.writeInt(0); output.writeShort(1); output.writeShort(1); output.writeInt(-239)
                        output.writeInt(-1); output.writeByte(128)
                        var requested = false
                        var resized = false
                        repeat(2) {
                            when (input.readUnsignedShort()) {
                                0x0301 -> { input.readFully(ByteArray(8)); requested = true }
                                0xfb00 -> {
                                    val w = input.readUnsignedShort()
                                    val h = input.readUnsignedShort()
                                    check(w in 320..4096 && h in 320..4096 && w % 2 == 0 && h % 2 == 0)
                                    check(input.readUnsignedShort() == 256 && input.readInt() == 42 && input.readInt() == 0)
                                    check(input.readUnsignedShort() == w && input.readUnsignedShort() == h && input.readInt() == 17)
                                    resized = true
                                }
                                else -> error("Unexpected viewport message")
                            }
                        }
                        check(requested && resized)
                    }
                    // A real EOF must reconnect once. A server rejection on the next connection must stop retries.
                    listener.accept().use { socket ->
                        socket.soTimeout = 15_000
                        val output = DataOutputStream(socket.getOutputStream())
                        output.writeBytes("RFB 003.008\n")
                        DataInputStream(socket.getInputStream()).readFully(ByteArray(12))
                        val reason = "Session ended".toByteArray()
                        output.writeByte(0); output.writeInt(reason.size); output.write(reason)
                    }
                }
                button(R.string.vnc_hosts).performClick()
                compose.waitUntil(10_000) { compose.onAllNodesWithText(row.name).fetchSemanticsNodes().size == 1 }
                compose.onNodeWithTag("vnc_card_" + row.id).performClick()
                val label = compose.activity.getString(R.string.vnc_connect)
                compose.waitUntil(10_000) { compose.onAllNodesWithText(label).fetchSemanticsNodes().size == 1 }
                compose.onNodeWithText(label).performClick()
                // Navigation transitions and the session LaunchedEffect need Compose frames.
                // A blocking Future.get here freezes the Android test clock before connect.
                compose.waitUntil(35_000) { accepted.isDone }
                accepted.get(1, TimeUnit.SECONDS)
                compose.waitUntil(10_000) {
                    compose.onAllNodesWithText("Session ended", substring = true).fetchSemanticsNodes().size == 1
                }
                compose.onNodeWithTag("vnc_retry").assertDoesNotExist()
                val activity = compose.activity
                compose.runOnIdle { activity.onBackPressedDispatcher.onBackPressed() }
                button(R.string.edit).assertIsDisplayed()
            } finally {
                store.edit(store.snapshot().profiles) { state -> state.update(state.profiles.filterNot { it.id == row.id }) }
            }
        }
    }

    @Test fun repeatedSshBackKeepsHomeUsable() {
        button(R.string.ssh_hosts_title).performClick()
        // Dispatch both taps before Compose can dispose the exiting toolbar.
        button(R.string.ssh_hosts_back).performTouchInput { doubleClick() }
        button(R.string.ssh_hosts_title).assertIsDisplayed().performClick()
        button(R.string.ssh_hosts_back).assertIsDisplayed()
        val activity = compose.activity
        compose.runOnIdle { activity.onBackPressedDispatcher.onBackPressed() }
        button(R.string.ssh_hosts_title).assertIsDisplayed()
    }

    @Test fun oldBackCallbackCannotCloseAnotherVisitToTheSameRoute() {
        button(R.string.ssh_hosts_title).performClick()
        val oldBack = backAction(R.string.ssh_hosts_back)
        button(R.string.ssh_hosts_back).performClick()
        button(R.string.ssh_hosts_title).performClick()
        compose.runOnIdle { oldBack() }
        button(R.string.ssh_hosts_back).assertIsDisplayed()
    }

    @Test fun repeatedEditorBackReturnsToDetailsBeforeHome() {
        val repository = DeviceRepository(DeviceDatabase.getDatabase(compose.activity.applicationContext))
        val device = Device(name = "Nav-${UUID.randomUUID()}", host = "test.invalid", username = "", password = "")
        val id = runBlocking { repository.insertDevice(device) }
        try {
            compose.waitUntil(10_000) { compose.onAllNodesWithText(device.name).fetchSemanticsNodes().size == 1 }
            compose.onNodeWithText(device.name).performClick()
            button(R.string.edit).performClick()
            // The detail toolbar has its own Back button at the same coordinates.
            // Replay the editor action itself even when animations are disabled.
            val editorBack = backAction(R.string.back)
            compose.runOnIdle {
                editorBack()
                editorBack()
            }
            button(R.string.edit).assertIsDisplayed()
            button(R.string.back).performTouchInput { doubleClick() }
            button(R.string.ssh_hosts_title).assertIsDisplayed()
        } finally {
            runBlocking { repository.deleteDevice(device.copy(id = id)) }
        }
    }
}
