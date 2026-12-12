// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import java.nio.file.Files
import java.nio.file.Path
import java.security.KeyPairGenerator
import java.util.UUID
import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.runBlocking
import org.apache.sshd.common.config.keys.KeyUtils
import org.apache.sshd.common.digest.BuiltinDigests
import org.apache.sshd.common.file.virtualfs.VirtualFileSystemFactory
import org.apache.sshd.common.keyprovider.KeyPairProvider
import org.apache.sshd.server.SshServer
import org.apache.sshd.server.session.ServerSession
import org.apache.sshd.sftp.common.SftpConstants
import org.apache.sshd.sftp.server.SftpEventListener
import org.apache.sshd.sftp.server.SftpSubsystemFactory
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

/** Only synthetic paths and credentials over a disposable loopback SFTP session. */
class SftpDirectoryReaderLoopbackTest {
    @get:Rule val temp = TemporaryFolder()

    @Test(timeout = 55_000)
    fun verifiesTrustBeforeAuthAndListsWithoutFollowingAliasesOrExceedingBudget() {
        val root = temp.newFolder("browse").toPath()
        val docs = Files.createDirectory(root.resolve("docs"))
        val crowded = Files.createDirectory(root.resolve("crowded"))
        Files.write(docs.resolve("note.txt"), byteArrayOf(1, 2, 3))
        Files.createSymbolicLink(root.resolve("alias"), Path.of("docs"))
        repeat(207) { Files.createFile(crowded.resolve("file-$it")) }

        val hostKey = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val knownPin = KeyUtils.getFingerPrint(BuiltinDigests.sha256, hostKey.public)
        val password = UUID.randomUUID().toString()
        val attempts = AtomicInteger()
        val server = SshServer.setUpDefaultServer()
        server.setHost("127.0.0.1")
        server.setPort(0)
        server.setKeyPairProvider(KeyPairProvider.wrap(hostKey))
        server.setFileSystemFactory(VirtualFileSystemFactory(root))
        server.setSubsystemFactories(listOf(SftpSubsystemFactory.Builder().build()))
        server.setPasswordAuthenticator { user, input, _ ->
            attempts.incrementAndGet()
            user == "fixture" && input == password
        }
        try {
            server.start()
            val id = UUID.randomUUID()
            val endpoint = SshEndpoint.of("127.0.0.1", server.port)
            var pin: String? = null
            val transport = AndroidSshTransport(object : SshHostPins {
                override fun read(target: SshEndpoint) = if (target == endpoint) pin else null
                override fun compareAndSet(target: SshEndpoint, previous: String?, replacement: String): Boolean = false
            })
            val profile = SshProfileWire(id.toString(), "fixture", "127.0.0.1", server.port,
                "fixture", "", emptyList(), "", "", 0)
            var issued: ByteArray? = null
            val reader = SavedSftpDirectoryReader({ input ->
                assertEquals(id, input)
                SshAuth.Password(password.toByteArray().also { issued = it })
            }, transport)
            val top = SftpPath.Root
            fun list(path: SftpPath) = runBlocking { reader.list(profile, path) }
            assertThrows(SshSavedCredentialRequired::class.java) {
                runBlocking { SavedSftpDirectoryReader({ null }, transport).list(profile, top) }
            }
            val first = assertThrows(HostPinRequired::class.java) { list(top) }
            assertEquals(knownPin, first.prompt.presentedFingerprint)
            assertEquals(0, attempts.get())
            assertTrue(checkNotNull(issued).all { it == 0.toByte() })
            pin = knownPin

            val listing = list(top)
            assertFalse(listing.limited)
            assertEquals(setOf("alias", "crowded", "docs"), listing.items.map { it.name }.toSet())
            assertTrue(listing.items.single { it.name == "docs" }.folder)
            val link = listing.items.single { it.name == "alias" }
            assertTrue(link.link)
            assertFalse(link.folder)
            assertThrows(SftpBrowseFailed::class.java) { list(checkNotNull(top.child("alias"))) }
            assertNull(top.child(".."))
            assertNull(top.child("../docs"))
            val note = list(checkNotNull(top.child("docs"))).items.single()
            assertEquals("note.txt", note.name)
            assertEquals(3L, note.byteSize)
            val wide = list(checkNotNull(top.child("crowded")))
            assertTrue(wide.limited)
            assertTrue(wide.items.size in 198..200)
            assertTrue(wide.items.all { !it.folder && !it.link && it.name.startsWith("file-") })
            assertTrue(checkNotNull(issued).all { it == 0.toByte() })
            assertTrue(attempts.get() > 0)
            assertArrayEquals(byteArrayOf(1, 2, 3), Files.readAllBytes(docs.resolve("note.txt")))
        } finally { server.stop(true) }
    }

    @Test(timeout = 50_000)
    fun cancelDuringReadDirClosesTransportBeforeTheServerReplies() {
        val root = temp.newFolder("blocked-browse").toPath()
        Files.createFile(root.resolve("fixture.txt"))
        val key = KeyPairGenerator.getInstance("RSA").apply { initialize(2048) }.generateKeyPair()
        val pin = KeyUtils.getFingerPrint(BuiltinDigests.sha256, key.public)
        val password = UUID.randomUUID().toString()
        val reading = CountDownLatch(1)
        val release = CountDownLatch(1)
        val closed = CountDownLatch(1)
        val factory = SftpSubsystemFactory.Builder().build().apply {
            addSftpEventListener(object : SftpEventListener {
                override fun received(session: ServerSession, type: Int, id: Int) {
                    if (type != SftpConstants.SSH_FXP_READDIR) return
                    session.addCloseFutureListener { closed.countDown() }
                    reading.countDown()
                    // Hold a real SFTP response until the assertions complete; never holds an OS shell.
                    if (!release.await(25, TimeUnit.SECONDS)) throw IOException("fixture gate expired")
                }
            })
        }
        val server = SshServer.setUpDefaultServer()
        server.setHost("127.0.0.1")
        server.setPort(0)
        server.setKeyPairProvider(KeyPairProvider.wrap(key))
        server.setFileSystemFactory(VirtualFileSystemFactory(root))
        server.setSubsystemFactories(listOf(factory))
        server.setPasswordAuthenticator { user, input, _ -> user == "fixture" && input == password }
        try {
            server.start()
            val endpoint = SshEndpoint.of("127.0.0.1", server.port)
            val transport = AndroidSshTransport(object : SshHostPins {
                override fun read(target: SshEndpoint): String? = if (target == endpoint) pin else null
                override fun compareAndSet(target: SshEndpoint, previous: String?, replacement: String): Boolean = false
            })
            val id = UUID.randomUUID()
            val reader = SavedSftpDirectoryReader({ SshAuth.Password(password.toByteArray()) }, transport)
            val profile = SshProfileWire(id.toString(), "fixture", "127.0.0.1", server.port,
                "fixture", "", emptyList(), "", "", 0)
            runBlocking {
                val result = async(Dispatchers.IO) { reader.list(profile, SftpPath.Root) }
                try {
                    assertTrue("server never received READDIR", reading.await(10, TimeUnit.SECONDS))
                    assertFalse("server has not sent a reply", result.isCompleted)
                    withTimeout(5_000) { result.cancelAndJoin() }
                    assertTrue(result.isCancelled)
                    assertTrue("SSH transport is still open", closed.await(5, TimeUnit.SECONDS))
                } finally {
                    release.countDown()
                }
            }
        } finally {
            release.countDown()
            server.stop(true)
        }
    }
}
