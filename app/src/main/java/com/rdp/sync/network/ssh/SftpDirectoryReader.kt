// SPDX-License-Identifier: MIT
package com.rdp.sync.network.ssh

import com.jcraft.jsch.ChannelSftp
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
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

internal data class SftpItem(
    val name: String,
    val folder: Boolean,
    val link: Boolean,
    val byteSize: Long?,
    val permissions: Int? = null,
)

internal data class SftpListing(val path: SftpPath, val items: List<SftpItem>, val limited: Boolean)

internal fun formatUnixPermissions(mode: Int, isDir: Boolean = false): String {
    val m = mode and 0x1FF
    return String(charArrayOf(
        if (isDir) 'd' else '-',
        if ((m and 0b100_000_000) != 0) 'r' else '-',
        if ((m and 0b010_000_000) != 0) 'w' else '-',
        if ((m and 0b001_000_000) != 0) 'x' else '-',
        if ((m and 0b000_100_000) != 0) 'r' else '-',
        if ((m and 0b000_010_000) != 0) 'w' else '-',
        if ((m and 0b000_001_000) != 0) 'x' else '-',
        if ((m and 0b000_000_100) != 0) 'r' else '-',
        if ((m and 0b000_000_010) != 0) 'w' else '-',
        if ((m and 0b000_000_001) != 0) 'x' else '-',
    ))
}

internal fun formatOctalPermissions(mode: Int): String = String.format("%04o", mode and 0x1FF)

internal fun parseOctalPermissions(input: String): Int? {
    val trimmed = input.trim()
    if (trimmed.isEmpty() || trimmed.length > 4 || trimmed.any { it !in '0'..'7' }) return null
    return trimmed.toIntOrNull(8)?.takeIf { it in 0..0x1FF }
}

internal fun formatReadableSize(bytes: Long): String = when {
    bytes < 1024 -> "$bytes B"
    bytes < 1024 * 1024 -> String.format("%.1f KB", bytes / 1024.0)
    bytes < 1024L * 1024 * 1024 -> String.format("%.1f MB", bytes / (1024.0 * 1024.0))
    else -> String.format("%.2f GB", bytes / (1024.0 * 1024.0 * 1024.0))
}

internal class SftpListingBudget(private val path: SftpPath, private val limit: Int = 200) {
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
                permissions = item.permissions?.let { it and 0x1FF },
            ))
        }
        return true
    }

    fun result() = SftpListing(
        path,
        items.values.sortedWith(compareByDescending<SftpItem> { it.folder }.thenBy { it.name }),
        limited,
    )
}

internal class SftpBrowseFailed : IOException("Could not browse the remote folder")
internal class SftpFileTooLargeException : IOException("File exceeds inline edit size limit")

internal const val SFTP_MAX_INLINE_EDIT_BYTES = 2 * 1024 * 1024L

internal class SavedSftpDirectoryReader(
    private val loadCredential: (UUID) -> SshAuth?,
    private val transport: AndroidSshTransport,
) {
    constructor(secrets: LocalSshCredentialStore, transport: AndroidSshTransport) : this(secrets::load, transport)

    suspend fun list(profile: SshProfileWire, path: SftpPath): SftpListing =
        withSftpChannel(profile, 24_000) { readDirectory(it, path) }

    suspend fun readTextFile(profile: SshProfileWire, path: SftpPath, name: String): String =
        withSftpChannel(profile, 30_000) { channel ->
            val target = resolveSafeChild(channel, path, name)
            val attrs = channel.lstat(target)
            if (attrs.isDir || attrs.isLink) throw SftpBrowseFailed()
            if (attrs.size > SFTP_MAX_INLINE_EDIT_BYTES) throw SftpFileTooLargeException()
            val out = ByteArrayOutputStream()
            channel.get(target, out)
            out.toString(Charsets.UTF_8.name())
        }

    suspend fun writeTextFile(profile: SshProfileWire, path: SftpPath, name: String, content: String) {
        withSftpChannel(profile, 30_000) { channel ->
            val target = resolveSafeChild(channel, path, name)
            channel.put(ByteArrayInputStream(content.toByteArray(Charsets.UTF_8)), target, ChannelSftp.OVERWRITE)
        }
    }

    suspend fun downloadFile(profile: SshProfileWire, path: SftpPath, name: String, output: OutputStream) {
        withSftpChannel(profile, 120_000) { channel ->
            val target = resolveSafeChild(channel, path, name)
            val attrs = channel.lstat(target)
            if (attrs.isDir || attrs.isLink) throw SftpBrowseFailed()
            channel.get(target, output)
            output.flush()
        }
    }

    suspend fun uploadFile(profile: SshProfileWire, path: SftpPath, name: String, input: InputStream) {
        withSftpChannel(profile, 120_000) { channel ->
            val target = resolveSafeChild(channel, path, name)
            channel.put(input, target, ChannelSftp.OVERWRITE)
        }
    }

    suspend fun createDirectory(profile: SshProfileWire, path: SftpPath, name: String) {
        withSftpChannel(profile, 24_000) { channel ->
            channel.mkdir(resolveSafeChild(channel, path, name))
        }
    }

    suspend fun renameItem(profile: SshProfileWire, path: SftpPath, oldName: String, newName: String) {
        withSftpChannel(profile, 24_000) { channel ->
            channel.rename(resolveSafeChild(channel, path, oldName), resolveSafeChild(channel, path, newName))
        }
    }

    suspend fun chmodItem(profile: SshProfileWire, path: SftpPath, name: String, permissions: Int) {
        require(permissions in 0..0x1FF) { "Invalid Unix permissions" }
        withSftpChannel(profile, 24_000) { channel ->
            channel.chmod(permissions, resolveSafeChild(channel, path, name))
        }
    }

    suspend fun deleteItem(profile: SshProfileWire, path: SftpPath, name: String, recursive: Boolean = true) {
        withSftpChannel(profile, 60_000) { channel ->
            deleteRemotePath(channel, resolveSafeChild(channel, path, name), recursive)
        }
    }

    private suspend fun <T> withSftpChannel(
        profile: SshProfileWire,
        timeoutMs: Long,
        operation: (ChannelSftp) -> T,
    ): T = coroutineScope {
        val active = AtomicReference<SshConnection?>()
        val expired = java.util.concurrent.atomic.AtomicBoolean(false)
        val timer = CoroutineScope(Dispatchers.IO).launch {
            delay(timeoutMs)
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
                    connection.withSftp(operation).also { if (expired.get()) throw SftpBrowseFailed() }
                } finally {
                    if (active.compareAndSet(connection, null)) connection.close()
                }
            }
        } catch (cancel: kotlinx.coroutines.CancellationException) {
            throw cancel
        } catch (failure: Exception) {
            currentCoroutineContext().ensureActive()
            when (failure) {
                is HostPinRequired, is SshSavedCredentialRequired, is SftpFileTooLargeException -> throw failure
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

    private fun resolveSafeDirectory(channel: ChannelSftp, path: SftpPath): String {
        val home = channel.realpath(".")
        val desired = path.under(home)
        if (channel.realpath(desired) != desired) throw SftpBrowseFailed()
        val attrs = channel.lstat(desired)
        if (!attrs.isDir || attrs.isLink) throw SftpBrowseFailed()
        return desired
    }

    private fun resolveSafeChild(channel: ChannelSftp, path: SftpPath, name: String): String {
        if (!SftpPath.safeName(name)) throw SftpBrowseFailed()
        return resolveSafeDirectory(channel, path).trimEnd('/') + "/" + name
    }

    private fun deleteRemotePath(channel: ChannelSftp, target: String, recursive: Boolean, depth: Int = 0) {
        if (depth > 32) throw SftpBrowseFailed()
        val attrs = channel.lstat(target)
        if (attrs.isDir && !attrs.isLink) {
            if (recursive) {
                val children = mutableListOf<String>()
                channel.ls(target) { entry ->
                    if (entry.filename != "." && entry.filename != "..") children.add(entry.filename)
                    ChannelSftp.LsEntrySelector.CONTINUE
                }
                for (childName in children) deleteRemotePath(channel, target.trimEnd('/') + "/" + childName, true, depth + 1)
            }
            channel.rmdir(target)
        } else {
            channel.rm(target)
        }
    }

    private fun readDirectory(channel: ChannelSftp, path: SftpPath): SftpListing {
        val desired = resolveSafeDirectory(channel, path)
        val page = SftpListingBudget(path)
        channel.ls(desired) { row ->
            val facts = row.attrs
            if (page.offer(SftpItem(
                    name = row.filename,
                    folder = facts.isDir,
                    link = facts.isLink,
                    byteSize = if (facts.isReg) facts.size else null,
                    permissions = facts.permissions and 0x1FF,
                ))) ChannelSftp.LsEntrySelector.CONTINUE
            else ChannelSftp.LsEntrySelector.BREAK
        }
        return page.result()
    }
}
