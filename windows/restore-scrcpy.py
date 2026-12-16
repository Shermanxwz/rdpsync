#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-only
"""Restore and verify pinned scrcpy-server v5.1 and Android platform-tools ADB binaries for Windows."""
from __future__ import annotations

import hashlib
import io
import os
import runpy
from pathlib import Path
import sys
import tempfile
import time
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parent
SERVERS = runpy.run_path(str(ROOT.parent / "scripts" / "restore-scrcpy-server.py"))
TARGET = ROOT / "Ui" / "obj" / "scrcpy"

SCRCPY_VERSION = SERVERS["SCRCPY_VERSION"]
USER_AGENT = "RdpSync-Build/1.6.0 (+https://github.com/Shermanxwz/rdpsync)"

SERVER_URL = SERVERS["SCRCPY_URL"]
SERVER_SHA256 = SERVERS["SCRCPY_SHA256"]
SERVER_SIZE = SERVERS["SCRCPY_SIZE"]

LICENSE_URL = "https://raw.githubusercontent.com/Genymobile/scrcpy/v5.1/LICENSE"
LICENSE_SHA256 = "01c12035bf35af37241298dc7ad538eb2a07e5c940437bc6876feeaa9d1951d0"
LICENSE_SIZE = 11387

WIN64_ZIP_URL = "https://github.com/Genymobile/scrcpy/releases/download/v5.1/scrcpy-win64-v5.1.zip"
WIN64_ZIP_SHA256 = "c605b06a5875f54dcceecc499dcee0eca0e3102ecfacf738660c12dbcbdc78d4"
WIN64_ZIP_SIZE = 11573911

# Strictly extract ONLY Apache-2.0 ADB host bridge binaries.
# NEVER extract scrcpy.exe or any GPL/FFmpeg/SDL DLL from the archive.
ADB_ARCHIVE_FILES: dict[str, tuple[str, int, str]] = {
    "adb.exe": (
        "scrcpy-win64-v5.1/adb.exe",
        8680600,
        "850de62ff164027a78f23f4ff3e38b1c0b697d84b3271e72f27c345aac02bb5a",
    ),
    "AdbWinApi.dll": (
        "scrcpy-win64-v5.1/AdbWinApi.dll",
        108184,
        "440711d973a1bec0aa50ba6cc9092c6b20fcc9cabbd96774630ef1eaa3f93e9f",
    ),
    "AdbWinUsbApi.dll": (
        "scrcpy-win64-v5.1/AdbWinUsbApi.dll",
        73368,
        "fbdd4b8e9646df7c8bfbefae742727feb0ec23a364c33885de62dab86af902a5",
    ),
}

EXPECTED_FILES: dict[str, tuple[int, str]] = {
    "scrcpy-server.jar": (SERVER_SIZE, SERVER_SHA256),
    SERVERS["PROBE_NAME"]: (SERVERS["PROBE_SIZE"], SERVERS["PROBE_SHA256"]),
    SERVERS["VIDEO_NAME"]: (SERVERS["VIDEO_SIZE"], SERVERS["VIDEO_SHA256"]),
    "LICENSE": (LICENSE_SIZE, LICENSE_SHA256),
    **{name: (size, digest) for name, (_, size, digest) in ADB_ARCHIVE_FILES.items()},
}


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def verify_file(path: Path, expected_size: int, expected_sha256: str) -> bool:
    if not path.is_file():
        return False
    data = path.read_bytes()
    return len(data) == expected_size and sha256_bytes(data) == expected_sha256


def all_verified(target_dir: Path) -> bool:
    return all(
        verify_file(target_dir / name, size, digest)
        for name, (size, digest) in EXPECTED_FILES.items()
    )


def download(url: str, expected_size: int, expected_sha256: str, label: str, attempts: int = 3) -> bytes:
    last_err: Exception | None = None
    for attempt in range(1, attempts + 1):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
            print(f"Downloading {label} from {url} (attempt {attempt}/{attempts}) ...")
            with urllib.request.urlopen(req, timeout=120) as resp:
                data = resp.read()
            actual_size = len(data)
            actual_sha = sha256_bytes(data)
            if actual_size != expected_size or actual_sha != expected_sha256:
                raise SystemExit(
                    f"{label} verification failed: expected size={expected_size} sha256={expected_sha256}, "
                    f"got size={actual_size} sha256={actual_sha}"
                )
            return data
        except SystemExit:
            raise
        except Exception as exc:
            last_err = exc
            if attempt < attempts:
                time.sleep(2 * attempt)
    raise SystemExit(f"Failed to download {label} after {attempts} attempts: {last_err}")


def atomic_write(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{path.name}.", dir=str(path.parent))
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(data)
        os.replace(tmp_name, path)
    except Exception:
        if os.path.exists(tmp_name):
            os.unlink(tmp_name)
        raise


def restore(target_dir: Path = TARGET) -> Path:
    SERVERS["restore_probe"](target_dir)
    SERVERS["restore_video"](target_dir)
    if all_verified(target_dir):
        print(f"scrcpy v{SCRCPY_VERSION} Windows assets already verified at {target_dir}")
        return target_dir

    target_dir.mkdir(parents=True, exist_ok=True)

    if not verify_file(target_dir / "scrcpy-server.jar", SERVER_SIZE, SERVER_SHA256):
        server_bytes = download(SERVER_URL, SERVER_SIZE, SERVER_SHA256, "scrcpy-server-v5.1")
        atomic_write(target_dir / "scrcpy-server.jar", server_bytes)

    if not verify_file(target_dir / "LICENSE", LICENSE_SIZE, LICENSE_SHA256):
        license_bytes = download(LICENSE_URL, LICENSE_SIZE, LICENSE_SHA256, "scrcpy v5.1 LICENSE")
        atomic_write(target_dir / "LICENSE", license_bytes)

    need_adb = any(
        not verify_file(target_dir / name, size, digest)
        for name, (_, size, digest) in ADB_ARCHIVE_FILES.items()
    )
    if need_adb:
        zip_bytes = download(WIN64_ZIP_URL, WIN64_ZIP_SIZE, WIN64_ZIP_SHA256, "scrcpy-win64-v5.1.zip")
        with zipfile.ZipFile(io.BytesIO(zip_bytes)) as archive:
            for name, (member_path, expected_size, expected_sha256) in ADB_ARCHIVE_FILES.items():
                try:
                    extracted = archive.read(member_path)
                except KeyError as exc:
                    raise SystemExit(f"Missing expected archive member: {member_path}") from exc
                actual_sha = sha256_bytes(extracted)
                if len(extracted) != expected_size or actual_sha != expected_sha256:
                    raise SystemExit(
                        f"Extracted {name} verification failed: expected size={expected_size} "
                        f"sha256={expected_sha256}, got size={len(extracted)} sha256={actual_sha}"
                    )
                atomic_write(target_dir / name, extracted)

    if not all_verified(target_dir):
        raise SystemExit(f"Post-restore verification failed in {target_dir}")

    print(f"Restored and verified scrcpy v{SCRCPY_VERSION} Windows assets -> {target_dir}")
    return target_dir


def main(argv: list[str]) -> int:
    target = Path(argv[1]) if len(argv) > 1 else TARGET
    restore(target)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
