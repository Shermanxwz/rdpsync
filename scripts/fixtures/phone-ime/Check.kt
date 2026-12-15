// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

/** Use the shipping metadata query and parser on the fixture's actual phone. */
fun main() {
    check(System.getenv("RUNNER_ENVIRONMENT") == "github-hosted")
    val process = ProcessBuilder("adb", "-e", "shell", ScrcpyEditorFocus.QUERY).start()
    val metadata = process.inputStream.bufferedReader().use { it.readText() }
    check(process.waitFor() == 0)
    val editor = ScrcpyEditorFocus.sample(metadata, 2_500)
    println("Editor signals $editor")
    val shouldOpen = editor.shouldOpen(null, null, true)
    if (!shouldOpen || !editor.canTakeOver(true)) {
        // The fixture is synthetic. Limit diagnostics to the filtered metadata.
        println(metadata.lines().take(12) + metadata.lines().takeLast(36))
        error("Did not transfer the editor to the controller")
    }
    check(!editor.shouldOpen(editor, editor.requestId, true))
    println("PASS controller recognized the tap exactly once")
}
