// SPDX-License-Identifier: MIT
package com.rdp.sync.network

import java.io.IOException
import org.junit.Assert.assertEquals
import org.junit.Test

class RdpDiagnosticsTest {
    @Test fun onlyFixedCategoriesAppearInDiagnosticsEvenWhenFailuresContainPrivateData() {
        val detail = "fixture-user@host.invalid /private/fixture-dir sample-login"
        val error = IllegalStateException(detail, IOException(detail))
        error.addSuppressed(SecurityException(detail))
        assertEquals("state", rdpFailureCategory(error))
        assertEquals("无法创建远程桌面会话（阶段：state）", rdpFailureMessage(error))
        assertEquals("permission", rdpFailureCategory(SecurityException(detail)))
        assertEquals("native-library", rdpFailureCategory(UnsatisfiedLinkError(detail)))
        assertEquals("io", rdpFailureCategory(IOException(detail)))
        assertEquals("memory", rdpFailureCategory(OutOfMemoryError(detail)))
        assertEquals("runtime", rdpFailureCategory(object : Throwable() {
            override val message: String get() = throw AssertionError("No exception text should be read")
        }))
    }
}
