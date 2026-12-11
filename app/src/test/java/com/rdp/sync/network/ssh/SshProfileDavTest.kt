package com.rdp.sync.network.ssh

import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.Assert.*
import org.junit.Test

class SshProfileDavTest {
    private val valid = SshProfileCodec.encode(emptyList())

    @Test fun missingFileUsesAtomicCreateAndTouchesOnlySshFile() {
        MockWebServer().use { s ->
            s.start()
            s.enqueue(MockResponse().setResponseCode(404))
            s.enqueue(MockResponse().setResponseCode(201))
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

    @Test fun weakTagDoesNotAuthorizeAWrite() {
        MockWebServer().use { s ->
            s.start()
            s.enqueue(MockResponse().setBody(valid).addHeader("ETag", "W/\"weak\""))
            val dav = SshProfileDav(s.url("/").toString(), "fake", "synthetic")
            val snapshot = dav.load()
            assertFalse(snapshot.canUpdate)
            assertThrows(SshDavReadOnly::class.java) { dav.save(emptyList(), snapshot) }
            assertEquals(1, s.requestCount)
        }
    }
}
