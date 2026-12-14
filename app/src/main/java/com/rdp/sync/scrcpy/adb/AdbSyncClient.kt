// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.adb

import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID

data class AdbStatResult(
    val mode: Int,
    val size: Long,
    val mtimeSeconds: Long,
) {
    val exists: Boolean get() = mode != 0 || size != 0L || mtimeSeconds != 0L
    val isDirectory: Boolean get() = (mode and 0xF000) == 0x4000
}

data class AdbDirEntry(
    val name: String,
    val mode: Int,
    val size: Long,
    val mtimeSeconds: Long,
) {
    val isDirectory: Boolean get() = (mode and 0xF000) == 0x4000
}

data class ApkInstallResult(
    val success: Boolean,
    val output: String,
)

/**
 * Pure Kotlin ADB `sync:` protocol client supporting `stat`, `list`, `push`, `pull`,
 * `mkdir`, `delete`, `rename`, and remote `installApk`.
 */
class AdbSyncClient(private val client: AdbClient) {

    fun stat(remotePath: String): AdbStatResult {
        client.openStream("sync:").use { stream ->
            sendRequest(stream, ID_STAT, remotePath)
            val resp = ByteArray(16)
            stream.readFully(resp)
            val buf = ByteBuffer.wrap(resp).order(ByteOrder.LITTLE_ENDIAN)
            val id = buf.int
            if (id != ID_STAT) throw IOException("Unexpected ADB sync STAT response id: 0x${id.toUInt().toString(16)}")
            val mode = buf.int
            val size = buf.int.toLong() and 0xFFFFFFFFL
            val mtime = buf.int.toLong() and 0xFFFFFFFFL
            sendQuit(stream)
            return AdbStatResult(mode, size, mtime)
        }
    }

    fun list(remotePath: String): List<AdbDirEntry> {
        val entries = mutableListOf<AdbDirEntry>()
        client.openStream("sync:").use { stream ->
            sendRequest(stream, ID_LIST, remotePath)
            val header = ByteArray(20)
            while (true) {
                stream.readFully(header, 0, 4)
                val id = ByteBuffer.wrap(header, 0, 4).order(ByteOrder.LITTLE_ENDIAN).int
                when (id) {
                    ID_DENT -> {
                        stream.readFully(header, 4, 16)
                        val buf = ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN)
                        buf.int // id
                        val mode = buf.int
                        val size = buf.int.toLong() and 0xFFFFFFFFL
                        val mtime = buf.int.toLong() and 0xFFFFFFFFL
                        val nameLen = buf.int
                        val nameBytes = ByteArray(nameLen)
                        stream.readFully(nameBytes)
                        entries.add(AdbDirEntry(nameBytes.toString(Charsets.UTF_8), mode, size, mtime))
                    }
                    ID_DONE -> {
                        // Consume remaining 16 bytes of DONE dent header.
                        stream.readFully(header, 4, 16)
                        break
                    }
                    ID_FAIL -> {
                        stream.readFully(header, 4, 4)
                        val msgLen = ByteBuffer.wrap(header, 4, 4).order(ByteOrder.LITTLE_ENDIAN).int
                        val msg = ByteArray(msgLen).also { stream.readFully(it) }.toString(Charsets.UTF_8)
                        throw IOException("ADB sync LIST failed: $msg")
                    }
                    else -> throw IOException("Unexpected ADB sync LIST id: 0x${id.toUInt().toString(16)}")
                }
            }
            sendQuit(stream)
        }
        return entries
    }

    fun push(
        remotePath: String,
        mode: Int = 0b110_100_100, // 0644
        input: InputStream,
        totalBytes: Long = -1L,
        mtimeSeconds: Long = System.currentTimeMillis() / 1000L,
        onProgress: ((transferred: Long, total: Long) -> Unit)? = null,
    ): Long {
        client.openStream("sync:").use { stream ->
            sendRequest(stream, ID_SEND, "$remotePath,$mode")
            val chunk = ByteArray(SYNC_DATA_MAX)
            var transferred = 0L
            while (true) {
                val n = input.read(chunk)
                if (n < 0) break
                if (n == 0) continue
                val hdr = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN)
                    .putInt(ID_DATA)
                    .putInt(n)
                    .array()
                stream.outputStream.write(hdr)
                stream.outputStream.write(chunk, 0, n)
                transferred += n
                onProgress?.invoke(transferred, totalBytes)
            }
            val done = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN)
                .putInt(ID_DONE)
                .putInt(mtimeSeconds.toInt())
                .array()
            stream.outputStream.write(done)

            val resp = ByteArray(8)
            stream.readFully(resp)
            val buf = ByteBuffer.wrap(resp).order(ByteOrder.LITTLE_ENDIAN)
            val id = buf.int
            val len = buf.int
            when (id) {
                ID_OKAY -> {
                    sendQuit(stream)
                    return transferred
                }
                ID_FAIL -> {
                    val msg = ByteArray(len).also { stream.readFully(it) }.toString(Charsets.UTF_8)
                    throw IOException("ADB sync PUSH failed: $msg")
                }
                else -> throw IOException("Unexpected ADB sync PUSH response: 0x${id.toUInt().toString(16)}")
            }
        }
    }

    fun pull(
        remotePath: String,
        output: OutputStream,
        onProgress: ((transferred: Long) -> Unit)? = null,
    ): Long {
        var total = 0L
        client.openStream("sync:").use { stream ->
            sendRequest(stream, ID_RECV, remotePath)
            val hdr = ByteArray(8)
            while (true) {
                stream.readFully(hdr)
                val buf = ByteBuffer.wrap(hdr).order(ByteOrder.LITTLE_ENDIAN)
                val id = buf.int
                val len = buf.int
                when (id) {
                    ID_DATA -> {
                        val data = ByteArray(len)
                        stream.readFully(data)
                        output.write(data)
                        total += len
                        onProgress?.invoke(total)
                    }
                    ID_DONE -> break
                    ID_FAIL -> {
                        val msg = ByteArray(len).also { stream.readFully(it) }.toString(Charsets.UTF_8)
                        throw IOException("ADB sync PULL failed: $msg")
                    }
                    else -> throw IOException("Unexpected ADB sync PULL id: 0x${id.toUInt().toString(16)}")
                }
            }
            sendQuit(stream)
        }
        return total
    }

    fun mkdir(remotePath: String): String = client.execShell("mkdir -p ${shellQuote(remotePath)}")
    fun delete(remotePath: String): String = client.execShell("rm -rf ${shellQuote(remotePath)}")
    fun rename(fromPath: String, toPath: String): String =
        client.execShell("mv ${shellQuote(fromPath)} ${shellQuote(toPath)}")

    fun installApk(
        apkInput: InputStream,
        apkSize: Long = -1L,
        onProgress: ((transferred: Long, total: Long) -> Unit)? = null,
    ): ApkInstallResult {
        val remoteTmp = "/data/local/tmp/rdpsync_install_${UUID.randomUUID()}.apk"
        return try {
            push(remoteTmp, mode = 0b110_100_100, input = apkInput, totalBytes = apkSize, onProgress = onProgress)
            val output = client.execShell("pm install -r ${shellQuote(remoteTmp)}").trim()
            ApkInstallResult(success = output.contains("Success"), output = output)
        } finally {
            runCatching { client.execShell("rm -f ${shellQuote(remoteTmp)}") }
        }
    }

    private fun sendRequest(stream: AdbStream, id: Int, path: String) {
        val pathBytes = path.toByteArray(Charsets.UTF_8)
        val hdr = ByteBuffer.allocate(8 + pathBytes.size).order(ByteOrder.LITTLE_ENDIAN)
            .putInt(id)
            .putInt(pathBytes.size)
            .put(pathBytes)
            .array()
        stream.outputStream.write(hdr)
    }

    private fun sendQuit(stream: AdbStream) {
        runCatching {
            val quit = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN)
                .putInt(ID_QUIT)
                .putInt(0)
                .array()
            stream.outputStream.write(quit)
        }
    }

    companion object {
        const val SYNC_DATA_MAX = 64 * 1024
        const val ID_STAT = 0x54415453 // "STAT"
        const val ID_LIST = 0x5453494c // "LIST"
        const val ID_DENT = 0x544e4544 // "DENT"
        const val ID_SEND = 0x444e4553 // "SEND"
        const val ID_RECV = 0x56434552 // "RECV"
        const val ID_DATA = 0x41544144 // "DATA"
        const val ID_DONE = 0x454e4f44 // "DONE"
        const val ID_OKAY = 0x59414b4f // "OKAY"
        const val ID_FAIL = 0x4c494146 // "FAIL"
        const val ID_QUIT = 0x54495551 // "QUIT"

        internal fun shellQuote(arg: String): String = "'" + arg.replace("'", "'\"'\"'") + "'"
    }
}
