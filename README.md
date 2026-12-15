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

With Smart Auto, both clients sample control acknowledgements, frame delivery and queue growth twice a second. The [bundled server](scripts/scrcpy-live/README.md) adjusts the encoder bitrate in place where the device supports it, including during a drag. If congestion persists, Auto can reduce the frame rate and mirror resolution after the gesture or keyboard composition ends. Virtual displays retain their layout, apps and input channel. Fit-to-window still follows actual viewport changes.

Recovery requires sustained motion and headroom. A failed upgrade increases the interval before the next attempt. Recording pauses adaptation. Manual presets and cameras keep their configured quality.

Open Tools on Android or More on Windows to view connection details, switch fit/fill, open quick settings or adjust remote volume. Backlog reports how much frame delivery has fallen behind the video timestamps. RTT comes from control acknowledgements. The Windows tab menu opens the latest saved phone profile for editing. Reconnect to apply changes.

**Use local keyboard on connect** starts each session with the controller in charge of typing. On Android, tap a remote text field to open the local keyboard. If the phone does not report a fresh editor request, tap **Keys**. On Windows, click the field and type with your usual input method. To request the phone's keyboard for the focused field, use **Show remote** on the typing strip or in Tools, or choose the remote keyboard in the Windows session menu. Switch back at any time. This choice lasts for the current connection. Clear the saved checkbox to start with the phone's own keyboard.

During takeover the controller temporarily attaches a virtual hardware keyboard and checks that Android recognizes it as an alphabetic keyboard. If UHID is unavailable, it tries Android’s built-in uinput tool and releases the keyboard when the connection ends or stops responding. Some Android builds restrict both mechanisms and may still show the phone keyboard. The Android controller checks input type and request timing after taps without retrieving field contents.

Windows remembers the normal window size after you resize a saved session. Each device has its own size on this computer. Maximizing and entering full screen preserve it. Use the arrow beside the app icon to switch tabs in a narrow window.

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
Use Windows with .NET 9, the Windows SDK, PowerShell 7, Git, Python 3.11+, JDK 21 and Android SDK 35 with build-tools 35.0.0. Set ANDROID_HOME to the SDK root. The desktop checkout uses the same [phone server](scripts/scrcpy-live/README.md) as Android.

```powershell
git submodule update --init --recursive
./windows/lib/BuildAxMSTSCLib.ps1
python windows/restore-terminal.py
python windows/restore-scrcpy.py
dotnet build windows/RdpSync.sln -c Release
dotnet test windows/RdpSync.Tests/RdpSync.Tests.csproj -c Release --no-build
```

For contribution guidelines and privacy pre-push checks, see [CONTRIBUTING.md](CONTRIBUTING.md) and [CHANGELOG.md](CHANGELOG.md).
