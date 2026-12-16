#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Actual Android input window and actual server, on a disposable hosted emulator."""
import os
import re
import socket
import struct
import sys
import subprocess
import threading
import time
from contextlib import closing
from pathlib import Path

if os.getenv("RUNNER_ENVIRONMENT") != "github-hosted" or os.getenv("GITHUB_ACTIONS") != "true":
    raise SystemExit("Only run this fixture on the disposable GitHub emulator")


adaptive = "--adaptive" in sys.argv
server_file = "rdpsync-video-5.1-v1.jar" if adaptive else "server.jar"
scid = "05486157" if adaptive else "05486156"


def adb(*args):
    return subprocess.check_output(["adb", "-e", *args], text=True, timeout=20).strip()


def shell(*args):
    return adb("shell", *args)


def await_system():
    # sys.boot_completed can precede the first unlocked user and package scan.
    # Only repeat read-only readiness probes. Never repeat a failed exercise.
    deadline = time.monotonic() + 120
    stable_pid = None
    stable_since = None
    while time.monotonic() < deadline:
        try:
            pid = shell("pidof", "system_server")
            if (pid.isdecimal() and shell("getprop", "sys.boot_completed") == "1" and
                    "RUNNING_UNLOCKED" in shell("dumpsys", "user") and
                    shell("pm", "path", "android").startswith("package:") and
                    "/" in shell("settings", "get", "secure", "default_input_method") and
                    "Physical size:" in shell("wm", "size")):
                if pid != stable_pid:
                    stable_since = time.monotonic()
                    stable_pid = pid
                elif time.monotonic() - stable_since >= 10:
                    return
            else:
                stable_pid = None
        except (subprocess.CalledProcessError, subprocess.TimeoutExpired):
            stable_pid = None
        time.sleep(1)
    raise TimeoutError("Package, user, IME and window services did not stabilize")


def signals():
    return adb("logcat", "-d", "-v", "raw", "-s", "MirrorTest:I", "*:S").splitlines()


def visible(lines):
    return next((s for s in reversed(lines) if s.startswith("visible=")), "")


def focused(lines):
    return next((s for s in reversed(lines) if s.startswith("focused=")), "") == "focused=true"


def foreground():
    # On some images, "window windows" omits focus information entirely.
    return [line.strip() for line in shell("dumpsys", "window", "displays").splitlines()
            if "mCurrentFocus=" in line or "mFocusedApp=" in line][:4]


def expect(check, label, timeout=6):
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        lines = signals()
        if check(lines):
            print("PASS", label, flush=True)
            return
        time.sleep(0.09)
    print(foreground())
    print([line.strip() for line in shell("dumpsys", "input_method").splitlines()
           if "mInputShown=" in line or "mCurMethodId=" in line or "mCurFocusedWindow=" in line][:6])
    raise AssertionError(f"{label}: {signals()[-20:]}")


def connect(port):
    for _ in range(80):
        try:
            with closing(socket.create_connection(("127.0.0.1", int(port)), 3)) as s:
                if s.recv(1) == b"\0":
                    return s.dup()
        except OSError:
            pass
        time.sleep(0.12)
    raise AssertionError("No control handshake")


def packet(video, n):
    # A timed socket can return short reads at any packet boundary.
    data = bytearray()
    while len(data) < n:
        block = video.recv(min(65536, n - len(data)))
        if not block:
            raise EOFError("Video stream ended")
        data.extend(block)
    return data


def consume(video, frame, stopped, dimensions):
    # Discard each payload in memory. A session header or codec configuration
    # alone doesn't prove a live video stream.
    try:
        while True:
            meta, size = struct.unpack(">QI", packet(video, 12))
            if meta & (1 << 63):
                width = meta & 0xffffffff
                assert width > 0 and size > 0
                frame.clear()
                dimensions.append((width, size))
                continue  # new session (flags, width, height), no payload
            if not 0 < size <= 16 * 1024 * 1024:
                raise ValueError("Invalid video packet size")
            packet(video, size)
            if not meta & (1 << 62):
                frame.set()
    except (OSError, EOFError, ValueError):
        stopped.set()


def prepare_editor():
    # A queued HOME can displace an already displayed Activity on cold boots.
    # Wait for focus and insets from the real editor instead of am start -W.
    shell("input", "keyevent", "KEYCODE_WAKEUP")
    shell("wm", "dismiss-keyguard")
    width, height = re.findall(r"(\d+)x(\d+)", shell("wm", "size"))[-1]
    x, y = str(int(width) // 2), str(int(height) // 3)
    deadline = time.monotonic() + 60
    relaunch_at = 0
    stopped_launcher = False
    while time.monotonic() < deadline:
        lines = signals()
        if focused(lines) and visible(lines):
            if visible(lines) == "visible=true" and "tap" in lines:
                break
            shell("input", "tap", x, y)
        elif time.monotonic() >= relaunch_at:
            focus = foreground()
            print("Waiting for editor", focus, flush=True)
            # On a cold API 35 Google image a launcher ANR can cover the test
            # editor indefinitely. Limit recovery to that exact system dialog,
            # once on this disposable emulator, before any server is started.
            if not stopped_launcher and any(
                "mCurrentFocus=" in line and "Application Not Responding: com.google.android.apps.nexuslauncher}" in line
                for line in focus
            ):
                shell("am", "force-stop", "com.google.android.apps.nexuslauncher")
                stopped_launcher = True
            print(shell("am", "start", "-n", "org.rdpsync.fixture/.Editor"), flush=True)
            relaunch_at = time.monotonic() + 5
        time.sleep(0.7)
    # No retries after the server starts. Check both IME transitions and the
    # effect of actual control packets, independent of the cold-boot wait above.
    expect(lambda s: focused(s) and "tap" in s and visible(s) == "visible=true", "initial keyboard visible")
    shell("input", "keyevent", "KEYCODE_BACK")
    expect(lambda s: focused(s) and visible(s) == "visible=false", "keyboard dismissed by user")


def tune(link, dimensions, frame, rate, size=0, fps=0):
    # Keep both original sockets open. A live rate adjustment must not restart
    # capture. A change of pixel limits must deliver a new format AND pixels.
    sessions = len(dimensions)
    link.sendall(struct.pack(">BIHB", 0x70, rate, size, fps))
    expected = f"RdpSync video limits {size} {fps}" if size else f"RdpSync live bitrate {rate}"
    deadline = time.monotonic() + 12
    while time.monotonic() < deadline:
        if stopped.is_set():
            raise AssertionError("Stream ended during adaptive video adjustment")
        if expected in Path("server.log").read_text(errors="replace"):
            if not size:
                assert len(dimensions) == sessions, "Rate-only change restarted video"
                break
            if len(dimensions) > sessions and max(dimensions[-1]) == size and frame.is_set():
                break
        time.sleep(0.08)
    else:
        raise AssertionError(f"No {expected}, observed {dimensions}")
    print("PASS", expected, "on existing connection", dimensions[-1], flush=True)


def scroll_and_read(link, size, frame, dimensions):
    # Match the pause-and-scroll trace used by both runtime monitor suites.
    # Require actual content movement and new video for every full gesture.
    w, h = size
    initial = signals().count("scrolled")
    formats = len(dimensions)
    for turn in range(4):
        frame.clear()
        start = time.monotonic()
        for step in range(31):
            action = 0 if step == 0 else 1 if step == 30 else 2
            y = int(h * (.72 - .44 * step / 30))
            link.sendall(struct.pack(">BBqiiHHHII", 2, action, 0, w // 6, y,
                                     w, h, 0 if action == 1 else 65535, 0, 0))
            if step < 30:
                time.sleep(max(0, start + (step + 1) / 30 - time.monotonic()))
        expect(lambda s: s.count("scrolled") == initial + turn + 1, f"article swipe {turn + 1}")
        assert frame.wait(3) and not stopped.is_set(), "Video stalled while scrolling"
        assert len(dimensions) == formats, "Unexpected format reset during a swipe"
        time.sleep(max(0, start + 4 - time.monotonic()))
    print("PASS four 1s swipes with 3s reading intervals on one live stream", flush=True)


def exercise(link, size, frame, dimensions):
    w, h = size
    taps = signals().count("tap")
    destroyed = signals().count("destroyed")
    if adaptive:
        scroll_and_read(link, size, frame, dimensions)
    frame.clear()
    for action in (0, 1):
        link.sendall(struct.pack(">BBqiiHHHII", 2, action, 0, w // 2, h // 3,
                                 w, h, 0 if action else 65535, 0, 0))
        if not action:
            time.sleep(0.06)
    expect(lambda s: s.count("tap") > taps and visible(s) == "visible=true", "native IME on remote tap")
    assert frame.wait(8), "Video stalled during the touch"

    if adaptive:
        tune(link, dimensions, frame, 650000)
        tune(link, dimensions, frame, 900000)
        tune(link, dimensions, frame, 500000, 480, 12)
    frame.clear()
    link.sendall(struct.pack(">BI", 1, 2) + b"ab")
    expect(lambda s: "ascii" in s, "two characters from INJECT_TEXT")
    singles = signals().count("single")
    for action in (0, 1):
        link.sendall(struct.pack(">BBIII", 0, action, 67, 0, 0))
    expect(lambda s: s.count("single") > singles, "backspace down/up")
    if adaptive:
        tune(link, dimensions, frame, 1000000, max(size), 20)
        frame.clear()
    text = "中文🙂".encode()
    link.sendall(struct.pack(">BQBI", 9, 0, 1, len(text)) + text)
    expect(lambda s: s.count("paste") == 1, "Unicode pasted once")
    assert frame.wait(8), "Video stalled during text entry"
    assert signals().count("destroyed") == destroyed, "Editor recreated during input"
    assert shell("settings", "get", "secure", "show_ime_with_hard_keyboard") == before
    print("PASS unchanged keyboard preference and continuous video", flush=True)


try:
    print("Android API", shell("getprop", "ro.build.version.sdk"), flush=True)
    await_system()
    print(shell("wm", "size"), shell("wm", "density"), shell("df", "-h", "/data"), flush=True)
    if adaptive:
        shell("am", "force-stop", "org.rdpsync.fixture")
        adb("logcat", "-c")
    else:
        adb("install", "--no-streaming", "-t", "editor.apk")
    before = shell("settings", "get", "secure", "show_ime_with_hard_keyboard")
    adb("push", server_file, f"/data/local/tmp/{server_file}")
    prepare_editor()
except Exception:
    print(adb("logcat", "-d", "-s", "ActivityTaskManager:I", "WindowManager:W",
              "AndroidRuntime:E", "MirrorTest:I", "*:S")[-4000:])
    raise
port = adb("forward", "tcp:0", "localabstract:scrcpy_" + scid)
with Path("server.log").open("w") as log:
    proc = subprocess.Popen(["adb", "-e", "shell", f"CLASSPATH=/data/local/tmp/{server_file}",
                             "app_process", "/", "com.genymobile.scrcpy.Server", "5.1",
                             "scid=" + scid, "log_level=debug", "tunnel_forward=true",
                             "control=true", "video=true", "audio=false", "power_on=false",
                             "max_size=800", "max_fps=10", "video_bit_rate=1000000",
                             "clipboard_autosync=false", "send_device_meta=false", "cleanup=false"],
                            stdout=log, stderr=subprocess.STDOUT)
    try:
        with connect(port) as video, socket.create_connection(("127.0.0.1", int(port)), 4) as stream:
            video.settimeout(60)
            codec, flags, width, height = struct.unpack(">4sIII", packet(video, 16))
            assert codec == b"h264" and flags & 0x80000000 and width > 0 and height > 0
            size = width, height
            print("Encoded display", size, flush=True)
            frame, stopped = threading.Event(), threading.Event()
            dimensions = [size]
            threading.Thread(target=consume, args=(video, frame, stopped, dimensions), daemon=True).start()
            assert frame.wait(12), "No encoded video frame before manual input"
            exercise(stream, size, frame, dimensions)
            assert not stopped.is_set() and proc.poll() is None, "Video ended during manual input"
            print("PASS encoded frames before and after manual input")
    except Exception:
        print(adb("logcat", "-d", "-v", "brief", "-s", "AndroidRuntime:E", "MediaCodec:W",
                  "CCodec:W", "CCodecBufferChannel:W", "Codec2Client:W", "*:S")[-3000:])
        raise
    finally:
        adb("forward", "--remove", "tcp:" + port)
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.terminate()
            proc.wait(timeout=5)
        print(Path("server.log").read_text()[-2400:])
