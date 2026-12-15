# RdpSync scrcpy 5.1 server

The desktop and Android packages build the same adaptive video server from
[Genymobile/scrcpy](https://github.com/Genymobile/scrcpy/tree/3d624f8bab1295f3e8afc104296024128f62189a)
under the [Apache License 2.0](https://github.com/Genymobile/scrcpy/blob/3d624f8bab1295f3e8afc104296024128f62189a/LICENSE).
The source revision and archive digest are pinned in [build.py](build.py).
RdpSync modifications are in [live.patch](live.patch). They add runtime
encoder control, isolate UHID creation errors and use the numeric values
of newer Android SDK version constants for API 35 compilation.

## Reproducing the server

Use Python 3, Git, a JDK 21 on PATH and an Android SDK with platform 35 and
build-tools 35.0.0. Set ANDROID_HOME to the SDK root. The Android and
Windows package workflows invoke this automatically. For an independent
build run `python scripts/scrcpy-live/build.py server.jar` from the repository
root. The script extracts Java and AIDL sources into a temporary directory,
applies the patch, compiles the classes and bundles one DEX with fixed ZIP
metadata. Both platform restore scripts check the finished length and SHA-256.

## Selection and compatibility

Both clients choose one server before resolving an Auto preset into encoder
parameters. A display in Auto uses rdpsync-video-5.1-v1.jar (221228 bytes, SHA-256
85edc0315270b7210769a81aa8306a33067492044401a347357497c29fb591f3). Manual presets and camera sessions
use the [unmodified scrcpy 5.1 release](https://github.com/Genymobile/scrcpy/releases/tag/v5.1).
The two have distinct deployment paths. Changing quality mode requires a
reconnect. Neither server receives requests to monitor or suppress the IME.

Only Auto sends the eight-byte big-endian message 0x70. The type is followed
by bitrate (32 bits), maximum edge in pixels (16 bits) and frame cap (8 bits).
Zero edge and frame cap request a bitrate adjustment on the running encoder.
If the device rejects it, a substantial change can reconfigure video after an
idle interval. Other format changes use scrcpy’s video reset mechanism and
keep the existing control socket. Recording pauses automatic adjustments.
The hosted phone-input workflow checks both builds against real Android
editors and checks bitrate and resolution changes on an open connection.
