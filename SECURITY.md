# Security Policy

## Reporting a Vulnerability

Report the app version, operating system version and minimal reproduction steps. Do not include passwords, tokens, private keys, private server addresses or screenshots containing personal desktop content. Use the repository's private vulnerability reporting option if available; public issues should contain only non-sensitive information.

## Windows and SSH identity checks

The Windows client uses the installed RDP ActiveX control. Confirm unexpected certificate warnings independently. The Android certificate policy below is specific to the FreeRDP client.

SSH host fingerprints are device-local. First use and key changes require one explicit trust decision. The confirmation shows the SHA-256 fingerprint, plus the previous value on a change. Compare it with the server console before accepting. Reconnecting to a matching key uses the saved login directly. Windows protects credentials with DPAPI for the current account. Android uses Android Keystore. Both depend on the security of the signed-in device.

SSH defaults to `rdpsync_ssh_profiles.json`, which only accepts host metadata. Enabling credential sync selects `rdpsync_ssh_devices.json`. **It stores plaintext SSH login passwords, private keys and passphrases.** Check the HTTPS destination and the account before confirming. Grant file and backup access only to people who may use those logins. Trusted host fingerprints and local key paths always remain device-local. Switching modes leaves the previous file intact. See [SSH sync behavior](docs/SSH_SYNC_PROTOCOL.md) for overwrite, deletion and conflict handling.

## Android RDP server identity

- TLS certificate verification is mandatory. Legacy non-TLS RDP security is disabled, including compatibility mode.
- A first connection is rejected **before authentication** until the user explicitly trusts the displayed SHA-256 certificate fingerprint. Compare it using a separate trusted channel with the server administrator. Clicking trust without checking does not protect against a first-connection attacker.
- Trust is bound to the saved profile, canonical host, port and effective server name. Every connection checks the exact leaf-certificate fingerprint, including CA-valid certificates. Pins are local and are not synchronized.
- A changed certificate is rejected and requires a new explicit decision with an old/new fingerprint warning. There is no automatic trust of changed certificates or redirected/gateway endpoints.
- Trust-on-first-use pinning is not an enterprise PKI/revocation-management system. Legitimate certificate renewals require deliberate reapproval.

### Checking the fingerprint independently

Ask the administrator, through an already trusted channel or the server console, for the **leaf certificate actually bound to the direct RDP listener**. Export only its public certificate as a single DER-encoded `.cer` file; do not export or share a private key/PFX. Microsoft documents [public certificate export](https://learn.microsoft.com/en-us/powershell/module/pki/export-certificate) and [RDP listener certificate selection](https://learn.microsoft.com/en-us/troubleshoot/windows-server/remote/remote-desktop-listener-certificate-configurations).

On a trusted Windows computer, hash that DER file using [certutil](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/certutil#-hashfile):

```bat
certutil -hashfile "rdp-server.cer" SHA256
```

Compare all 64 hexadecimal characters with the app. Windows' usual 40-character SHA-1 thumbprint is **not** this SHA-256 fingerprint. Hashing PEM text, a root certificate or a PFX file gives a different value. Do not accept a change merely because the displayed host/name looks familiar; investigate and verify it independently first. This procedure does not require changing the server's certificate or policy.

## Android local credentials

RDP passwords and the saved WebDAV password are encrypted with a device-bound Android Keystore AES-256-GCM key and a fresh random IV. Profile metadata, usernames and certificate fingerprints are not secrets encrypted by this feature. Passwords are necessarily available in process memory while connecting or explicitly exporting them; protection against a compromised/rooted device is not claimed.

Existing Room plaintext password rows are migrated transactionally and idempotently. WebDAV preference migration uses a durable atomic commit. Encryption or storage failures retain recoverable original data rather than silently writing empty passwords. If a key is lost or ciphertext is damaged, the profile remains visible but connecting/exporting its password is blocked; deliberately re-enter the password in Edit. The app does not delete or silently rotate keys to "repair" data.

Android backup/data transfer of app data is disabled because device-bound encrypted credentials cannot be restored independently of their key. Existing plaintext may remain in historical SQLite pages/WAL, filesystem snapshots or previously exported backups; field encryption is **not** forensic erasure. Do not uninstall the old app as a migration step.

## WebDAV Sync

- The default profile-only mode reads/writes **`rdpsync_profiles.json`**, with passwords omitted. It never rewrites or deletes an older `rdpsync_devices.json` file.
- Legacy/password-inclusive sync is a separate explicit choice. It reads/writes **`rdpsync_devices.json`**, including plaintext passwords, after an on-screen warning. Old app versions understand only this legacy file. These two files are intentionally independent; select the intended source explicitly.
- RDP merge uses `If-None-Match: *` for a missing file and `If-Match` for a strong ETag. A rejected write stops the merge before the client imports rows or changes their order. Reload the file before trying again. Explicit Upload overwrites the selected file. On older servers with weak or missing validators, or servers that ignore preconditions, coordinate edits on one device at a time. Remote writes and local database updates are separate operations.
- Password omission does not mean an empty password. Import retains the matching local credential using connection/account identity; unmatched local profiles are retained. New passwordless profiles retain a durable “password missing” state and cannot silently log in with an empty password. Explicit empty passwords in a password-inclusive import retain their meaning.
- This is **not end-to-end encrypted sync**. HTTPS protects transport, not against the WebDAV administrator or an exposed remote backup. Use HTTPS and a trusted endpoint; protect or remove old secret-bearing backups yourself when appropriate.

## Build and Remaining Boundaries

The current Android candidate uses `com.rdp.sync`. Pull requests build with a development signer and cannot replace a release signed with a different key. Earlier preview packages had separate application IDs. Keep any installation that contains required local data. Windows CI generates interop references and exercises a disposable desktop without publishing binaries.

RDP uploads write the selected file as a whole. Coordinate edits across devices. An HTTPS server account, backup reader or compromised device can read a legacy password export. When possible use the profile-only file and enter credentials locally.

The pinned FreeRDP/OpenSSL build, tests and known coverage limits are documented in [verification notes](docs/VERIFICATION.md). Neither automated emulator testing nor these security improvements constitute a complete security audit or Microsoft Windows App parity certification.

## Optional File Clipboard Boundary

File transfer is off by default, separately negotiated after deliberate consent, and limited to regular-file snapshots. Drive/home-directory redirection remains disabled. Native code receives immutable read-only file descriptors, not peer-selected local paths. Incoming names, counts, lengths, tokens, stream IDs and ranges are validated; stale offers and unsolicited bodies are rejected. Android exports require a proven newly created child of the selected tree, never an existing file. Providers that cannot establish this relationship fail closed.

The initial outbound file-data admission budget is 32 MiB **per connection lifetime**, with a separate finite 1 MiB metadata/control-response budget. Rereads consume allowance; cancellation and re-offering do not restore it. Limits are checked before admitting CLIPRDR output, rather than inferring socket drain from queued-byte counters. Abuse/exhaustion can terminate transfer or the connection instead of generating unbounded error replies. This is not a claim that total native, TLS, codec and Android memory is 8 MiB or that admitted bytes have reached durable remote storage.

Private staging has file/count/disk-space limits and is not the credential-encrypted store. User cancellation is cooperative and cannot undo remote copies; native leases are closed before local snapshot cleanup. Export errors may leave only a newly created partial copy, with the complete staged source retained until session end. Process death, hostile document providers and filesystem remnants remain relevant boundaries; see [privacy notes](PRIVACY.md). Folder trees and large-file parity are deliberately outside this initial implementation.


## Android storage permissions

Phone storage redirection requires a separate grant. It can expose every directory allowed by Android storage permissions. Prefer the private space for a small selection of files, or the explicit clipboard transfer for a single exchange. An Android permission alone does not start an RDP share.

## Android app-private Shared Space

The new filesystem device is confined to a persistent app-private workspace, not
a server-selected path or direct SAF tree. A custom RDPDR implementation uses a
single root-relative no-follow broker for remote operations and local file
management. Read-only is the default explicit grant; read/write also permits
remote rename/deletion inside that space. Grants are endpoint-bound and
connection-scoped, not stored in profiles or restored with navigation state.
A stopped grant cannot be reused by an automatic compatibility reconnect.

Picker and confirmation selections use broker-owned handles, including pinned
import parents and export/mutation objects. Concurrent path replacement must not
change the selected object. Local export snapshots deny conflicting writers;
imports publish exclusively without replacing an existing name. This is not a
generic live read/write Android folder provider. Unsupported filesystem operations
return errors rather than pretending success; see the
[native protocol contract](docs/SHARED_DRIVE_NATIVE.md).

Drive transport output uses an exact-source-pinned read-only pending-buffer
accessor under FreeRDP's existing write lock. It does not weaken TLS verification,
authentication or redirect policy. All incremental queue/memory limits and the
actual stalled-peer test boundary are documented in the contract; no total-RSS
or unlimited-storage claim is made. Malformed/flooded traffic can fail closed;
ordinary storage exhaustion does not intentionally disconnect the desktop.

Workspace files are not protected by the password encryption layer and are not
automatically backed up. Explicit export is the recovery mechanism. Cancellation
and unlinking are not forensic erasure, and bytes already delivered to a remote
computer cannot be revoked. Final runtime acceptance for this new device remains
pending until its exact-commit CI evidence is recorded.
