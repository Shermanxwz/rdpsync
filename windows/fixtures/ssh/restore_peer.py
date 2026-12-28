#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-only
"""Install only the loopback peer's six pinned runtime JARs on a fresh CI runner."""
from hashlib import sha256
from http.client import HTTPException
import os
from pathlib import Path
from urllib.request import urlopen

MIRRORS = (
    "https://repo.maven.apache.org/maven2/",
    "https://maven-central.storage-download.googleapis.com/maven2/",
)
# Keep SSHD aligned with the Android JVM test. Never fetch a digest with its JAR.
ARTIFACTS = {
    "org/apache/sshd/sshd-common/2.20.1/sshd-common-2.20.1.jar":
        "19212364751ca6b0227298fa72da06338eba1cc8d7c8e11b35115f7590dd2b59",
    "org/apache/sshd/sshd-core/2.20.1/sshd-core-2.20.1.jar":
        "267525ebf83dbb5a9c72f372c8ba03a1512b1d27129b0271c56f68c73814534f",
    "org/apache/sshd/sshd-sftp/2.20.1/sshd-sftp-2.20.1.jar":
        "79912130d3903adc0f35690d2654f138cd82b5242ae06b36417c4b9b383577f0",
    "org/slf4j/slf4j-api/1.7.36/slf4j-api-1.7.36.jar":
        "d3ef575e3e4979678dc01bf1dcce51021493b4d11fb7f1be8ad982877c16a1c0",
    "org/slf4j/jcl-over-slf4j/1.7.36/jcl-over-slf4j-1.7.36.jar":
        "ab57ca8fd223772c17365d121f59e94ecbf0ae59d08c03a3cb5b81071c019195",
    "org/bouncycastle/bcprov-jdk18on/1.87/bcprov-jdk18on-1.87.jar":
        "12d2d3dd82a9ec15e92ec7c7943ee64f6097c6dc12c07e984f1693b77565b9aa",
}


def load_jar(path, expected):
    for mirror in MIRRORS:
        try:
            with urlopen(mirror + path, timeout=20) as response:
                data = response.read(16 * 1024 * 1024)
        except (OSError, HTTPException):
            continue
        if sha256(data).hexdigest() != expected:
            raise ValueError(f"SSH fixture integrity failure for {Path(path).name}")
        return data
    raise RuntimeError(f"SSH fixture download failed for {Path(path).name}")


def install(destination):
    # Keep the wildcard classpath private and free of unrelated or stale files.
    jars = {Path(path).name: load_jar(path, digest) for path, digest in ARTIFACTS.items()}
    destination.mkdir(mode=0o700)
    for filename, data in jars.items():
        (destination / filename).write_bytes(data)
    print(f"Verified {len(jars)} SSH fixture dependencies.")


if __name__ == "__main__":
    install(Path(os.environ["RUNNER_TEMP"]) / "rdpsync-ssh-jars")
