// SPDX-License-Identifier: MIT
package com.rdp.sync.network

import java.io.IOException

/** Callers supply a fixed operation name. Never pass the throwable itself to Logcat. */
internal fun rdpFailureCategory(failure: Throwable): String = when (failure) {
    is SecurityException -> "permission"
    is IOException -> "io"
    is LinkageError -> "native-library"
    is OutOfMemoryError -> "memory"
    is IllegalArgumentException -> "argument"
    is IllegalStateException -> "state"
    else -> "runtime"
}

internal fun rdpFailureMessage(failure: Throwable): String =
    "无法创建远程桌面会话（阶段：" + rdpFailureCategory(failure) + "）"
