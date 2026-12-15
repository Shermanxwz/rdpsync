// SPDX-License-Identifier: MIT
package com.rdp.sync.scrcpy.player

/** Use the shipping metadata query and parser on the fixture's actual phone. */
private fun query(): String {
    val process = ProcessBuilder("adb", "-e", "shell", ScrcpyEditorFocus.QUERY).start()
    val metadata = process.inputStream.bufferedReader().use { it.readText() }
    check(process.waitFor() == 0)
    return metadata
}

fun main() {
    check(System.getenv("RUNNER_ENVIRONMENT") == "github-hosted")
    // Do not count the cold JVM or logcat startup as part of the tap.
    val before = ScrcpyEditorFocus.sample(query(), 0)
    println("ready")
    check(readLine() == "tap")
    var metadata = ""
    val started = System.nanoTime()
    var pending: ScrcpyEditorFocus.Sample? = null
    for (delay in listOf(105L, 160L, 340L, 340L, 340L, 340L, 340L)) {
        Thread.sleep(delay)
        metadata = query()
        val age = (System.nanoTime() - started) / 1_000_000L
        val deadline = if (pending == null) 2_400L else 4_000L
        val editor = ScrcpyEditorFocus.sample(metadata, (age + 85L).coerceAtMost(deadline), pending = pending)
        println("Editor signals $age ms $editor")
        if (age > deadline || !editor.follows(pending)) break
        if (editor.shouldOpen(before, before.requestId, true)) {
            if (!editor.canTakeOver(true)) {
                pending = editor
                continue
            }
            check(!editor.shouldOpen(editor, editor.requestId, true))
            println("PASS controller recognized the tap exactly once")
            return
        }
    }
    // The fixture is synthetic. Limit diagnostics to the filtered metadata.
    println(metadata.lines().take(12) + metadata.lines().takeLast(36))
    error("Did not transfer the editor to the controller")
}
