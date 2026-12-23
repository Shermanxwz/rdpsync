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

Both clients use only the [VeNCrypt 0.2 subtypes](https://github.com/rfbproto/rfbproto/blob/master/rfbproto.rst#vencrypt).

| Transport | None | VNC | Plain |
| --- | ---: | ---: | ---: |
| TLS | 257 | 258 | 259 |
| X509 | 260 | 261 | 262 |

All six subtypes require a TLS leaf certificate. Verify its SHA-256 fingerprint independently before accepting it. Changes require explicit review. A pinned endpoint cannot silently downgrade to another security type. Anonymous TLS without a certificate and standard unencrypted Plain (256) are unsupported. Trust applies to the configured endpoint even when the tunnel uses a temporary local port.

Extended Clipboard carries UTF-8 text when negotiated. For classic ServerCutText, both clients try strict UTF-8 first and decode the entire message as ISO-8859-1 (Latin-1) if the byte sequence is invalid. Classic ClientCutText still sends Latin-1. Clipboard text is capped at 1 MiB. Read-only mode blocks outbound input and clipboard writes.

The [TrollVNC input mapping](https://github.com/owngoal-dev/TrollVNC#key-input-mapping) uses the right button for Home and the middle button for power. With the iPhone preset, **Paste** explicitly sends the local text even when automatic sync is off. It then sends Command+V (Super+V) after a short delay. Enable Extended Clipboard on the server for Unicode text.

## 1.7.0 session controls

Android and Windows use the same schema 1 profiles for iPhone, macOS, Linux and Windows. Session overrides, measured quality, cursor images, screen layouts and retry state stay in memory. Neither document gains a field or changes its canonical order.

- **Resolution.** Generic and Linux profiles request a matching desktop by default. macOS starts with resizing off. iPhone and read-only sessions never request it. After the server advertises a screen list with ExtendedDesktopSize, a settled viewport (350 ms) can issue SetDesktopSize (251). The client requests a single screen using the first advertised ID and flags, with even dimensions between 320 and 4096 pixels. Both differences below 16 pixels count as a match. Only one request can be pending at the server. A refusal disables further requests until reconnect. Local zoom and the on-screen keyboard do not change the target.
- **Quality.** An in-session selection sends SetEncodings without reconnecting. Auto starts balanced. With Fence RTT at most 45 ms and at least 12 FPS it favors high quality. Above 130 ms or at most 2 FPS during delivery it favors low data. Other samples favor balanced. A change requires two consecutive observations and a four-second cooldown between switches. The Tight JPEG quality and compression hints are 8/3, 6/5 and 3/8 respectively for high, balanced and low data. Servers decide how to encode each update.
- **Pointer and statistics.** Cursor rectangles (−239) carry a hotspot, 32-bit pixels and a row-padded transparency mask. The limit is 256 × 256. An empty shape clears the image. Android draws it in trackpad mode. Windows shows it over the interactive frame. Open the Android edge menu or hover over Windows connection info for resolution, FPS, RTT, encoding and quality.
- **Files.** Files (SFTP) resolves the saved SSH UUID separately from the desktop and uses the SSH host’s login and host key checks. Its filesystem can differ from the VNC target. Windows file drops only open the adjacent file manager. No file contents or transfer state enter WebDAV. VNC read-only mode controls the desktop. SFTP permissions come from the SSH account.
- **Clipboard and recovery.** Android checks for new local text on connection and after focus returns when sync is enabled and the desktop is writable. Remote text is never sent straight back. After the first image, transport loss can trigger retries after 1, 2, 4, 8 and 12 seconds. New pixels reset the budget. Login, trust, TLS and protocol errors, missing SSH hosts and explicit cancellation stop automatic recovery.

**1.7.0 双端会话说明**

iPhone、Mac、Linux 和 Windows 共用原生 VNC 客户端。WebDAV 仍使用 schema 1。临时画质、调档结果、屏幕布局、光标和重连状态均不写入同步文件。通用和 Linux 默认启用自适应远端分辨率，macOS 默认关闭，iPhone 和只读模式不会发起调整。远端拒绝后本次连接停止请求。

在 Android 磁吸菜单或 Windows 工具栏可切换画质并查看分辨率、帧率、往返延迟、编码和实际画质。自动模式按延迟与画面到达频率调档。远端光标随画面缩放。启用剪贴板同步后，Android 在窗口重新获得焦点时检查新文字。已出画的会话断网后依次等待 1、2、4、8、12 秒，可立即重连或取消。认证、证书和主机密钥错误不会自动重试。

「文件传输 (SFTP)」使用关联的 SSH 主机、登录信息和主机密钥校验。文件所在主机可能与 VNC 目标不同。Windows 拖入文件仅打开文件管理器，上传仍需手动选择。VNC 只读仅限制桌面交互，文件权限由 SSH 账号决定。

## Verification

The shared loopback server exercises protocol versions, Classic and Apple login, TLS confirmation and replacement, SSH forwarding, all advertised image encodings, desktop resize acceptance and refusal, live quality changes with Fence echoes, cursor masks and size limits, keyboard and pointer events, and clipboard exchange. Cross-client tests exchange both WebDAV documents and compare canonical bytes. Hosted Android and Windows UI tests exercise the platform decoders and native session surfaces. Hardware acceptance should cover a rotating iOS display, both macOS login methods, clipboard round trips and a certificate change on a real server.
