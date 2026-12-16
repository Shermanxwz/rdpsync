**English** | [简体中文](README.zh-CN.md)

# RdpSync for Android and Windows

**RdpSync** is a cross-platform, open-source remote workspace combining native **RDP remote desktops**, **remote Android control**, **modern SSH terminals**, **SFTP file management**, and **private HTTPS WebDAV cross-device sync** across **Android** and **Windows** — with zero vendor cloud lock-in and zero telemetry.

Download the signed Android APK or the Windows x64 portable package from the [latest release](https://github.com/Shermanxwz/rdpsync/releases/latest).

- **Unified Brand Identity**: Shared emerald-teal + obsidian display + luminous mint `>_` icon (`assets/rdpsync_icon.svg`) across Windows desktop and Android adaptive/monochrome launchers.
- **Dual-License Structure**: Android client is licensed under [MIT](LICENSE); Windows client is licensed under [GPL-3.0](windows/LICENSE). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

---

## Core Features

### Remote phones

Use the built-in scrcpy 5.1 client over an SSH tunnel, TCP or USB. For a tunnel, select a saved SSH host and enter the ADB address and port as seen from that host.

| Goal | Display mode |
| --- | --- |
| Control apps already open on the phone | Mirror device screen |
| Run apps on a separate display that follows the local window | Fit to this window |
| Specify the resolution and density of a separate display | Custom virtual display |

Smart Auto is the default for new devices. To set a frame rate or bit rate, expand the quality section on the Android device details page or open advanced options in the Windows editor.

Smart Auto checks device and link capabilities on connection. During playback both clients sample control acknowledgements, frame delivery and queue growth twice a second. The [adaptive video build](scripts/scrcpy-live/README.md) adjusts bitrate in place on supported codecs, even during a drag. If congestion persists, Auto can reduce frame rate and mirror resolution after the gesture or text composition ends. Virtual displays retain their layout. Quality recovers in steps when moving video shows headroom. Recording pauses adaptation. When recording ends, Auto resumes from the current bitrate.

Short scrolls count toward recovery even when you pause to read. The first eligible upgrade needs at least eight seconds from startup and four seconds of healthy moving video. Congestion slows later attempts. On links with sustained pressure even at low video rates, the next Auto connection can start default Opus audio at 64 kbps instead of 128 kbps.

On eligible devices Auto can compare H.264 and H.265 with synthetic frames after the session is idle. No screen content is used for this check. A successful comparison can select H.265 on a later connection to the same device and size within 30 minutes. If that selection fails to start or decode, the client retries H.264 once.

An in-memory congestion hint can lower the next Auto launch tier for the same device and transport for up to five minutes. It never changes your saved profile. Fixed presets, custom settings and camera sessions use the [unmodified scrcpy 5.1 server](https://github.com/Genymobile/scrcpy/releases/tag/v5.1).

Open Tools on Android or More on Windows to view connection details, switch fit/fill, open quick settings or adjust remote volume. Backlog reports how much frame delivery has fallen behind the video timestamps. RTT comes from control acknowledgements. The Windows tab menu opens the latest saved phone profile for editing. Reconnect to apply changes.

Tap a field to use the phone's own keyboard. On Windows, click the field and type with your desktop keyboard or IME. On Android, tap **Keys** in the bottom bar to type with your local keyboard. Use the hide button to dismiss it. The remote keyboard follows the remote OS and may remain visible while you type locally.

Standard input never polls for editors, registers a hardware keyboard or edits the phone's IME settings. **UHID hardware keyboard** is optional and can change how Android displays its own keyboard. Old profiles load without the discontinued takeover setting.

Windows remembers the normal size and maximized state for each saved, resizable session on this computer. Restore returns to the previous normal size. Minimizing, entering full screen, and switching tabs keep each device’s preference intact. Use the arrow beside the app icon to switch tabs in a narrow window.

Remote phone sync verifies each WebDAV upload by reading it back. When overwriting a longer file, the client pads the end with JSON whitespace. Merge can repair a duplicated suffix only if the original document validates. For other damaged documents, choose **Upload** from a device with the complete list to replace the remote copy.

On Android, opening the local keyboard keeps the video at its current size. The image shifts up temporarily if the keyboard covers the tapped remote input position. To refresh a stuck image manually, choose **Refresh video** in Android Tools or the Windows overflow menu. This keeps the connection and virtual display open.

### Android Client (`com.rdp.sync`)
- **Native FreeRDP 3.32.2 Engine**: Built from pinned upstream FreeRDP 3.32.2 + OpenSSL 3.5.9 LTS with hardware-accelerated MediaCodec H.264 / AVC444 decoding (persisted per user preference) and RDPEI native direct-touch input.
- **Unified Remote Sharing & Experience Card**: Clean Material You `DeviceDetailScreen` with a single persistent configuration card directly below the Connect button (automatically synced with in-session display/network settings):
  - **Phone Storage Redirection (`RDPDR`)**: Mount phone storage inside the remote Windows/Linux desktop.
  - **Bidirectional Clipboard Sync (`CLIPRDR`)**: Enabled by default with loopback protection and a 512 KB safety cap.
  - **3-Mode Remote Audio (`RDPSND`)**: Play on phone, keep on remote PC, or mute.
  - **On-Demand Microphone (`AUDIN`) & Camera (`RDPECAM`)**: Backed by AAudio/OpenSLES and Android NDK Camera2 HAL + MediaCodec H.264; runtime permissions are requested only when explicitly enabled.
  - **Per-Device `/admin` Console Session**: Toggle `FreeRDP_ConsoleSession` per device in `DeviceEditScreen`.
- **Desktop-Class Mobile Input & Reliability**:
  - Full external Bluetooth/USB mouse (`TOOL_TYPE_MOUSE` hover, left/right/middle click, scroll wheel) and physical hardware keyboard scancode passthrough.
  - Equal-height symmetric floating HUD (`1 full-width + 2×2`), `FLAG_KEEP_SCREEN_ON` during active sessions, and frosted 1-tap reconnect banners on weak-network disconnects.
- **Termius-Grade SSH Terminal & Full SFTP Manager**:
  - Midnight-navy terminal UI (`#0E1320`) with top session tab pills, crisp ANSI palette, 2-row Termius-style accessory bar (sticky `Ctrl`/`Alt`, `{}` symbol strip, arrows, `Tab`/`Esc`/`Del`, SFTP shortcut), 1,200-line scrollback buffer, persisted pinch-to-zoom (`10sp..20sp`), 20s SSH KeepAlive, bracketed paste, smart word/path/URL selection, and 1-tap reconnect preserving scrollback.
  - Full **read/write SFTP manager** supporting SAF downloads, in-app text editing and save-back, `chmod` permissions, local file uploads, new folders, rename, and recursive directory delete.
- **Clean Home Screen**: Uncluttered RDP and SSH device cards with custom drag-and-drop ordering, grouping, search, and only genuinely relevant status badges (`Admin` or missing/locked credential warning).

### Windows Client (Portable Desktop)
- **Multi-Protocol Tabbed Workspace**: Manage RDP, RemoteApp, SSH, Telnet, Serial (COM auto-scan & baud/8N1 framing), and LocalApp sessions from a balanced 3-column home card grid (`320×174`) with unified dark/light theming.
- **True Borderless Fullscreen + Magnetic Floating Orb**: Full borderless fullscreen for RDP, SSH, Telnet, and Serial (legacy RDP blue connection bar disabled) paired with a transparent draggable magnetic `FullscreenFloatingOrbWindow` (auto-dims when idle, hides/restores cleanly on `Alt+Tab`, and opens a 4-item frosted dark menu: `Exit Fullscreen`, `Reconnect`, `Send Ctrl+Alt+Del`, `Disconnect & Close`).
- **Modern Built-In Terminal**: Locally packaged `xterm.js` hosted in WebView2 with SSH.NET (no PuTTY required), full copy/paste (`Ctrl+Shift+C`/`Ctrl+Insert`, `Ctrl+Shift+V`/`Shift+Insert` bracketed paste), dark context menu, compact micro-toolbar (`SFTP` / `Copy` / `Paste` / `Clear` / `A-` / `A+` / `Fullscreen`), persisted `Ctrl+Wheel` zoom, 5,000-line scrollback, and untrusted remote `OSC 52`/`OSC 8` blocked.
- **Complete Protocol & Sharing Configuration**: Expandable rounded New/Edit Device modal covering RDP/RemoteApp clipboard (default ON), local drives, PnP USB, 3-mode audio, microphone, printer, camera, smartcard, ports, fullscreen/multi-monitor, domain, SSH private key picker, and automatically remembered defaults for new devices.

### Cross-Device Private WebDAV Sync
- Works 100% offline/locally by default; optionally sync RDP & SSH device catalogs and card ordering between Android and Windows over any private **HTTPS WebDAV** collection — no public database listener or third-party cloud required.
- Supports **Upload**, **Download**, and **Two-Way Merge** with ETag conflict detection and pre-upload verification on servers with weak/missing ETags.

| File in WebDAV Collection | Contents | Sync Mode |
| --- | --- | --- |
| `rdpsync_profiles.json` | RDP connection metadata & custom order | Default (passwords omitted) |
| `rdpsync_devices.json` | Legacy RDP profiles with **plaintext passwords** | Explicit opt-in with upload warning |
| `rdpsync_ssh_profiles.json` | SSH host metadata, groups, tags & order | Default SSH manual sync |
| `rdpsync_ssh_devices.json` | SSH profiles + **plaintext login passwords** | Explicit opt-in (requires v1.5.1+ on both sides) |
| `rdpsync_scrcpy_profiles.json` | Remote phone connections and display settings | Default metadata sync |
| `rdpsync_scrcpy_devices.json` | Remote phone profiles and available plaintext SSH passwords | Opt-in password sync |

> **Security Note**: Private keys, passphrases, and trusted host/certificate fingerprints **always remain device-local** and are never uploaded to WebDAV. HTTPS protects data in transit, while anyone with read access to your WebDAV server or its backups can read files stored there.

---

## Architecture & Tech Stack

| Layer | Android (`app/`) | Windows (`windows/`) |
| --- | --- | --- |
| **Language & UI** | Kotlin, Jetpack Compose, Material 3 (Material You) | C# (.NET 9), WPF, custom rounded dark/light theme |
| **RDP Engine** | FreeRDP 3.32.2 + WinPR + OpenSSL 3.5.9 LTS (JNI/C, NDK) | Windows System RDP ActiveX (`AxMsRdpClient09`) |
| **Audio / Video / Peripherals** | MediaCodec H.264/AVC444, AAudio/OpenSLES (`RDPSND`/`AUDIN`), NDK Camera2 (`RDPECAM`), `RDPDR`, `CLIPRDR`, `RDPEI` | Native RDP redirection (Clipboard, Drives, PnP USB, Audio, Mic, Camera, Printer, SmartCard, Ports) |
| **SSH & SFTP** | JSch 2.28.9 + custom ANSI/VT terminal emulator & SFTP manager | SSH.NET + locally bundled `xterm.js` in WebView2 |
| **Local Persistence** | Room (SQLite) + Android Keystore AES-GCM credential cipher | Local SQLite (Dapper) + Windows DPAPI credential protection |
| **Cross-Device Sync** | OkHttp HTTPS WebDAV client (`rdpsync_*` JSON wire protocol) | .NET HttpClient HTTPS WebDAV coordinator (`rdpsync_*` JSON wire protocol) |
| **CI & Automated Verification** | GitHub Actions: Native JNI build + regression tests, Unit/Lint/Signed APK, Product UI acceptance, xrdp/GNOME/API29 emulator E2E | GitHub Actions: .NET 9 build, xUnit tests, automated GUI screenshot acceptance, public source privacy gate |

---

## Quick Start: Sync Two Devices

1. Create a private **HTTPS WebDAV** folder (e.g., Nextcloud, OwnCloud, Synology, or private Nginx/Caddy WebDAV) with a dedicated app password.
2. Open **WebDAV Settings** on both Android and Windows, enter the same collection URL and account, test the connection, and save.
3. **RDP Sync**: Upload profiles from your primary device, then Download or Merge on the second device (local passwords survive profile-only imports).
4. **SSH Sync**: Open the cloud sync menu in the SSH list, choose **Two-Way Merge / Upload / Download** (optionally check **Include SSH passwords** on both sides if desired), and sync.
5. On first connection to any RDP or SSH host, verify the displayed **SHA-256 fingerprint** before trusting; any future certificate or host-key change triggers an explicit old/new fingerprint warning.

---

## Security & Privacy

- **Zero Telemetry & Zero Cloud Lock-In**: No analytics, advertising, crash-reporting SDKs, or project-operated servers.
- **Strict Identity Verification**:
  - Android RDP enforces mandatory TLS + Trust-On-First-Use (TOFU) leaf-certificate SHA-256 pinning (legacy non-TLS RDP is disabled).
  - SSH host keys are verified locally by SHA-256 fingerprint on both platforms.
- **Device-Bound Credential Storage**: Android Keystore (AES-GCM, backup disabled) on mobile; Windows DPAPI (current-user scope) on desktop.
- Read full details in [SECURITY.md](SECURITY.md), [PRIVACY.md](PRIVACY.md), [docs/SSH_SYNC_PROTOCOL.md](docs/SSH_SYNC_PROTOCOL.md), and [docs/VERIFICATION.md](docs/VERIFICATION.md).

---

## Building from Source

### Android
Requires JDK 21, Android SDK 35, Android NDK (`28.0.13004108`), and CMake/Ninja:

```bash
# 1. Build pinned FreeRDP 3.32.2 + OpenSSL 3.5.9 LTS native runtime & run native regression tests
bash scripts/build-native.sh
bash scripts/test-native.sh

# 2. Build & test the Android app
./gradlew testDebugUnitTest assembleDebug
```

### Windows
Use Windows with .NET 9, the Windows SDK, PowerShell 7, Git, Python 3.11+, JDK 21 and Android SDK 35 with build-tools 35.0.0. Set ANDROID_HOME to the SDK root. The desktop checkout uses the same [phone servers](scripts/scrcpy-live/README.md) as Android.

```powershell
git submodule update --init --recursive
./windows/lib/BuildAxMSTSCLib.ps1
python windows/restore-terminal.py
python windows/restore-scrcpy.py
dotnet build windows/RdpSync.sln -c Release
dotnet test windows/RdpSync.Tests/RdpSync.Tests.csproj -c Release --no-build
```

For contribution guidelines and privacy pre-push checks, see [CONTRIBUTING.md](CONTRIBUTING.md) and [CHANGELOG.md](CHANGELOG.md).
