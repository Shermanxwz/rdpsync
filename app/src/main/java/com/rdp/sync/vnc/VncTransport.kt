// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import android.content.Context
import com.rdp.sync.network.ssh.AndroidSshTransport
import com.rdp.sync.network.ssh.LocalSshCredentialStore
import com.rdp.sync.network.ssh.LocalSshHostPins
import com.rdp.sync.network.ssh.LocalSshProfiles
import com.rdp.sync.network.ssh.SshAuth
import com.rdp.sync.network.ssh.SshConnectionFailed
import com.rdp.sync.network.ssh.SshEndpoint
import com.rdp.sync.network.ssh.SshHostPins
import com.rdp.sync.network.ssh.SshProfileWire
import java.io.IOException
import java.util.UUID

internal class VncJumpLoginRequired(val label: String) : IOException("需要 SSH 登录凭据")
internal class VncJumpFailed(val label: String) : IOException("SSH 连接失败")

internal fun VncProfile.linkedHost(hosts: List<SshProfileWire>): SshProfileWire? =
    if (tunneled) hosts.singleOrNull { it.id == sshProfileId } else null

internal object VncTransport {
    fun run(context: Context, profile: VncProfile, client: VncClient, temporary: String?) {
        profile.validate()
        if (!profile.tunneled) return client.run()
        val jump = profile.linkedHost(LocalSshProfiles(context).list())
            ?: throw VncProtocolError("找不到关联的 SSH 主机，请先同步 SSH 列表", VncProtocolError.Reason.MISSING_SSH)
        val label = "${jump.name} · ${jump.username}@${jump.host}:${jump.port}"
        val endpoint = SshEndpoint.of(jump.host, jump.port)
        val auth = temporary?.let { SshAuth.Password(it.toByteArray()) }
            ?: LocalSshCredentialStore(context).load(UUID.fromString(jump.id)) ?: throw VncJumpLoginRequired(label)
        try {
            tunnel(profile, client, endpoint, jump.username, auth, LocalSshHostPins(context))
        } catch (e: SshConnectionFailed) {
            if (e.transport) throw IOException("SSH 连接中断")
            throw VncJumpFailed(label)
        }
    }

    internal fun tunnel(profile: VncProfile, client: VncClient, endpoint: SshEndpoint, username: String,
                        auth: SshAuth, pins: SshHostPins) {
        val connection = try { AndroidSshTransport(pins).connect(endpoint, username, auth) }
        finally {
            when (auth) {
                is SshAuth.Password -> auth.bytes.fill(0)
                is SshAuth.PrivateKey -> { auth.encoded.fill(0); auth.passphrase?.fill(0) }
            }
        }
        connection.use {
            it.openLocalPortForward(profile.host, profile.port).use { port -> client.run(port.localHost, port.localPort) }
        }
    }
}
