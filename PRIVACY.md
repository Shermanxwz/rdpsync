# Privacy

RdpSync uses local storage and user-selected infrastructure. There is no project-operated cloud service, analytics, advertising or crash-reporting SDK.

## Android local data

The app stores profile names, RDP host/port, username/domain/server name, preferred dimensions, display settings and per-profile certificate fingerprints. RDP and saved WebDAV passwords use Android Keystore-backed authenticated encryption; profile metadata and WebDAV URL/username remain readable within the app's private storage. Passwords exist in memory while needed. Details and migration/key-loss limitations are in [SECURITY.md](SECURITY.md).

SSH host metadata and trust fingerprints are stored locally. Saved SSH login material uses a device-bound Android Keystore key. A file selected for key import remains at its original location unless you remove it.

The Android connector records operation names and fixed error categories for native exceptions. System and third-party logs can still include device or network information. Review logs before sharing them.

Android backup and device-to-device transfer of application data are disabled. The 1.5.0 candidate uses the `com.rdp.sync` package. An earlier preview with a different package ID has separate storage. A build signed with a development key cannot update a release signed with a different key.

## Windows local data

Windows stores profiles and UI settings locally. The current Windows account protects saved logins using DPAPI. Profile names, endpoints, tags, account names, trust fingerprints and ordering remain sensitive metadata. A user or process with access to that account may read them. Other users cannot import DPAPI-protected data as a portable password vault. Older 1Remote stores can require fresh credentials.

New Windows RDP profiles keep clipboard, printers, drives, cameras, microphone, ports and smart cards off. A newly imported WebDAV or `.rdp` profile does not grant these permissions. Review existing profiles and any additional local RDP options before use. Previously saved local choices remain effective. Existing drives and drives attached later have separate controls. Selecting drives alone never grants general Plug and Play access. A file exported for existing drives can contain local drive letters.

The native terminal uses local xterm.js resources and WebView2. Terminal traffic goes to the chosen SSH server. The in-app SFTP preview lists directories in the remote home without downloading files or allowing writes. Legacy external runners have their own logging, settings and network behavior. Built-in command templates do not pass a saved password on the command line.

Application diagnostics record operation categories and call sites. Before sharing a report, check it and any screenshots for local data. Changes to diagnostics do not erase old logs, past screenshots or previously exported backups.

## Network data

Connections, sync and update checks have different destinations.

- Windows checks the latest RdpSync release on `api.github.com` when its version checker starts and once per hour by default. GitHub receives the request IP address and a fixed `RdpSync-release-check/1` user agent. This request contains no profile, session or account data. Select **Do not check for new version** in General settings to turn it off.
- SSH and SFTP contact the selected host. After the host key is verified, the server receives the login exchange and the commands or directory requests for that session. External clients and configured external databases can make additional connections.

- Android checks the selected RDP certificate against the local trust decision. Windows uses the system RDP control and its certificate policy. Check any identity warning with the server administrator.
- WebDAV authentication goes to the configured service. Clients can check and create missing parent collections on that service. They do not follow redirects or keep a shared WebDAV cookie jar. Use HTTPS. Connection settings are local. Editing the URL or username clears the password in the draft.
- Manual SSH sync can send names, host addresses, ports, usernames, groups, tags, icons, colors, order and stable IDs to `rdpsync_ssh_profiles.json`. Windows separates local-only profiles and the WebDAV account catalog. Android offers the local SSH list for manual reconciliation with the confirmed account. Check the destination and the list before confirming.
- SSH login passwords, passphrases, private keys, local key references and host trust are excluded from the sync format. Do not put secrets in names, tags or other metadata.
- Default profile-only sync uses `rdpsync_profiles.json`, including connection metadata but **omitting passwords**. Its download/import preserves matching local passwords.
- Explicit legacy/password-inclusive sync uses `rdpsync_devices.json` and includes plaintext RDP passwords. It is not end-to-end encrypted. The default mode does not delete or modify an existing legacy file; old copies may still contain passwords.
- WebDAV connection testing creates a uniquely named file with a random marker, reads it back and deletes it after verification. A failed check may leave a small probe in the collection.

Local render/network statistics support optional adaptive display quality; they are not uploaded to a project telemetry endpoint. Automated CI screenshots and logs use an isolated synthetic test desktop, not user servers.

## Android app-private Shared Space

The private sharing option exposes only the dedicated in-app space during a grant. Importing files copies their contents there. They can remain in the space between sessions. Read-only grants still allow the remote system to copy the data. A read/write grant also allows remote modification and deletion. Stop sharing before opening a different session. Revocation cannot retrieve a copy that has left the device.

## Phone Storage Redirection (`RdpSync on Android`)

Phone storage redirection is **off by default**. When you explicitly enable phone storage sharing and grant Android file access (`MANAGE_EXTERNAL_STORAGE` on Android 11+ or external storage permissions on Android 8–10), the remote desktop mounts your phone's external storage directories (`Download`, `DCIM`, `Documents`, `Pictures`, etc.) directly over RDPDR as **"RdpSync on Android" / "Android 上的 RdpSync"**.

- Only the user-selected RDP session receives drive redirection while enabled; no data is uploaded to any project-operated service.
- Read/write access allows remote session applications to directly read, create, modify, rename, and delete files in the redirected phone folders.
- Stopping sharing (**Stop sharing / 停止共享**) or disconnecting revokes future remote access for the session; already completed writes, deletions, or transmitted bytes cannot be recalled, and a stale drive icon may remain visible in the remote file manager until refreshed or reconnected.
- Note: Version 1.4.0 offered phone storage redirection. The 1.5.0 candidate also provides a separate app-private Shared Space.

## Explicit File Transfer (CLIPRDR Fallback)

RDPsync also retains optional, session-scoped file clipboard transfer to the selected RDP server as a fallback when you prefer not to redirect phone storage. It is off by default, does not watch Android's clipboard, synchronize text automatically, redirect a phone drive, or upload files to a project-operated service. Initial activation requires explicit reconnection; selecting files and publishing them are separate actions.

Only files selected through Android's document picker are read for sending. Private temporary snapshots retain the chosen names, lengths and contents while offered. The remote server can read a published snapshot until it is withdrawn or the session closes; closing the dialog alone does not withdraw it. Downloading remote file contents requires explicit confirmation after viewing the list, and writing outside private staging requires a separately selected export directory. No permanent document-access grant is requested.

Temporary file contents are not encrypted by the credential-storage feature. Normal teardown closes native file handles before cleanup; process interruption can leave app-private cache remnants until a later cleanup or Android cache eviction. Neither deletion nor cancellation is forensic erasure, and cancellation cannot recall bytes already received by the peer. Failed exports can leave a newly created incomplete file in the selected directory; existing destination files are not intentionally overwritten. Filenames, document URIs and raw provider exceptions must not be added to diagnostic logs.

Do not publish sync files, credentials, private hostnames or screenshots of private desktops in bug reports.
