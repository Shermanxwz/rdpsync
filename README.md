**English** | [简体中文](README.zh-CN.md)

# RdpSync for Android, Windows, and Linux

Connect to **RDP and VNC desktops**, open **SSH terminals**, transfer files over **SFTP** or control another **Android device** from your phone, Windows PC, or Linux desktop. Profiles live on the device. To share your list between clients, connect them to your own HTTPS WebDAV folder.

### Published builds

| Platform | Download | Verify |
| --- | --- | --- |
| Linux x64 · v1.8.0 (AppImage) | [AppImage](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/RdpSync-v1.8.0-linux-x64.AppImage) · `chmod +x` and run | [SHA-256](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/RdpSync-v1.8.0-linux-x64.AppImage.sha256) · [SHA256SUMS](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/SHA256SUMS.txt) |
| Linux x64 · v1.8.0 (Ubuntu / Debian) | [Debian `.deb`](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/rdpsync_1.8.0_amd64.deb) · `sudo apt install ./rdpsync_1.8.0_amd64.deb` | [SHA-256](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/rdpsync_1.8.0_amd64.deb.sha256) · [SHA256SUMS](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/SHA256SUMS.txt) |
| Linux x64 · v1.8.0 (Portable) | [Portable `.tar.gz`](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/RdpSync-v1.8.0-linux-x64-portable.tar.gz) · Extract and run `./rdpsync` | [SHA-256](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/RdpSync-v1.8.0-linux-x64-portable.tar.gz.sha256) · [SHA256SUMS](https://github.com/Shermanxwz/rdpsync/releases/download/v1.8.0/SHA256SUMS.txt) |
| Android 8.0 or later · ARM64 · v1.7.3 | [Signed APK](https://github.com/Shermanxwz/rdpsync/releases/download/v1.7.3/RdpSync-v1.7.3-android-release.apk) | [SHA-256](https://github.com/Shermanxwz/rdpsync/releases/download/v1.7.3/RdpSync-v1.7.3-android-release.apk.sha256) |
| Windows x64 · v1.7.3 | [Portable ZIP](https://github.com/Shermanxwz/rdpsync/releases/download/v1.7.3/RdpSync-v1.7.3-win-x64-portable.zip) · Extract and run `RdpSync.exe` | [SHA-256](https://github.com/Shermanxwz/rdpsync/releases/download/v1.7.3/RdpSync-v1.7.3-win-x64-portable.zip.sha256) |

**[What changed in v1.8.0](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.8.0)** · [Linux desktop guide](linux/README.md) · [Latest release](https://github.com/Shermanxwz/rdpsync/releases/latest)

- **Native Linux desktop client (v1.8.0)**　1:1 Windows-aligned multi-tab Linux desktop workbench (`.NET 8` + `Avalonia 11`) with in-process **FreeRDP 3** (`librdpsync_freerdp.so`, TLS/NLA TOFU pinning, dynamic `disp` resize, `cliprdr` clipboard, `rdpsnd` PulseAudio, opt-in single-directory `rdpdr`), custom Skia VT100 **SSH** & dual-pane **SFTP**, native **VNC**, embedded **Scrcpy 5.1** (`libavcodec`/FFmpeg + Concentus/PulseAudio + ADB file explorer & app launcher), and full 8-file WebDAV sync, shipped as `.AppImage`, `.deb`, and portable `.tar.gz`.
- **WebDAV non-truncating overwrite protection & read-back verification (v1.7.3+)**　All RDP, SSH, VNC and remote-phone WebDAV uploads across Android, Windows, and Linux pad shorter overwrites with JSON whitespace, verify every `PUT` byte-for-byte via read-back `GET`, auto-repair bounded duplicate suffixes and allow explicit **Upload** recovery over damaged remote files.
- **SSH private-key WebDAV sync & Ed25519 (v1.7.1–v1.7.2)**　Opt-in WebDAV sync for SSH private keys and passphrases across Android, Windows, and Linux (`rdpsync_ssh_devices.json`); Android bundles Bouncy Castle (`bcprov-jdk18on 1.87`) for OpenSSH `Ed25519`/`Ed448` keys and modern KEX; desktop editors encrypt keys locally via Windows DPAPI or Linux `libsecret` / `0600` AES-256-GCM.
- **Native VNC tab (Android, Windows & Linux)**　Connect natively to TrollVNC on iPhone, Mac Screen Sharing (Apple ARD / Classic), and VNC servers on Linux and Windows (including certificate-pinned VeNCrypt and SSH tunneling), with WebDAV sync for profiles, ordering and opt-in passwords.
- **Dynamic display, quality & cursor**　Switch quality live or use RTT/FPS automatic quality; generic and Linux profiles request matching remote resolution (`SetDesktopSize`) by default; remote cursor shapes scale with the desktop.
- **SFTP, clipboard & recovery**　Open **SFTP** directly from tunneled VNC cards and sessions (drag files onto a Windows VNC tab to open the file manager); UTF-8 clipboard with Android foreground resume sync and iPhone paste; up to five automatic retries after transient network drops.

[Changelog](CHANGELOG.md) · [Published releases](https://github.com/Shermanxwz/rdpsync/releases)

## First connection

| Goal | Start here |
| --- | --- |
| Open a remote desktop | Add an RDP device with its address, port and username. Review clipboard, drive, audio and peripheral sharing before connecting. |
| Open a VNC display | Add a VNC device and select TCP or an SSH tunnel. On iPhone, use Paste for Unicode text. |
| Use a terminal or transfer files | Add an SSH host, verify its host key fingerprint, then open a terminal or SFTP from that host. |
| Control an Android device | Add a remote phone via an SSH tunnel, direct ADB or USB. Devices that support wireless debugging can also be paired first. |

**Before you sync**　Profile sync omits login passwords and SSH private keys by default. Choosing to include them writes **plaintext credentials** to the corresponding WebDAV file. Anyone with access to that file or a backup can read them. See [Privacy](PRIVACY.md).

The Android client uses the [MIT license](LICENSE). The Windows client derives from 1Remote and uses [GPL-3.0](windows/LICENSE), and the Linux desktop client also uses GPL-3.0. See [third-party notices](THIRD_PARTY_NOTICES.md).

---

## Core Features

### Native VNC

Open **VNC → Add**. Choose TCP or a saved SSH host. With a tunnel, enter the address as seen by that host, often `127.0.0.1`. Use port 5900 for a typical desktop or select 5901 for a TrollVNC server configured on that port. Choose iPhone for Home and power shortcuts. For macOS, enter a system username for Apple ARD or leave it blank for a configured VNC password.

Use the Android edge menu for touch, trackpad, zoom, keyboard and fullscreen controls. On Windows and Linux, use the session toolbar or fullscreen floating orb for controls. Hold Ctrl while scrolling to zoom on Windows. Clipboard sharing starts off on mobile/Windows VNC unless enabled in the profile. Use SSH or certificate-bearing VeNCrypt on untrusted networks. Verify a new or changed certificate fingerprint independently. The [VNC guide](docs/VNC_SYNC_PROTOCOL.md) covers login, certificate verification and sync.

### Remote phones

Use the built-in scrcpy 5.1 client over an SSH tunnel, TCP or USB across Android, Windows, and Linux. For a tunnel, select a saved SSH host and enter the ADB address and port as seen from that host.

| Goal | Display mode |
| --- | --- |
| Control apps already open on the phone | Mirror device screen |
| Run apps on a separate display that follows the local window | Fit to this window |
| Specify the resolution and density of a separate display | Custom virtual display |

Smart Auto is the default for new devices. To set a frame rate or bit rate, expand the quality section on the Android device details page or open advanced options in the desktop editor.

Smart Auto checks device and link capabilities on connection. During playback clients sample control acknowledgements, frame delivery and queue growth twice a second. The [adaptive video build](scripts/scrcpy-live/README.md) adjusts bitrate in place on supported codecs, even during a drag. If congestion persists, Auto can reduce frame rate and mirror resolution after the gesture or text composition ends. Virtual displays retain their layout. Quality recovers in steps when moving video shows headroom. Recording pauses adaptation. When recording ends, Auto resumes from the current bitrate.

Short scrolls count toward recovery even when you pause to read. The first eligible upgrade needs at least eight seconds from startup and four seconds of healthy moving video. Congestion slows later attempts. On links with sustained pressure even at low video rates, the next Auto connection can start default Opus audio at 64 kbps instead of 128 kbps.

On eligible devices Auto can compare H.264 and H.265 with synthetic frames after the session is idle. No screen content is used for this check. A successful comparison can select H.265 on a later connection to the same device and size within 30 minutes. If that selection fails to start or decode, the client retries H.264 once.

An in-memory congestion hint can lower the next Auto launch tier for the same device and transport for up to five minutes. It never changes your saved profile. Fixed presets, custom settings and camera sessions use the [unmodified scrcpy 5.1 server](https://github.com/Genymobile/scrcpy/releases/tag/v5.1).

Open Tools on Android or the session toolbar on Windows and Linux to view connection details, switch fit/fill, capture lossless PNG screenshots, browse phone storage over ADB Sync, launch installed apps, or adjust remote volume. Backlog reports how much frame delivery has fallen behind the video timestamps. RTT comes from control acknowledgements.

Tap a field to use the phone's own keyboard. On Windows and Linux, click the field and type with your desktop keyboard or IME. On Android, tap **Keys** in the bottom bar to type with your local keyboard. Use the hide button to dismiss it. The remote keyboard follows the remote OS and may remain visible while you type locally.

Standard input never polls for editors, registers a hardware keyboard or edits the phone's IME settings. **UHID hardware keyboard** is optional and can change how Android displays its own keyboard. Old profiles load without the discontinued takeover setting.

Remote phone sync verifies each WebDAV upload by reading it back. When overwriting a longer file, the client pads the end with JSON whitespace. Merge can repair a duplicated suffix only if the original document validates. For other damaged documents, choose **Upload** from a device with the complete list to replace the remote copy.

### Session controls on Android, Windows, and Linux

| Feature | Android | Windows | Linux |
| --- | --- | --- | --- |
| Remote desktop | FreeRDP supports direct touch, a trackpad and external input devices. Adaptive display and hardware decoding are separate settings. A session can fall back to software decoding. | The system RDP control supports RemoteApp, multiple monitors, domain settings and device redirection. | Embedded FreeRDP 3 (`librdpsync_freerdp.so`) renders directly inside `SessionTabWindow` with TLS/NLA TOFU pinning, dynamic `disp` resize, PS/2 scancode + Unicode input, and `Ctrl+Alt+Del`. |
| Sharing and audio | Configure clipboard and storage sharing or choose where to play sound. Microphone and camera redirection depend on permission and server support. | Expand sharing options in the editor for clipboard, drives, printers, smart cards, audio and peripherals. Clipboard redirection starts enabled. | Supports 2-way `cliprdr` UTF-8 clipboard, `rdpsnd` PulseAudio playback (with headless fallback), and explicit opt-in single-directory `rdpdr` sharing (off by default). |
| Terminal and files | The SSH terminal includes shortcut keys, text selection, paste, zoom and scrollback. Use SFTP for uploads, downloads and file management. | The SSH terminal loads a local copy of `xterm.js` in WebView2. Copy with `Ctrl+Shift+C` and paste with `Ctrl+Shift+V`. Built-in SFTP supports file transfers and management. | Custom Skia-rendered `xterm-256color` / TrueColor VT100 PTY terminal (zero external browser/process) with CJK support, TOFU host-key pinning, and an embedded dual-pane SFTP file explorer. |
| Session controls | Use the floating menu for display and input options. Open the local keyboard from the remote phone toolbar. | Use the tab switcher in narrow windows and the draggable floating menu to exit full screen. | Multi-tab session workbench with edge-snapping fullscreen floating orb (protocol-aware quick actions for RDP, VNC, SSH, and Scrcpy) and automatic focus release on mouse leave. |

### Cross-Device Private WebDAV Sync

RDP, SSH, VNC and remote phones use separate files across Android, Windows, and Linux. You can upload, download or merge changes. If the server lacks strong ETags, reading the file again before upload cannot prevent every conflict. Use one writer at a time.

| File in WebDAV Collection | Contents | Sync Mode |
| --- | --- | --- |
| `rdpsync_profiles.json` | RDP connection metadata & custom order | Default (passwords omitted) |
| `rdpsync_devices.json` | Legacy RDP profiles with **plaintext passwords** | Explicit opt-in with upload warning |
| `rdpsync_ssh_profiles.json` | SSH host metadata, groups, tags & order | Default SSH manual sync |
| `rdpsync_ssh_devices.json` | SSH profiles + **plaintext login passwords, private keys & passphrases** | Explicit opt-in (backward-compatible with v1.5.1+) |
| `rdpsync_vnc_profiles.json` | VNC endpoints, SSH references, presets and order | Default VNC sync |
| `rdpsync_vnc_devices.json` | VNC profiles and **plaintext login passwords** | Explicit opt-in |
| `rdpsync_scrcpy_profiles.json` | Remote phone connections and display settings | Default metadata sync |
| `rdpsync_scrcpy_devices.json` | Remote phone profiles and available plaintext SSH passwords | Opt-in password sync |

> **Security Note**: Trusted RDP, SSH, and VNC host/certificate fingerprints **always remain device-local** and are never uploaded to WebDAV. SSH passwords, private keys, and passphrases are only uploaded when you explicitly opt into `rdpsync_ssh_devices.json`. HTTPS protects data in transit, while anyone with read access to your WebDAV server or its backups can read files stored there.

---

## Architecture & Tech Stack

| Layer | Android (`app/`) | Windows (`windows/`) | Linux (`linux/`) |
| --- | --- | --- | --- |
| **Language & UI** | Kotlin, Jetpack Compose, Material 3 (Material You) | C# (.NET 9), WPF, custom rounded dark/light theme | C# (.NET 8), Avalonia 11.2.3, Skia dark/light theme |
| **RDP Engine** | FreeRDP 3.32.2 + WinPR + OpenSSL 3.5.9 LTS (JNI/C, NDK) | Windows System RDP ActiveX (`AxMsRdpClient09`) | Native FreeRDP 3.x + WinPR 3 + OpenSSL 3 (`librdpsync_freerdp.so` C ABI) |
| **Audio / Video / Peripherals** | MediaCodec H.264/AVC444, AAudio/OpenSLES (`RDPSND`/`AUDIN`), NDK Camera2 (`RDPECAM`), `RDPDR`, `CLIPRDR`, `RDPEI` | Native RDP redirection (Clipboard, Drives, PnP USB, Audio, Mic, Camera, Printer, SmartCard, Ports) | `libavcodec`/FFmpeg H.264/HEVC/AV1, Concentus Opus + `libpulse-simple`, `DISP`, `CLIPRDR`, `RDPSND`, opt-in `RDPDR` |
| **VNC** | Kotlin RFB, Android bitmap decoding, shared desktop gestures | .NET RFB and WPF native tabs with a BGRA back buffer | .NET RFB 3.3/3.7/3.8 + Avalonia `WriteableBitmap` (`Bgra8888`) |
| **SSH & SFTP** | JSch 2.28.9 + Bouncy Castle 1.87 (`Ed25519`/`Ed448` & modern KEX) + custom ANSI/VT terminal emulator & SFTP manager | SSH.NET + locally bundled `xterm.js` in WebView2 | SSH.NET 2026.0.1 + custom Skia VT100/`xterm-256color` PTY & dual-pane SFTP |
| **Local Persistence** | Room (SQLite) + Android Keystore AES-GCM credential cipher | Local SQLite (Dapper) + Windows DPAPI credential protection | SQLite + `libsecret-1` keyring (`0600` HKDF-SHA256 AES-256-GCM fallback) |
| **Cross-Device Sync** | OkHttp HTTPS WebDAV client (`rdpsync_*` JSON wire protocol) | .NET HttpClient HTTPS WebDAV coordinator (`rdpsync_*` JSON wire protocol) | .NET HttpClient 8-file non-truncating HTTPS WebDAV orchestrator |
| **CI & Automated Verification** | GitHub Actions: Native JNI build + regression tests, Unit/Lint/Signed APK, Product UI acceptance, xrdp/GNOME/API29 emulator E2E | GitHub Actions: .NET 9 build, MSTest tests, automated GUI screenshot acceptance, public source privacy gate | GitHub Actions Ubuntu 24.04: CMake/Ninja, `-warnaserror`, 34 MSTests, 31-step 4-protocol live Xvfb E2E (`xrdp`/`Xvnc`/`sshd`/H.264), `.tar.gz`/`.AppImage`/`.deb` |

---

## Quick Start: Sync Devices

1. Create a private **HTTPS WebDAV** folder (e.g., Nextcloud, OwnCloud, Synology, or private Nginx/Caddy WebDAV) with a dedicated app password.
2. Open **WebDAV Settings** on Android, Windows, or Linux, enter the same collection URL and account, test the connection, and save.
3. **RDP Sync**: Upload profiles from your primary device, then Download or Merge on your other devices (local passwords survive profile-only imports).
4. **SSH Sync**: Open the cloud sync menu in the SSH list, choose **Two-Way Merge / Upload / Download** (optionally check **Include SSH passwords / private keys** on participating clients if desired), and sync.
5. **VNC & Remote phones**　Open sync from the VNC or remote phone list, choose the same mode across clients and confirm the destination.
6. Check the server identity on first use and when it changes. Android and Linux pin RDP certificate SHA-256 fingerprints locally (TOFU with changed-certificate blocking), Windows uses the system RDP control’s certificate policy, and SSH host keys and VeNCrypt VNC certificates are verified locally on each client.

---

## Security & Privacy

- **Network access**　Sessions and sync use servers you choose. The Windows version checker queries GitHub for the latest release.
- **Strict Identity Verification**:
  - Android and Linux RDP enforce mandatory TLS + Trust-On-First-Use (TOFU) leaf-certificate SHA-256 pinning and block unexpected certificate changes (legacy non-TLS RDP is disabled).
  - SSH host keys and VeNCrypt VNC certificates are verified locally by SHA-256 fingerprint across all three platforms.
- **Device-Bound Credential Storage**: Android Keystore (AES-GCM, backup disabled) on mobile; Windows DPAPI (current-user scope) on Windows; `libsecret` keyring (`0600` HKDF-SHA256 + AES-256-GCM fallback) on Linux.
- Read full details in [SECURITY.md](SECURITY.md), [PRIVACY.md](PRIVACY.md), [docs/SSH_SYNC_PROTOCOL.md](docs/SSH_SYNC_PROTOCOL.md), [docs/VNC_SYNC_PROTOCOL.md](docs/VNC_SYNC_PROTOCOL.md), and [docs/VERIFICATION.md](docs/VERIFICATION.md).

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

### Linux
Requires Ubuntu 24.04+ (or equivalent Linux x64 distro) with `.NET 8 SDK`, `CMake`, `Ninja`, `pkg-config`, `freerdp3-dev`, `libssl-dev`, and `python3` (see [linux/README.md](linux/README.md) for distro packages and Xvfb E2E):

```bash
python3 -c 'import pathlib, runpy; runpy.run_path("scripts/restore-scrcpy-server.py")["restore"](pathlib.Path("linux/RdpSync.Linux/obj/scrcpy/scrcpy-server.jar"))'
cmake -S linux/RdpSync.Linux.Native -B linux/RdpSync.Linux.Native/build -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build linux/RdpSync.Linux.Native/build
dotnet build linux/RdpSync.Linux.sln -c Release -warnaserror
dotnet test linux/RdpSync.Linux.sln -c Release --no-build
bash linux/package-linux.sh /tmp/rdpsync-linux-dist
```

For contribution guidelines and privacy pre-push checks, see [CONTRIBUTING.md](CONTRIBUTING.md) and [CHANGELOG.md](CHANGELOG.md).
