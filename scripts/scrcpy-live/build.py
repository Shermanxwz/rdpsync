#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Build the RdpSync scrcpy 5.1 variant from hash-pinned upstream source. No Gradle plugins."""
import hashlib
import io
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import urllib.request
import zipfile

HERE = Path(__file__).resolve().parent
REV = "3d624f8bab1295f3e8afc104296024128f62189a"
SOURCE_SHA256 = "4ebcd4df1262130831c0dab0582ea61a7c63d3dd1e0ecbf19af52f8f5044b0ce"


def sources(work):
    url = f"https://codeload.github.com/Genymobile/scrcpy/zip/{REV}"
    for attempt in range(3):
        try:
            with urllib.request.urlopen(url, timeout=45) as res:
                data = res.read(20 * 1024 * 1024)
            break
        except OSError:
            if attempt == 2:
                raise
            time.sleep(2)
    if hashlib.sha256(data).hexdigest() != SOURCE_SHA256:
        raise ValueError("Unexpected scrcpy source archive")
    prefix = f"scrcpy-{REV}/server/src/main/"
    with zipfile.ZipFile(io.BytesIO(data)) as source:
        for entry in source.namelist():
            if not entry.startswith(prefix) or not entry.endswith((".java", ".aidl")):
                continue
            out = work / entry[len(prefix):]
            out.parent.mkdir(parents=True, exist_ok=True)
            out.write_bytes(source.read(entry))
    src = work / "java/com/genymobile/scrcpy"
    subprocess.run(["git", "apply", "--whitespace=nowarn", HERE / "live.patch"], cwd=src, check=True)
    (src / "wrappers/ImeGuard.java").write_bytes((HERE / "ImeGuard.java").read_bytes())
    (src / "BuildConfig.java").write_text(
        'package com.genymobile.scrcpy;\npublic final class BuildConfig {\n'
        '    public static final boolean DEBUG = false;\n'
        '    public static final String VERSION_NAME = "5.1";\n}\n', encoding="utf-8")


def compile_server(work):
    sdk = Path(os.environ["ANDROID_HOME"])
    platform = sdk / "platforms/android-35"
    tools = sdk / "build-tools/35.0.0"
    android = platform / "android.jar"
    aidl = tools / ("aidl.exe" if os.name == "nt" else "aidl")
    for file in ("android/content/IOnPrimaryClipChangedListener.aidl", "android/view/IDisplayWindowListener.aidl"):
        framework = ["-p", platform / "framework.aidl"] if "/view/" in file else []
        # aidl.exe requires the same native path separators in both the
        # source path and the include root when checking the package name.
        root = work / "aidl"
        subprocess.run([aidl, "-o" + str(work / "java"), "-I" + str(root), *framework, root / file],
                       cwd=root, check=True)
    # Use a relative, sorted argfile so Windows paths and command length do not affect the output.
    java = work / "java"
    sources_list = sorted(p.relative_to(java).as_posix() for p in java.rglob("*.java"))
    (java / "files.txt").write_text("\n".join(sources_list), encoding="utf-8")
    classes = work / "classes"
    classes.mkdir()
    subprocess.run(["javac", "-encoding", "UTF-8", "-source", "8", "-target", "8", "-g:source,lines",
                    "-bootclasspath", android, "-cp", tools / "core-lambda-stubs.jar", "-d", classes,
                    "@files.txt"], cwd=java, check=True)
    with zipfile.ZipFile(work / "classes.jar", "w") as archive:
        for item in sorted(classes.rglob("*.class")):
            archive.write(item, item.relative_to(classes).as_posix())
    subprocess.run(["java", "-cp", tools / "lib/d8.jar", "com.android.tools.r8.D8", "--release",
                    "--min-api", "21", "--lib", android, "--output", work, work / "classes.jar"], cwd=work, check=True)
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w") as jar:
        entry = zipfile.ZipInfo("classes.dex")
        entry.create_system = 3
        jar.writestr(entry, (work / "classes.dex").read_bytes())
    return out.getvalue()


def build():
    with tempfile.TemporaryDirectory(prefix="rdpsync-server-") as tmp:
        work = Path(tmp)
        sources(work)
        data = compile_server(work)
        print("scrcpy 5.1 RdpSync", len(data), hashlib.sha256(data).hexdigest())
        return data


if __name__ == "__main__":
    Path(sys.argv[1]).write_bytes(build())
