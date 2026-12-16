#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Restore stock scrcpy and a separately verified live-video build for Auto mode."""
from __future__ import annotations

import hashlib
import os
import runpy
from pathlib import Path
import sys
import tempfile
import urllib.request

SCRCPY_VERSION = "5.1"
SCRCPY_URL = "https://github.com/Genymobile/scrcpy/releases/download/v5.1/scrcpy-server-v5.1"
SCRCPY_SHA256 = "7adb82c9634e015df3b34d7eef44a2a0fde4cd2a5d302a886e438e47f15c1739"
SCRCPY_SIZE = 734514
VIDEO_NAME = "rdpsync-video-5.1-v1.jar"
VIDEO_SHA256 = "85edc0315270b7210769a81aa8306a33067492044401a347357497c29fb591f3"
VIDEO_SIZE = 221228

PROBE_NAME = "rdpsync-codec-v1.jar"
PROBE_SIZE = 5272
PROBE_SHA256 = "c39398f787aed76b08a4ad6ca3dc3b21121464d5bc1c42309c70c189d438022f"

DEFAULT_OUTPUT = Path("app/build/generated/scrcpy-assets/scrcpy/scrcpy-server.jar")
USER_AGENT = "RdpSync-Build/1.6.0 (+https://github.com/Shermanxwz/rdpsync)"


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def verify_existing(path: Path) -> bool:
    if not path.is_file():
        return False
    data = path.read_bytes()
    return len(data) == SCRCPY_SIZE and sha256_bytes(data) == SCRCPY_SHA256


def restore(output_path: Path = DEFAULT_OUTPUT) -> Path:
    if verify_existing(output_path):
        print(f"scrcpy-server v{SCRCPY_VERSION} already verified at {output_path} ({SCRCPY_SIZE} bytes)")
        return output_path

    output_path.parent.mkdir(parents=True, exist_ok=True)
    req = urllib.request.Request(SCRCPY_URL, headers={"User-Agent": USER_AGENT})
    print(f"Downloading scrcpy-server v{SCRCPY_VERSION} from {SCRCPY_URL} ...")
    with urllib.request.urlopen(req, timeout=60) as resp:
        data = resp.read()

    actual_size = len(data)
    actual_sha = sha256_bytes(data)
    if actual_size != SCRCPY_SIZE or actual_sha != SCRCPY_SHA256:
        raise SystemExit(
            f"scrcpy-server v{SCRCPY_VERSION} verification failed: "
            f"expected size={SCRCPY_SIZE} sha256={SCRCPY_SHA256}, "
            f"got size={actual_size} sha256={actual_sha}"
        )

    atomic_write(output_path, data)
    print(f"Restored and verified scrcpy-server v{SCRCPY_VERSION} -> {output_path} ({actual_size} bytes, sha256={actual_sha})")
    return output_path


def atomic_write(output_path: Path, data: bytes) -> None:
    fd, tmp_name = tempfile.mkstemp(prefix=".scrcpy-server-", dir=str(output_path.parent))
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(data)
        os.replace(tmp_name, output_path)
    finally:
        Path(tmp_name).unlink(missing_ok=True)


def restore_video(directory: Path) -> Path:
    path = directory / VIDEO_NAME
    if path.is_file() and path.stat().st_size == VIDEO_SIZE and sha256_bytes(path.read_bytes()) == VIDEO_SHA256:
        return path
    data = runpy.run_path(str(Path(__file__).parent / "scrcpy-live" / "build.py"))["build"]()
    if len(data) != VIDEO_SIZE or sha256_bytes(data) != VIDEO_SHA256:
        raise SystemExit(f"Unexpected live video server: {len(data)} bytes, sha256={sha256_bytes(data)}")
    directory.mkdir(parents=True, exist_ok=True)
    atomic_write(path, data)
    return path


def restore_probe(directory: Path) -> Path:
    path = directory / PROBE_NAME
    if path.is_file() and path.stat().st_size == PROBE_SIZE and sha256_bytes(path.read_bytes()) == PROBE_SHA256:
        return path
    data = runpy.run_path(str(Path(__file__).parent / "scrcpy-live" / "codec_probe.py"))["build"]()
    if len(data) != PROBE_SIZE or sha256_bytes(data) != PROBE_SHA256:
        raise SystemExit(f"Unexpected SDK probe: {len(data)} bytes, sha256={sha256_bytes(data)}")
    directory.mkdir(parents=True, exist_ok=True)
    atomic_write(path, data)
    return path


def main(argv: list[str]) -> int:
    target = Path(argv[1]) if len(argv) > 1 else DEFAULT_OUTPUT
    restore(target)
    restore_video(target.parent)
    restore_probe(target.parent)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
