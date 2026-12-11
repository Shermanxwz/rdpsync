// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import org.junit.Assert.*
import org.junit.Test

class SshDavConfirmationTargetTest {
    @Test fun canonicalFileAndExactAccountAreShown() {
        val configured = requireNotNull(SshDavConfirmationTarget.from("https://EXAMPLE.invalid:443/share/rdpsync_profiles.json", "dav-user"))
        assertEquals("https://example.invalid/share/rdpsync_ssh_profiles.json", configured.fileUrl)
        assertEquals("dav-user", configured.username)
        assertEquals(configured, SshDavConfirmationTarget.from("https://example.invalid/share/", "dav-user"))
        assertEquals(configured, SshDavConfirmationTarget.from("https://example.invalid/share/rdpsync_ssh_profiles.json", "dav-user"))
        assertNotEquals(configured, SshDavConfirmationTarget.from("https://example.invalid/share/", "other-user"))
    }

    @Test fun refusesUrlCredentialsQueriesFragmentsAndAllHttpInProductionDisplay() {
        for (url in listOf("http://127.0.0.1:8000/share/", "http://example.invalid/share/",
            "https://embedded@example.invalid/share/", "https://example.invalid/share/?token=secret",
            "https://example.invalid/share/#fragment")) assertNull(SshDavConfirmationTarget.from(url, "dav-user"))
        assertNull(SshDavConfirmationTarget.from("https://example.invalid/share/", "user:secret"))
    }
}
