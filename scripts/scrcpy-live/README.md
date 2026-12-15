# RdpSync scrcpy 5.1 server

The desktop and Android packages build the same companion server from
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
When changing the server, rebuild and verify both artifacts before updating
the pinned values. Do not commit generated binaries.

## Protocol extension

Control type `0x70` is followed by a big-endian unsigned 32-bit bitrate
in bits per second, a big-endian unsigned 16-bit maximum edge in pixels,
and a one-byte frame-rate limit. With edge and frame rate both zero, the
encoder receives an in-place bitrate update. A codec rejecting that
operation can reconfigure its capture. A nonzero pair requests a new
encoder format while retaining the current control, audio and display
sessions. The client only sends the extension to the packaged server
using its own deployment path. The virtual display's actual dimensions
remain under the existing viewport resize command. Manual quality
settings do not start the automatic controller.
