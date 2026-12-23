# VNC profiles and WebDAV sync, schema 1

Open **VNC** and use its WebDAV menu on both clients. Choose the same folder, account and mode. If a device uses an SSH tunnel, sync its SSH host separately. The UUID has to resolve to a local SSH profile before the connection can start.

## Files and limits

| File | `format` | Maximum UTF-8 bytes | Root members, in writer order |
| --- | --- | ---: | --- |
| `rdpsync_vnc_profiles.json` | `rdpsync-vnc-profiles` | 2,097,152 | `format`, `schema`, `profiles` |
| `rdpsync_vnc_devices.json` | `rdpsync-vnc-devices` | 4,194,304 | `format`, `schema`, `profiles`, `passwords` |

Each request targets exactly one document. Both use integer `schema` 1 and up to 500 profiles. The metadata portion must also fit the metadata limit in password mode. The default document has no credential fields. Opting in writes **plaintext VNC or macOS login passwords** to the second document. Anyone with access to the file or a backup can read them. Returning to metadata mode leaves earlier uploads in place. SSH credentials, private keys, passphrases, certificate pins, host keys, local window geometry and sync history stay on the device.

An empty metadata document is valid.

```json
{"format":"rdpsync-vnc-profiles","schema":1,"profiles":[]}
```

The password document adds a required `passwords` object. Each member name is the exact UUID of a profile in this file. Each value is a string of 1–4,096 UTF-8 bytes. An empty map is valid. Keep secrets out of names, groups and tags.

## Profile encoding

All 16 members are required. The following table gives their canonical order. Character limits count UTF-16 code units. Text fields reject control characters. A UUID uses 36 lowercase hexadecimal and hyphen characters in the 8-4-4-4-12 layout.

| Member | Type and constraints |
| --- | --- |
| `id` | Unique UUID |
| `name` | Nonblank string, up to 128 |
| `connectionMode` | `direct` or `ssh_tunnel` |
| `host` | IPv4, bare IPv6 or a DNS name up to 253 ASCII characters. Each DNS label has 1–63 letters, digits or internal hyphens. A final dot is allowed. Keep the port separate. A tunnel resolves the target from the SSH server. |
| `port` | Integer 1–65535 |
| `sshProfileId` | JSON null for direct connections, SSH profile UUID for a tunnel |
| `username` | String up to 128. Empty selects password-only login when available. |
| `targetOs` | `generic`, `ios`, `macos` or `linux` |
| `viewOnly` | Boolean |
| `scaleMode` | `fit`, `fill` or `original` |
| `qualityPreset` | `auto`, `balanced`, `high` or `low` |
| `clipboardSync` | Boolean, off for a new profile |
| `inputMode` | `touch` or `trackpad`. Windows preserves this Android preference. |
| `group` | String up to 128 |
| `tags` | Array of up to 32 nonblank strings, each up to 64 |
| `sortOrder` | Integer 0–1,000,000 |

Writers use compact UTF-8 with no BOM or final newline, decimal integers and lowercase JSON booleans. They escape quotes and backslashes with a backslash, and U+0000–U+001F as lowercase four-digit Unicode escapes. Other characters are emitted directly, including supplementary characters. Sort profiles by numeric `sortOrder`, then ordinal UUID. Preserve tag order. Sort password keys by ordinal UUID. Readers reject extra, duplicate, missing or mistyped members, invalid UTF-8 and duplicate IDs.

A UUID is bound to its exact connection mode, host, port, SSH profile ID and username. Clients remember a digest of this tuple even after deletion. Rebinding fails before any remote write or local credential association. Create a new profile when moving to another endpoint or login. Legacy Windows database cards remain local.

## Reconciliation

Each device keeps an encrypted common snapshot per destination document and WebDAV account. It includes metadata and comparison digests for secrets. History is bounded to eight scopes and 4,096 endpoint bindings. Reaching the limit fails the operation without evicting a trust decision.

| Operation | Result |
| --- | --- |
| Merge | For each UUID, accept matching values or the only side changed since the common snapshot. Deletion propagates when the other side is unchanged. Divergent edits, including edit versus delete, stop the operation. Metadata and passwords are compared independently. |
| Upload | Replace the selected cloud document with the local set after endpoint and version checks. |
| Download | Prefer incoming rows and any supplied passwords. Keep local-only rows and passwords missing from the import. Leave the remote document unchanged. |

On first merge the common snapshot is empty. Disjoint profiles combine, while different values for the same UUID require resolution. A missing remote file after a previous sync or during download is a conflict. A metadata-only import retains local credentials for surviving UUIDs. The clients prepare the encrypted local update before uploading and commit it atomically after a successful write. An interrupted connection after PUT can leave the outcome uncertain. Fetch again before deciding how to reconcile.

## Transport and concurrency

Use a private HTTPS collection. HTTP is allowed only for loopback fixtures. Clients refuse redirects, scope each read to its document and account, enforce byte limits and request an uncached representation.

1. GET the selected document. For a new file use `If-None-Match: *` on PUT.
2. With a strong ETag, use that exact value in `If-Match`.
3. With a weak or missing ETag, repeat the GET and compare SHA-256 of the entire original byte sequence, including password-only changes. Abort if the representation changed or became unavailable. Use the new strong ETag if present, otherwise use `If-Match: *`. The wildcard checks existence only. Concurrent writers can still race between the final GET and PUT, so use one writer at a time on such servers.
4. Treat inconsistent version information as read-only. A precondition failure stops the upload. Clients never retry with an unconditional overwrite.

Android stores the catalog under no-backup storage with Android Keystore AES-GCM. Windows uses a current-user DPAPI envelope. Both keep local trust decisions separate from sync.

## Session interoperability

The clients speak RFB 3.3, 3.7 and 3.8 and reply with 3.8 to the Apple 003.889 banner. Set a system username for Apple ARD or VeNCrypt Plain. Classic VNC uses only the first eight password bytes. Neither Classic VNC nor Apple ARD protects subsequent framebuffer traffic on its own. Use a verified SSH tunnel or certificate-bearing VeNCrypt for untrusted networks.

The default mapping follows the [RFB VeNCrypt extension](https://github.com/rfbproto/rfbproto/blob/master/rfbproto.rst#vencrypt). Some numbering conventions overlap. Only select the compatibility option for a server explicitly using the second row.

| Numbering | X509None | X509Vnc | X509Plain | TLSNone | TLSVnc | TLSPlain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard 0.2 | 260 | 261 | 262 | 257 | 258 | 259 |
| Explicit compatibility option | 258 | 259 | 260 | 256 | 257 | 261 |

Both modes require a TLS leaf certificate. Verify its SHA-256 fingerprint independently before accepting it. Changes require explicit review. A pinned endpoint cannot silently downgrade to another security type. Anonymous TLS without a certificate and standard unencrypted Plain (256) are unsupported. Trust applies to the configured endpoint even when the tunnel uses a temporary local port.

Extended Clipboard carries UTF-8 text when negotiated. For classic ServerCutText, both clients try strict UTF-8 first and decode the entire message as ISO-8859-1 (Latin-1) if the byte sequence is invalid. Classic ClientCutText still sends Latin-1. Clipboard text is capped at 1 MiB. Read-only mode blocks outbound input and clipboard writes. The [TrollVNC input mapping](https://github.com/owngoal-dev/TrollVNC#key-input-mapping) uses the right button for Home and the middle button for power.

## Verification

The shared loopback server exercises protocol versions, Classic and Apple login, TLS confirmation and replacement, SSH forwarding, all advertised image encodings, changes of desktop size, keyboard and pointer events, and clipboard exchange. Cross-client tests exchange both WebDAV documents and compare canonical bytes. Hosted Android and Windows UI tests exercise the platform decoders and native session surfaces. Hardware acceptance should cover a rotating iOS display, both macOS login methods, clipboard round trips and a certificate change on a real server.
