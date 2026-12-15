// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import com.rdp.sync.network.ssh.SshAuth
import java.util.UUID

/**
 * Coordinates metadata-only 3-way WebDAV sync (`rdpsync_scrcpy_profiles.json`) and
 * opt-in password WebDAV sync (`rdpsync_scrcpy_devices.json`).
 */
class ScrcpySyncCoordinator(
    private val readState: () -> ScrcpyLocalSyncState,
    private val writeState: (ByteArray) -> Unit,
    private val loadCredential: (UUID) -> SshAuth?,
    private val saveCredential: (UUID, SshAuth) -> Unit,
    private val forgetCredential: (UUID) -> Unit,
) {
    fun syncProfiles(
        dav: ScrcpyProfileDav,
        scopeTarget: String,
        davUsername: String,
        mode: ScrcpySyncMode = ScrcpySyncMode.MERGE,
    ): ScrcpyManualSyncResult {
        val current = readState()
        val scope = scrcpyDavAncestorScope(scopeTarget, davUsername)
        val snapshot = dav.loadProfiles(replaceDamaged = mode == ScrcpySyncMode.UPLOAD && current.profiles.isNotEmpty())
        val tx = prepareScrcpyManualSync(current, scope, snapshot, mode)
        val encoded = ScrcpyLocalStateCodec.encode(tx.state)
        if (tx.push) {
            try {
                dav.saveProfiles(tx.state.profiles, tx.snapshot)
            } catch (conflict: ScrcpyDavConflict) {
                throw conflict
            } catch (_: ScrcpyDavFailure) {
                throw ScrcpyManualSyncWriteUncertain()
            }
        }
        try {
            writeState(encoded)
        } catch (failure: Exception) {
            if (tx.push) throw ScrcpyManualSyncWriteUncertain()
            throw failure
        }
        return ScrcpyManualSyncResult(
            profiles = tx.state.profiles,
            uploaded = tx.push,
        )
    }

    fun syncWithPasswords(
        dav: ScrcpyProfileDav,
        mode: ScrcpySyncMode = ScrcpySyncMode.MERGE,
    ): ScrcpyManualSyncResult {
        val current = readState()
        val batch = ScrcpyPasswordBatch(
            load = loadCredential,
            save = saveCredential,
            forget = forgetCredential,
        )
        return syncScrcpyPasswords(
            current = current,
            dav = dav,
            mode = mode,
            batch = batch,
            persist = writeState,
        )
    }
}
