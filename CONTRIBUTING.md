# Contributing to RdpSync

RdpSync supports Android and Windows. Its main features are remote desktops, SSH terminals, read-only SFTP browsing and WebDAV profile sync.

## Ground Rules

- Do not commit real RDP hosts, usernames, passwords, WebDAV URLs, access tokens, private keys, personal contact details, or screenshots containing sensitive desktop content.
- Check your Git author and committer email before pushing. Use a GitHub noreply address to keep a private address out of history. Run `PRIVACY_BASE=$(git merge-base origin/main HEAD) python3 scripts/check-public-source.py` on committed changes before publishing a branch. The check prints categories and counts only. Review screenshots, logs and commit messages yourself as well.
- Use placeholders such as `example.com`, `user`, `password`, and `<repository-url>` in documentation and examples.
- Use full upstream commit IDs for external GitHub Actions. Review release notes and action inputs before updating. Keep the recorded emulator revision in sync with the reviewed IME fixture.
- Keep source changes focused. Avoid unrelated formatting churn in files you are not changing.
- Prefer clear bug reports with reproducible steps, Android version, device model, server type, and app version.

## Development Environment

Recommended baseline:

- JDK 21
- Android SDK 35 and build-tools 35.0.0 (also required for the [adaptive video server](scripts/scrcpy-live/README.md) in the Windows build)
- Android NDK installed locally
- CMake/Ninja from Android SDK tooling
- Gradle wrapper from this repository
- A WebDAV test endpoint with disposable credentials
- A test RDP endpoint with non-production credentials

The current app module targets Android API 35 and minimum API 26. Native build scripts currently assume an Android NDK under `/opt/android-sdk/ndk/28.0.13004108`; override `ANDROID_HOME`/`ANDROID_NDK` if your SDK layout differs.

## Native Dependency Build

The canonical scripts pin FreeRDP 3.32.2 by commit and OpenSSL 3.5.9 LTS by SHA256. Build the actual runtime before any APK is considered installable:

```bash
bash scripts/build-native.sh
bash scripts/test-native.sh
```

Generated native libraries are copied into `app/src/main/jniLibs/arm64-v8a/` and are ignored by Git.

The native host fixtures include production bridge code with Android/JNI stubs and sanitizer instrumentation; they are not a real-server test. In ptrace-only sandboxes, use `ASAN_OPTIONS=detect_leaks=0` and disclose that LeakSanitizer was unavailable.

## APK Build

```bash
bash scripts/build-apk.sh
```

For Gradle-only checks after native libraries are present:

```bash
./gradlew --no-daemon :app:assembleDebug
./gradlew --no-daemon :app:lintDebug
./gradlew --no-daemon :app:testDebugUnitTest
```

`scripts/build-apk.sh` runs unit tests, lint, packaging and ELF, JNI, signature and alignment checks. This candidate uses `com.rdp.sync`. Keep development builds on test devices. Emulator workflows use synthetic xrdp and GNOME desktops on hosted runners.

## Windows and cross-client tests

Follow [the build instructions](README.md#windows) from a checkout with the pinned Dragablz submodule. Regenerate SDK interop references and verified xterm assets when setting up a clean checkout. Generated assemblies and dependency archives stay outside source control. Windows desktop tests run on a disposable hosted runner.

The [Android CI workflow](.github/workflows/android.yml) builds the .NET protocol probe for the Kotlin cross-client test. The XML report must contain the executed loopback test. Do not substitute a real SSH server or personal WebDAV collection. Run `python3 scripts/test-public-source.py` for the privacy check fixtures. To inspect a candidate range locally, fetch the complete Git history and set `PRIVACY_BASE` to the full SHA of the target branch before running `python3 scripts/check-public-source.py`.

## RDP Debugging Notes

- Validate credentials and NLA/CredSSP behavior with a desktop FreeRDP client when possible.
- Keep test hosts disposable. Do not paste real production server addresses into public issues.
- If a server requires NLA, avoid adding fallback behavior that silently downgrades authentication.
- Check that the APK contains the expected `arm64-v8a` native libraries before testing on device.
- Keep connection logs useful but avoid logging credentials, tokens, or full private URLs.

## WebDAV Debugging Notes

- The settings screen should pass "test connection" before sync is considered ready.
- WebDAV input should be a collection URL, not a direct JSON file URL. The app attempts to normalize common mistakes.
- Test upload, download, merge, and failed-auth behavior separately.
- Merge behavior should preserve existing useful values and must not silently swallow WebDAV errors.
- Use HTTPS WebDAV endpoints for any non-disposable data.

## Documentation Changes

Describe the specific platform, signing identity, protected fields and test limits. Never include account exports or raw remote-desktop traces in examples.

## Release Checklist

- Build public APKs from the same commit that is tagged.
- Keep release notes aligned with the tagged source.
- Stable releases require a reviewed release build and update-compatible signing identity. An explicitly authorized development preview may attach a debug-signed APK only as a clearly labelled prerelease with a separate package and disclosed update/data limitations; never present it as a stable or production-signed build.
- Verify the APK contains the native `arm64-v8a` FreeRDP/OpenSSL libraries before publishing.
- Do one final secret scan for real hosts, usernames, passwords, WebDAV URLs, access tokens, and private keys.
