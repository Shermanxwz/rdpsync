// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.apache.sshd.common.config.keys.KeyUtils
import org.apache.sshd.common.digest.BuiltinDigests
import org.apache.sshd.common.keyprovider.KeyPairProvider
import org.apache.sshd.server.Environment
import org.apache.sshd.server.ExitCallback
import org.apache.sshd.server.Signal
import org.apache.sshd.server.SignalListener
import org.apache.sshd.server.SshServer
import org.apache.sshd.server.channel.ChannelSession
import org.apache.sshd.server.command.Command
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.InputStream
import java.io.OutputStream
import java.security.KeyPairGenerator
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit

/** No OS shell or external system: the in-process server reads exactly three fixture bytes. */
class AndroidSshPtyLoopbackTest {
    @Test(timeout = 55_000)
    fun pinnedPtySendsInputRendersByteReplyResizesAndCloses() {
        val key = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val pin = KeyUtils.getFingerPrint(BuiltinDigests.sha256, key.public)
        val requested = CompletableFuture<Triple<String?, String?, String?>>()
        val resized = CompletableFuture<Pair<String?, String?>>()
        val receipt = CompletableFuture<String>()
        val password = UUID.randomUUID().toString()
        val secret = password.toByteArray(Charsets.UTF_8)
        val server = SshServer.setUpDefaultServer()
        server.setHost("127.0.0.1")
        server.setPort(0)
        server.setKeyPairProvider(KeyPairProvider.wrap(key))
        server.setPasswordAuthenticator { user, value, _ -> user == "fixture" && value == password }
        server.setShellFactory { FixtureShell(requested, resized, receipt) }
        try {
            server.start()
            val endpoint = SshEndpoint.of("127.0.0.1", server.port)
            val transport = AndroidSshTransport(object : SshHostPins {
                override fun read(target: SshEndpoint): String? = if (target == endpoint) pin else null
                override fun compareAndSet(target: SshEndpoint, previous: String?, replacement: String): Boolean = false
            })
            SshTerminalSession { columns, rows ->
                transport.openTerminal(endpoint, "fixture", SshAuth.Password(secret), columns, rows)
            }.use { session ->
                session.start(SshTerminalSession.Size(80, 24))
                assertEquals(Triple("vt100", "80", "24"), requested.get(10, TimeUnit.SECONDS))
                runBlocking { withTimeout(10_000) { session.status.first { it == SshTerminalSession.Status.CONNECTED } } }
                session.resize(SshTerminalSession.Size(100, 32))
                assertEquals("100" to "32", resized.get(8, TimeUnit.SECONDS))
                assertTrue(session.send("abc"))
                assertEquals("abc", receipt.get(8, TimeUnit.SECONDS))
                runBlocking {
                    withTimeout(8_000) {
                        session.frame.first { f -> f.lines.first().joinToString("") { it.text }.startsWith("fixture:abc") }
                        session.status.first { it == SshTerminalSession.Status.CLOSED }
                    }
                }
            }
        } finally {
            secret.fill(0)
            server.stop(true)
        }
    }

    internal class FixtureShell(
        private val requested: CompletableFuture<Triple<String?, String?, String?>>,
        private val resized: CompletableFuture<Pair<String?, String?>>,
        private val receipt: CompletableFuture<String>,
    ) : Command {
        private lateinit var input: InputStream
        private lateinit var output: OutputStream
        private lateinit var exit: ExitCallback
        private var worker: Thread? = null

        override fun setInputStream(value: InputStream) { input = value }
        override fun setOutputStream(value: OutputStream) { output = value }
        override fun setErrorStream(value: OutputStream) = Unit
        override fun setExitCallback(value: ExitCallback) { exit = value }

        override fun start(channel: ChannelSession, env: Environment) {
            env.addSignalListener(SignalListener { _, _ ->
                val state = env.env
                resized.complete(state[Environment.ENV_COLUMNS] to state[Environment.ENV_LINES])
            }, Signal.WINCH)
            val state = env.env
            requested.complete(Triple(state[Environment.ENV_TERM], state[Environment.ENV_COLUMNS], state[Environment.ENV_LINES]))
            worker = Thread({
                try {
                    val received = input.readNBytes(3).toString(Charsets.UTF_8)
                    check(received == "abc")
                    receipt.complete(received)
                    output.write("fixture:abc\r\n".toByteArray(Charsets.UTF_8))
                    output.flush()
                    exit.onExit(0)
                } catch (failure: Exception) {
                    receipt.completeExceptionally(failure)
                    exit.onExit(1)
                }
            }, "rdpsync-pty-fixture").apply { isDaemon = true; start() }
        }

        override fun destroy(channel: ChannelSession) {
            worker?.interrupt()
        }
    }
}
