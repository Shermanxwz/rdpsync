# RdpSync for Linux Desktop (`v1.8.0`)

Native Linux x64 desktop workbench for **RDP**, **SSH / SFTP**, **VNC**, and **Remote Android Phones (Scrcpy 5.1)**, built with `.NET 8`, `Avalonia 11.2.3`, and an in-process **FreeRDP 3.x** C bridge (`librdpsync_freerdp.so`). Fully wire-compatible with RdpSync for Android and Windows over private HTTPS WebDAV.

## 1:1 Capability Parity with Windows

| Capability | Linux Implementation (`linux/`) |
| --- | --- |
| **Embedded Multi-Tab Workbench** | `SessionTabWindow` with protocol badges, live telemetry bar, responsive dark/light palettes, system tray integration, and edge-snapping `FullscreenFloatingOrbWindow` |
| **RDP (Native Embedded)** | In-process `librdpsync_freerdp.so` (`freerdp3` + `freerdp-client3` + `winpr3`, zero external `xfreerdp` process): TLS/NLA negotiation, `0600` TOFU & changed-certificate blocking (`RdpCertificatePins`), `BGRA32` dirty-rect rendering, `disp` dynamic resolution, `cliprdr` 2-way UTF-8 clipboard, `rdpsnd` PulseAudio (`sys:fake` headless fallback), opt-in single-folder `rdpdr` (strictly OFF by default), `Ctrl+Alt+Del`, and `OPENSSL_cleanse` credential wiping |
| **SSH Terminal & Dual-Pane SFTP** | `SSH.NET 2026.0.1` + custom Skia `Vt100TerminalBuffer` (`xterm-256color` / TrueColor, CJK double-width glyphs, alternate screen `?1049h/l`, scrollback, clipboard) + TOFU / red host-key-change MITM blocking (`SshLocalHostPins`) + embedded dual-pane `SshSftpTabHost` (`Ed25519` / RSA keys & passwords) |
| **VNC (Native RFB)** | Pure managed RFB 3.3 / 3.7 / 3.8 engine (`Raw`, `CopyRect`, `Hextile`, `Zlib`, `ZRLE`, `Tight`, `RichCursor`), None / VNC DES / Apple ARD / certificate-pinned VeNCrypt TLS, direct TCP or SSH tunnel, `SetDesktopSize`, RTT-adaptive quality, and 2-way UTF-8 clipboard |
| **Remote Phones (Scrcpy 5.1)** | Built-in ADB client (TCP, SSH tunnel, or local USB `adb` bridge, Android 11+ wireless pairing, USB discovery), Smart Auto two-stage adaptive bitrate/resolution, sub-millisecond `libavcodec` P/Invoke + `ffmpeg` fallback H.264/H.265/AV1 decoder (live rotation), `Concentus` Opus + `libpulse-simple` audio, lossless PNG capture, MP4 recording, `ScrcpyFileExplorerWindow` (`AdbSyncClient`), and `ScrcpyAppLauncherWindow` |
| **8-File WebDAV Sync & Local Secrets** | Full 8-file schema-1 HTTPS WebDAV sync (`Upload` / `Download` / `Merge`) with trailing space (`0x20`) padding on shorter `PUT`s, 3-attempt byte-for-byte read-back `GET` verification, and `libsecret-1.so.0` keyring encryption (`0600` HKDF-SHA256 + AES-256-GCM fallback) |

## Runtime Dependencies

Self-contained release packages already bundle the `.NET 8` runtime and Avalonia/Skia libraries. Install the native FreeRDP 3, media, and keyring runtime packages from your distribution:

- **Ubuntu 24.04+ / Debian 13+**:
  ```bash
  sudo apt-get update
  sudo apt-get install -y libfreerdp3-3 libfreerdp-client3-3 libwinpr3-3 libssl3 \
    libsecret-1-0 libx11-6 libfontconfig1 ffmpeg libpulse0 adb
  ```
- **Fedora 40+**:
  ```bash
  sudo dnf install -y freerdp-libs openssl-libs libsecret libX11 fontconfig \
    ffmpeg-free pulseaudio-libs android-tools
  ```
- **Arch Linux**:
  ```bash
  sudo pacman -S --needed freerdp openssl libsecret libx11 fontconfig \
    ffmpeg libpulse android-tools
  ```

## Installation & Launch

### 1. AppImage (Single-File, No Installation)
```bash
chmod +x RdpSync-v1.8.0-linux-x64.AppImage
./RdpSync-v1.8.0-linux-x64.AppImage
# On systems without FUSE2:
./RdpSync-v1.8.0-linux-x64.AppImage --appimage-extract-and-run
```

### 2. Debian / Ubuntu Package (`.deb`)
```bash
sudo apt-get install -y ./rdpsync_1.8.0_amd64.deb
rdpsync
```

### 3. Portable Archive (`.tar.gz`)
```bash
tar -xzf RdpSync-v1.8.0-linux-x64-portable.tar.gz
cd RdpSync-v1.8.0-linux-x64
./rdpsync
```

## XDG Data Paths & CLI Options

By default, RdpSync follows the XDG Base Directory specification with `0700` / `0600` owner-only permissions:

- **Config**: `${XDG_CONFIG_HOME:-~/.config}/RdpSync/RdpSync.json`
- **Local Stores & Pin Vaults**: `${XDG_DATA_HOME:-~/.local/share}/RdpSync/` (`RdpSync.db`, `rdp-pins/`, `SshHostPins/`, `ssh/`, `vnc/`, `scrcpy/`)
- **Logs**: `${XDG_STATE_HOME:-~/.local/state}/RdpSync/logs/rdpsync.log`
- **Autostart Entry**: `${XDG_CONFIG_HOME:-~/.config}/autostart/rdpsync.desktop`

Supported command-line flags:

```text
rdpsync-linux [options]
  --data-dir <dir>       Override XDG config/data/state root directory (portable/isolated mode)
  --ui-self-test <dir>   Run full 4-protocol live Xvfb E2E acceptance suite and write JSON/PNG report
  -v, --version          Print RdpSync, native FreeRDP, and .NET runtime versions
  -h, --help             Show CLI usage help
```

## Building & Packaging from Source

Requires `.NET 8 SDK`, `CMake >= 3.16`, `Ninja`, `pkg-config`, `gcc`/`clang`, `freerdp3-dev`, `libssl-dev`, and `python3` (from the repository root):

```bash
# 1. Restore verified stock scrcpy-server v5.1
python3 -c 'import pathlib, runpy; runpy.run_path("scripts/restore-scrcpy-server.py")["restore"](pathlib.Path("linux/RdpSync.Linux/obj/scrcpy/scrcpy-server.jar"))'

# 2. Build native FreeRDP 3 C bridge (librdpsync_freerdp.so)
cmake -S linux/RdpSync.Linux.Native -B linux/RdpSync.Linux.Native/build -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build linux/RdpSync.Linux.Native/build

# 3. Build & run unit tests (0 warnings enforced)
dotnet build linux/RdpSync.Linux.sln -c Release -warnaserror
dotnet test linux/RdpSync.Linux.sln -c Release --no-build

# 4. (Optional) Run full 31-step 4-protocol live E2E acceptance under Xvfb
xvfb-run -a -s "-screen 0 1440x900x24" \
  ./linux/RdpSync.Linux/bin/Release/net8.0/rdpsync-linux \
  --data-dir /tmp/rdpsync-test-data \
  --ui-self-test /tmp/rdpsync-test-report

# 5. Build self-contained .tar.gz, .AppImage, .deb, and SHA256SUMS.txt
bash linux/package-linux.sh /tmp/rdpsync-linux-dist
```
