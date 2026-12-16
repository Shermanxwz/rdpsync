[English](README.md) | **简体中文**

# RdpSync（Android & Windows 跨端远程桌面与 SSH 工作台）

**RdpSync** 是一款开源、跨平台的原生远程运维工作台，将 **原生 RDP 远程桌面**、**远程手机**、**现代 SSH 终端**、**全功能 SFTP 文件管理** 与 **私有 HTTPS WebDAV 跨端同步** 融为一体，覆盖 **Android** 与 **Windows** 双端——零云端绑定、零遥测、零广告。

从 [最新发行版](https://github.com/Shermanxwz/rdpsync/releases/latest) 下载签名 Android APK 或 Windows x64 便携包。

- **双端统一品牌视觉**：Windows 桌面端与 Android 自适应/单色图标 1:1 统一采用翡翠青绿 + 曜石黑屏 + 薄荷绿 `>_` 极简图标（`assets/rdpsync_icon.svg`）。
- **双端开源许可**：Android 客户端采用 [MIT](LICENSE) 许可，Windows 客户端采用 [GPL-3.0](windows/LICENSE) 许可；第三方原生组件声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

---

## 核心功能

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

### Android 客户端（`com.rdp.sync`）
- **原生 FreeRDP 3.32.2 内核**：基于锁定源码构建的 FreeRDP 3.32.2 + OpenSSL 3.5.9 LTS，支持硬件加速 MediaCodec H.264 / AVC444 解码（持久化偏好）与 RDPEI 原生直触输入。
- **统一“远程共享与体验”卡片**：重构后的 Material You `DeviceDetailScreen` 移除冗余信息卡片，在连接按钮下方提供统一配置卡片（自动持久化并与会话内显示/网络设置实时同步）：
  - **手机存储共享（`RDPDR`）**：将手机存储挂载进远端 Windows / Linux 桌面。
  - **双向剪贴板同步（`CLIPRDR`）**：默认开启，内置回环防抖与 512 KB 安全上限保护。
  - **远端音频三态模式（`RDPSND`）**：在手机播放 / 保留在远端电脑 / 静音。
  - **按需麦克风（`AUDIN`）与摄像头（`RDPECAM`）重定向**：底层打通 AAudio/OpenSLES 与 Android NDK Camera2 HAL + MediaCodec H.264，仅在用户主动开启时申请运行时权限。
  - **单设备 `/admin` 控制台会话**：在 `DeviceEditScreen` 按设备独立开关 `FreeRDP_ConsoleSession`。
- **桌面级外设输入与弱网体验**：
  - 完整支持蓝牙/USB 外接实体鼠标（`TOOL_TYPE_MOUSE` 悬停、左/右/中键、滚轮）与实体键盘硬件扫描码直通。
  - 等高对称悬浮 HUD（`1 整行 + 2×2`）、活跃会话自动保持屏幕常亮（`FLAG_KEEP_SCREEN_ON`），弱网断线时弹出毛玻璃暗色横幅支持一键重连。
- **Termius 级 SSH 终端与全功能 SFTP 管理器**：
  - 午夜深蓝暗色终端（`#0E1320`），配备顶部会话标签胶囊、清晰 ANSI 配色、双排 Termius 风格快捷栏（粘滞 `Ctrl`/`Alt`、`{}` 符号条、方向键、`Tab`/`Esc`/`Del`、SFTP 快捷入口）、1,200 行滚动缓冲、双指缩放字号（`10sp..20sp` 持久化）、20 秒 SSH KeepAlive 心跳、Bracketed Paste、智能词/路径/URL 选区，以及保留滚动缓冲的一键重连。
  - 全功能**读写 SFTP 文件管理器**：支持 SAF 下载、应用内文本编辑与回写、`chmod` 权限修改、本地文件上传、新建文件夹、重命名与递归删除目录。
- **极简清爽首页**：无冗余分辨率/协议静态胶囊，支持自定义拖拽排序、分组、搜索，仅在真正需要时展示状态徽章（`Admin` 或凭据缺失/锁定提醒）。

### Windows 客户端（便携桌面端）
- **多协议多标签工作台**：采用均衡三列首页卡片（`320×174`）统一管理 RDP、RemoteApp、SSH、Telnet、串口（COM 自动扫描与波特率/8N1 帧格式）与 LocalApp，支持浅色/深色主题统一适配。
- **真无边框全屏 + 磁吸悬浮球**：RDP、SSH、Telnet 与串口均支持真无边框全屏（关闭传统 RDP 蓝色连接栏），配备透明可拖拽磁吸悬浮球 `FullscreenFloatingOrbWindow`（静置自动变淡、`Alt+Tab` 随焦点自动显隐，展开 4 项毛玻璃暗色菜单：`退出全屏`、`重新连接`、`发送 Ctrl+Alt+Del`、`断开并关闭`）。
- **现代内置终端**：基于 SSH.NET 与 WebView2 内嵌本地 `xterm.js`（无需 PuTTY），完整支持复制粘贴（`Ctrl+Shift+C`/`Ctrl+Insert`、`Ctrl+Shift+V`/`Shift+Insert` Bracketed Paste）、暗色右键菜单、紧凑微工具栏（`SFTP` / `复制` / `粘贴` / `清屏` / `A-` / `A+` / `全屏`）、持久化 `Ctrl+滚轮` 缩放、5,000 行滚动缓冲，同时拦截不可信远端 `OSC 52`/`OSC 8`。
- **完整协议与共享配置**：圆角新建/编辑设备弹窗内置可展开的「连接、显示与共享」面板，覆盖 RDP/RemoteApp 剪贴板（默认开启）、本地磁盘、PnP USB、三态音频、麦克风、打印机、摄像头、智能卡、端口、全屏/多屏、域、SSH 私钥选择，并自动记忆用户默认偏好。

### 私有 HTTPS WebDAV 跨端同步
- 双端默认 100% 本地离线运行；如需跨设备同步 RDP / SSH 设备列表与卡片顺序，只需在双端配置同一个私有 **HTTPS WebDAV** 目录，无需暴露任何公网数据库端口或依赖第三方云服务。
- 支持 **上传覆盖**、**下载更新** 与 **双向合并**，具备强 ETag 冲突检测与弱/无 ETag 服务器上传前全量复检保护。

| WebDAV 目录文件 | 内容 | 使用方式 |
| --- | --- | --- |
| `rdpsync_profiles.json` | RDP 连接元数据与自定义排序 | 默认模式（不含密码） |
| `rdpsync_devices.json` | 兼容旧版 RDP 数据（含**明文密码**） | 显式开启并弹出上传风险提示 |
| `rdpsync_ssh_profiles.json` | SSH 主机元数据、分组、标签与排序 | SSH 默认手动同步 |
| `rdpsync_ssh_devices.json` | SSH 配置 + **明文登录密码** | 显式勾选「含密码」（双端需 v1.5.1+） |
| `rdpsync_scrcpy_profiles.json` | 远程手机连接与显示设置 | 默认不含密码 |
| `rdpsync_scrcpy_devices.json` | 远程手机配置与可用的 SSH 明文密码 | 选择含密码同步时使用 |

> **安全提示**：SSH 私钥、私钥口令以及已信任的 RDP/SSH 指纹**始终仅保存在本机**，绝不上传 WebDAV。HTTPS 保障传输安全，但对你的 WebDAV 服务器或其备份有读权限的人仍可读取其中的文件。

---

## 架构与技术栈

| 分层 | Android 端（`app/`） | Windows 端（`windows/`） |
| --- | --- | --- |
| **语言与界面** | Kotlin、Jetpack Compose、Material 3（Material You） | C#（.NET 9）、WPF、定制圆角深浅双色主题 |
| **RDP 协议内核** | FreeRDP 3.32.2 + WinPR + OpenSSL 3.5.9 LTS（JNI/C、NDK） | Windows 系统原生 RDP ActiveX（`AxMsRdpClient09`） |
| **音视频与外设通道** | MediaCodec H.264/AVC444、AAudio/OpenSLES（`RDPSND`/`AUDIN`）、NDK Camera2（`RDPECAM`）、`RDPDR`、`CLIPRDR`、`RDPEI` | 原生 RDP 重定向（剪贴板、磁盘、PnP USB、音频、麦、摄像头、打印机、智能卡、端口） |
| **SSH 与 SFTP** | JSch 2.28.9 + 自研 ANSI/VT 终端模拟器与读写 SFTP 管理器 | SSH.NET + WebView2 内嵌本地 `xterm.js` |
| **本机持久化与加密** | Room（SQLite）+ Android Keystore AES-GCM 凭据加密 | 本地 SQLite（Dapper）+ Windows DPAPI 当前用户凭据保护 |
| **跨端同步** | OkHttp HTTPS WebDAV 客户端（`rdpsync_*` JSON 线协议） | .NET HttpClient HTTPS WebDAV 协调器（`rdpsync_*` JSON 线协议） |
| **云端 CI 与自动化验收** | GitHub Actions：原生 JNI 编译与回归测试、单测/Lint/正式签名 APK、Product UI 验收、xrdp/GNOME/API29 模拟器全链路 E2E | GitHub Actions：.NET 9 构建、xUnit 单测、自动 GUI 截图验收、公开源码隐私门禁 |

---

## 快速上手：双端同步配置

1. 准备一个私有 **HTTPS WebDAV** 目录（如 Nextcloud、群晖、自建 Nginx/Caddy WebDAV）并生成专用应用密码。
2. 在 Android 与 Windows 的 **WebDAV 设置**中填入相同的目录地址和账号，测试连接通过后保存。
3. **RDP 同步**：在主力设备上传配置，在另一台设备选择下载或合并（仅同步元数据时会自动保留本机已存密码）。
4. **SSH 同步**：打开 SSH 列表的云端同步菜单，选择 **双向合并 / 上传覆盖 / 下载更新**（按需在双端一致勾选 **含密码**）即可同步。
5. 首次连接任意 RDP 或 SSH 主机时，请核对展示的 **SHA-256 指纹**再信任；后续若证书或主机密钥发生变更，客户端会拦截并展示新旧指纹对比告警。

---

## 安全与隐私设计

- **零遥测、零云端绑定**：不包含任何统计、广告、崩溃上报 SDK 或项目方托管服务器。
- **严格身份校验**：Android RDP 强制 TLS 与首次信任（TOFU）叶证书 SHA-256 指纹钉扎（禁用旧版非 TLS RDP）；双端 SSH 主机密钥均在本地按 SHA-256 指纹核验。
- **设备级凭据保护**：Android 使用 Keystore AES-GCM（禁用系统备份）；Windows 使用当前账户 DPAPI 加密。
- 完整安全与隐私文档见 [SECURITY.md](SECURITY.md)、[PRIVACY.md](PRIVACY.md)、[docs/SSH_SYNC_PROTOCOL.md](docs/SSH_SYNC_PROTOCOL.md) 与 [docs/VERIFICATION.md](docs/VERIFICATION.md)。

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
