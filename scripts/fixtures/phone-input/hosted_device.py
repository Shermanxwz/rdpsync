# SPDX-License-Identifier: MIT
"""Read-only boot readiness checks shared by the hosted phone fixtures."""
import os
import subprocess
import time

if os.getenv("RUNNER_ENVIRONMENT") != "github-hosted" or os.getenv("GITHUB_ACTIONS") != "true":
    raise SystemExit("Only run this fixture on the disposable GitHub emulator")


def adb(*args, timeout=20):
    return subprocess.check_output(["adb", "-e", *args], text=True, timeout=timeout).strip()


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
