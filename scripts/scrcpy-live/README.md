# RdpSync scrcpy 5.1 server

The desktop and Android packages build the same companion server from
[Genymobile/scrcpy](https://github.com/Genymobile/scrcpy/tree/3d624f8bab1295f3e8afc104296024128f62189a)
under the [Apache License 2.0](https://github.com/Genymobile/scrcpy/blob/3d624f8bab1295f3e8afc104296024128f62189a/LICENSE).
The source revision and archive digest are pinned in [build.py](build.py).
RdpSync modifications are in [live.patch](live.patch) and [ImeGuard.java](ImeGuard.java). They add runtime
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

Control types `0x71` and `0x72` select local and remote typing respectively
and carry no payload. For a virtual display created by this session, Android
12+ can apply the HIDE or LOCAL input policy directly. For a mirrored phone,
the client registers an alphabetic keyboard, verifies it in InputReader and
restores the original soft keyboard preference on disconnect.

Some keyboards still open with a hardware keyboard attached. Starting with
the `5.1-r2` companion, mirrored sessions on Android 11+ check the window
service methods available on the device and read the primary display's IME
inset. During local typing the helper can request a targeted dismissal via
the input method service or the system status bar if the ADB shell has
permission. It checks for a reappearing window after input, slows to at most
one local visibility check per second when idle and stops on manual handoff
or session close. Other devices retain the hardware keyboard path. The
helper never changes the selected input method, sends Back or reads editor
contents. Custom keyboards drawn inside an app can be outside OS IME control.

The Android controller uses filtered editor metadata after a tap. It matches
the original show request with its dismissal and waits for a visible input
view to go away before opening the controller's keyboard. Navigation, stale
events and an unrelated hide cannot act as a new tap.

## Testing a new Android image

Run the GitHub-hosted [Mirrored phone keyboard](../../.github/workflows/phone-ime.yml)
workflow. To cover a new published x86_64 image, add its SDK
package suffix to the matrix, retaining any minor version as a quoted string.
The disposable editor and the controller parser run against the same server
as both clients. The fixture reads actual IME insets, sends a touch through
the encoded session, enters a key, hands control back and reclaims it. The
test APK stays in the workflow artifacts and is never installed by RdpSync.
