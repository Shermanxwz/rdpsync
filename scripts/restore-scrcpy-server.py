#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Download and verify the pinned scrcpy-server v5.1 binary into generated Android assets."""
from __future__ import annotations

import hashlib
import os
from pathlib import Path
import sys
import tempfile
import urllib.request

SCRCPY_VERSION = "5.1"
SCRCPY_URL = "https://github.com/Genymobile/scrcpy/releases/download/v5.1/scrcpy-server-v5.1"
SCRCPY_SHA256 = "7adb82c9634e015df3b34d7eef44a2a0fde4cd2a5d302a886e438e47f15c1739"
SCRCPY_SIZE = 734514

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

    fd, tmp_name = tempfile.mkstemp(prefix=".scrcpy-server-", dir=str(output_path.parent))
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(data)
        os.replace(tmp_name, output_path)
    except Exception:
        if os.path.exists(tmp_name):
            os.unlink(tmp_name)
        raise

    print(f"Restored and verified scrcpy-server v{SCRCPY_VERSION} -> {output_path} ({actual_size} bytes, sha256={actual_sha})")
    return output_path


def main(argv: list[str]) -> int:
    target = Path(argv[1]) if len(argv) > 1 else DEFAULT_OUTPUT
    restore(target)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
