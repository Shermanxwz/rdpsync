# SSH profile and credential sync

The two clients share a directory with older RDP clients. RDP uses `rdpsync_profiles.json` or the legacy `rdpsync_devices.json`. SSH uses `rdpsync_ssh_profiles.json` by default and `rdpsync_ssh_devices.json` for explicit credential transfers (passwords and private keys). A client that only understands RDP can keep updating RDP data without replacing SSH records.

## Metadata document

UTF-8 JSON, schema 1, at most 1 MiB and 500 profiles. The top-level keys must be exactly `schema`, `format` and `profiles`. The format is `rdpsync-ssh-profiles`. Each profile must contain exactly these keys.

| Fields | Meaning |
| --- | --- |
| `id` | Stable lowercase UUID generated on the client |
| `name`, `host`, `port`, `username` | Display name and login endpoint |
| `group`, `tags`, `icon`, `color` | Presentation metadata, up to 32 tags |
| `sortOrder` | Integer order with the ID as a deterministic tie-breaker |

[Android codec](../app/src/main/java/com/rdp/sync/network/ssh/SshProfileWire.kt) and [Windows codec](../windows/Ui/Service/Sync/SshProfileWire.cs) enforce field types and bounds. Keep secrets out of every text field. Authentication material, private-key references, host trust and file-sharing grants have no wire fields.

## Metadata-only sync

1. Choose merge, upload or download from the SSH list. Both clients can sync the local list directly with the configured WebDAV account. The Windows **账号资料库** view also opens an existing account-specific catalog separately.
2. Fetch the file without following redirects. Identify the last accepted common snapshot by destination and account. Password rotation keeps the same identity. The Windows local list stores the most recent metadata snapshot with an account digest. A different account starts a new merge history.
3. Merge reconciles against the common snapshot. Upload replaces the selected remote list. Download updates matching IDs and retains local-only rows. The new common snapshot contains only rows present on the server. Reject conflicting edits, a missing previously observed document or reuse of a UUID for a different endpoint. To change a bound host, port or user, create a new profile.
4. Create with `If-None-Match: *`. For updates, use the strong ETag from the download in `If-Match`. If the server sends no ETag or a valid weak tag, repeat the uncached GET and compare SHA-256 hashes of the exact response bodies, including passwords when selected. Stop if the file disappeared, changed or returned malformed or duplicate ETags. If the bytes still match, use the new strong ETag when available or `If-Match: *` to require an existing file. The wildcard cannot detect another edit between the second GET and the PUT. Sync one device at a time on these servers. If a write may have completed without a local commit, check the server and reconcile again.
5. First use shows the presented key. Changes show the old and new fingerprints together. A single acceptance resumes the requested terminal or SFTP session. Returning to a matching key uses the saved login directly.

## Optional credential sync (passwords and private keys)

The [Android](../app/src/main/java/com/rdp/sync/network/ssh/SshDeviceDocument.kt) and [Windows](../windows/Ui/Service/Sync/SshDeviceDocument.cs) codecs use a separate UTF-8 JSON document of up to 4 MiB. The fields are `schema` (integer 1), `format` (`rdpsync-ssh-devices`), `profiles` (the same array and limits as above), `passwords` (a map from profile ID to **plaintext** login password), and optional `privateKeys` (a map from profile ID to `{ "key": "<UTF-8 OpenSSH/PEM private key>", "passphrase": "<optional non-empty UTF-8 passphrase>" }`). When no private keys are present, `privateKeys` is omitted for backward compatibility with older clients; both omitted and `{}` decode identically. Each password must have a matching ID and contain 1 to 4096 UTF-8 bytes. Each private key must have a matching ID, contain 1 to 65536 UTF-8 bytes with a supported OpenSSH/PEM private key header (`BEGIN OPENSSH PRIVATE KEY`, `BEGIN PRIVATE KEY`, `BEGIN ENCRYPTED PRIVATE KEY`, `BEGIN RSA PRIVATE KEY`, `BEGIN EC PRIVATE KEY`, or `BEGIN DSA PRIVATE KEY`), and an optional non-empty passphrase of up to 4096 UTF-8 bytes. Unknown entry fields and the same profile ID appearing in both `passwords` and `privateKeys` are rejected. Up to 500 entries per credential map are allowed. Local key file paths, host trust fingerprints, and WebDAV credentials have no wire fields.

Choose the same password option on both devices and check the WebDAV account in settings. Both clients validate immutable ID bindings and use the conditional write rules above. Each file has independent ETags. The metadata sync ancestor contains no passwords.

| Operation | Behavior |
| --- | --- |
| Merge | Combine the lists by UUID. Prefer local metadata and saved credentials (password or private key), filling gaps from the other copy. |
| Upload | Replace the remote document with the selected catalog, including removal of remote-only entries. |
| Download | Update matching profiles and credentials (allowing password and private key mutual replacement when the remote supplies a credential) and add new ones. Keep local-only hosts and existing local credentials when remote omits a host's credential. |

A local deletion or a metadata-only sync leaves the password file untouched. To remove a remote password, clear it locally and explicitly upload the intended catalog. Merging while another copy still holds that password can restore it. Rotate any exposed credentials and check server version history and backups separately.

The Windows editor and downloads use current-user DPAPI even before a first connection for both passwords and synced private keys. The pending record is bound to the catalog, profile ID, endpoint and username. After host verification and successful authentication the local record is bound to the verified host key. Android stores downloaded passwords and private keys with the existing Android Keystore credential store. Both clients check the saved host key before authentication.

## Verification

[CrossClientLoopbackTest](../app/src/test/java/com/rdp/sync/network/ssh/CrossClientLoopbackTest.kt) uses production protocol sources in both runtimes. A disposable WebDAV peer accepts a Kotlin write, a .NET update and a Kotlin read. The .NET client authenticates with the downloaded password and verifies the downloaded private key and passphrase. Kotlin authenticates with the replacement password and verifies the replacement private key and passphrase from .NET. Tests also exercise stale writes, endpoint trust, terminal I/O, resize and read-only SFTP. The Windows desktop and Android instrumentation workflows separately exercise the installed client stacks. See [verification](VERIFICATION.md) for scope.
