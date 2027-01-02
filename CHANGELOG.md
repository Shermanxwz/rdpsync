# Changelog

## 1.8.0 - 2027-01-03

- **Native Linux Desktop Client (`linux/`, 1:1 Windows Capability Parity)**:
  - Added a native `.NET 8` + `Avalonia 11.2.3` multi-tab Linux x64 desktop client with responsive dark/light themes, XDG Base Directory isolation (`--data-dir`), `libsecret-1` keyring encryption (`0600` HKDF-SHA256 + AES-256-GCM fallback), system tray integration, and an edge-snapping fullscreen floating orb.
  - **Embedded FreeRDP 3 (`RdpTabHost` + `librdpsync_freerdp.so`)**: Built an in-process C bridge linking system `freerdp3` / `freerdp-client3` / `winpr3` (zero external `xfreerdp` process) with TLS/NLA negotiation, `0600` TOFU SHA-256 certificate pinning and changed-certificate blocking, opaque `BGRA32` dirty-rect rendering, `disp` dynamic resize, `cliprdr` 2-way UTF-8 clipboard, `rdpsnd` PulseAudio (`sys:fake` headless fallback), opt-in single-directory `rdpdr` (off by default), `Ctrl+Alt+Del`, and `OPENSSL_cleanse` credential zeroization.
  - **Embedded SSH / SFTP, VNC, and Scrcpy 5.1**: Added zero-external-process `SSH.NET` + custom Skia `Vt100TerminalBuffer` (`xterm-256color`/TrueColor, CJK double-width, TOFU & host-key-change blocking) and dual-pane `SshSftpTabHost`; pure managed RFB 3.3/3.7/3.8 `VncTabHost` (Apple ARD, Classic DES, pinned VeNCrypt TLS, SSH tunnel, adaptive quality); and embedded Scrcpy 5.1 `ScrcpyTabHost` (`libavcodec`/FFmpeg H.264/HEVC/AV1 decoding, Concentus Opus + `libpulse-simple` audio, wireless pairing, USB discovery, ADB Sync file explorer, and app launcher).
  - **8-File Non-Truncating WebDAV Sync, 3-Format Packaging & Ubuntu CI**: Full cross-platform wire compatibility with Android and Windows (`v1.7.3` space-padded non-truncating `PUT` + 3-attempt byte-for-byte read-back `GET`), self-contained `.AppImage`, `.deb`, and portable `.tar.gz` packaging (`linux/package-linux.sh`), and automated 31-step 4-protocol live Xvfb E2E verification on Ubuntu 24.04 (`.github/workflows/linux.yml`).

**三端更新（Linux 原生桌面端首发）**

- **新增 Linux 原生桌面客户端（与 Windows 端四大协议 1:1 对齐）**：
  - 基于 `.NET 8` + `Avalonia 11.2.3` 打造多标签会话工作台，支持深浅双色主题、XDG 标准目录与 `--data-dir` 便携隔离、`libsecret-1` 系统密钥环（含 `0600` HKDF-SHA256 + AES-256-GCM 兜底加密）、托盘驻留及全屏四边吸附悬浮球；
  - **进程内嵌 FreeRDP 3 远程桌面（`librdpsync_freerdp.so` + `RdpTabHost`）**：支持 TLS/NLA 协商、服务端证书 SHA-256 首次信任固定（TOFU）与变更红色阻断、`disp` 动态分辨率、`cliprdr` 双向剪贴板、`rdpsnd` PulseAudio 音频、默认严格关闭的显式单目录 `rdpdr` 映射、`Ctrl+Alt+Del` 及断开时内存凭据清零；
  - **原生 SSH / SFTP、VNC 与 Scrcpy 5.1 远程手机**：内置自绘 Skia `xterm-256color` 交互终端与双栏 SFTP 文件管理器、纯托管 RFB/VNC 标签页（支持 Apple ARD / VeNCrypt / SSH 跳板），以及基于 `libavcodec`/FFmpeg + Concentus/PulseAudio 的低延迟 Scrcpy 5.1 手机投屏（含无线配对、USB 扫描、远程文件管理与应用启动器）；
  - **8 文件防截断 WebDAV 同步与三形态发布包**：全面兼容 Android 与 Windows 的 8 文件防残留回读校验协议，提供免安装 `.AppImage`、Ubuntu/Debian `.deb` 与便携 `.tar.gz` 安装包，并接入 Ubuntu 24.04 云端四协议真机 Xvfb CI。

## 1.7.3 - 2026-12-31

- **WebDAV Non-Truncating Overwrite & Read-Back Integrity Fix (Android & Windows)**:
  - Unified RDP (`rdpsync_profiles.json`, `rdpsync_devices.json`), SSH (`rdpsync_ssh_profiles.json`, `rdpsync_ssh_devices.json`), and VNC (`rdpsync_vnc_profiles.json`, `rdpsync_vnc_devices.json`) WebDAV clients with the remote-phone (`ScrcpyProfileDav`) upload integrity safeguards.
  - Added trailing ASCII space (`0x20`) padding whenever a `PUT` overwrites a longer existing remote document so non-truncating WebDAV backends never retain stale trailing JSON or deleted credential fragments.
  - Added 3-attempt byte-for-byte post-`PUT` read-back verification (`250ms * attempt` backoff), bounded duplicate-suffix auto-repair (`<= 64` bytes), and explicit `Upload` recovery over damaged remote files when local profiles are non-empty.
  - Bumped release version to `1.7.3` (`versionCode = 44` on Android, `1.7.3.0` on Windows).

**双端更新**

- **统一修复 RDP / SSH / VNC WebDAV 短文件覆写尾部残留与写后回读校验**：
  - 将 RDP、SSH 与 VNC 的 6 类 WebDAV 同步文件全面对齐远程手机模块的防残留写入机制：覆写更短内容时自动以 JSON 合法空格（`0x20`）补齐至原文件字节长度，彻底杜绝部分不截断尾部的 WebDAV 网关残留旧 JSON 尾段或已删除凭据片段；
  - 每次 `PUT` 写入后执行最多 3 次逐字节 `GET` 回读校验，不一致时立即报错并保护本机数据；
  - 支持受界重复尾缀（`<= 64 B`）自动修复，并在远端同步文件已损坏时允许从资料非空的设备通过显式「上传」直接覆盖恢复。

## 1.7.2 - 2026-12-29

- **Android Ed25519 / Modern SSH Cryptography Fix**:
  - Bundled Bouncy Castle (`org.bouncycastle:bcprov-jdk18on:1.87`, MIT license) with `mwiede/jsch` so Android ART supports OpenSSH `Ed25519` / `Ed448` private-key authentication, `curve25519-sha256` / `mlkem768x25519-sha256` KEX, and `chacha20-poly1305@openssh.com` (previously Android ART lacked JDK 15 `EdECPrivateKeySpec`, causing `Ed25519` keys synced via WebDAV to fail public-key authentication on Android).
  - Verified live OpenSSH `Ed25519` private-key WebDAV round-trip, Android Keystore persistence, and SFTP authentication directly on the GitHub-hosted Android 15 Emulator.
  - Updated Android SSH credential help copy to reflect WebDAV private-key sync.
- **Windows Unified SSH Edit Dialog & WebDAV Private-Key Upload Fix**:
  - Updated the main-window SSH device editor to inspect local DPAPI credentials and clearly display saved private-key/password status (plus one-click clear/replace).
  - Importing an OpenSSH/PEM private key file (with optional passphrase) in the Windows SSH edit dialog now immediately encrypts and saves it into DPAPI so WebDAV Upload includes the private key right away without requiring a prior connection.
  - Updated main-window WebDAV sync confirmation and result summary to display synced SSH private-key counts alongside passwords.
  - Bumped release version to `1.7.2` (`versionCode = 43` on Android, `1.7.2.0` on Windows).

**双端更新**

- **修复 Android 端 `Ed25519` 私钥无法登录 SSH 的问题**：为 Android 打包 `Bouncy Castle (bcprov-jdk18on 1.87)` 轻量加密后端，补齐 Android ART 缺失的 `Ed25519` / `Ed448` 签名与现代密钥交换算法，并在 GitHub Actions 真实 Android 15 模拟器上完成 `Ed25519` 私钥登录与 SFTP 端到端验证。
- **修复 Windows 主界面「编辑 SSH 设备」弹窗与 WebDAV 同步提示**：
  - 打开编辑弹窗时实时检测本机 DPAPI 已保存的 SSH 私钥/密码状态并清晰提示，支持一键清除或替换凭据；
  - 在弹窗中选择并导入 OpenSSH/PEM 私钥文件（支持口令）后立即加密写入本机 DPAPI，无需先连一次即可直接通过 WebDAV 上传同步私钥；
  - 更新主界面 WebDAV 上传确认文案及同步结果条，明确显示同步的 SSH 密码数与私钥数。

## 1.7.1 - 2026-12-28

- **Dual-platform SSH Private Key WebDAV Sync (Android & Windows)**:
  - Extended `rdpsync_ssh_devices.json` with a backward-compatible optional `privateKeys` map (`key` + optional `passphrase`) alongside `passwords`, allowing one-click opt-in WebDAV sync of SSH private keys across Android and Windows.
  - Added mutual replacement between password and private key during `Download` / `Merge`, strict wire validation (65,536-byte key limit, supported OpenSSH/PEM headers, overlap rejection, secret-redacted errors), Android Keystore AES-256-GCM storage, and Windows DPAPI pending (`RSP1`) + host-fingerprint-bound private key storage.
  - Verified cross-client Kotlin ↔ .NET WebDAV private-key round-trips via `CrossClientLoopbackTest` and Windows/Android unit suites.
  - Bumped release version to `1.7.1` (`versionCode = 42` on Android, `1.7.1.0` on Windows).

## 1.7.0 - 2026-12-23

- Added native VNC for iPhone, macOS, Linux and Windows with Apple ARD, Classic VNC, pinned VeNCrypt and SSH forwarding. Separate schema 1 WebDAV documents sync ordered profiles and optional passwords.
- Tunneled sessions open the SSH host’s verified SFTP browser. Windows supports an adjacent file tab and drag-to-open.
- Added server-aware desktop resizing, live quality selection, automatic quality based on RTT and frame delivery, remote cursor shapes and session statistics.
- Added UTF-8 clipboard support, foreground sync on Android and iPhone paste. Established sessions retry transient network failures up to five times.

**双端更新**

- 新增独立原生 VNC 页，支持 iPhone、macOS、Linux 和 Windows。支持 Apple ARD、传统 VNC、证书固定的 VeNCrypt 与 SSH 隧道。WebDAV 沿用独立的 schema 1 配置与可选密码文档。
- 隧道会话可打开关联主机的 SFTP 浏览器。Windows 支持相邻标签和拖入文件打开管理器。
- 新增按窗口调整远端分辨率、画质热切换、按延迟和帧率自动调档、远端光标和实时统计。
- 支持 UTF-8 剪贴板、Android 前台恢复同步和 iPhone 粘贴。已出画的会话遇到临时网络故障时最多重试五次。

## 1.6.11 - 2026-12-18

- Windows now lets you sort SSH host cards from the home screen with the same drag, move-to-top, previous and next controls as RDP.
- Each move saves the order locally. During a search, hidden hosts stay in place. WebDAV carries the order with the SSH profiles, keeping credentials linked to the same host IDs.
- Android remains at 1.6.10.

## 1.6.10 - 2026-12-16

- Android RDP and remote phone sessions use the safe display area by default and remember your full-screen preference.
- Windows fixes hangs and crashes when opening, switching or closing sessions.

## 1.6.9 - 2026-12-16

- Restore the last maximized or normal window for each saved, resizable Windows session. Minimize, F11 and tab switches preserve the separate restore size.
- Recover Smart Auto quality across short scrolls and reading pauses. Allow earlier trials on healthy new connections, then back off after congestion. Adjust ADB video credit from delivered frames and control delays. On a recent severely constrained path, start default Opus audio at 64 kbps for the next Auto connection.
- Measure synthetic AVC and HEVC samples during idle time on eligible phones. An approved result can select HEVC on a later connection. A video startup or decoder failure returns to AVC once. Fixed and custom presets remain unchanged.
- Keep Android RDP decoder fallback local to the current session. Pause rejected automatic resize requests without disabling local frame pacing or changing the saved preferences.

## 1.6.8 - 2026-12-16

- Leave the phone keyboard under Android control. Use the Android toolbar for local typing or the focused desktop editor on Windows. Retire automatic keyboard takeover, input-field polling and remote settings scripts. Existing profiles remain readable.
- Use the unmodified scrcpy 5.1 release for fixed presets and cameras, and a pinned [adaptive video variant](scripts/scrcpy-live/README.md) for Auto display sessions. UHID keyboard input remains optional.
- Keep live bitrate changes during drags. Delay format changes until input settles, recover in smaller steps, and reuse recent congestion hints for the same device and transport for up to five minutes.
- Test native phone input against real Android editors, verify desktop focus changes, and reject unexpected server commands in hosted playback tests.

## 1.6.7 - 2026-12-15

- Restore drag and double-click on unused Windows title bar space, including narrow session windows. Keep the recent sessions toggle and Exit in the tray.
- Verify Android actually recognizes the remote hardware keyboard before claiming local takeover. Use a shared session-scoped helper on both controllers and restore the original setting when releasing it. Apply a display-specific keyboard policy on virtual screens and dismiss unexpected mirrored IMEs on supported Android 15+ devices.
- Use in-session bitrate control for Auto on both controllers. Defer format changes during active gestures or composition and keep the existing virtual display, audio and input sessions.
- Build the bundled scrcpy 5.1 variant from a pinned source revision with a documented patch.

## 1.6.6 - 2026-12-15

- Remember normal window sizes separately for each saved device on Windows. Keep controls visible in narrow title bars and allow switching overflow tabs from a menu.
- Show the Android controller keyboard for a fresh editor tap. Match numeric, phone and text layouts, discard stale input connections and keep the manual keyboard button available.
- Make the remote keyboard an explicit session action on Android and Windows. Restore the phone's settings on handoff and support a time-limited fallback for devices without a virtual USB keyboard.
- Repair a repeated suffix on otherwise valid WebDAV phone documents. Prevent shorter uploads from leaving old credential bytes and verify every upload by reading it back before recording success.

## 1.6.5 - 2026-12-15

- Adapt remote phone mirroring to video backlog and control acknowledgements on Android and Windows. Reduce quality during sustained congestion and restore it gradually when the link recovers.
- Keep keyboard input on the controlling device by default. Open the Android keyboard only on request and switch to the remote keyboard from either client.
- Fix editing a saved phone from its Windows session tab. Reconnect to apply saved changes.
- Retry a stalled first picture on Android using the buffered key frame after a rotation or refresh.
- Use the Windows executable version for the About page, diagnostics and update checks.
- Add Opus playback on Windows and expose scaling, volume and connection diagnostics in both clients.

## 1.6.4 - 2026-12-15

- Keep remote phone controls responsive under video backpressure. Recover missing decoder references in the same session and surface connection errors with a retry action.
- Keep virtual displays open during automatic quality selection. Update the input geometry with decoded images and postpone window resizing during a drag.
- Keep Android video dimensions stable when the local keyboard opens. Only pan for a covered input position.
- Simplify remote phone setup, surface display choices and preserve exact custom video settings on Android and Windows.
- Route long text through the clipboard protocol and report oversize pastes without interrupting playback.

For the earlier remote phone releases see [1.6.0](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.6.0), [1.6.1](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.6.1), [1.6.2](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.6.2) and [1.6.3](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.6.3).

## 1.5.7 (Android) - 2026-12-14

- Removed the static `1280 × 720` resolution pill and hardcoded `TLS · NLA` badge from Android home RDP cards so cards stay clean and uncluttered.
- Home RDP cards now only display status badges when genuinely relevant (`Admin` when `/admin` console session is enabled, or missing/locked password warning).

## 1.5.6 - 2026-12-14

### Brand & Unified Icon (Desktop + Mobile 1:1)
- Replaced the legacy icon across both Windows (`LOGO.ico`, `LOGO_D.ico`, `logo32~400.png`), Android (`ic_launcher_{background,foreground,monochrome}.xml` + all `mipmap-*` densities), and `assets/rdpsync_icon.svg` with a unified "Less is More" satin emerald-teal + obsidian display + luminous mint `>_` icon, sharp from `16×16` taskbar to `512×512` launcher and Android 13+ monochrome themed icons.

### Android
- Redesigned `DeviceDetailScreen` to remove the redundant Connection Info card and replace it with a single Material You **Remote Sharing & Experience** card right below the primary connect CTA, automatically persisting every choice across sessions and syncing with in-session display/network settings:
  - Phone storage redirection (`RDPDR`), bidirectional clipboard text sync (`CLIPRDR`, default ON with loopback guard & 512 KB cap), 3-mode remote audio selector (`Play on phone` / `Keep on remote PC` / `Mute`), on-demand microphone redirection (`AUDIN` via AAudio/OpenSLES, runtime `RECORD_AUDIO` only when enabled), on-demand camera redirection (`RDPECAM` via FreeRDP 3.32.2 Android NDK Camera2 HAL + MediaCodec H.264, runtime `CAMERA` only when enabled), and persisted hardware decode (`H.264 / AVC444`).
- Added per-device `/admin` console session toggle (`FreeRDP_ConsoleSession`) in `DeviceEditScreen`.
- Added full external Bluetooth/USB mouse (`TOOL_TYPE_MOUSE` hover, left/right/middle buttons, scroll wheel) and physical hardware keyboard scancode passthrough, `FLAG_KEEP_SCREEN_ON` during active RDP/SSH sessions, and frosted 1-tap reconnect banners on weak-network disconnects (preserving SSH 1,200-line scrollback).
- Polished Android SSH terminal with persisted two-finger pinch-to-zoom (`10sp..20sp`), 20s SSH KeepAlive heartbeat, bracketed paste with newline normalization, and smart long-press word/path/URL selection.

### Windows
- Added true borderless fullscreen for RDP, SSH, Telnet, and Serial sessions (with legacy RDP blue connection bar disabled) paired with a dedicated transparent draggable magnetic `FullscreenFloatingOrbWindow` (auto-dims when idle, hides/restores with focus on `Alt+Tab`, and expands a compact 4-item frosted dark menu: `Exit Fullscreen`, `Reconnect`, `Send Ctrl+Alt+Del` for RDP, and `Disconnect & Close`).
- Removed the titlebar Always-on-Top pin button, legacy `Show 'Icon' button`, and redundant `Customize` tab submenu.
- Restored full copy/paste and usability in Windows SSH/Telnet/Serial terminals (`Ctrl+Shift+C`/`Ctrl+Insert` copy, `Ctrl+Shift+V`/`Shift+Insert` bracketed paste, dark right-click context menu, rounded compact micro-toolbar with `SFTP`/`Copy`/`Paste`/`Clear`/`A-`/`A+`/`Fullscreen`, persisted `Ctrl+Wheel` zoom, 5,000-line scrollback) while keeping untrusted remote `OSC 52`/`OSC 8` blocked.
- Restored full protocol configuration options in the rounded New/Edit Device modal (expandable **Connection, Display & Sharing** panel with slim rounded scrollbar): RDP/RemoteApp clipboard (default ON), local drives, PnP USB, 3-mode audio, microphone, printer, camera, smartcard, ports, fullscreen/multi-monitor, domain, SSH private key picker, Serial COM port auto-scan & baud/8N1 framing, LocalApp arguments, and unified dark/light FTP host theming — automatically remembering user defaults across new devices.

## 1.5.5 - 2026-12-14

### Android
- Redesigned the SSH terminal to match Termius's dark midnight-navy visual language (`#0E1320`, top session tab pills with emerald active state, crisp ANSI palette, bright emerald block cursor) while using the native mobile IME with a compact 2-row Termius accessory bar (selection/copy, paste, `{}` symbol strip, SFTP shortcut, sticky `Ctrl`/`Alt`, arrow keys, `Tab`/`Esc`/`Del`).
- Added a 1,200-line terminal scrollback buffer and drag text selection with a floating Copy / Copy All / Paste bar, and removed `FLAG_SECURE` (`SecureFlagPolicy.SecureOn`) from SSH dialogs so users can take screenshots freely.
- Upgraded the Android SFTP browser to a full read/write manager supporting file downloads (SAF), in-app text editing and save-back, permissions (`chmod`), local file uploads, new folders, rename, recursive directory delete, quick action bar, soft light-theme badges, and non-truncating compact metadata.
- Removed the redundant "Show toolbar" toggle from the connected RDP floating HUD and redesigned the menu into an equal-height symmetric grid (`1 full-width + 2×2`) that stays clean across 320dp/600dp and 1.0x/1.5x font scaling.

### Windows
- Refined home cards into a balanced 3-column layout (`320×174`) showing full device names without horizontal or vertical clipping, removed multi-select checkboxes, selection green outlines, duplicate actions, and legacy PuTTY/WinSCP blocks, and unified RDP and SSH cards with consistent bottom-row SVG icon buttons.
- Fixed the reorder banner layout so it pushes the card grid down cleanly without overlapping top-row cards.
- Replaced the legacy full-page server editor with the modern centered rounded New/Edit Device modal featuring a segmented pill protocol selector and unlocked host/port/username editing for existing SSH profiles.
- Restored usable protocols with built-in WebView2 `xterm.js` runners for Telnet and Serial, direct SFTP explorer routing, and optional local VNC viewer selection, paired with dynamic top protocol tabs that appear when devices are added and disappear when the last device of a protocol is deleted.
- Upgraded the Windows SFTP explorer with full dark/light theme support, async text editing/saving, file & folder download, upload, permissions (`chmod`), mkdir, rename, recursive folder delete, context menu, keyboard shortcuts, and human-readable file sizes.
- Localized remaining raw English SSH WebDAV sync banner messages into clean Chinese.

## 1.5.2 (Android)

- Fix a blank home screen after tapping Back twice in quick succession. A departing SSH or RDP screen can only close itself. A delayed callback from an earlier visit cannot close a newly opened screen.
- Cover repeated taps, Android Back and nested editor navigation on phone and expanded layouts.

## 1.5.1

- Reuse the RDP list, sorting controls, sync menu and settings on Android. Tap a host to open a terminal or use the folder icon for SFTP.
- Keep the Android terminal input and SFTP list within the visible window. On short screens the terminal shortcuts move beside the input so the keyboard leaves room to type and send.
- Sync directly from the Windows host list and double-click to connect. Use saved credentials automatically and keep a manual login picker available.
- Trust a new SSH host in one click on either platform. Show both fingerprints when a key changes and resume the connection after approval.
- Save or update SSH login passwords directly in the Windows and Android host editors. The Windows login prompt can also save a local connection card to the SSH catalog after successful sign-in.
- Optionally transfer SSH profiles and login passwords in a separate plaintext WebDAV file, `rdpsync_ssh_devices.json`. Choose merge, upload or download. Private keys, passphrases and host trust stay on the device.
- Update existing SSH files on WebDAV servers with weak or missing ETags. Both clients read the file again before writing and stop if any bytes changed.
- Test a password round trip using both client implementations against a disposable SSH and WebDAV service.

## 1.5.0

- Added a Windows WPF client, shared RDP profile ordering, device-local SSH credentials, an interactive terminal and a read-only SFTP browser.
- Separated SSH metadata from both RDP files. Added conditional writes and scoped SSH conflict handling. Both editors discard the old login when the WebDAV destination changes.
- RDP merge checks the remote revision when available and protects first-time creation. A rejected write leaves local records and ordering intact. WebDAV directory provisioning stops on authorization errors and redirects.
- Restored separate app-private and phone storage grants on Android. Adjusted the session menu and keyboard strip to keep the remote display usable in small viewports.
- Made resource sharing opt-in for new Windows RDP and RemoteApp entries. A file import no longer grants access to local devices. The Android certificate dialog ignores stray taps outside it and cancelling releases the rejected session.
- Removed the Windows utility dependency without a visible redistribution license. Generate RDP interop assemblies with the installed SDK and verify local terminal assets at build time.
- Added cross-client protocol tests, GUI acceptance, privacy checks and stricter separation of development builds from official signing.

## 1.4.0 - 2026-11-26

- **Ubuntu GNOME Virtual Display & Safe GDM Handover**:
  - Allowed verified same-endpoint, same-pinned-certificate GNOME Remote Login (`gnome-remote-desktop` GDM -> user Wayland session) redirection in `freerdp_bridge.c` while strictly rejecting cross-endpoint, port-changed, gateway, legacy, or changed-certificate handovers.
  - Sent dynamic portrait/landscape orientation (`ORIENTATION_PORTRAIT` / `ORIENTATION_LANDSCAPE`) in initial session profiles and `MS-RDPEDISP` `SendMonitorLayout` requests.
  - Updated `ResizeCoordinator` to automatically clear stale `failedTarget` once the remote server confirms a new framebuffer size.
- **Linux Touch, Drag & Gesture Pipeline**:
  - Added zero-wait double-tap-and-drag left-button latch in both Trackpad/Pointer and Direct-Touch modes (eliminating the 500ms long-press wait), with haptic confirmation and automatic window reset on cancel, scroll, or drag end.
  - Normalized 2-finger trackpad wheel scrolling and Direct-Touch fallback wheel scrolling across 160–560dpi screen densities.
  - Added 2-finger tap right-click gesture in Direct-Touch mode.
- **Opt-In MediaCodec H.264 / AVC444 Decoding with Auto-Fallback**:
  - Added an opt-in Display Settings toggle (`hardwareDecode`) backed by FreeRDP 3.32.2 `WITH_MEDIACODEC=ON` (H.264 / AVC444 / AVC444v2).
  - Added automatic Frame-1 decode-failure fallback to software RemoteFX Progressive + GDI to prevent black-screen stalls on incompatible device decoders.
- **Custom Device List Ordering & UI Polish**:
  - Added Room database migration `v3 -> v4` (`sortOrder`), transactional TopAppBar reorder mode (pin to top, move up, move down) without touching encrypted credentials, and backward-compatible WebDAV `sortOrder` sync.
  - Removed the top-right green checkmark badge from both Android 8–15 adaptive vector icons and legacy mipmap launcher icons.
- **Release Packaging**:
  - Bumped official package version to `versionName = "1.4.0"` (`versionCode = 22`, `com.rdp.sync`), signed with the persistent official `RDPsync Official` V1+V2+V3 release certificate for seamless in-place upgrade over `v1.3.x`, 16 KiB ELF page-aligned (`arm64-v8a`).

## 1.3.4 - 2026-11-16

- Fixed multi-character Chinese IME commits and `"发送文字"` corrupting/reordering text (such as typing `"百度"` producing `"5ea6 百"`) on Ubuntu 24.04 GNOME Remote Desktop 46 (Wayland) + IBus + Firefox:
  - Added protocol-thread wire-transmission acknowledgments (`enqueue_input_sync` + `g_input_sync_cond` on `CLOCK_MONOTONIC`, signaled after `execute_input()` writes each FastPath PDU without holding `g_lock`) so multi-character ISO-14755 keystroke sequences can never coalesce inside `s->commands[]` into a `0ms` burst.
  - Replaced single-shot `INPUT_UBUNTU_HEX` bursts with a 3-phase wire-synchronized ISO-14755 state machine (`send_ubuntu_hex_codepoint`): `LCtrl+LShift+U` press/release + `14ms` async D-Bus `modifiers_dropped` latch (dropping `Ctrl` before hex digits so `'c'`/`'d'` never risk `Ctrl+C`/`Ctrl+D`), individually paced unmodified hex nibbles, and `Space` commit followed by an RTT-adaptive `90ms–140ms` post-commit wire-idle settle window so Mutter's `CLUTTER_PRIORITY_EVENTS + 1` `done_idle_cb` flushes `zwp_text_input_v3.done` and Firefox e10s `IMContextWrapper::OnSelectionChange` -> `ResetIME()` completes cleanly before the next character begins.
- Upgraded the live Ubuntu 24.04 GNOME Wayland CI E2E harness (`run-ubuntu-live-ime-e2e.sh`, `ubuntu_gtk_ime_desktop.py`, and `UbuntuLiveChineseImeInstrumentedTest`) to run real asynchronous `ibus-daemon` D-Bus IPC (`GTK_IM_MODULE=ibus`, `IBUS_ENABLE_SYNC_MODE=0`, `IBUS_ENABLE_CTRL_SHIFT_U=1`) plus Firefox-equivalent `12ms` post-commit asynchronous `reset_im_context()`, explicitly gating multi-character `"百度"` (`assertFalse(txt.contains("5ea6"))`), consecutive Chinese/English sentences, and `"发送文字"`.
- Bumped official package version to `versionName = "1.3.4"` (`versionCode = 21`, `com.rdp.sync`), signed with the persistent official release certificate for seamless in-place upgrade over `v1.3.3` / `v1.3.2`.

## 1.3.3 - 2026-11-16

- Fixed the root causes of Ubuntu graphical desktop direct Chinese IME input and `"发送文字"` (`Send text`) pasting stale clipboard contents or escaped hex literals:
  - Enabled `CLIPRDR_FLAG_LOCAL_TO_REMOTE` (`0x00000001`) in `FreeRDP_ClipboardFeatureMask` while keeping `CLIPRDR_FLAG_REMOTE_TO_LOCAL = 0`, preventing FreeRDP 3.32.2's `cliprdr_filter_format_list` from stripping outbound `CF_UNICODETEXT (13)` formats.
  - Added dual-engine automatic Unix backend routing (`rdpsync_transfer_is_xrdp_peer` + `OSMAJORTYPE_UNIX`): on **Ubuntu GNOME Remote Desktop 46 (Wayland)** (where WinPR 3.32.2's `winpr_utf8ToUtfEscapedString` escapes `CF_UNICODETEXT` into literal `\uXXXX` text), direct Chinese IME commits and `"发送文字"` automatically stream via 2ms-paced ISO-14755 (`Ctrl+Shift+U <hex> Space`) with zero remote clipboard touch; on **Ubuntu `xrdp` (X11)** and **Windows**, outbound `CF_UNICODETEXT (13)` strictly awaits `CB_FORMAT_LIST_RESPONSE(CB_RESPONSE_OK)` + selection-ownership settle before `Ctrl+V` (never firing blind `Ctrl+V` onto stale clipboard data).
- Removed manual `"直输:自动"` input-mode selectors from `MagneticEdgeHud` and `SessionImeQuickBar` (and purged legacy `linux_ime_mode` overrides on upgrade), making Windows, Ubuntu GNOME Wayland, and Ubuntu `xrdp` X11 text input 100% zero-configuration automatic detection while promoting `"发送文字"` (`Send text`) directly into the primary 3×2 Bento grid.
- Added an unmodified FreeRDP 3.32.2 `cliprdr_filter_format_list` native C sanitizer test (`ubuntu_cliprdr_filter_test`) and live end-to-end Android 15 emulator -> real Ubuntu 24.04 **GNOME Remote Desktop 46 (Wayland)** + real Ubuntu 24.04 **`xrdp` (X11)** graphical desktop verification (`UbuntuLiveChineseImeInstrumentedTest`) with pre-armed stale clipboard traps.

## 1.3.2 - 2026-11-15

- Fixed missing Android home screen launcher icon after installation by correcting `<category android:name="android.intent.category.LAUNCHER" />` and explicit `android:enabled="true"` on `.ui.MainActivity` in `AndroidManifest.xml`.
- Configured a persistent official production release signing keystore (`CN=RDPsync Official`, `SHA-256: 68:73:44:CE:FB:4A:91:9C:65:DE:9C:09:5E:D4:A9:39:5C:F3:9D:D8:78:22:F2:5B:73:B0:2F:75:24:DD:F9:18`, V1+V2+V3 schemes) via GitHub Actions Secrets so `RDPsync-v1.3.2-arm64-v8a.apk` (`com.rdp.sync`, `versionCode = 19`) and all future releases support direct in-place upgrade without `Android Debug` signature conflicts or OEM risk quarantines.
- Added Android 8–15 (`API 26+`) vector Adaptive Launcher Icons (`mipmap-anydpi-v26/ic_launcher.xml` and `ic_launcher_round.xml`) plus Android 13–15 Material You monochrome icon layers.
- Hardened `scripts/verify-apk.py` and `scripts/test-product-ui.py` to enforce `aapt` `launchable-activity`, packaged adaptive icon resources, non-debuggable release packaging, and persistent official certificate fingerprint verification in CI.

## 1.3.1 - 2026-11-15

- Fixed IPv4 post-connect session disconnects (`frame=0x0`) on Windows RDP hosts by disabling unnegotiated byte-buffer `GfxH264` defaults while retaining `GfxSmallCache`, enabling TCP KeepAlive (`15s / 5s / 3`), accepting Windows `rdpclip.exe` `CB_TEMP_DIRECTORY (0x0006)` PDUs, and making text-only `CLIPRDR` resilient to nonstandard remote clipboard frames without tearing down the session.
- Fixed Ubuntu (`xrdp` X11 and GNOME Remote Desktop Wayland) direct mobile Chinese/CJK IME input and `"发送文字"` (`Send Text`): added `xrdp` 4-byte zero-trailer peer fingerprinting alongside FreeRDP `CAPSTYPE_GENERAL` `OSMAJORTYPE_UNIX` detection, pure-text `CB_FORMAT_LIST` (`CF_UNICODETEXT` / `UTF8_STRING` without `FileGroupDescriptorW` interference), X11 selection-ownership settle timing, and universal clipboard-paste bulk text delivery so neither Chinese nor English triggers remote Pinyin candidate bars.
- Replaced the private app-confined `Shared space` and redundant file-transfer menus with Microsoft Windows App–style direct phone storage redirection (`Android 上的 RdpSync` / `RdpSync on Android`): once Android file access (`MANAGE_EXTERNAL_STORAGE` / storage runtime permission) is granted, remote desktops directly read and write real phone folders (`Download`, `DCIM`, `Documents`, `Pictures`, etc.).

## 1.3.0 - 2026-11-15

- Switched back to the official package identity `com.rdp.sync` (`versionCode = 17`, `versionName = "1.3.0"`), producing verified non-debuggable release APKs alongside debug instrumentation APKs.
- Replaced the bottom-right floating session menu button with `MagneticEdgeHud` (auto-tucking translucent edge capsule capped at `MAX_FRACTION = 0.78f`) and `SessionImeQuickBar`, eliminating occlusion over the remote desktop's bottom-right taskbar, input indicator, and system tray; refined `DeviceListScreen` spatial layout.
- Enabled FreeRDP 3.32.2 Android NDK `MediaCodec` H.264 hardware decoding (`-DWITH_MEDIACODEC=ON`, backporting upstream FreeRDP PR #13706 weak-symbol availability guards for `minSdk 26`), runtime `video/avc` hardware decoder detection, 64-bit aligned scanline batch copying, adaptive high-refresh `FramePacer` (`60/90/120/144Hz`), and sub-pixel trackpad ballistics.
- Added `rdpsync_ubuntu_ime.h` and `LinuxTextInputMode` to deliver direct mobile Chinese/CJK IME commit parity on Ubuntu (`xrdp` / GNOME Remote Desktop) via isolated text-only outbound `CLIPRDR` (`CF_UNICODETEXT` / `UTF8_STRING` + atomic paste) with automatic zero-channel ISO-14755 (`Ctrl+Shift+U`) fallback, strictly isolated from file-transfer consent.

## 1.2.0-preview.4

- Add a session-menu “Rotate screen” action to switch phone portrait/landscape without restarting the session; restore the prior orientation policy when leaving.
- Use `RDPsync` consistently for the launcher and app title.
- Publish as a separate development-signed `.preview4` package; earlier preview installs and data are not overwritten or automatically migrated.

## 1.2.0 Preview 3 — implementation and release scope

- Added an opt-in RDPDR filesystem for the persistent app-private Shared space, with read-only default and separate read/write consent. The app and remote peer access the same confined workspace; explicit Android file-picker import/export copies do not synchronize phone folders.
- Added app-side browsing, create/rename/delete, bounded storage and remote backpressure, conflicting-handle errors, revocation and reconnect persistence. Remote access never includes other app files or arbitrary phone directories.
- Refreshed connection screens, forms, settings and sharing dialogs with coherent English/Chinese, light/dark design and accessible interaction targets, preserving fullscreen desktop and IME behavior.
- Kept clipboard file transfer as a separate negotiated fallback, with honest unconfirmed/unsupported/rejected/accepted drive states.
- Uses a distinct development-signed `com.rdp.sync.preview3` package, versionCode 15. Preview 2 and its data remain untouched; no automatic migration or future signer compatibility is promised.
- Acceptance is commit-specific. See `docs/PRODUCT_UI_ACCEPTANCE.md`, `docs/SHARED_DRIVE_DESIGN.md` and `docs/VERIFICATION.md`; candidate descriptions are not a claim of completed Windows, physical-device or final runtime certification.

## 1.1.0 previews — historical implementation notes

- Touch-first sessions with an explicit temporary touchpad toggle; preserved device profiles with transactional credential encryption migration.
- Real Display Control negotiation with requested/actual resolution tracking, aspect-preserving window sizing, profile/HD/FHD choices, timeout/unsupported fallback and deliberate reconnect.
- Optional measured adaptive quality with hysteresis, freshness checks and no idle/no-sample downgrade; local vsync presentation without Compose frame churn.
- Dirty-region union/stride/pixel correctness, safe same-area resize, owner-thread native input and teardown, bounded ordered input, held mouse/extended keys and IME composition.
- Pinned FreeRDP 3.32.2 (includes reachable DRDYNVC allocation security fix) and OpenSSL 3.5.9 LTS; removed invalid legacy OpenSSL MD4 callback casts.
- App-private HOME/cache initialization required by current FreeRDP on Android, with a real context-allocation instrumentation gate and sanitized startup diagnostics.
- Explicit visible adaptive cause distinguishes local render pressure from network measurements; sync error boundaries prevent malformed legacy password payloads from leaking through diagnostics.
- Reproducible native APK CI, native production-source sanitizer fixtures, Kotlin regressions, and standard hosted Android emulator plus isolated xrdp fixture.
- Mandatory TLS certificate pinning with explicit first-use/changed-certificate approval before login; stale trust decisions rejected.
- Android Keystore AES-GCM local password storage, non-destructive legacy migration and visible key-loss recovery. Default password-free WebDAV file separate from explicit legacy/password-inclusive sync.
- Side-by-side development-signed `com.rdp.sync.preview` package; later Preview 2 uses `com.rdp.sync.preview2`. Published historical APKs remain unchanged. No production signing key or app-store deployment.

Known limitations: first-use fingerprints need independent verification; explicitly selected legacy WebDAV sync contains plaintext passwords (not end-to-end encryption); no H.264/RDPGFX acceleration or physical-device parity claim. See docs/VERIFICATION.md.

## 1.0.11 - 2026-07-01

### Fixed

- Removed the public debug APK from the latest GitHub release so users only see the release artifact.
- Bumped the app version after the `v1.0.10` tag/release-asset mismatch.
- Removed RDP host and username values from native connection logs and startup diagnostics.

### Documentation

- Updated README version and renderer wording to match the current Android `View` bitmap renderer.
- Added clearer release hygiene notes so tags, APK assets, and release notes should come from the same commit.

## 1.0.9 - 2026-07-01

### Added

- Enabled the Android FreeRDP client channel build path for RDPEI native touch input (`WITH_CHANNELS=ON`, `CHANNEL_RDPEI_CLIENT=ON`, DRDYNVC client channel enabled) while keeping X11/Wayland/SDL/server components disabled.
- Added a JNI `nativeSendTouchEvent(pointerId, eventType, x, y)` path and Kotlin `sendTouchEvent(...)` wrapper for direct-touch down/move/up/cancel events.
- Direct-touch drag now attempts RDPEI first, so horizontal drag/scroll gestures can use native touch instead of relying only on HWheel simulation.

### Fallback

- If RDPEI is not compiled, the server does not negotiate the RDPEI dynamic channel, the channel disconnects, or sending a touch event fails, direct-touch falls back to the existing wheel/HWheel path and pointer/mouse fallback without crashing.

## 1.0.8 - 2026-07-01

### Improved

- Added real native frame-loop pacing so the FreeRDP check loop no longer hot-spins between socket checks.
- Added direct native dirty-region copies into the Android `Bitmap` with `AndroidBitmap_lockPixels`, removing the Java `IntArray` to `Bitmap.setPixels` hop from the render path.
- Moved RDP frame polling and bitmap updates off the Compose UI coroutine, leaving the main thread to receive completed frames and schedule invalidation.
- Guarded bitmap writes and draws with a shared frame lock to avoid tearing while keeping the expensive copy work off the UI thread.

## 1.0.7 - 2026-06-30

### Improved

- Reused the RDP frame `Bitmap` and pixel buffer across frames to reduce GC and long-session heat.
- Added native `frame_id` based frame de-duplication so static remote pages no longer redraw on every 16ms tick.
- Added FreeRDP GDI dirty-rectangle tracking and dirty-region pixel copy for lower CPU and memory bandwidth use.
- Replaced the Compose `Image` frame renderer with a custom Android `View` backed by `Canvas.drawBitmap`.
- Mapped remote dirty rectangles to screen-space partial invalidation for smoother Amazon backend/table workflows.

## 1.0.6 - 2026-06-29

### Improved

- Improved mobile touch scrolling smoothness with a stable 60fps wheel event scheduler.
- Reduced cursor jitter by removing redundant mouse-move events before every wheel frame.
- Added frame-rate independent inertial decay for more natural release momentum.
- Smoothed fling velocity estimation to avoid drag displacement and inertia stacking into overly fast scrolling.

### Notes

- RDPEI native touch input remains disabled in the shipped build because the current FreeRDP libraries are built with `WITH_CHANNELS=OFF` and `CHANNEL_RDPEI_CLIENT` unavailable. This release intentionally avoids unsafe `freerdp_client_*` references and keeps the stable wheel fallback path.

## 1.0.3 - 2026-06-27

### Fixed

- Fixed CredSSP/NLA failures against strict Windows RDP servers by disabling TLS graphical-login fallback when CredSSP is enabled.
- Verified against real RDP endpoint: connection test passed, first frame received.
- Cleaned temporary probe files from the Android native crate.

### Verified

- `./gradlew clean :app:assembleDebug :app:testDebugUnitTest :app:lintDebug`
- APK contains native .so libraries, classes.dex, AndroidManifest.xml, and launcher icons.

## 1.0.2

### Fixed

- Restored CredSSP/NLA authentication path for Windows servers that require NLA.
- Improved RDP error messages for TCP, CredSSP, and negotiation failures.

## 1.0.1

### Added

- WebDAV connection test with PROPFIND/MKCOL/PUT/GET/DELETE validation.
- App icon resources.
- GitHub Actions workflow and project documentation.

### Fixed

- WebDAV 405/409 handling and URL normalization.
- Mobile screen-size based RDP session resolution.
