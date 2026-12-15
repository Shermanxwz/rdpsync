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
    print(adb("logcat", "-d", "-v", "brief", "-s", "AndroidRuntime:E", "*:S")[-1000:])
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


def consume(video):
    # Drain the in-memory test stream. Never save frames to disk.
    try:
        while video.recv(65536):
            pass
    except OSError:
        return


def prepare_editor():
    print(shell("am", "start", "-W", "-n", "org.rdpsync.fixture/.Editor"))
    expect(lambda s: visible(s) == "visible=false", "editor ready", timeout=15)
    width, height = re.findall(r"(\d+)x(\d+)", shell("wm", "size"))[-1]
    x, y = str(int(width) // 2), str(int(height) // 3)
    # A fresh emulator can draw the activity before the keyboard service
    # has bound its first input connection. Warm it before starting capture.
    until = time.monotonic() + 35
    while time.monotonic() < until and visible(signals()) != "visible=true":
        shell("input", "tap", x, y)
        time.sleep(1.0)
    expect(lambda s: visible(s) == "visible=true", "initial keyboard visible")
    return x, y


def exercise(link, size, point):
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
    link.sendall(b"\x71")
    expect(lambda s: visible(s) == "visible=false", "second takeover")
    print("IME transitions", signals()[-25:])


print("Android API", shell("getprop", "ro.build.version.sdk"), flush=True)
# Keep the disposable software-rendered display at a phone aspect ratio.
# The test exercises both touch and video without taxing a cold 1080p compositor.
shell("wm", "size", "480x854")
shell("wm", "density", "200")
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
                             "max_size=720", "max_fps=10", "video_bit_rate=1000000",
                             "clipboard_autosync=false", "send_device_meta=false", "cleanup=false"],
                            stdout=log, stderr=subprocess.STDOUT)
    try:
        with connect(port) as video, socket.create_connection(("127.0.0.1", int(port)), 4) as stream:
            video.settimeout(20)
            # v5.1 sends a codec ID and then a separate 12-byte session
            # packet. A timed socket can return short reads at any boundary.
            header = b""
            while len(header) < 16:
                block = video.recv(16 - len(header))
                assert block, "Video ended before the session header"
                header += block
            codec, flags, width, height = struct.unpack(">4sIII", header)
            assert codec == b"h264" and flags & 0x80000000 and width > 0 and height > 0
            size = width, height
            print("Encoded display", size, flush=True)
            threading.Thread(target=consume, args=(video,), daemon=True).start()
            exercise(stream, size, point)
    finally:
        adb("forward", "--remove", "tcp:" + port)
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.terminate()
            proc.wait(timeout=5)
        print(Path("server.log").read_text()[-2400:])
