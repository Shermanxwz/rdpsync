#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Actual Android input window and actual server, on a disposable hosted emulator."""
import os
import re
import socket
import struct
import subprocess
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


def exercise(link):
    print(shell("am", "start", "-W", "-n", "org.rdpsync.fixture/.Editor"))
    expect(lambda s: visible(s) == "visible=false", "editor ready")
    width, height = re.findall(r"(\d+)x(\d+)", shell("wm", "size"))[-1]
    x, y = str(int(width) // 2), str(int(height) // 3)
    shell("input", "tap", x, y)
    expect(lambda s: visible(s) == "visible=true", "initial keyboard visible")
    # Configuration changes during emulator startup can recreate the activity
    # before the tap. Never accept a recreation after takeover starts.
    destroyed = signals().count("destroyed")
    link.sendall(b"\x71")
    expect(lambda s: visible(s) == "visible=false", "takeover dismissed the visible window")
    reasons = re.findall(r"reason=(?:Unknown=\d+|[A-Z_]+)", shell("dumpsys", "input_method"))
    print("Input events", reasons[-6:])
    time.sleep(3.4)  # let the server observer go idle
    assert visible(signals()) == "visible=false", signals()
    # Wake the control path with a Shift press and release.
    for action in [0, 1]:
        link.sendall(struct.pack(">BBIII", 0, action, 59, 0, 0))
    taps = signals().count("tap")
    shell("input", "tap", x, y)
    expect(lambda s: s.count("tap") > taps, "tapped the original editor again")
    time.sleep(0.75)
    expect(lambda s: visible(s) == "visible=false", "controller input re-armed dismissal")
    subprocess.run(["java", "-jar", "focus.jar"], check=True, timeout=15)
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
adb("install", "-t", "editor.apk")
shell("settings", "put", "secure", "show_ime_with_hard_keyboard", "1")
adb("push", "server.jar", "/data/local/tmp/mirror-ci.jar")
port = adb("forward", "tcp:0", "localabstract:scrcpy_05486156")
with Path("server.log").open("w") as log:
    proc = subprocess.Popen(["adb", "-e", "shell", "CLASSPATH=/data/local/tmp/mirror-ci.jar",
                             "app_process", "/", "com.genymobile.scrcpy.Server", "5.1",
                             "scid=05486156", "log_level=debug", "tunnel_forward=true",
                             "control=true", "video=false", "audio=false", "power_on=false",
                             "clipboard_autosync=false", "send_device_meta=false", "cleanup=false"],
                            stdout=log, stderr=subprocess.STDOUT)
    try:
        with connect(port) as stream:
            exercise(stream)
    finally:
        adb("forward", "--remove", "tcp:" + port)
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.terminate()
            proc.wait(timeout=5)
        print(Path("server.log").read_text()[-2400:])
