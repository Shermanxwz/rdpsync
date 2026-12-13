# RdpSync for Android and Windows

RdpSync manages remote desktop connections, SSH terminals and read-only SFTP browsing. Both clients can work locally. To share profiles and card order between devices, give them the same private HTTPS WebDAV collection. No public database listener is required.

**Builds and downloads.** See [releases](https://github.com/Shermanxwz/rdpsync/releases) for signed Android APKs and Windows portable packages. SSH password sync requires 1.5.1 or later on both devices. [Version 1.5.0](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.5.0) supports SSH metadata sync only.

## Features

- Android uses Jetpack Compose and FreeRDP. Windows uses .NET 9 WPF, the system RDP ActiveX control, a local SQLite database and a tabbed desktop.
- Both clients support local RDP cards, custom order, SSH profile groups, search, host-key review and an interactive terminal. The SSH catalog is separate from legacy RDP profiles.
- Windows uses SSH.NET and a locally packaged xterm.js page in WebView2. The new SSH catalog does not require PuTTY. Optional external runners remain separately installed.
- See [verification and limitations](docs/VERIFICATION.md), [the SSH wire format](docs/SSH_SYNC_PROTOCOL.md) and [privacy](PRIVACY.md).

## Connect two devices

1. Create a private HTTPS WebDAV collection. Use a dedicated application password and limit access to that collection.
2. Open WebDAV settings on each device, enter the same directory and account and test the connection. Changing either field clears the password in the editor. Save the new settings explicitly.
3. For RDP, upload the first device’s profiles. On the other device, download or merge them. Matching local passwords survive a profile-only import. Merge checks for changes when the server supplies a strong ETag. Avoid simultaneous edits on servers without version checks. Upload replaces the whole selected file.
4. Save a login password in the SSH host editor. Leave the password blank on later edits to keep the existing credential. Tap a host on Android or double-click it on Windows to connect. Use the folder icon or **SFTP** to browse. On first use, **Trust and connect** resumes your operation. A key change shows both fingerprints before replacement.
5. On Android, open the cloud menu on the SSH list, choose the direction and optionally enable **Include SSH passwords**. On Windows, choose **双向合并**, **上传覆盖** or **下载更新**, optionally check **含密码**, then click **同步**. Both clients can sync the local list directly. Windows also keeps earlier account catalogs available under **账号资料库**.
6. Upload or merge from the first device, then download or merge on the other device. Select the same password option on both. Choose **其他凭据…** in the Windows host editor to sign in another way. Hold Shift while opening a saved Windows SSH card to choose credentials or copy the card and password to the SSH catalog after login.

| File in the collection | Contents | Use |
| --- | --- | --- |
| `rdpsync_profiles.json` | RDP connection metadata and order | Default, passwords omitted |
| `rdpsync_devices.json` | Legacy RDP data including **plaintext passwords** | Explicit, with an upload warning |
| `rdpsync_ssh_profiles.json` | SSH metadata only | Independent manual sync with conditional writes |
| `rdpsync_ssh_devices.json` | SSH profiles and **plaintext login passwords** | Explicit upload, download or merge |

SSH **Upload** replaces the selected file. **Download** updates matching IDs and keeps local-only hosts and saved private keys. Metadata **Merge** reconciles changes against the last common copy. Password **Merge** combines both lists, prefers local values and fills missing passwords. To remove a password from WebDAV, clear it locally and upload the intended list. A merge can restore a password still present on the server.

On WebDAV servers with weak or missing ETags, both SSH clients recheck the entire file before uploading. Sync one device at a time because the server can still accept a change between that check and the upload.

HTTPS protects data in transit. The server and its backups can read these files. Changing modes leaves old files in place. Keep secrets out of names, groups and tags.

[![Android](https://img.shields.io/badge/Android-8.0%2B-green)](https://developer.android.com)
[![Kotlin](https://img.shields.io/badge/Kotlin-2.0-blue)](https://kotlinlang.org)
[![FreeRDP](https://img.shields.io/badge/FreeRDP-3.x-orange)](https://www.freerdp.com)
[![Android License](https://img.shields.io/badge/Android-MIT-yellow)](LICENSE)
[![Windows License](https://img.shields.io/badge/Windows-GPL--3.0-blue)](windows/LICENSE)

## Android 1.4.0 highlights

Version 1.4.0 introduced the following Android features. For SSH login password sync, install version 1.5.1 or later on both devices.

- **Ubuntu GNOME Virtual Display & Safe GDM Handover**: Allows verified same-endpoint, same-pinned-certificate GNOME Remote Login (`gnome-remote-desktop` GDM → user Wayland session) redirection while strictly rejecting cross-endpoint, port-changed, gateway, legacy, or changed-certificate handovers. Sends real `ORIENTATION_PORTRAIT` / `ORIENTATION_LANDSCAPE` hints in initial profiles and `MS-RDPEDISP` `SendMonitorLayout` requests, and automatically clears stale `ResizeCoordinator` `failedTarget` state when the server confirms a new framebuffer size.
- **Linux Touch, Drag & Gesture Pipeline**: Adds zero-wait double-tap-and-drag left-button latch in both Trackpad/Pointer and Direct-Touch modes (eliminating the 500ms long-press wait) with haptic confirmation, density-normalized wheel scrolling across 160–560dpi screens, and 2-finger tap right-click in Direct-Touch mode.
- **Opt-In MediaCodec H.264 / AVC444 Hardware Decode with Auto-Fallback**: Exposes a Display Settings toggle (`hardwareDecode`, off by default) backed by FreeRDP 3.32.2 Android NDK `MediaCodec` (`WITH_MEDIACODEC=ON` with API 26 weak-symbol guards), paired with automatic Frame-1 fallback to software RemoteFX Progressive + GDI if hardware decode fails on the first frame, 64-bit aligned scanline copying, and adaptive `60/90/120/144Hz` `FramePacer` vsync pacing.
- **Custom Device List Ordering & Cleaner Icons**: Adds Room migration `v3 → v4` (`sortOrder`), TopAppBar reorder mode (pin to top, move up/down) without touching encrypted credentials, backward-compatible WebDAV `sortOrder` sync, and refined Android 8–15 adaptive launcher icons.
- **Zero-Occlusion `MagneticEdgeHud` & Automatic Chinese IME**: Keeps the translucent auto-tucking edge capsule (`MAX_FRACTION = 0.78f`) that never blocks the remote taskbar or system tray, plus zero-configuration automatic detection across Windows, Ubuntu GNOME Remote Desktop (Wayland, wire-synchronized 3-phase ISO-14755), and Ubuntu `xrdp` (X11, `CB_FORMAT_LIST_RESPONSE(OK)`-gated `CF_UNICODETEXT` paste) for direct mobile CJK input and **Send text / 发送文字**.

## File sharing on Android

Sharing starts off. The session menu lets you choose an app-private Shared Space or explicitly authorize accessible phone storage. Select read-only access unless the remote desktop needs to modify files. Read/write includes rename and deletion. Stopping the share or disconnecting revokes future access. A remote file manager may retain a stale drive icon.

- **Opt-in by default**: Phone storage sharing starts **off**. When enabled in the session drive dialog and granted Android file access (`MANAGE_EXTERNAL_STORAGE` on Android 11+ or external storage permissions on Android 8–10), the remote desktop mounts real phone directories (`Download`, `DCIM`, `Documents`, `Pictures`, etc.) directly as **`RdpSync on Android` / `Android 上的 RdpSync`**.
- **Immediate revocation**: Choose **Stop sharing / 停止共享** or disconnect to revoke future remote access for the session (remote file managers such as Windows Explorer may keep a stale icon until refreshed or reconnected).
- **Optional clipboard fallback**: Explicit **CLIPRDR clipboard file transfer** (`Send files / Receive files`) remains available in Display Settings and the session menu for users who prefer one-off file copy/paste without mounting phone storage.

## Session Display, Rotation & Security Baseline

Every session starts in **direct-touch, fullscreen mode**, with the **MagneticEdgeHud** edge handle opening keyboard, disconnect, **Rotate screen / 旋转屏幕** (in-session phone portrait/landscape orientation request without rotating the remote bitmap), input, drive, and display controls; bordered toolbars remain opt-in. Android system bars can be revealed with an edge swipe. Display settings offer **fit window**, saved profile dimensions, 1280×720, and 1920×1080, with economy/balanced/sharp quality ceilings, opt-in adaptive quality, and opt-in MediaCodec H.264/AVC444 hardware decode.

- Live resolution and orientation changes use the RDP Display Control channel (`MS-RDPEDISP`) after server capability negotiation. The displayed size is the **actual received framebuffer**, not a stretched approximation. Unsupported or unacknowledged requests retain the current session and offer an explicit reconnect.
- On older xrdp 0.9.24 servers, live resizing can interrupt the session. Use a fixed profile resolution with adaptive mode off if the server cannot be updated. The [comparison tests](docs/VERIFICATION.md) record these failures separately from successful resizes.
- Fit-window sizing preserves aspect ratio and safely bounds memory; rotation/window changes are debounced. Opening the Android keyboard does not request a remote desktop resize.
- Adaptive mode uses genuine server-reported RTT/bandwidth plus local bitmap-copy/draw-submission timings with sustained samples and asymmetric cooldowns; idle, absent, and stale network reports are never guessed from Wi-Fi/cellular state.
- Quality changes adjust **remote pixel count and local presentation FPS**, keeping fixed manual resolutions exact when adaptive mode is off.
- Normal connections use the RDP Graphics Pipeline (RDPGFX) with RemoteFX Progressive software decode by default and opt-in Android NDK `MediaCodec` H.264/AVC444 hardware decoding (with automatic Frame-1 software fallback). Compatibility mode remains classic GDI.
- Native rendering unions all damage until consumed, respects both row strides, and removes redundant channel conversions. A lifecycle-bound Android `View` polls on vsync without per-frame Compose recomposition.
- Input is an ordered, bounded worker stream with held mouse buttons, extended keys, IME composition, and cancellation/release handling.
- Mandatory TLS with explicit per-profile SHA-256 fingerprint pinning (TOFU): new or changed certificates stop before login and require explicit approval. Saved passwords use device-bound Android Keystore AES-GCM encryption; unavailable credentials remain visible and require deliberate re-entry.
- Default WebDAV sync uses password-free `rdpsync_profiles.json` (preserving custom `sortOrder`); explicit legacy sync uses the separate secret-bearing `rdpsync_devices.json`, without silently overwriting old backups.

Published historical releases ([v1.3.4](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.3.4), [Preview 4](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.2.0-preview.4), [Preview 3](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.2.0-preview.3), and earlier) remain preserved unchanged on the [Releases](https://github.com/Shermanxwz/rdpsync/releases) page. Historical architecture and verification notes are kept in [docs/VERIFICATION.md](docs/VERIFICATION.md) and [docs/SHARED_DRIVE_DESIGN.md](docs/SHARED_DRIVE_DESIGN.md).

## Highlights

- RDP desktop connections powered by FreeRDP 3.32.2 through a C/JNI bridge, including verified same-endpoint GNOME Remote Login (GDM) handover.
- Opt-in hardware-accelerated `MediaCodec` H.264 / AVC444 decoding with automatic Frame-1 fallback to software RemoteFX Progressive + GDI.
- Direct mobile Chinese / CJK IME input parity across both Windows and Ubuntu (`xrdp` / GNOME Remote Desktop) hosts.
- Edge-magnetic `MagneticEdgeHud` session controls with zero bottom-right taskbar occlusion and in-session screen rotation.
- Custom device list ordering (pin to top, move up/down) synced via WebDAV across Android devices.
- Direct phone storage redirection (`RdpSync on Android`) over RDPDR plus optional CLIPRDR file transfer fallback.
- Mobile-oriented pointer/trackpad mode and direct-touch mode with zero-wait double-tap-and-drag and 2-finger right-click.
- RDPEI native touch input is attempted first in direct-touch drags, with density-normalized wheel/HWheel fallback if the channel is unavailable.
- Smooth touch scrolling with wheel batching and fling decay.
- Android `View` based renderer paced by Android vsync (`60/90/120/144Hz`).
- Reusable bitmap/frame buffer path to reduce allocations during long sessions.
- Native dirty-rectangle tracking and `frameId` de-duplication to avoid unnecessary redraws.
- Server-negotiated dynamic remote resolution, with honest capability fallback and optional measured adaptive quality.
- No analytics SDK, telemetry SDK, advertising SDK, or bundled third-party tracking.

## Use Cases

- Keep the same RDP server list on several Android phones or tablets.
- Connect to Windows desktops, Windows Server hosts, or Ubuntu / `xrdp` / GNOME Remote Desktop endpoints from a touch screen.
- Use a self-hosted WebDAV service such as Nextcloud, Alist, CloudDrive2, or another standards-compatible provider for profile backup.
- Test or operate remote Windows and Linux tools from a mobile device without relying on a proprietary profile sync service.

## Feature Overview

### RDP Connection

- Host, port, username, password, domain, server name, and resolution fields.
- CredSSP/NLA oriented connection path through FreeRDP.
- Mandatory TLS with explicit per-profile endpoint-bound SHA-256 certificate trust; changed certificates are rejected until deliberately approved.
- Screen keep-awake behavior during an active remote desktop session.
- Hardware accelerated Android activity rendering.

### Mobile Input

- Pointer mode for trackpad-like cursor control with sub-pixel ballistics, zero-wait double-tap-and-drag, and 2-finger tap right-click.
- Direct-touch mode for touch-to-coordinate interaction, with zero-wait double-tap-and-drag and 2-finger tap right-click.
- RDPEI native touch down/move/up/cancel is used first for direct-touch drags when the server negotiates the channel.
- Unicode text input on Windows plus automatic outbound text-only `CLIPRDR` / wire-synchronized 3-phase ISO-14755 Chinese & CJK commit support on Ubuntu (`xrdp` / GNOME Remote Desktop).
- Density-normalized (160–560dpi) axis-aware scroll handling and high-refresh wheel event scheduling remain as fallback for servers or builds without RDPEI.
- Fling velocity smoothing to avoid overly aggressive remote scrolling.

### Rendering

- FreeRDP classic GDI, `MediaCodec` H.264, and software RDPGFX render into the unified native primary buffer.
- Graphics surface/cache allocations and output mappings are bounded before delegated decoding; diagnostic codec counters reflect successfully processed commands, not only a requested capability.
- JNI copies 64-bit aligned RGBA dirty rows directly into an Android-compatible ARGB_8888 bitmap.
- A single reusable Android `Bitmap` is retained across frames when size is stable.
- `frameId` only advances when the native side has a changed frame.
- Dirty rectangles are tracked by the native bridge and used to reduce pixel copying work.
- `RdpDesktopView` draws the reusable bitmap through Android `Canvas` invalidation.

### WebDAV Sync & Custom Ordering

- Custom device list ordering (`sortOrder`, Room schema v4) with TopAppBar reorder controls (pin to top, move up, move down) that preserve encrypted local credentials untouched.
- Default profile-only sync uses `rdpsync_profiles.json` (including backward-compatible `sortOrder`); explicit legacy/password-inclusive sync uses `rdpsync_devices.json`. These are independent files; the safe default never erases the legacy backup.
- Android uses OkHttp for WebDAV. Windows uses HttpClient.
- The connection test checks a unique random file and verifies its contents before deleting it.
- URLs are normalized so a mistakenly entered file URL can be treated as its parent collection.
- Merge uses a stable connection/account key including host, port, username, domain and server name. Omitted passwords preserve matching local secrets; imports retain unmatched local profiles.

### Explicit File Transfer (Optional CLIPRDR Fallback)

- Alongside direct phone storage redirection (`RdpSync on Android`), **会话菜单 → 发送文件 / 接收文件** (also reachable from Display Settings) provides optional clipboard-based file transfer. It is off by default; first activation requires an explicit reconnect confirmation because the file-only clipboard channel is negotiated at connection start. This is strictly isolated from text IME clipboard commits and does not expose phone directories.
- **Send:** select regular files using Android's system picker, stage private snapshots, then explicitly choose **提供给远程剪贴板**. Paste in the remote file manager. Serving bytes is not proof that the remote application saved them; confirm the remote files yourself.
- **Receive:** copy files in the remote file manager, choose **读取远程文件列表**, then confirm receipt. Contents are downloaded only after confirmation. Export each complete file by selecting a destination directory; the app creates a new name and does not overwrite existing files.
- The initial send allowance is **32 MiB cumulatively per RDP connection**, including repeated range requests. Incoming files are limited to 128 MiB each, 64 files and 256 MiB total private staging, with a 64 MiB free-space reserve.
- Only ordinary files are supported; folders, shortcuts and virtual documents are rejected. Closing the file dialog does not withdraw an explicitly published snapshot; **停止共享**, leaving the session or disconnecting does.

## Android architecture

| Area | Implementation |
| --- | --- |
| UI | Jetpack Compose screens plus `RdpDesktopView` & `MagneticEdgeHud` for the live desktop |
| State | ViewModel, Kotlin Flow, Compose state |
| Local data | Room database for device profiles, SharedPreferences for WebDAV settings |
| Sync | OkHttp WebDAV client, JSON payload format |
| RDP engine | FreeRDP 3.32.2 native libraries (`WITH_MEDIACODEC=ON`) |
| Native bridge | C/JNI bridge in `app/src/main/cpp/freerdp_bridge.c` + `rdpsync_ubuntu_ime.h` |
| Crypto/TLS dependency | OpenSSL 3.5.9 LTS built for Android and linked with FreeRDP |
| Build | Gradle, Android Gradle Plugin, CMake, Android NDK |

## Privacy Model

RdpSync is designed to avoid project-owned cloud services.

- No analytics SDK or uploaded telemetry is included. Local session counters are used for diagnostics and optional adaptive quality.
- No advertising SDK is included.
- Android protects saved secrets with Android Keystore. Windows uses DPAPI for the current account. Connection metadata, including endpoints and usernames, remains locally readable.
- SSH private keys, key passphrases and host trust stay on the device. SSH password sync is optional.
- Default WebDAV JSON includes connection metadata but omits passwords. Password-inclusive sync uses separate plaintext RDP and SSH files.

For more detail, see [PRIVACY.md](PRIVACY.md) and [SECURITY.md](SECURITY.md).

## Quick Start

### Download

Choose the signed Android APK (`com.rdp.sync`) and the Windows x64 portable ZIP from [GitHub Releases](https://github.com/Shermanxwz/rdpsync/releases). Check the version on each download before using SSH password sync.

- Minimum Android version: Android 8.0, API 26
- Packaged ABI target: `arm64-v8a` (16 KiB ELF page-aligned)

### Build the Android candidate

```bash
git clone https://github.com/Shermanxwz/rdpsync.git
cd rdpsync

export ANDROID_HOME=/path/to/android-sdk
export JAVA_HOME=/path/to/jdk-21
bash scripts/build-apk.sh
```

The script builds FreeRDP and OpenSSL from pinned sources, runs tests and lint, verifies APKs and writes a checksum. The current source builds `com.rdp.sync`, version 1.5.2, code 25. A development signer cannot upgrade an official installation. Test on a disposable emulator or a separate device and keep your existing installation intact.

### Build the Windows candidate

Use the same source revision on 64-bit Windows with the .NET 9 SDK, the Windows SDK, .NET Framework SDK tools including AxImp, PowerShell 7, Python 3 and the WebView2 Runtime. In the checkout, run these commands in PowerShell.

```powershell
git submodule update --init --recursive
./windows/lib/BuildAxMSTSCLib.ps1
python windows/restore-terminal.py
dotnet restore windows/RdpSync.sln
dotnet build windows/RdpSync.sln -c Release --no-restore
dotnet test windows/RdpSync.Tests/RdpSync.Tests.csproj -c Release --no-build
```

The interop assemblies come from the installed Windows RDP control. The terminal restore verifies the downloaded archive and the individual files before packaging them. Neither step requires committing generated binaries. [Windows CI](.github/workflows/windows.yml) also runs the desktop against temporary local services.

## Contributing

Issues and pull requests are welcome. Keep reports free of private server addresses, production credentials, personal tokens, or screenshots containing sensitive desktop content. See [CONTRIBUTING.md](CONTRIBUTING.md) for the development workflow.

## License

The Android project is [MIT licensed](LICENSE). The Windows source derives from [1Remote 1.3.0](https://github.com/1Remote/1Remote/tree/1.3.0) under [GPL-3.0](windows/LICENSE). Dragablz is the pinned Git submodule. See [third-party notices](THIRD_PARTY_NOTICES.md) for dependency details.

## Acknowledgements

- [FreeRDP](https://www.freerdp.com) for the RDP implementation.
- [OpenSSL](https://www.openssl.org) for TLS and cryptographic primitives used by the native stack.
- [OkHttp](https://square.github.io/okhttp/) for WebDAV HTTP requests.
- Android Jetpack libraries including Compose, Room, and lifecycle components.
