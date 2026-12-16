#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Build the independent SDK-only timing probe without altering either scrcpy server."""
import hashlib
import io
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile


def build():
    sdk = Path(os.environ["ANDROID_HOME"])
    android = sdk / "platforms/android-35/android.jar"
    d8 = sdk / "build-tools/35.0.0/lib/d8.jar"
    with tempfile.TemporaryDirectory(prefix="rdpsync-probe-") as tmp:
        root = Path(tmp)
        subprocess.run(["javac", "-encoding", "UTF-8", "-source", "8", "-target", "8", "-g:none",
                        "-bootclasspath", android, "-d", root, Path(__file__).resolve().with_name("CodecProbe.java")],
                       check=True)
        subprocess.run(["java", "-cp", d8, "com.android.tools.r8.D8", "--release", "--min-api", "29",
                        "--lib", android, "--output", root, root / "com/rdpsync/probe/CodecProbe.class"],
                       cwd=root, check=True)
        out = io.BytesIO()
        with zipfile.ZipFile(out, "w") as jar:
            entry = zipfile.ZipInfo("classes.dex")
            entry.create_system = 3
            jar.writestr(entry, (root / "classes.dex").read_bytes())
        data = out.getvalue()
        print("RdpSync SDK codec probe", len(data), hashlib.sha256(data).hexdigest())
        return data


if __name__ == "__main__":
    Path(sys.argv[1]).write_bytes(build())
