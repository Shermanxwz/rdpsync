# SSH profile sync in the 1.5.0 candidate

The two clients share a directory with older RDP clients. RDP uses `rdpsync_profiles.json` or the legacy `rdpsync_devices.json`. SSH uses its own `rdpsync_ssh_profiles.json` resource. A client that only understands RDP can keep updating RDP data without replacing SSH records.

## Document

UTF-8 JSON, schema 1, at most 1 MiB and 500 profiles. The top-level keys must be exactly `schema`, `format` and `profiles`. The format is `rdpsync-ssh-profiles`. Each profile must contain exactly these keys.

| Fields | Meaning |
| --- | --- |
| `id` | Stable lowercase UUID generated on the client |
| `name`, `host`, `port`, `username` | Display name and login endpoint |
| `group`, `tags`, `icon`, `color` | Presentation metadata, up to 32 tags |
| `sortOrder` | Integer order with the ID as a deterministic tie-breaker |

[Android codec](../app/src/main/java/com/rdp/sync/network/ssh/SshProfileWire.kt) and [Windows codec](../windows/Ui/Service/Sync/SshProfileWire.cs) enforce field types and bounds. Keep secrets out of every text field. Authentication material, private-key references, host trust and file-sharing grants have no wire fields.

## Manual operation

1. Confirm the displayed file URL and account. Android reconciles its local list with the confirmed account. Windows has a local-only catalog and separate account catalogs. Copy a local record into the intended catalog before syncing.
2. Fetch the file without following redirects. Identify the last accepted common snapshot by destination and account. A password rotation does not create a new identity.
3. Reconcile against the common snapshot. Reject conflicting changes, a missing previously observed document or reuse of a UUID for a different endpoint. To change a bound host, port or user, create a new profile.
4. Create with `If-None-Match: *` or update with `If-Match` and the strong ETag from that exact read. A conflict or an unavailable validator prevents a blind overwrite. If a write may have completed without a local commit, check the server and explicitly reconcile again.
5. Verify SSH host trust independently on each device. Unknown or changed keys require a user decision before authentication. Native terminals and directory listings use local credentials.

The WebDAV operator can see and change metadata. Conditional writes require server enforcement. Neither the SSH document nor either RDP file is an encrypted credential vault. Portable SSH credential sync is intentionally disabled. Any future vault needs a separate design and review covering key restoration, wrong passwords, loss, tampering and interrupted writes.

## Verification

[CrossClientLoopbackTest](../app/src/test/java/com/rdp/sync/network/ssh/CrossClientLoopbackTest.kt) uses production protocol sources in both runtimes. A disposable WebDAV peer accepts a Kotlin write, a .NET update and a Kotlin read. Tests also exercise stale writes, endpoint trust, terminal I/O, resize and read-only SFTP. The Windows desktop and Android instrumentation workflows separately exercise the installed client stacks. See [verification](VERIFICATION.md) for scope.
