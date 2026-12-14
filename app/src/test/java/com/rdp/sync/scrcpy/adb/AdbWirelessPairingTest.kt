// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.adb

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.io.FileInputStream
import java.net.InetAddress
import java.security.KeyStore
import java.util.concurrent.Executors
import javax.crypto.AEADBadTagException
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket

class AdbWirelessPairingTest {
    @get:Rule val temp = TemporaryFolder()

    @Test
    fun spake2AgreesOnMatchingCodeAndDivergesOnMismatch() {
        val secret = "482910-exported-material".toByteArray(Charsets.UTF_8)
        val client = AdbSpake2.createClient(secret)
        val server = AdbSpake2.createServer(secret)

        val cMsg = client.generateMessage()
        val sMsg = server.generateMessage()
        assertEquals(32, cMsg.size)
        assertEquals(32, sMsg.size)

        val cKey = client.processMessage(sMsg)
        val sKey = server.processMessage(cMsg)
        assertArrayEquals(cKey, sKey)

        // Wrong code must derive a completely different key
        val badClient = AdbSpake2.createClient("000000-exported-material".toByteArray(Charsets.UTF_8))
        val badServer = AdbSpake2.createServer(secret)
        val badCMsg = badClient.generateMessage()
        val badSMsg = badServer.generateMessage()
        assertFalse(badClient.processMessage(badSMsg).contentEquals(badServer.processMessage(badCMsg)))
    }

    @Test(timeout = 30_000)
    fun tls13EndToEndPairingExchangesPeerInfoAndRejectsWrongCode() {
        val ksFile = File(temp.root, "pair-fixture.p12")
        val ksPass = "fixturepass"
        val keytool = File(System.getProperty("java.home"), "bin/keytool").absolutePath
        val proc = ProcessBuilder(
            keytool, "-genkeypair",
            "-alias", "adbpair",
            "-keyalg", "RSA", "-keysize", "2048",
            "-dname", "CN=adb-pairing-fixture",
            "-storetype", "PKCS12",
            "-keystore", ksFile.absolutePath,
            "-storepass", ksPass,
            "-validity", "1",
        ).redirectErrorStream(true).start()
        assertEquals("keytool failed: ${proc.inputStream.readBytes().toString(Charsets.UTF_8)}", 0, proc.waitFor())

        val ks = KeyStore.getInstance("PKCS12").apply {
            FileInputStream(ksFile).use { load(it, ksPass.toCharArray()) }
        }
        val kmf = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply {
            init(ks, ksPass.toCharArray())
        }
        val serverCtx = SSLContext.getInstance("TLSv1.3").apply { init(kmf.keyManagers, null, null) }
        val serverSock = serverCtx.serverSocketFactory.createServerSocket(
            0, 8, InetAddress.getByName("127.0.0.1")
        ) as SSLServerSocket
        serverSock.enabledProtocols = arrayOf("TLSv1.3")

        val sharedExported = ByteArray(64) { (it * 3 + 7).toByte() }
        val expectedCode = "654321"
        val deviceGuid = "adb-device-guid-fixture-01"
        val receivedClientPub = arrayOfNulls<ByteArray>(1)
        val exec = Executors.newCachedThreadPool()

        val serverTask = exec.submit {
            repeat(2) {
                val clientSock = serverSock.accept() as SSLSocket
                clientSock.use { tls ->
                    tls.startHandshake()
                    val spake = AdbSpake2.createServer(expectedCode.toByteArray(Charsets.UTF_8) + sharedExported)
                    val (t1, cMsg) = AdbWirelessPairing.readPacket(tls.inputStream)
                    require(t1 == AdbWirelessPairing.TYPE_SPAKE2_MSG)
                    val sMsg = spake.generateMessage()
                    AdbWirelessPairing.writePacket(tls.outputStream, AdbWirelessPairing.TYPE_SPAKE2_MSG, sMsg)
                    val aesKey = AdbWirelessPairing.hkdfSha256(spake.processMessage(cMsg), AdbWirelessPairing.HKDF_INFO, 16)
                    val (t2, encPeer) = AdbWirelessPairing.readPacket(tls.inputStream)
                    require(t2 == AdbWirelessPairing.TYPE_PEER_INFO)
                    try {
                        val decPeer = AdbWirelessPairing.gcmDecrypt(aesKey, 0L, encPeer)
                        val parsed = AdbWirelessPairing.decodePeerInfo(decPeer)
                        receivedClientPub[0] = parsed.data
                        val replyInfo = AdbWirelessPairing.encodePeerInfo(
                            AdbWirelessPairing.PEER_INFO_ADB_DEVICE_GUID,
                            deviceGuid.toByteArray(Charsets.UTF_8),
                        )
                        val encReply = AdbWirelessPairing.gcmEncrypt(aesKey, 0L, replyInfo)
                        AdbWirelessPairing.writePacket(tls.outputStream, AdbWirelessPairing.TYPE_PEER_INFO, encReply)
                    } catch (_: AEADBadTagException) {
                        // Wrong pairing code: close connection cleanly
                    }
                }
            }
        }

        try {
            val adbKey = AdbKeyPair.generate("pair@rdpsync")
            val pairing = AdbWirelessPairing(
                keyPair = adbKey,
                keyingMaterialProvider = TlsKeyingMaterialProvider { _, _, _ -> sharedExported },
            )

            // 1. Valid pairing code succeeds and exchanges PeerInfo
            val peerInfo = pairing.pair("127.0.0.1", serverSock.localPort, expectedCode)
            assertEquals(AdbWirelessPairing.PEER_INFO_ADB_DEVICE_GUID, peerInfo.type)
            assertEquals(deviceGuid, peerInfo.data.toString(Charsets.UTF_8))
            assertArrayEquals(adbKey.adbPublicKeyPayload().dropLast(1).toByteArray(), receivedClientPub[0])

            // 2. Wrong pairing code fails cleanly
            assertThrows(Exception::class.java) {
                pairing.pair("127.0.0.1", serverSock.localPort, "111111")
            }
        } finally {
            serverSock.close()
            exec.shutdownNow()
            runCatching { serverTask.get() }
        }
    }
}
