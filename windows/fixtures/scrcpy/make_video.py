# SPDX-License-Identifier: MIT
"""Generate motion on a hosted test runner. No encoder or footage ships in the product."""
import hashlib
import io
import os
import pathlib
import re
import struct
import subprocess
import tempfile
import time
import urllib.request
import zipfile

URL = ("https://files.pythonhosted.org/packages/2c/c6/"
       "fa760e12a2483469e2bf5058c5faff664acf66cadb4df2ad6205b016a73d/"
       "imageio_ffmpeg-0.6.0-py3-none-win_amd64.whl")
SHA = "02fa47c83703c37df6bfe4896aab339013f62bf02c5ebf2dce6da56af04ffc0a"


def encode(exe, width, height):
    data = subprocess.check_output([
        str(exe), "-loglevel", "error", "-f", "lavfi", "-i",
        f"testsrc2=size={width}x{height}:rate=30", "-frames:v", "60",
        "-threads", "1", "-c:v", "libx264", "-preset", "ultrafast",
        "-tune", "zerolatency", "-profile:v", "baseline",
        "-x264-params", "keyint=30:aud=1:repeat-headers=1",
        "-pix_fmt", "yuv420p", "-f", "h264", "pipe:1",
    ], timeout=45)
    output = bytearray(struct.pack(">III", 1 << 31, width, height))
    headers = bytearray()
    frames = 0
    for nal in re.split(b"\\x00\\x00(?:\\x00)?\\x01", data):
        if not nal:
            continue
        kind = nal[0] & 31
        chunk = b"\0\0\0\1" + nal
        if kind in (7, 8):
            headers.extend(chunk)
        elif kind in (1, 5):
            if headers:
                output.extend(struct.pack(">QI", 1 << 62, len(headers)) + headers)
                headers.clear()
            pts = frames * 1_000_000 // 30
            flags = 1 << 61 if kind == 5 else 0
            output.extend(struct.pack(">QI", pts | flags, len(chunk)) + chunk)
            frames += 1
    assert frames == 60, frames
    return output


def main():
    assert os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
    root = pathlib.Path(os.environ["RUNNER_TEMP"])
    for attempt in range(3):
        try:
            with urllib.request.urlopen(URL, timeout=45) as response:
                wheel = response.read()
            break
        except OSError:
            if attempt == 2:
                raise
            time.sleep(3)
    if hashlib.sha256(wheel).hexdigest() != SHA:
        raise RuntimeError("Unexpected test-encoder digest")
    with tempfile.TemporaryDirectory(dir=root) as scratch:
        exe = pathlib.Path(scratch) / "ffmpeg.exe"
        with zipfile.ZipFile(io.BytesIO(wheel)) as archive:
            name, = [n for n in archive.namelist() if n.endswith(".exe")]
            exe.write_bytes(archive.read(name))
        portrait = encode(exe, 480, 968)
        landscape = encode(exe, 816, 544)
        (root / "rdpsync-remote-video.bin").write_bytes(portrait + portrait + landscape + portrait)


if __name__ == "__main__":
    main()
