# RDPsync (Android & Windows)

Cross-platform remote desktop client for **Android** (FreeRDP 3.x JNI, Jetpack Compose) and **Windows** (.NET 9 WPF, multi-tab RDP) with unified **WebDAV profile & custom card ordering sync** (`rdpsync_profiles.json` / `rdpsync_devices.json`).

## Release 1.5.0: RdpSync Windows Desktop Client (`windows/`) & Unified WebDAV Sync

**RDPsync v1.5.0** expands the repository into a unified Android + Windows monorepo (`Shermanxwz/rdpsync`):

- **Unified Teal × Cool-Slate Design System**: Mirrors the `rdpsync-android` Material-3 dark (`#0E1518` / `#121B1F` / `#172226` / `#7DDBC9`) and light (`#F3F7F8` / `#FAFCFD` / `#FFFFFF` / `#006B5B`) visual hierarchy across desktop cards, monospace `host:port` metadata, and 1-click theme switching.
- **Custom Home Card Ordering (`sortOrder`)**: Supports 2D card drag-and-drop plus dedicated Reorder Mode (`置顶 / 前移 / 后移`), syncing card order bidirectionally with Android over WebDAV without touching encrypted credentials.
- **100% WebDAV Parity & Zero Public DB Exposure**: Directly reads/writes `rdpsync_profiles.json` (password-free default) and `rdpsync_devices.json` (optional with passwords) with automatic `PROPFIND` / `MKCOL` provisioning, local SQLite storage, and Windows DPAPI (`CurrentUser`) credential encryption—completely eliminating public MySQL/PostgreSQL exposure.
- **Clean Zero-Telemetry, Zero-Nag Desktop Experience**: Built on a streamlined `.NET 9` WPF multi-tab engine (derived from 1Remote under GPL-3.0 in [`windows/LICENSE`](windows/LICENSE); Android root project remains MIT under [`LICENSE`](LICENSE)) with all rating nag popups and third-party telemetry removed.

[![Android](https://img.shields.io/badge/Android-8.0%2B-green)](https://developer.android.com)
[![Kotlin](https://img.shields.io/badge/Kotlin-2.0-blue)](https://kotlinlang.org)
[![FreeRDP](https://img.shields.io/badge/FreeRDP-3.x-orange)](https://www.freerdp.com)
[![License](https://img.shields.io/badge/License-MIT-yellow)](LICENSE)

## Release 1.4.0: Linux/GNOME Pipeline, MediaCodec H.264/AVC444 & Custom Device Ordering

The latest official release is **RDPsync v1.4.0** (`com.rdp.sync`, `versionCode = 22`, `versionName = "1.4.0"`), shipping verified 16 KiB ELF page-aligned `arm64-v8a` APKs signed with the persistent `RDPsync Official` V1+V2+V3 certificate for seamless in-place upgrades over `v1.3.x`.

- **Ubuntu GNOME Virtual Display & Safe GDM Handover**: Allows verified same-endpoint, same-pinned-certificate GNOME Remote Login (`gnome-remote-desktop` GDM → user Wayland session) redirection while strictly rejecting cross-endpoint, port-changed, gateway, legacy, or changed-certificate handovers. Sends real `ORIENTATION_PORTRAIT` / `ORIENTATION_LANDSCAPE` hints in initial profiles and `MS-RDPEDISP` `SendMonitorLayout` requests, and automatically clears stale `ResizeCoordinator` `failedTarget` state when the server confirms a new framebuffer size.
- **Linux Touch, Drag & Gesture Pipeline**: Adds zero-wait double-tap-and-drag left-button latch in both Trackpad/Pointer and Direct-Touch modes (eliminating the 500ms long-press wait) with haptic confirmation, density-normalized wheel scrolling across 160–560dpi screens, and 2-finger tap right-click in Direct-Touch mode.
- **Opt-In MediaCodec H.264 / AVC444 Hardware Decode with Auto-Fallback**: Exposes a Display Settings toggle (`hardwareDecode`, off by default) backed by FreeRDP 3.32.2 Android NDK `MediaCodec` (`WITH_MEDIACODEC=ON` with API 26 weak-symbol guards), paired with automatic Frame-1 fallback to software RemoteFX Progressive + GDI if hardware decode fails on the first frame, 64-bit aligned scanline copying, and adaptive `60/90/120/144Hz` `FramePacer` vsync pacing.
- **Custom Device List Ordering & Cleaner Icons**: Adds Room migration `v3 → v4` (`sortOrder`), TopAppBar reorder mode (pin to top, move up/down) without touching encrypted credentials, backward-compatible WebDAV `sortOrder` sync, and refined Android 8–15 adaptive launcher icons.
- **Zero-Occlusion `MagneticEdgeHud` & Automatic Chinese IME**: Keeps the translucent auto-tucking edge capsule (`MAX_FRACTION = 0.78f`) that never blocks the remote taskbar or system tray, plus zero-configuration automatic detection across Windows, Ubuntu GNOME Remote Desktop (Wayland, wire-synchronized 3-phase ISO-14755), and Ubuntu `xrdp` (X11, `CB_FORMAT_LIST_RESPONSE(OK)`-gated `CF_UNICODETEXT` paste) for direct mobile CJK input and **Send text / 发送文字**.

## Direct Phone Storage Redirection (`RdpSync on Android`)

Since `v1.3.1`, RDPsync replaced the earlier Preview 3 app-private Shared Space screen with direct Microsoft Windows App–style phone storage redirection over RDPDR:

- **Opt-in by default**: Phone storage sharing starts **off**. When enabled in the session drive dialog and granted Android file access (`MANAGE_EXTERNAL_STORAGE` on Android 11+ or external storage permissions on Android 8–10), the remote desktop mounts real phone directories (`Download`, `DCIM`, `Documents`, `Pictures`, etc.) directly as **`RdpSync on Android` / `Android 上的 RdpSync`**.
- **Immediate revocation**: Choose **Stop sharing / 停止共享** or disconnect to revoke future remote access for the session (remote file managers such as Windows Explorer may keep a stale icon until refreshed or reconnected).
- **Optional clipboard fallback**: Explicit **CLIPRDR clipboard file transfer** (`Send files / Receive files`) remains available in Display Settings and the session menu for users who prefer one-off file copy/paste without mounting phone storage.

## Session Display, Rotation & Security Baseline

Every session starts in **direct-touch, fullscreen mode**, with the **MagneticEdgeHud** edge handle opening keyboard, disconnect, **Rotate screen / 旋转屏幕** (in-session phone portrait/landscape orientation request without rotating the remote bitmap), input, drive, and display controls; bordered toolbars remain opt-in. Android system bars can be revealed with an edge swipe. Display settings offer **fit window**, saved profile dimensions, 1280×720, and 1920×1080, with economy/balanced/sharp quality ceilings, opt-in adaptive quality, and opt-in MediaCodec H.264/AVC444 hardware decode.

- Live resolution and orientation changes use the RDP Display Control channel (`MS-RDPEDISP`) after server capability negotiation. The displayed size is the **actual received framebuffer**, not a stretched approximation. Unsupported or unacknowledged requests retain the current session and offer an explicit reconnect.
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
- WebDAV upload, download, merge, and connection-test flows are implemented with OkHttp.
- The connection test validates collection creation and read/write/delete behavior.
- URLs are normalized so a mistakenly entered file URL can be treated as its parent collection.
- Merge uses a stable connection/account key including host, port, username, domain and server name. Omitted passwords preserve matching local secrets; imports retain unmatched local profiles.

### Explicit File Transfer (Optional CLIPRDR Fallback)

- Alongside direct phone storage redirection (`RdpSync on Android`), **会话菜单 → 发送文件 / 接收文件** (also reachable from Display Settings) provides optional clipboard-based file transfer. It is off by default; first activation requires an explicit reconnect confirmation because the file-only clipboard channel is negotiated at connection start. This is strictly isolated from text IME clipboard commits and does not expose phone directories.
- **Send:** select regular files using Android's system picker, stage private snapshots, then explicitly choose **提供给远程剪贴板**. Paste in the remote file manager. Serving bytes is not proof that the remote application saved them; confirm the remote files yourself.
- **Receive:** copy files in the remote file manager, choose **读取远程文件列表**, then confirm receipt. Contents are downloaded only after confirmation. Export each complete file by selecting a destination directory; the app creates a new name and does not overwrite existing files.
- The initial send allowance is **32 MiB cumulatively per RDP connection**, including repeated range requests. Incoming files are limited to 128 MiB each, 64 files and 256 MiB total private staging, with a 64 MiB free-space reserve.
- Only ordinary files are supported; folders, shortcuts and virtual documents are rejected. Closing the file dialog does not withdraw an explicitly published snapshot; **停止共享**, leaving the session or disconnecting does.

## Architecture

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
- RDP passwords are stored locally using device-bound Android Keystore authenticated encryption.
- The saved WebDAV password uses the same encrypted storage; endpoint and account metadata are not encrypted.
- Default WebDAV JSON includes connection metadata but omits passwords. Explicit legacy sync includes plaintext passwords.

For more detail, see [PRIVACY.md](PRIVACY.md) and [SECURITY.md](SECURITY.md).

## Quick Start

### Download

Get the latest `RDPsync-v1.4.0-arm64-v8a.apk` (`com.rdp.sync`, `versionCode 22`) from the project's [GitHub Releases](https://github.com/Shermanxwz/rdpsync/releases) page.

- Minimum Android version: Android 8.0, API 26
- Packaged ABI target: `arm64-v8a` (16 KiB ELF page-aligned)

### Build Commands

```bash
git clone https://github.com/Shermanxwz/rdpsync.git
cd rdpsync-android

export ANDROID_HOME=/path/to/android-sdk
export JAVA_HOME=/path/to/jdk-21
bash scripts/build-apk.sh
```

`scripts/build-apk.sh` builds pinned FreeRDP 3.32.2 and OpenSSL 3.5.9 LTS from verified source, runs unit tests and Lint, builds and verifies the `com.rdp.sync` release APK (`versionName = "1.4.0"`, `versionCode = 22` in `app/build.gradle.kts`), and outputs its SHA-256 digest.

## Contributing

Issues and pull requests are welcome. Keep reports free of private server addresses, production credentials, personal tokens, or screenshots containing sensitive desktop content. See [CONTRIBUTING.md](CONTRIBUTING.md) for the development workflow.

## License

Android is MIT; see [LICENSE](LICENSE). The Windows source derives from [1Remote v1.3.0](https://github.com/1Remote/1Remote/tree/1.3.0) under [GPL-3.0](windows/LICENSE). Dragablz and Shawn.Utils are pinned Git submodules. PuTTY and KiTTY executables are not included; legacy terminal profiles require an independently installed executable selected in Protocol Runner settings. VNC profiles also need an external viewer. Windows profile credentials use DPAPI tied to the Windows account; credentials from legacy 1Remote stores must be re-entered. Windows CI uses temporary SDK-generated interop wrappers and publishes GUI evidence only, not binaries.

## Acknowledgements

- [FreeRDP](https://www.freerdp.com) for the RDP implementation.
- [OpenSSL](https://www.openssl.org) for TLS and cryptographic primitives used by the native stack.
- [OkHttp](https://square.github.io/okhttp/) for WebDAV HTTP requests.
- Android Jetpack libraries including Compose, Room, and lifecycle components.
