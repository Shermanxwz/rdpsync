package com.rdp.sync.network.ssh

import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import okio.Buffer
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class SshProfileDavTest {
    private val valid = SshProfileCodec.encode(emptyList())

    @Test fun missingFileUsesAtomicCreateAndTouchesOnlySshFile() {
        MockWebServer().use { s ->
            s.start()
            s.enqueue(MockResponse().setResponseCode(404))
            s.enqueue(MockResponse().setResponseCode(201))
            s.enqueue(MockResponse().setBody(valid))
            val dav = SshProfileDav(s.url("/profiles/").toString(), "fake", "synthetic")
            val snapshot = dav.load()
            assertTrue(snapshot.canUpdate)
            dav.save(emptyList(), snapshot)
            assertEquals("/profiles/rdpsync_ssh_profiles.json", s.takeRequest().path)
            val put = s.takeRequest()
            assertEquals("PUT", put.method)
            assertEquals("*", put.getHeader("If-None-Match"))
            assertNull(put.getHeader("If-Match"))
            assertEquals(valid, put.body.readUtf8())
        }
    }

    @Test fun concurrentEditIsNotReplayedAsUnconditionalWrite() {
        MockWebServer().use { s ->
            s.start()
            s.enqueue(MockResponse().setBody(valid).addHeader("ETag", "\"original\""))
            s.enqueue(MockResponse().setResponseCode(412))
            val dav = SshProfileDav(s.url("/").toString(), "fake", "synthetic")
            val snapshot = dav.load()
            assertThrows(SshDavConflict::class.java) { dav.save(emptyList(), snapshot) }
            s.takeRequest()
            assertEquals("\"original\"", s.takeRequest().getHeader("If-Match"))
            assertEquals(2, s.requestCount)
        }
    }

    @Test fun snapshotCannotBeUsedByAnotherAccountInstance() {
        MockWebServer().use { s ->
            s.start()
            s.enqueue(MockResponse().setResponseCode(404))
            val one = SshProfileDav(s.url("/").toString(), "one", "synthetic")
            val two = SshProfileDav(s.url("/").toString(), "two", "synthetic")
            val snapshot = one.load()
            assertThrows(SshDavReadOnly::class.java) { two.save(emptyList(), snapshot) }
            assertEquals(1, s.requestCount)
        }
    }

    @Test fun rechecksAnExistingFileWithoutAStrongTagAndUsesAnyFreshStrongTag() {
        for ((initial, latest, expected) in listOf(
            Triple(null, null, "*"), Triple("W/\"old\"", "W/\"new\"", "*"), Triple(null, "\"latest\"", "\"latest\""),
        )) MockWebServer().use { s ->
            s.enqueue(MockResponse().setBody(valid).apply { initial?.let { addHeader("ETag", it) } })
            s.enqueue(MockResponse().setBody(valid).apply { latest?.let { addHeader("ETag", it) } })
            s.enqueue(MockResponse().setResponseCode(204))
            s.enqueue(MockResponse().setBody(valid))
            val dav = SshProfileDav(s.url("/").toString(), "fake", "synthetic")
            val snapshot = dav.load()
            assertTrue(snapshot.canUpdate)
            dav.save(emptyList(), snapshot)
            assertEquals(4, s.requestCount)
            repeat(2) {
                val read = s.takeRequest()
                assertEquals("GET", read.method)
                assertEquals("no-cache, no-store", read.getHeader("Cache-Control"))
                assertEquals("/rdpsync_ssh_profiles.json", read.path)
            }
            val put = s.takeRequest()
            assertEquals("PUT", put.method)
            assertEquals(expected, put.getHeader("If-Match"))
            assertNull(put.getHeader("If-None-Match"))
        }
    }

    @Test fun missingChangedOrInvalidRecheckCannotOverwriteTheOriginal() {
        for (response in listOf(
            MockResponse().setResponseCode(404),
            MockResponse().setBody(valid + "\n"),
            MockResponse().setBody(valid).addHeader("ETag", "invalid"),
        )) MockWebServer().use { s ->
            s.enqueue(MockResponse().setBody(valid).addHeader("ETag", "W/\"weak\""))
            s.enqueue(response)
            s.enqueue(MockResponse().setResponseCode(204))
            val dav = SshProfileDav(s.url("/").toString(), "fake", "synthetic")
            val snapshot = dav.load()
            assertThrows(SshDavConflict::class.java) { dav.save(emptyList(), snapshot) }
            assertEquals(2, s.requestCount)
            repeat(2) { assertEquals("GET", s.takeRequest().method) }
        }
    }

    @Test fun recheckFailureIsReportedBeforeAnyWriteIsAttempted() {
        MockWebServer().use { s ->
            s.enqueue(MockResponse().setBody(valid))
            s.enqueue(MockResponse().setResponseCode(503))
            val dav = SshProfileDav(s.url("/").toString(), "fake", "synthetic")
            val existing = dav.load()
            assertThrows(SshDavReadOnly::class.java) { dav.save(emptyList(), existing) }
            assertEquals(2, s.requestCount)
            repeat(2) { assertEquals("GET", s.takeRequest().method) }
        }
    }

    @Test fun malformedAndMultipleTagsNeverAuthorizeAWrite() {
        for (tags in listOf(listOf("W/invalid"), listOf("*"), listOf("\"a\"", "\"b\""))) MockWebServer().use { s ->
            s.enqueue(MockResponse().setBody(valid).apply { tags.forEach { addHeader("ETag", it) } })
            val dav = SshProfileDav(s.url("/").toString(), "fake", "synthetic")
            val snapshot = dav.load()
            assertFalse(snapshot.canUpdate)
            assertThrows(SshDavReadOnly::class.java) { dav.save(emptyList(), snapshot) }
            assertEquals(1, s.requestCount)
        }
    }

    @Test fun nonTruncatingServerPadsShorterWritesRepairsDuplicateSuffixAndRecoversOnUpload() {
        val rawFile = java.util.concurrent.atomic.AtomicReference<ByteArray?>(null)
        val tamperReadBack = java.util.concurrent.atomic.AtomicBoolean(false)
        MockWebServer().use { s ->
            s.dispatcher = object : Dispatcher() {
                override fun dispatch(request: RecordedRequest): MockResponse = when (request.method) {
                    "GET" -> {
                        val cur = rawFile.get() ?: return MockResponse().setResponseCode(404)
                        val buf = Buffer().write(cur)
                        if (tamperReadBack.get()) buf.writeUtf8("x")
                        MockResponse().setResponseCode(200).addHeader("ETag", "\"v1\"").setBody(buf)
                    }
                    "PUT" -> {
                        val incoming = request.body.readByteArray()
                        val prev = rawFile.get()
                        rawFile.set(if (prev != null && prev.size > incoming.size) {
                            prev.copyOf().also { System.arraycopy(incoming, 0, it, 0, incoming.size) }
                        } else incoming)
                        MockResponse().setResponseCode(204)
                    }
                    else -> MockResponse().setResponseCode(405)
                }
            }
            s.start()
            val dav = SshProfileDav(s.url("/").toString(), "fake", "synthetic")
            val rowA = SshProfileWire(UUID.randomUUID().toString(), "Primary Host", "a.invalid", 22, "tester", "", emptyList(), "", "", 0)
            val rowB = SshProfileWire(UUID.randomUUID().toString(), "Long Secondary Host Name", "b.invalid", 22, "tester", "ops", listOf("prod"), "", "", 1)

            dav.save(listOf(rowA, rowB), dav.load())
            val initialSize = checkNotNull(rawFile.get()).size

            dav.save(listOf(rowA), dav.load())
            val padded = checkNotNull(rawFile.get())
            assertEquals(initialSize, padded.size)
            assertEquals(' '.code.toByte(), padded.last())
            assertEquals(listOf(rowA), dav.load().profiles)

            val clean = String(padded, Charsets.UTF_8).trimEnd(' ').toByteArray(Charsets.UTF_8)
            rawFile.set(clean + clean.copyOfRange(clean.size - 6, clean.size))
            val dupSnap = dav.load()
            assertTrue(dupSnap.needsRepair)
            assertEquals(listOf(rowA), dupSnap.profiles)

            rawFile.set(padded + "}broken-tail".toByteArray(Charsets.UTF_8))
            assertThrows(SshDavFailure::class.java) { dav.load(replaceDamaged = false) }
            val recovery = dav.load(replaceDamaged = true)
            assertTrue(recovery.needsRepair)
            dav.save(listOf(rowA), recovery)
            assertEquals(listOf(rowA), dav.load().profiles)

            tamperReadBack.set(true)
            val beforeFail = dav.load(replaceDamaged = true)
            assertThrows(SshDavFailure::class.java) { dav.save(listOf(rowA), beforeFail) }
        }
    }
}
