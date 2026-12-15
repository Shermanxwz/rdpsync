#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Actual Android input window and actual server, on a disposable hosted emulator."""
import os
import re
import socket
import struct
import subprocess
import threading
import time
from contextlib import closing
from pathlib import Path

if os.getenv("RUNNER_ENVIRONMENT") != "github-hosted" or os.getenv("GITHUB_ACTIONS") != "true":
    raise SystemExit("Only run this fixture on the disposable GitHub emulator")


def adb(*args):
    return subprocess.check_output(["adb", "-e", *args], text=True, timeout=20).strip()


def shell(*args):
    return adb("shell", *args)


def signals():
    return adb("logcat", "-d", "-v", "raw", "-s", "MirrorTest:I", "*:S").splitlines()


def visible(lines):
    return next((s for s in reversed(lines) if s.startswith("visible=")), "")


def expect(check, label, timeout=6):
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        lines = signals()
        if check(lines):
            print("PASS", label, flush=True)
            return
        time.sleep(0.09)
    print([line for line in shell("dumpsys", "window", "windows").splitlines()
           if "mCurrentFocus" in line or "mFocusedApp" in line][:4])
    print("Last events", re.findall(r"reason=(?:Unknown=\d+|[A-Z_]+)", shell("dumpsys", "input_method"))[-15:])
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


def consume(video, frame, stopped):
    # Discard each payload in memory. A session header or codec configuration
    # alone doesn't prove a live video stream.
    try:
        while True:
            meta, size = struct.unpack(">QI", packet(video, 12))
            if meta & (1 << 63):
                continue  # new session (flags, width, height), no payload
            if not 0 < size <= 16 * 1024 * 1024:
                raise ValueError("Invalid video packet size")
            packet(video, size)
            if not meta & (1 << 62):
                frame.set()
    except (OSError, EOFError, ValueError):
        stopped.set()


def prepare_editor():
    shell("input", "keyevent", "KEYCODE_WAKEUP")
    shell("wm", "dismiss-keyguard")
    print(shell("am", "start", "-W", "-n", "org.rdpsync.fixture/.Editor"))
    expect(lambda s: visible(s) == "visible=false", "editor ready", timeout=15)
    width, height = re.findall(r"(\d+)x(\d+)", shell("wm", "size"))[-1]
    x, y = str(int(width) // 2), str(int(height) // 3)
    # A fresh emulator can draw the activity before the keyboard service
    # has bound its first input connection. Warm it before starting capture.
    until = time.monotonic() + 35
    while time.monotonic() < until and visible(signals()) != "visible=true":
        focus = [line for line in shell("dumpsys", "window", "windows").splitlines() if "mCurrentFocus=" in line]
        if focus and "org.rdpsync.fixture" not in focus[0]:
            print("Restoring editor after emulator startup", focus[0])
            shell("wm", "dismiss-keyguard")
            shell("am", "start", "-W", "-n", "org.rdpsync.fixture/.Editor")
        shell("input", "tap", x, y)
        time.sleep(1.0)
    expect(lambda s: visible(s) == "visible=true", "initial keyboard visible")
    return x, y


def exercise(link, size, point, frame):
    x, y = point
    assert visible(signals()) == "visible=true", "Keyboard disappeared before takeover"
    # Configuration changes during emulator startup can recreate the activity
    # before the tap. Never accept a recreation after takeover starts.
    destroyed = signals().count("destroyed")
    link.sendall(b"\x71")
    expect(lambda s: visible(s) == "visible=false", "takeover dismissed the visible window")
    reasons = re.findall(r"reason=(?:Unknown=\d+|[A-Z_]+)", shell("dumpsys", "input_method"))
    print("Input events", reasons[-6:])
    time.sleep(3.4)  # let the server observer go idle
    assert visible(signals()) == "visible=false", signals()
    taps = signals().count("tap")
    # Use the actual touch wire format on the real encoded display. A Shift
    # event would itself generate visibility events on several IMEs.
    with subprocess.Popen(["java", "-jar", "focus.jar"], stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, text=True) as controller:
        assert controller.stdout.readline().strip() == "ready"
        w, h = size
        for action in [0, 1]:
            link.sendall(struct.pack(">BBqiiHHHII", 2, action, 0, w // 2, h // 3,
                                     w, h, 0 if action else 65535, 0, 0))
            if not action:
                time.sleep(0.06)
        try:
            output = controller.communicate("tap\n", timeout=20)[0]
        except subprocess.TimeoutExpired:
            controller.kill()
            raise
        print(output, flush=True)
        assert controller.returncode == 0
    expect(lambda s: s.count("tap") > taps, "tapped the original editor again")
    time.sleep(0.75)
    expect(lambda s: visible(s) == "visible=false", "controller input re-armed dismissal")
    for action in [0, 1]:
        link.sendall(struct.pack(">BBIII", 0, action, 29, 0, 0))
    expect(lambda s: "edited" in s, "same editor accepted a controller key")
    link.sendall(b"\x72")
    time.sleep(0.2)
    shell("input", "tap", x, y)
    expect(lambda s: visible(s) == "visible=true", "manual remote keyboard")
    time.sleep(0.9)
    assert visible(signals()) == "visible=true" and signals().count("destroyed") == destroyed, signals()
    print("PASS remote keyboard stayed visible and editor never closed")
    frame.clear()
    link.sendall(b"\x71")
    expect(lambda s: visible(s) == "visible=false", "second takeover")
    assert frame.wait(8), "No video frame after the final keyboard switch"
    assert signals().count("destroyed") == destroyed, signals()
    print("IME transitions", signals()[-25:])


print("Android API", shell("getprop", "ro.build.version.sdk"), flush=True)
# Keep the disposable software-rendered display at a phone aspect ratio.
# Use macroblock-aligned dimensions for the emulator's software AVC encoder.
shell("wm", "size", "480x800")
shell("wm", "density", "200")
print(shell("df", "-h", "/data"))
adb("install", "-t", "editor.apk")
shell("settings", "put", "secure", "show_ime_with_hard_keyboard", "1")
adb("push", "server.jar", "/data/local/tmp/mirror-ci.jar")
point = prepare_editor()
port = adb("forward", "tcp:0", "localabstract:scrcpy_05486156")
with Path("server.log").open("w") as log:
    proc = subprocess.Popen(["adb", "-e", "shell", "CLASSPATH=/data/local/tmp/mirror-ci.jar",
                             "app_process", "/", "com.genymobile.scrcpy.Server", "5.1",
                             "scid=05486156", "log_level=debug", "tunnel_forward=true",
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
            threading.Thread(target=consume, args=(video, frame, stopped), daemon=True).start()
            assert frame.wait(12), "No encoded video frame before keyboard takeover"
            exercise(stream, size, point, frame)
            assert not stopped.is_set() and proc.poll() is None, "Video ended during keyboard takeover"
            print("PASS encoded frames before and after keyboard handoff")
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
