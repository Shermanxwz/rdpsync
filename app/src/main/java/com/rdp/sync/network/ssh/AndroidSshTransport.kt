// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import android.content.Context
import android.util.AtomicFile
import com.jcraft.jsch.ChannelShell
import com.jcraft.jsch.ChannelSftp
import com.jcraft.jsch.HostKey
import com.jcraft.jsch.HostKeyRepository
import com.jcraft.jsch.JSch
import com.jcraft.jsch.Session
import com.jcraft.jsch.SocketFactory
import com.jcraft.jsch.UserInfo
import java.io.Closeable
import java.io.File
import java.io.FileNotFoundException
import java.io.InputStream
import java.io.OutputStream
import java.net.IDN
import java.net.Socket
import java.security.MessageDigest
import java.util.Base64
import java.util.Locale
import java.util.Properties

/** The trust namespace includes the port and is independent of username or profile ID. */
data class SshEndpoint private constructor(val host: String, val port: Int) {
    val pinId: String get() = "[$host]:$port"

    init {
        require(port in 1..65535)
        require(host.isNotEmpty() && host == canonicalHost(host))
    }

    companion object {
        fun of(host: String, port: Int = 22) = SshEndpoint(canonicalHost(host), port)

        private fun canonicalHost(input: String): String {
            val host = input.trim().removeSurrounding("[", "]")
            require(!host.contains('%')) // No interface/zone syntax in saved endpoints.
            if (host.contains(':')) {
                // Keep the literal rather than triggering DNS resolution during trust checks.
                require(host.all { it in "0123456789abcdefABCDEF:." })
                return host.lowercase(Locale.ROOT)
            }
            val noRootDot = host.removeSuffix(".")
            require(noRootDot.isNotEmpty())
            return IDN.toASCII(noRootDot, IDN.USE_STD3_ASCII_RULES).lowercase(Locale.ROOT)
        }
    }
}

data class HostPinPrompt internal constructor(
    val endpoint: SshEndpoint,
    val presentedFingerprint: String,
    val previousFingerprint: String?,
) {
    val changed: Boolean get() = previousFingerprint != null
}

class HostPinRequired(val prompt: HostPinPrompt) : Exception(
    if (prompt.changed) "SSH host identity changed" else "SSH host identity is unverified"
)

interface SshHostPins {
    fun read(endpoint: SshEndpoint): String?
    /** Atomically replace only the exact key last displayed to the user. */
    fun compareAndSet(endpoint: SshEndpoint, previous: String?, replacement: String): Boolean
}

/** Local only: no sync, no export, no Android Auto Backup. This stores public key digests, not credentials. */
class LocalSshHostPins(context: Context) : SshHostPins {
    private val path = AtomicFile(File(context.applicationContext.noBackupFilesDir, "ssh-host-pins.properties"))

    override fun read(endpoint: SshEndpoint): String? = synchronized(fileLock) {
        readAll().getProperty(endpoint.pinId)?.also { requireFingerprint(it) }
    }

    override fun compareAndSet(endpoint: SshEndpoint, previous: String?, replacement: String): Boolean =
        synchronized(fileLock) {
            requireFingerprint(replacement)
            val props = readAll()
            if (props.getProperty(endpoint.pinId) != previous) return@synchronized false
            props.setProperty(endpoint.pinId, replacement)
            val out = path.startWrite()
            try {
                props.store(out, "RdpSync local SSH host fingerprints")
                path.finishWrite(out)
                true
            } catch (failure: Exception) {
                path.failWrite(out)
                throw failure
            }
        }

    private fun readAll(): Properties {
        val result = Properties()
        try {
            path.openRead().use(result::load)
        } catch (_: FileNotFoundException) {
            if (path.baseFile.exists()) throw IllegalStateException("SSH trust store unavailable")
        }
        return result
    }

    private companion object { val fileLock = Any() }
}

private fun requireFingerprint(fingerprint: String) {
    // OpenSSH displays the SHA-256 of the raw SSH public key blob in unpadded base64.
    require(Regex("SHA256:[A-Za-z0-9+/]{43}").matches(fingerprint))
}

internal fun sshFingerprint(key: ByteArray): String =
    "SHA256:" + Base64.getEncoder().withoutPadding()
        .encodeToString(MessageDigest.getInstance("SHA-256").digest(key))

/** Library callbacks cannot create, overwrite or delete trust. Strict checking uses only explicit pins. */
internal class StrictHostKeys(
    private val endpoint: SshEndpoint,
    private val pins: SshHostPins,
) : HostKeyRepository {
    var prompt: HostPinPrompt? = null
        private set

    override fun check(host: String, key: ByteArray): Int {
        if (host != endpoint.pinId || key.isEmpty()) return HostKeyRepository.CHANGED
        val pinned = pins.read(endpoint)
        val actual = sshFingerprint(key)
        if (pinned == actual) return HostKeyRepository.OK
        prompt = HostPinPrompt(endpoint, actual, pinned)
        return if (pinned == null) HostKeyRepository.NOT_INCLUDED else HostKeyRepository.CHANGED
    }

    override fun add(hostkey: HostKey?, ui: UserInfo?) = Unit
    override fun remove(host: String?, type: String?) = Unit
    override fun remove(host: String?, type: String?, key: ByteArray?) = Unit
    override fun getKnownHostsRepositoryID(): String = "rdpsync-local-ssh-pins"
    override fun getHostKey(): Array<HostKey> = emptyArray()
    override fun getHostKey(host: String?, type: String?): Array<HostKey> = emptyArray()
}

/**
 * Low-latency TCP socket factory for JSch sessions (disables Nagle's algorithm and sizes
 * send/receive buffers for real-time interactive SSH & tunneled scrcpy video/control streams).
 */
private class LowLatencySocketFactory : SocketFactory {
    override fun createSocket(host: String, port: Int): Socket = Socket(host, port).apply {
        runCatching { tcpNoDelay = true }
        runCatching { keepAlive = true }
        runCatching { receiveBufferSize = SOCKET_BUFFER_BYTES }
        runCatching { sendBufferSize = SOCKET_BUFFER_BYTES }
    }

    override fun getInputStream(socket: Socket): InputStream = socket.getInputStream()

    override fun getOutputStream(socket: Socket): OutputStream = socket.getOutputStream()

    private companion object {
        const val SOCKET_BUFFER_BYTES = 256 * 1024
    }
}

/** Caller owns and clears these buffers. Keystore/UI persistence is outside this transport. */
sealed interface SshAuth {
    class Password(val bytes: ByteArray) : SshAuth
    class PrivateKey(val encoded: ByteArray, val passphrase: ByteArray?) : SshAuth
}

/** Blocking API. The client UI must call it from an IO dispatcher and close sessions on cancellation. */
class AndroidSshTransport(private val pins: SshHostPins) {
    /** Call only after showing this exact fingerprint and authenticating it out of band. */
    fun trustDisplayedPin(prompt: HostPinPrompt): Boolean {
        requireFingerprint(prompt.presentedFingerprint)
        return pins.compareAndSet(prompt.endpoint, prompt.previousFingerprint, prompt.presentedFingerprint)
    }

    fun connect(endpoint: SshEndpoint, username: String, auth: SshAuth): SshConnection {
        require(username.isNotBlank() && username.none { it.isISOControl() })
        ensureModernCryptoBackend()
        val client = JSch()
        val trust = StrictHostKeys(endpoint, pins)
        val session = client.getSession(username, endpoint.host, endpoint.port)
        session.setHostKeyAlias(endpoint.pinId)
        session.setHostKeyRepository(trust)
        session.setSocketFactory(LowLatencySocketFactory())
        session.setConfig("StrictHostKeyChecking", "yes")
        session.setConfig("PreferredAuthentications", if (auth is SshAuth.Password) "password" else "publickey")
        session.setConfig("compression.c2s", "none")
        session.setConfig("compression.s2c", "none")
        session.setServerAliveInterval(20_000)
        session.setServerAliveCountMax(3)
        try {
            when (auth) {
                is SshAuth.Password -> {
                    val copy = auth.bytes.copyOf()
                    try { session.setPassword(copy) } finally { copy.fill(0) }
                }
                is SshAuth.PrivateKey -> {
                    val key = auth.encoded.copyOf()
                    val passphrase = auth.passphrase?.copyOf()
                    try { client.addIdentity("rdpsync-local", key, null, passphrase) }
                    finally { key.fill(0); passphrase?.fill(0) }
                }
            }
            session.connect(12_000)
            return SshConnection(client, session)
        } catch (ex: Exception) {
            session.disconnect()
            runCatching { client.removeAllIdentity() }
            trust.prompt?.let { throw HostPinRequired(it) }
            // Server-supplied messages and auth details are not suitable for persistent logs/UI.
            val transport = generateSequence<Throwable>(ex) { it.cause }.take(8).any {
                it is java.net.SocketException || it is java.net.SocketTimeoutException || it is java.net.UnknownHostException
            }
            throw SshConnectionFailed(transport)
        }
    }

    private companion object {
        @Volatile
        private var cryptoConfigured = false

        // Android ART omits JDK 15+ EdECPrivateKeySpec/XECPrivateKeySpec. Ensure mwiede/jsch
        // always resolves its Bouncy Castle lightweight implementations when JCE EdDSA is absent.
        fun ensureModernCryptoBackend() {
            if (cryptoConfigured) return
            synchronized(this) {
                if (cryptoConfigured) return
                val hasJceEdDsa = runCatching {
                    Class.forName("java.security.spec.EdECPrivateKeySpec")
                    true
                }.getOrDefault(false)
                if (!hasJceEdDsa) {
                    JSch.setConfig("ssh-ed25519", "com.jcraft.jsch.bc.SignatureEd25519")
                    JSch.setConfig("ssh-ed448", "com.jcraft.jsch.bc.SignatureEd448")
                    JSch.setConfig("keypairgen.eddsa", "com.jcraft.jsch.bc.KeyPairGenEdDSA")
                    JSch.setConfig("keypairgen_fromprivate.eddsa", "com.jcraft.jsch.bc.KeyPairGenEdDSA")
                    JSch.setConfig("xdh", "com.jcraft.jsch.bc.XDH")
                }
                cryptoConfigured = true
            }
        }
    }
}

class SshConnectionFailed(val transport: Boolean = false) : Exception("SSH connection failed")

class SshConnection internal constructor(private val client: JSch, private val session: Session) : Closeable {
    fun openShell(columns: Int, rows: Int, terminalType: String = "vt100"): SshPty {
        require(terminalType == "vt100")
        require(columns in 1..500 && rows in 1..300)
        val shell = session.openChannel("shell") as ChannelShell
        try {
            shell.setPty(true)
            shell.setPtyType(terminalType, columns, rows, 0, 0)
            val input = shell.inputStream
            val output = shell.outputStream
            shell.connect(10_000)
            return SshPty(shell, input, output)
        } catch (ex: Exception) {
            shell.disconnect()
            throw SshConnectionFailed()
        }
    }

    // Keep file destination and explicit upload/download confirmation in the caller, not the transport.
    internal fun <T> withSftp(operation: (ChannelSftp) -> T): T {
        val channel = session.openChannel("sftp") as ChannelSftp
        try {
            channel.connect(10_000)
            return operation(channel)
        } finally {
            channel.disconnect()
        }
    }

    fun openLocalPortForward(remoteHost: String, remotePort: Int): SshPortForward {
        require(remoteHost.isNotBlank() && remoteHost.length <= 253 && remoteHost.none { it.isWhitespace() || it.isISOControl() })
        require(remotePort in 1..65535)
        try {
            val localPort = session.setPortForwardingL("127.0.0.1", 0, remoteHost, remotePort)
            return SshPortForward(session, "127.0.0.1", localPort, remoteHost, remotePort)
        } catch (_: Exception) {
            throw SshConnectionFailed()
        }
    }

    override fun close() {
        session.disconnect()
        runCatching { client.removeAllIdentity() }
    }
}

class SshPortForward internal constructor(
    private val session: Session,
    val localHost: String,
    val localPort: Int,
    val remoteHost: String,
    val remotePort: Int,
) : Closeable {
    @Volatile
    private var closed = false

    override fun close() {
        if (closed) return
        closed = true
        runCatching {
            if (session.isConnected) {
                session.delPortForwardingL(localHost, localPort)
            }
        }
    }
}

class SshPty internal constructor(
    private val channel: ChannelShell,
    val input: InputStream,
    val output: OutputStream,
) : Closeable {
    fun resize(columns: Int, rows: Int) {
        require(columns in 1..500 && rows in 1..300)
        if (channel.isConnected) channel.setPtySize(columns, rows, 0, 0)
    }
    override fun close() = channel.disconnect()
}
