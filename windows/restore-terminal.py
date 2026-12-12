#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-only
"""Restore only the three reviewed files, without invoking npm or a package install script."""
import base64
import hashlib
import io
import tarfile
import urllib.request
from pathlib import Path

URL = "https://registry.npmjs.org/@xterm/xterm/-/xterm-5.5.0.tgz"
SHA512 = "hqJHYaQb5OptNunnyAnkHyM8aCjZ1MEIDTQu1iIbbTD/xops91NB5yq1ZK/dC2JDbVWtF23zUtl9JE2NqwT87A=="
FILES = {
    "package/lib/xterm.js": ("xterm.js", "1f991ac3b4b283ebf96e60ae23a00a52765dd3a2e46fa6fdda9f1aab032f7495"),
    "package/css/xterm.css": ("xterm.css", "ba8e6985669488981ccf40c0cefe3aba80722cb6c92de7ad628b0bd717faf2b6"),
    "package/LICENSE": ("xterm.LICENSE", "b569f629d00f2626a8100df2a1798210535621e42164dfd426a6fe5aac7b0ccd"),
}


def restore():
    with urllib.request.urlopen(URL, timeout=45) as response:
        archive = response.read(2 * 1024 * 1024)
    if hashlib.sha512(archive).digest() != base64.b64decode(SHA512, validate=True):
        raise ValueError("Terminal archive integrity mismatch")
    verified = {}
    with tarfile.open(fileobj=io.BytesIO(archive), mode="r:gz") as tar:
        for path, (name, digest) in FILES.items():
            member = tar.getmember(path)
            if not member.isfile() or member.size > 512 * 1024:
                raise ValueError("Unexpected terminal resource")
            with tar.extractfile(member) as source:
                data = source.read()
            if hashlib.sha256(data).hexdigest() != digest:
                raise ValueError(f"Integrity mismatch for {name}")
            verified[name] = data
    root = Path(__file__).resolve().parent / "Ui" / "obj" / "terminal"
    root.mkdir(parents=True, exist_ok=True)
    for name, data in verified.items():
        (root / name).write_bytes(data)
    print("Verified xterm 5.5.0 scripts, stylesheet and license.")


if __name__ == "__main__":
    restore()
