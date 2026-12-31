[English](README.md) | **简体中文**

# RdpSync · Android 与 Windows 远程连接工具

在手机或电脑上连接 **RDP 和 VNC 远程桌面**、打开 **SSH 终端**、通过 **SFTP** 管理文件，或控制另一台 **Android 设备**。连接资料保存在本机。需要在两端共用设备列表时，可接入自己的 HTTPS WebDAV 目录。

### 已发布的稳定版

| 平台 | 下载 | 校验 |
| --- | --- | --- |
| Android 8.0 及以上 · ARM64 · v1.7.3 | [正式签名 APK](https://github.com/Shermanxwz/rdpsync/releases/download/v1.7.3/RdpSync-v1.7.3-android-release.apk) | [SHA-256](https://github.com/Shermanxwz/rdpsync/releases/download/v1.7.3/RdpSync-v1.7.3-android-release.apk.sha256) |
| Windows x64 · v1.7.3 | [便携版 ZIP](https://github.com/Shermanxwz/rdpsync/releases/download/v1.7.3/RdpSync-v1.7.3-win-x64-portable.zip) · 解压后运行 `RdpSync.exe` | [SHA-256](https://github.com/Shermanxwz/rdpsync/releases/download/v1.7.3/RdpSync-v1.7.3-win-x64-portable.zip.sha256) |

**[v1.7.3 更新说明](https://github.com/Shermanxwz/rdpsync/releases/tag/v1.7.3)** · [查看最新版本](https://github.com/Shermanxwz/rdpsync/releases/latest)

- **全模块 WebDAV 短覆写防残留与写后回读校验（v1.7.3）**　RDP、SSH、VNC 与远程手机全部 8 类 WebDAV 同步文件统一支持短文件覆写空格补齐、`PUT` 后逐字节回读校验、受界重复尾缀自愈以及显式「上传」覆盖修复损坏文件。
- **双端 SSH 私钥 WebDAV 同步与 Ed25519 支持（v1.7.1–v1.7.2）**　支持在 Android 与 Windows 间按需显式同步 SSH 私钥与口令（`rdpsync_ssh_devices.json`）；Android 打包 Bouncy Castle（`bcprov-jdk18on 1.87`）补齐 OpenSSH `Ed25519`/`Ed448` 与现代密钥交换算法；Windows 编辑 SSH 弹窗实时显示本机 DPAPI 凭据状态，导入私钥文件后立即写入 DPAPI 供 WebDAV 上传。
- **双端独立原生 VNC 页**　原生连接 iPhone 上的 TrollVNC、Mac 屏幕共享（Apple ARD / Classic）及 Linux / Windows 的 VNC 服务（支持证书固定 VeNCrypt 与 SSH 隧道），支持 WebDAV 跨端同步配置、排序与按需显式密码同步。
- **动态分辨率、自适应画质与光标**　会话内可热切换画质或按延迟与帧率自动调档；通用与 Linux 预设默认按窗口请求远端分辨率（`SetDesktopSize`）；远端光标形态随桌面缩放同步显示。
- **原生 SFTP 融合、剪贴板与断线重连**　隧道会话与卡片一键打开跳板机 **SFTP** 文件管理器（Windows 拖入文件可快速打开管理器）；支持 UTF-8 剪贴板、Android 前台恢复同步与 iPhone 中文粘贴；已出画会话遇网络抖动最多自动重试五次。

[更新记录](CHANGELOG.md) · [已发布版本](https://github.com/Shermanxwz/rdpsync/releases)

## 第一次连接

| 目标 | 操作 |
| --- | --- |
| 登录远程桌面 | 添加 RDP 设备，填写地址、端口和用户名。按需确认剪贴板、磁盘、音频和外设共享选项。 |
| 连接 VNC 屏幕 | 在 VNC 页添加设备，选择直连或 SSH 隧道。iPhone 可用「粘贴」发送中文。 |
| 打开终端或传输文件 | 添加 SSH 主机，核对主机密钥指纹，再从该主机打开终端或 SFTP。 |
| 操作安卓手机 | 添加远程手机，选择 SSH 隧道、ADB 直连或 USB。支持无线调试的设备也可以先配对。 |

**同步前请留意**　默认同步连接配置时不包含登录密码和 SSH 私钥。选择「含密码/私钥」后，对应的 WebDAV 文件会包含**明文凭据**。能读取该文件或其备份的人也能读取这些内容。详见[隐私说明](PRIVACY.md)。

Android 客户端采用 [MIT](LICENSE)，Windows 客户端基于 1Remote，采用 [GPL-3.0](windows/LICENSE)。参阅[第三方组件说明](THIRD_PARTY_NOTICES.md)。

---

## 核心功能

### 原生 VNC

打开「VNC → 新建 VNC 设备」，选择 TCP 直连或已有 SSH 主机。经隧道连接时，填写从跳板机访问的目标地址，同机服务通常填 `127.0.0.1`。桌面常用端口为 5900，TrollVNC 如配置为 5901 可一键选择。iPhone 预设提供 Home 和电源键。macOS 填写系统用户名可使用 Apple ARD，留空可使用已启用的传统 VNC 密码。

Android 在磁吸菜单切换直触、触控板、键盘和全屏。Windows 将指针移到会话右边缘可打开工具栏，按住 Ctrl 滚动可缩放。剪贴板同步默认关闭。跨不可信网络时请使用 SSH 隧道或提供证书的 VeNCrypt，首次连接及换证时请独立核对指纹。登录、TLS 证书校验与同步规则见 [VNC 协议说明](docs/VNC_SYNC_PROTOCOL.md)。

### 远程手机

通过 SSH 隧道、TCP 或 USB 连接 Android 设备。两端都使用内置的 scrcpy 5.1。选择 SSH 隧道时，可直接关联已保存的主机。ADB 地址和端口从该 SSH 主机的角度填写。

| 你想做什么 | 显示方式 |
| --- | --- |
| 继续操作手机上已经打开的应用 | 镜像原屏 |
| 在独立屏幕打开应用，并随本机窗口调整尺寸 | 适配本机窗口 |
| 给独立屏幕指定分辨率和密度 | 自定义虚拟屏 |

新建设备默认使用智能自适应。需要固定帧率或码率时，在 Android 设备详情中展开「清晰度」，或在 Windows 编辑窗口打开「高级选项」。

智能自适应在连接时根据设备编码能力和链路延迟选档。两端每半秒观察控制回执、画面到达与积压情况。使用[视频调节服务端](scripts/scrcpy-live/README.md)时，支持在线调节的编码器可在拖动期间改变码率。如果持续拥堵，待手势和文字输入结束后再调低帧率和镜像分辨率。独立虚拟屏保留布局，可继续跟随窗口调整尺寸。画面持续更新、链路有余量时分步恢复画质。录屏期间暂停自动调节，停止录屏后从当前码率继续。

短滑动之间停下来阅读时，保留近期累计的有效视频时间。新连接最早在 8 秒后尝试升档，还要满足至少 4 秒的健康动态画面。发生拥堵后会延长等待。低码率下仍持续积压时，下次同链路自动连接可将默认 Opus 音频从 128 kbps 暂降到 64 kbps。

符合条件的设备会在操作空闲时用合成画面比较 H.264 和 H.265，不读取屏幕内容用于测试。测试通过后，30 分钟内重连同一设备和尺寸时可自动使用 H.265。自动选择的编码启动或解码失败时，用 H.264 重试一次。

程序在内存中保留最多 5 分钟的拥堵记录，仅用于同一设备、同一连接方式的下次自动选档，不改已保存的配置。固定档位、自定义画质与摄像头使用[官方 scrcpy 5.1 原版服务端](https://github.com/Genymobile/scrcpy/releases/tag/v5.1)。

在 Android 的「工具」或 Windows 的「更多操作」中可以查看连接信息、切换适应或填满窗口、打开快捷设置、调节远端音量。积压时间反映画面相对于视频时间戳逐渐落后的程度。RTT 来自控制回执。Windows 会话标签的「编辑」会打开当前保存的手机配置，重新连接后生效。

点输入框即可使用被控手机自己的键盘。Windows 端点选输入框后可直接使用电脑键盘和输入法。Android 端需要本机输入法时，点底栏「键盘」，再点收起按钮关闭。被控端键盘由手机系统决定是否显示，本机输入时也可能保持可见。

标准输入模式不探测远端输入框，不注册虚拟键盘，也不修改手机的输入法设置。手动选择「UHID 硬件键盘」后，手机可能会按外接键盘方式显示输入法。旧配置仍能读取，原来的自动接管开关将被忽略。

Windows 会在本机按设备记住可调整大小的已保存会话上次是否最大化。点还原就回到之前拖动的普通窗口尺寸。最小化、全屏和切换标签都会保留各台设备自己的记录。多标签窗口较窄时，可以从图标旁的下拉菜单切换会话。

远程手机同步会回读校验上传结果。较短的新文件会用 JSON 允许的空白补齐原长度。合并时，只有原文完整且尾部重复的文件才会自动修复。如遇其他文件损坏，可从资料完整的设备选择「上传」覆盖远端副本。

Android 主控端弹出键盘时保持画面尺寸。点选的远端输入位置确实被遮挡时，画面才会临时上移。需要手动刷新时，在 Android 的「工具」或 Windows 的更多菜单中选择「刷新画面」。此操作保留当前连接和独立屏幕。

### Android 和 Windows 的会话操作

| 功能 | Android | Windows |
| --- | --- | --- |
| 远程桌面 | 使用 FreeRDP，支持直接触控、触控板和外接键鼠。自适应显示和硬件解码可分别设置，硬解不兼容时可为当前会话改用软件解码。 | 使用 Windows 自带的 RDP 控件，支持 RemoteApp、多显示器、域和设备重定向设置。 |
| 共享与声音 | 可设置剪贴板、存储和三种声音模式。按需开启麦克风或摄像头，实际可用性取决于授权和服务端支持。 | 在设备编辑器展开共享选项，选择剪贴板、磁盘、打印机、智能卡、音频和外设。初始设置默认开启剪贴板。 |
| 终端和文件 | SSH 终端支持常用组合键、选区复制、粘贴、缩放和历史回看。SFTP 支持上传、下载与文件管理。 | SSH 终端在 WebView2 中加载本地 `xterm.js`。使用 `Ctrl+Shift+C` 和 `Ctrl+Shift+V` 复制粘贴。内置 SFTP 可传输和管理文件。 |
| 会话控制 | 悬浮菜单可切换显示与输入选项，远程手机底栏可打开本机键盘。 | 会话标签支持窄窗口切换，全屏时可拖动悬浮球并从菜单退出全屏。 |

### 私有 HTTPS WebDAV 跨端同步

RDP、SSH、VNC 和远程手机各有独立的配置文件。VNC 同步从 VNC 页的 WebDAV 菜单发起。支持上传、下载和双向合并。如果服务端没有提供强 ETag，写入前重新读取仍无法避免所有并发冲突，请尽量一次只在一端写入。

| WebDAV 目录文件 | 内容 | 使用方式 |
| --- | --- | --- |
| `rdpsync_profiles.json` | RDP 连接元数据与自定义排序 | 默认模式（不含密码） |
| `rdpsync_devices.json` | 兼容旧版 RDP 数据（含**明文密码**） | 显式开启并弹出上传风险提示 |
| `rdpsync_ssh_profiles.json` | SSH 主机元数据、分组、标签与排序 | SSH 默认手动同步 |
| `rdpsync_ssh_devices.json` | SSH 配置 + **明文登录密码、私钥与口令** | 显式勾选「含密码/私钥」（向下兼容 v1.5.1+） |
| `rdpsync_vnc_profiles.json` | VNC 端点、SSH 引用、预设和排序 | VNC 默认同步 |
| `rdpsync_vnc_devices.json` | VNC 配置与**明文登录密码** | 显式选择含密码同步 |
| `rdpsync_scrcpy_profiles.json` | 远程手机连接与显示设置 | 默认不含密码 |
| `rdpsync_scrcpy_devices.json` | 远程手机配置与可用的 SSH 明文密码 | 选择含密码同步时使用 |

> **安全提示**：已信任的 RDP、SSH、VNC 主机与证书指纹**始终仅保存在本机**，绝不上传 WebDAV。SSH 密码、私钥及口令仅在你显式勾选并确认写入 `rdpsync_ssh_devices.json` 时才会上传。HTTPS 保障传输安全，但对你的 WebDAV 服务器或其备份有读权限的人仍可读取其中的文件。

---

## 架构与技术栈

| 分层 | Android 端（`app/`） | Windows 端（`windows/`） |
| --- | --- | --- |
| **语言与界面** | Kotlin、Jetpack Compose、Material 3（Material You） | C#（.NET 9）、WPF、定制圆角深浅双色主题 |
| **RDP 协议内核** | FreeRDP 3.32.2 + WinPR + OpenSSL 3.5.9 LTS（JNI/C、NDK） | Windows 系统原生 RDP ActiveX（`AxMsRdpClient09`） |
| **音视频与外设通道** | MediaCodec H.264/AVC444、AAudio/OpenSLES（`RDPSND`/`AUDIN`）、NDK Camera2（`RDPECAM`）、`RDPDR`、`CLIPRDR`、`RDPEI` | 原生 RDP 重定向（剪贴板、磁盘、PnP USB、音频、麦、摄像头、打印机、智能卡、端口） |
| **VNC** | Kotlin RFB、Android 位图解码与桌面手势 | .NET RFB、WPF 原生标签与 BGRA 背缓冲区 |
| **SSH 与 SFTP** | JSch 2.28.9 + Bouncy Castle 1.87（`Ed25519`/`Ed448` 与现代密钥交换）+ 自研 ANSI/VT 终端模拟器与读写 SFTP 管理器 | SSH.NET + WebView2 内嵌本地 `xterm.js` |
| **本机持久化与加密** | Room（SQLite）+ Android Keystore AES-GCM 凭据加密 | 本地 SQLite（Dapper）+ Windows DPAPI 当前用户凭据保护 |
| **跨端同步** | OkHttp HTTPS WebDAV 客户端（`rdpsync_*` JSON 线协议） | .NET HttpClient HTTPS WebDAV 协调器（`rdpsync_*` JSON 线协议） |
| **云端 CI 与自动化验收** | GitHub Actions：原生 JNI 编译与回归测试、单测/Lint/正式签名 APK、Product UI 验收、xrdp/GNOME/API29 模拟器全链路 E2E | GitHub Actions：.NET 9 构建、MSTest 单测、自动 GUI 截图验收、公开源码隐私门禁 |

---

## 快速上手：双端同步配置

1. 准备一个私有 **HTTPS WebDAV** 目录（如 Nextcloud、群晖、自建 Nginx/Caddy WebDAV）并生成专用应用密码。
2. 在 Android 与 Windows 的 **WebDAV 设置**中填入相同的目录地址和账号，测试连接通过后保存。
3. **RDP 同步**：在主力设备上传配置，在另一台设备选择下载或合并（仅同步元数据时会自动保留本机已存密码）。
4. **SSH 同步**：打开 SSH 列表的云端同步菜单，选择 **双向合并 / 上传覆盖 / 下载更新**（按需在双端一致勾选 **含密码/私钥**）即可同步。
5. **VNC 与远程手机**　分别从 VNC 页或远程手机列表打开同步。两端选择相同的同步模式，首次使用前复核目标目录。
6. 首次连接及身份变化时请核对服务器信息。Android RDP 在本机记录证书指纹，Windows RDP 使用系统控件的证书策略，SSH 主机密钥与 VeNCrypt VNC 证书在两端分别于本机保存信任记录。

---

## 安全与隐私设计

- **网络访问**　连接和同步使用你选择的服务器。Windows 版本检查会向 GitHub 查询最新版本。
- **严格身份校验**：Android RDP 强制 TLS 与首次信任（TOFU）叶证书 SHA-256 指纹钉扎（禁用旧版非 TLS RDP）；双端 SSH 主机密钥与 VeNCrypt VNC 证书均在本地按 SHA-256 指纹核验。
- **设备级凭据保护**：Android 使用 Keystore AES-GCM（禁用系统备份）；Windows 使用当前账户 DPAPI 加密。
- 完整安全与隐私文档见 [SECURITY.md](SECURITY.md)、[PRIVACY.md](PRIVACY.md)、[docs/SSH_SYNC_PROTOCOL.md](docs/SSH_SYNC_PROTOCOL.md)、[docs/VNC_SYNC_PROTOCOL.md](docs/VNC_SYNC_PROTOCOL.md) 与 [docs/VERIFICATION.md](docs/VERIFICATION.md)。

---

## 从源码构建

### Android
需要 JDK 21、Android SDK 35、Android NDK（`28.0.13004108`）与 CMake/Ninja：

```bash
# 1. 构建锁定版本的 FreeRDP 3.32.2 + OpenSSL 3.5.9 LTS 原生运行时并跑原生回归测试
bash scripts/build-native.sh
bash scripts/test-native.sh

# 2. 编译与单元测试
./gradlew testDebugUnitTest assembleDebug
```

### Windows
准备 .NET 9、Windows SDK、PowerShell 7、Git、Python 3.11 及以上版本、JDK 21 和 Android SDK 35（含 build-tools 35.0.0）。将 ANDROID_HOME 指向 SDK 根目录。Windows 会编译与 Android 相同的[手机服务端](scripts/scrcpy-live/README.md)。

```powershell
git submodule update --init --recursive
./windows/lib/BuildAxMSTSCLib.ps1
python windows/restore-terminal.py
python windows/restore-scrcpy.py
dotnet build windows/RdpSync.sln -c Release
dotnet test windows/RdpSync.Tests/RdpSync.Tests.csproj -c Release --no-build
```

贡献指南与变更日志请见 [CONTRIBUTING.md](CONTRIBUTING.md) 和 [CHANGELOG.md](CHANGELOG.md)。
