// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.adb

import android.hardware.usb.UsbConstants
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbDeviceConnection
import android.hardware.usb.UsbEndpoint
import android.hardware.usb.UsbInterface
import android.hardware.usb.UsbManager
import com.rdp.sync.network.ssh.AndroidSshTransport
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshConnection
import com.rdp.sync.network.ssh.SshEndpoint
import com.rdp.sync.network.ssh.SshHostPins
import com.rdp.sync.network.ssh.SshPortForward
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.net.InetSocketAddress
import java.net.Socket

/**
 * Framing-level ADB transport abstraction supporting TCP, SSH port-forwarded TCP, and USB OTG bulk endpoints.
 */
interface AdbTransport : Closeable {
    fun readMessage(): AdbMessage
    fun writeMessage(message: AdbMessage)
}

/**
 * Direct TCP transport to an ADB daemon (e.g., `127.0.0.1:5555` or LAN wireless ADB).
 */
class TcpAdbTransport(
    val host: String,
    val port: Int,
    connectTimeoutMs: Int = 10_000,
    readTimeoutMs: Int = 0,
) : AdbTransport {
    private val socket = Socket()
    private val input: BufferedInputStream
    private val output: BufferedOutputStream
    private val writeLock = Any()

    init {
        require(host.isNotBlank()) { "ADB host must not be blank" }
        require(port in 1..65535) { "Invalid ADB port: $port" }
        socket.tcpNoDelay = true
        socket.receiveBufferSize = 256 * 1024
        socket.sendBufferSize = 256 * 1024
        socket.connect(InetSocketAddress(host, port), connectTimeoutMs)
        if (readTimeoutMs > 0) socket.soTimeout = readTimeoutMs
        input = BufferedInputStream(socket.getInputStream(), 256 * 1024)
        output = BufferedOutputStream(socket.getOutputStream(), 256 * 1024)
    }

    override fun readMessage(): AdbMessage {
        val header = ByteArray(AdbProtocol.HEADER_BYTES)
        readFully(input, header, 0, header.size)
        val parsed = AdbProtocol.parseHeader(header)
        val payload = if (parsed.dataLength > 0) {
            ByteArray(parsed.dataLength).also { readFully(input, it, 0, it.size) }
        } else {
            ByteArray(0)
        }
        return AdbMessage(parsed.command, parsed.arg0, parsed.arg1, payload)
    }

    override fun writeMessage(message: AdbMessage) = synchronized(writeLock) {
        output.write(message.encodeHeader())
        if (message.data.isNotEmpty()) {
            output.write(message.data)
        }
        output.flush()
    }

    override fun close() {
        runCatching { socket.close() }
    }

    private fun readFully(stream: InputStream, buf: ByteArray, off: Int, len: Int) {
        var pos = 0
        while (pos < len) {
            val read = stream.read(buf, off + pos, len - pos)
            if (read < 0) throw EOFException("ADB TCP transport closed")
            pos += read
        }
    }
}

/**
 * SSH-tunneled ADB transport reusing RdpSync's existing JSch transport + StrictHostKeys fingerprint trust.
 * Opens an ephemeral `127.0.0.1:0 -> remoteAdbHost:remoteAdbPort` tunnel and tears it down cleanly on close.
 */
class SshTunneledAdbTransport private constructor(
    private val sshConnection: SshConnection,
    private val portForward: SshPortForward,
    private val tcp: TcpAdbTransport,
) : AdbTransport {
    val localTunnelPort: Int get() = portForward.localPort

    override fun readMessage(): AdbMessage = tcp.readMessage()
    override fun writeMessage(message: AdbMessage) = tcp.writeMessage(message)

    override fun close() {
        runCatching { tcp.close() }
        runCatching { portForward.close() }
        runCatching { sshConnection.close() }
    }

    companion object {
        fun connect(
            sshEndpoint: SshEndpoint,
            sshUsername: String,
            sshAuth: SshAuth,
            hostPins: SshHostPins,
            remoteAdbHost: String = "127.0.0.1",
            remoteAdbPort: Int = 5555,
            sshConnectTimeoutMs: Int = 10_000,
            adbConnectTimeoutMs: Int = 10_000,
        ): SshTunneledAdbTransport {
            val sshConnection = AndroidSshTransport(hostPins).connect(
                endpoint = sshEndpoint,
                username = sshUsername,
                auth = sshAuth,
            )
            var forward: SshPortForward? = null
            try {
                forward = sshConnection.openLocalPortForward(remoteAdbHost, remoteAdbPort)
                val tcp = TcpAdbTransport(
                    host = forward.localHost,
                    port = forward.localPort,
                    connectTimeoutMs = adbConnectTimeoutMs,
                )
                return SshTunneledAdbTransport(sshConnection, forward, tcp)
            } catch (ex: Exception) {
                runCatching { forward?.close() }
                runCatching { sshConnection.close() }
                throw ex
            }
        }
    }
}

/**
 * Android USB Host (OTG) ADB transport using class `0xFF`, subclass `0x42`, protocol `0x01` Bulk IN/OUT endpoints.
 */
class UsbOtgAdbTransport private constructor(
    private val connection: UsbDeviceConnection,
    private val usbInterface: UsbInterface,
    private val bulkIn: UsbEndpoint,
    private val bulkOut: UsbEndpoint,
    private val timeoutMs: Int,
) : AdbTransport {
    private val writeLock = Any()

    override fun readMessage(): AdbMessage {
        val header = ByteArray(AdbProtocol.HEADER_BYTES)
        bulkReadExact(header)
        val parsed = AdbProtocol.parseHeader(header)
        val payload = if (parsed.dataLength > 0) {
            ByteArray(parsed.dataLength).also { bulkReadExact(it) }
        } else {
            ByteArray(0)
        }
        return AdbMessage(parsed.command, parsed.arg0, parsed.arg1, payload)
    }

    override fun writeMessage(message: AdbMessage) = synchronized(writeLock) {
        val header = message.encodeHeader()
        bulkWriteExact(header)
        if (message.data.isNotEmpty()) {
            bulkWriteExact(message.data)
        }
    }

    private fun bulkReadExact(buffer: ByteArray) {
        var offset = 0
        while (offset < buffer.size) {
            val remaining = buffer.size - offset
            val chunk = ByteArray(minOf(remaining, 16 * 1024))
            val read = connection.bulkTransfer(bulkIn, chunk, chunk.size, timeoutMs)
            if (read < 0) throw IOException("USB ADB bulk read failed")
            if (read == 0) continue
            System.arraycopy(chunk, 0, buffer, offset, read)
            offset += read
        }
    }

    private fun bulkWriteExact(buffer: ByteArray) {
        var offset = 0
        while (offset < buffer.size) {
            val remaining = buffer.size - offset
            val chunkLen = minOf(remaining, 16 * 1024)
            val chunk = if (offset == 0 && chunkLen == buffer.size) buffer else buffer.copyOfRange(offset, offset + chunkLen)
            val written = connection.bulkTransfer(bulkOut, chunk, chunk.size, timeoutMs)
            if (written <= 0) throw IOException("USB ADB bulk write failed")
            offset += written
        }
    }

    override fun close() {
        runCatching { connection.releaseInterface(usbInterface) }
        runCatching { connection.close() }
    }

    companion object {
        const val ADB_CLASS = 0xFF
        const val ADB_SUBCLASS = 0x42
        const val ADB_PROTOCOL = 0x01

        fun findAdbInterface(device: UsbDevice): UsbInterface? {
            for (i in 0 until device.interfaceCount) {
                val iface = device.getInterface(i)
                if (iface.interfaceClass == ADB_CLASS &&
                    iface.interfaceSubclass == ADB_SUBCLASS &&
                    iface.interfaceProtocol == ADB_PROTOCOL
                ) {
                    return iface
                }
            }
            return null
        }

        fun open(usbManager: UsbManager, device: UsbDevice, timeoutMs: Int = 5_000): UsbOtgAdbTransport {
            val iface = findAdbInterface(device)
                ?: throw IOException("USB device does not expose an ADB interface (0xFF/0x42/0x01)")
            var epIn: UsbEndpoint? = null
            var epOut: UsbEndpoint? = null
            for (i in 0 until iface.endpointCount) {
                val ep = iface.getEndpoint(i)
                if (ep.type == UsbConstants.USB_ENDPOINT_XFER_BULK) {
                    if (ep.direction == UsbConstants.USB_DIR_IN) epIn = ep
                    else if (ep.direction == UsbConstants.USB_DIR_OUT) epOut = ep
                }
            }
            val inEndpoint = epIn ?: throw IOException("USB ADB Bulk IN endpoint missing")
            val outEndpoint = epOut ?: throw IOException("USB ADB Bulk OUT endpoint missing")
            val conn = usbManager.openDevice(device) ?: throw IOException("Unable to open USB device (permission required)")
            if (!conn.claimInterface(iface, true)) {
                conn.close()
                throw IOException("Failed to claim USB ADB interface")
            }
            return UsbOtgAdbTransport(conn, iface, inEndpoint, outEndpoint, timeoutMs)
        }
    }
}
