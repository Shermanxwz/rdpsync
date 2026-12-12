// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.jcraft.jsch.ChannelSftp
import java.io.IOException
import java.util.UUID
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runInterruptible

internal class SftpPath private constructor(private val parts: List<String>) {
    val label: String get() = if (parts.isEmpty()) "~" else "~/" + parts.joinToString("/")
    val parent: SftpPath? get() = if (parts.isEmpty()) null else SftpPath(parts.dropLast(1))

    fun child(name: String): SftpPath? {
        if (parts.size >= 24 || !safeName(name)) return null
        val list = parts + name
        return if (list.joinToString("/").toByteArray(Charsets.UTF_8).size > 2048) null else SftpPath(list)
    }

    fun under(home: String): String {
        require(home == "/" || (home.startsWith("/") && home.length <= 2048 &&
            home.removePrefix("/").split('/').all(::safeName)))
        return if (parts.isEmpty()) home else home.trimEnd('/') + "/" + parts.joinToString("/")
    }

    override fun equals(other: Any?): Boolean = other is SftpPath && parts == other.parts
    override fun hashCode(): Int = parts.hashCode()

    companion object {
        val Root = SftpPath(emptyList())
        fun safeName(name: String): Boolean = name.isNotEmpty() && name.length <= 255 &&
            name != "." && name != ".." && name.none {
                it.isISOControl() || Character.getType(it) == Character.FORMAT.toInt() || it in "/\\*?[]"
            }
    }
}

internal data class SftpItem(val name: String, val folder: Boolean, val link: Boolean, val byteSize: Long?)
internal data class SftpListing(val path: SftpPath, val items: List<SftpItem>, val limited: Boolean)

/** Counts all pushed rows, including rejected names, so a flood of bad names can't evade the cap. */
internal class SftpListingBudget(
    private val path: SftpPath,
    private val limit: Int = 200,
) {
    private val items = linkedMapOf<String, SftpItem>()
    private var count = 0
    private var limited = false
    init { require(limit in 1..200) }

    fun offer(item: SftpItem): Boolean {
        if (++count > limit) { limited = true; return false }
        if (SftpPath.safeName(item.name)) {
            items.putIfAbsent(item.name, item.copy(
                folder = item.folder && !item.link && path.child(item.name) != null,
                byteSize = item.byteSize?.takeIf { it >= 0 },
            ))
        }
        return true
    }

    fun result() = SftpListing(path,
        items.values.sortedWith(compareByDescending<SftpItem> { it.folder }.thenBy { it.name }), limited)
}

internal class SftpBrowseFailed : IOException("Could not browse the remote folder")

/** Listing only, no shell/exec, file download or other remote file operation. */
internal class SavedSftpDirectoryReader(
    private val loadCredential: (UUID) -> SshAuth?,
    private val transport: AndroidSshTransport,
) {
    constructor(secrets: LocalSshCredentialStore, transport: AndroidSshTransport) : this(secrets::load, transport)
    suspend fun list(profile: SshProfileWire, path: SftpPath): SftpListing = coroutineScope {
        val active = AtomicReference<SshConnection?>()
        val expired = java.util.concurrent.atomic.AtomicBoolean(false)
        // Independent watchdog stays alive if this route is canceled while JSch is blocking.
        val timer = CoroutineScope(Dispatchers.IO).launch {
            delay(24_000)
            expired.set(true)
            active.getAndSet(null)?.close()
        }
        try {
            runInterruptible(Dispatchers.IO) {
                val auth = loadCredential(UUID.fromString(profile.id)) ?: throw SshSavedCredentialRequired()
                val connection = try {
                    transport.connect(SshEndpoint.of(profile.host, profile.port), profile.username, auth)
                } finally {
                    when (auth) {
                        is SshAuth.Password -> auth.bytes.fill(0)
                        is SshAuth.PrivateKey -> { auth.encoded.fill(0); auth.passphrase?.fill(0) }
                    }
                }
                active.set(connection)
                try {
                    if (expired.get()) throw SftpBrowseFailed()
                    connection.withSftp { readDirectory(it, path) }.also { if (expired.get()) throw SftpBrowseFailed() }
                } finally {
                    if (active.compareAndSet(connection, null)) connection.close()
                }
            }
        } catch (cancel: kotlinx.coroutines.CancellationException) {
            throw cancel
        } catch (failure: Exception) {
            // JSch can translate an interrupted SFTP read into a protocol exception.
            // A closed preview must not publish an error or a new trust prompt.
            currentCoroutineContext().ensureActive()
            when (failure) {
                is HostPinRequired, is SshSavedCredentialRequired -> throw failure
                else -> throw SftpBrowseFailed()
            }
        } finally {
            timer.cancel()
            active.getAndSet(null)?.let { connection ->
                kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable + Dispatchers.IO) {
                    connection.close()
                }
            }
        }
    }

    private fun readDirectory(channel: ChannelSftp, path: SftpPath): SftpListing {
        val home = channel.realpath(".")
        val desired = path.under(home)
        // Reject symlink navigation and aliases. Server-side home access policy remains authoritative.
        if (channel.realpath(desired) != desired) throw SftpBrowseFailed()
        val attrs = channel.lstat(desired)
        if (!attrs.isDir || attrs.isLink) throw SftpBrowseFailed()
        val page = SftpListingBudget(path)
        channel.ls(desired) { row ->
            val facts = row.attrs
            if (page.offer(SftpItem(row.filename, facts.isDir, facts.isLink,
                    if (facts.isReg) facts.size else null))) ChannelSftp.LsEntrySelector.CONTINUE
            else ChannelSftp.LsEntrySelector.BREAK
        }
        return page.result()
    }
}
