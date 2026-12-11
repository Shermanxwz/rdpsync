package com.rdp.sync.network.ssh

import org.junit.Assert.*
import org.junit.Test

class SshProfileCodecTest {
    private val fixture = """{"schema":1,"format":"rdpsync-ssh-profiles","profiles":[{"id":"300824fd-5358-4b29-9bb7-82d0ffc875de","name":"双端测试","host":"ssh.example.invalid","port":2222,"username":"CaseSensitive","group":"Lab","tags":["manual"],"icon":"terminal","color":"teal","sortOrder":3}]}"""

    @Test fun portableFixtureRoundTrips() {
        val profiles = SshProfileCodec.decode(fixture)
        assertEquals(2222, profiles.single().port)
        assertEquals("CaseSensitive", profiles.single().username)
        assertEquals(profiles, SshProfileCodec.decode(SshProfileCodec.encode(profiles)))
    }

    @Test fun rejectsUnexpectedSecretWithoutEchoAndDoesNotTreatLegacyRdpAsSsh() {
        val secret = "synthetic-do-not-echo"
        val err = assertThrows(IllegalArgumentException::class.java) {
            SshProfileCodec.decode(fixture.replace("\"icon\"", "\"password\":\"$secret\",\"icon\""))
        }
        assertFalse(err.stackTraceToString().contains(secret))
        assertThrows(IllegalArgumentException::class.java) {
            SshProfileCodec.decode("""{"schema":1,"devices":[{"host":"rdp.example.invalid","port":3389}]}""")
        }
    }
}
