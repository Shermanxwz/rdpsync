# Third-party notices

The Android code uses the [MIT license](LICENSE). The Windows code has a [separate GPL-3.0 license](windows/LICENSE). Bundled third-party components retain their own licenses and copyright notices.

## Android native runtime

| Component | Pinned source | Bundled notices |
| --- | --- | --- |
| FreeRDP / WinPR 3.32.2 | [commit `97eff6ddfbbfaa8e42a126d362686bd001ff8bdc`](https://github.com/FreeRDP/FreeRDP/tree/97eff6ddfbbfaa8e42a126d362686bd001ff8bdc) | [Apache 2.0 license](app/src/main/assets/third_party/freerdp-3.32.2-LICENSE.txt), source notices below |
| OpenSSL 3.5.9 LTS, statically linked into the native runtime | [official source release](https://github.com/openssl/openssl/releases/tag/openssl-3.5.9); archive SHA256 `603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a` | [Apache 2.0 license](app/src/main/assets/third_party/openssl-3.5.9-LICENSE.txt), source notices below |
| Android CPU feature detection bundled by WinPR | The pinned FreeRDP source's `winpr/libwinpr/sysinfo/cpufeatures` | [Upstream NOTICE](app/src/main/assets/third_party/android-cpufeatures-NOTICE.txt), including the source's additional terms in the collection below |

[Native source notices](app/src/main/assets/third_party/native-source-NOTICES.txt) preserve exact upstream copyright/license comment blocks, with relative source paths. This conservative collection includes runtime source branches and optional implementations beyond the selected Android build; it is **not** a claim that every mentioned component is linked or enabled. RDPGFX normally uses software decoding. The optional MediaCodec H.264 path is disabled by default. The Android profile does not enable generic USB, audio playback or microphone redirection. The collection also preserves distinct terms such as WinPR's internal MD4 and CPU-feature sources instead of assuming every file has only the root Apache license.

All notice assets and their [provenance manifest](app/src/main/assets/third_party/manifest.json) are included in the APK at `assets/third_party/`. `scripts/verify-apk.py` checks that the APK contains the exact committed asset bytes. When changing dependency pins, regenerate and review the notices with `scripts/collect-native-notices.py` against the pinned source inputs, then run its `--check` mode and rebuild/verify the APK. No production signing, app-store or legal certification is implied by this packaging check.

## Narrow local FreeRDP transport addition

The Shared Space build applies [`patch-freerdp-flow-control.py`](scripts/patch-freerdp-flow-control.py)
to the exact commit above. It appends one read-only pending-ciphertext accessor;
it does not change TLS, authentication, certificate checks or transport writes.
The patch rejects four source-file hash mismatches, and the build rejects all
other working-tree changes. Its script SHA256 is
`2bff70af5face163878447ac2c53518029193c7a15f41a5db14b399c16e7cc5b`.
Per-ABI build provenance records the source pins, patch-suffix hash and resulting
transport-source hash. The separately built official reference client remains
unpatched. Upstream notices above are collected from the immutable upstream
commit; the local addition is this project's code, not an upstream feature.

## Android/JVM dependencies

JSch 2.28.9 ([upstream release](https://github.com/mwiede/jsch/releases/tag/jsch-2.28.9)) and Bouncy Castle Provider (`bcprov-jdk18on`) 1.87 ([upstream repository](https://github.com/bcgit/bc-java)) are pinned in [app/build.gradle.kts](app/build.gradle.kts) to provide full modern SSH cryptography (including Ed25519/Ed448, Curve25519/ML-KEM KEX, and ChaCha20-Poly1305) on Android ART. JSch's [BSD-style copyright and redistribution terms](app/src/main/assets/third_party/jsch-2.28.9-LICENSE.txt) and Bouncy Castle's [MIT license](app/src/main/assets/third_party/bcprov-jdk18on-1.87-LICENSE.txt) are preserved in the APK. Existing packaged resources, including OkHttp's public-suffix NOTICE, are retained. New `org.json`, MockWebServer and coroutine-test dependencies are `testImplementation` only and are not bundled into the user APK. Test tools and their notices do not turn the preview APK into a production-signed release.

## Bundled scrcpy-server v5.1

- The [adaptive video variant](scripts/scrcpy-live/README.md) builds from [scrcpy 5.1 source](https://github.com/Genymobile/scrcpy/tree/3d624f8bab1295f3e8afc104296024128f62189a). The [patch](scripts/scrcpy-live/live.patch) adds live encoder tuning and optional UHID error handling and inlines API constants. Both platforms ship this variant with the upstream Apache 2.0 license and verify its SHA-256.
- [Genymobile/scrcpy](https://github.com/Genymobile/scrcpy/releases/tag/v5.1) `scrcpy-server-v5.1` (`734514` bytes, SHA-256 `7adb82c9634e015df3b34d7eef44a2a0fde4cd2a5d302a886e438e47f15c1739`) is restored at build time by [`scripts/restore-scrcpy-server.py`](scripts/restore-scrcpy-server.py) into `assets/scrcpy/scrcpy-server.jar` and never committed as a binary blob in Git. Its [Apache 2.0 license](app/src/main/assets/third_party/scrcpy-5.1-LICENSE.txt) is preserved in the APK at `assets/third_party/scrcpy-5.1-LICENSE.txt`, and `scripts/verify-apk.py` verifies both the license text and the exact `scrcpy-server.jar` SHA-256.
- On Windows, [`windows/restore-scrcpy.py`](windows/restore-scrcpy.py) restores `scrcpy-server-v5.1` (`scrcpy/scrcpy-server.jar`), its upstream Apache-2.0 `LICENSE`, and strictly the three Apache-2.0 Android platform-tools USB ADB host bridge binaries (`adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`) extracted from `scrcpy-win64-v5.1.zip` (SHA-256 `c605b06a5875f54dcceecc499dcee0eca0e3102ecfacf738660c12dbcbdc78d4`) into `windows/Ui/obj/scrcpy/` and copies them to `scrcpy/` at build/publish time. `scrcpy.exe` and any FFmpeg/SDL libraries from the archive are never extracted or redistributed.

## Windows desktop and SSH components

- Windows derives from [1Remote](https://github.com/1Remote/1Remote/tree/1.3.0) under [GPL-3.0](windows/LICENSE). [Dragablz](https://github.com/1Remote/Dragablz/tree/b2b5f4b346809b324abc23d8ae73c3c7e7c90997) is pinned as a Git submodule.
- The SSH transports are [mwiede JSch](https://github.com/mwiede/jsch) 2.28.9 on Android and [SSH.NET](https://github.com/sshnet/SSH.NET) 2026.0.1 on Windows. Dependency declarations are in [Gradle](app/build.gradle.kts) and [Ui.csproj](windows/Ui/Ui.csproj).
- Windows decodes Opus using [Concentus 2.2.3](https://www.nuget.org/packages/Concentus/2.2.3). Its [license](windows/Ui/Concentus.LICENSE) is included in the portable distribution.
- Windows restores [xterm.js](https://github.com/xtermjs/xterm.js/tree/5.5.0) 5.5.0 with the package license. [The restore script](windows/restore-terminal.py) checks both the archive and extracted files. The terminal uses Microsoft WebView2. The RDP interop references come from Windows SDK tools and the installed Microsoft RDP control.
- [Apache MINA SSHD](https://github.com/apache/mina-sshd) 2.20.1 runs the disposable SSH and SFTP fixtures. The Android cross-client test and Windows test peer are development tools. The [fixture dependency list](windows/fixtures/ssh/restore_peer.py) pins each test JAR by SHA-256, including the [SLF4J](https://www.slf4j.org/license.html) 1.7.36 API and JCL bridge (MIT) and [Bouncy Castle Provider](https://github.com/bcgit/bc-java) 1.87 (MIT) for Ed25519 public-key verification. These fixture JARs are not shipped with Windows.
- The Windows test peer is built inside a separate [pinned IronRDP workspace](https://github.com/Devolutions/IronRDP/tree/0db28d5d2925fc6c4b2fbdb81d6d067d5f5a164f) using the upstream lockfile. Its Rust example runs only on the disposable runner and is excluded from the Windows application.

Review the licenses and notices for all direct and transitive dependencies before distributing binaries. The source verification workflow does not grant redistribution rights to system components or independently installed external applications.
