#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Build and verify the pinned RdpSync variant of scrcpy-server v5.1 into generated Android assets."""
from __future__ import annotations

import hashlib
import os
from pathlib import Path
import sys
import tempfile
import runpy

SCRCPY_VERSION = "5.1"
SCRCPY_SHA256 = "7ecb9c1e47d54c03463de876597e2de55de96a9693cbd4f2dce77ea370c60f1e"
SCRCPY_SIZE = 220528

DEFAULT_OUTPUT = Path("app/build/generated/scrcpy-assets/scrcpy/scrcpy-server.jar")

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
    data = runpy.run_path(str(Path(__file__).parent / "scrcpy-live" / "build.py"))["build"]()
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
