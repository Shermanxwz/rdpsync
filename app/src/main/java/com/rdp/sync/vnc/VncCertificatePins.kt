// SPDX-License-Identifier: MIT
package com.rdp.sync.vnc

import android.content.Context
import com.rdp.sync.security.CertificateChallengeSnapshot
import com.rdp.sync.security.CertificateEndpoint
import com.rdp.sync.security.CertificateTrustPolicy
import com.rdp.sync.security.CertificateTrustStore
import com.rdp.sync.security.PendingCertificateTrust
import java.io.IOException
import java.util.UUID

internal class VncPinRequired(val pending: PendingCertificateTrust) : IOException("VNC TLS 证书需要确认")

internal class VncCertificatePins(private val store: CertificateTrustStore, profile: VncProfile) : VncCertificateVerifier {
    // Keep the complete UUID and SSH route in the authority. A forwarded ephemeral port is never a pin key.
    private val endpoint by lazy {
        requireNotNull(CertificateEndpoint.of(0, profile.host, profile.port,
            "${profile.id}.${profile.sshProfileId ?: "direct"}.vnc.invalid"))
    }
    private val nonce = UUID.randomUUID().toString()
    override val pinned get() = store.fingerprint(endpoint) != null

    override fun verify(fingerprint: String) {
        val old = store.fingerprint(endpoint)
        if (old == fingerprint) return
        val challenge = CertificateChallengeSnapshot(1, fingerprint, "", "", endpoint.host, endpoint.port,
            endpoint.effectiveServerName, if (old == null) "untrusted" else "changed")
        throw VncPinRequired(checkNotNull(CertificateTrustPolicy.propose(endpoint, nonce, challenge, old)))
    }

    fun approve(pending: PendingCertificateTrust) =
        store.approve(pending, endpoint, nonce, pending.challenge)

    companion object {
        fun local(context: Context, profile: VncProfile): VncCertificatePins {
            val prefs = context.getSharedPreferences("vnc-certificates", Context.MODE_PRIVATE)
            return VncCertificatePins(CertificateTrustStore(object : CertificateTrustStore.Storage {
                override val namespace = "vnc-certificates"
                override fun read(key: String) = prefs.getString(key, null)
                override fun write(key: String, value: String) = prefs.edit().putString(key, value).commit()
            }), profile)
        }
    }
}
