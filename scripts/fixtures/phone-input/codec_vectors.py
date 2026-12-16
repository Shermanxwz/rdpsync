#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Regenerate the two small synthetic decoder fixtures on a GitHub-hosted Linux runner.
The hardware bit and timestamps are fake parser input, never performance evidence.
Output is test-only. Do not include it in client packages.
"""
from base64 import b64encode
from pathlib import Path
import re
import subprocess

def encode(codec):
    hevc = codec == "hevc"
    args = (["-c:v", "libx265", "-x265-params", "aud=1:bframes=0:log-level=error:pools=1:info=0"] if hevc else
            ["-c:v", "libx264", "-x264-params", "aud=1:bframes=0"])
    stream = subprocess.check_output([
        "ffmpeg", "-loglevel", "error", "-f", "lavfi", "-i", "color=green:size=480x800:rate=60",
        "-frames:v", "8", "-vf", "drawbox=x=10:y=40:w=80:h=120:color=black:t=fill",
        *args, "-tune", "zerolatency", "-preset", "ultrafast", "-f", "hevc" if hevc else "h264", "-"])
    header = b""
    frames = []
    for data in re.split(b"\0\0\0?\1", stream):
        if not data:
            continue
        tag = (data[0] >> 1) & 63 if hevc else data[0] & 31
        prefix = b"\0\0\0\1"
        if tag in ((32, 33, 34) if hevc else (7, 8)):
            header += prefix + data
        elif tag == (35 if hevc else 9):
            frames.append(b"")
        elif tag not in ((39, 40) if hevc else (6,)):
            frames[-1] += prefix + data
    assert header and len(frames) == 8 and all(frames)
    return f"RDC1 {codec} 1 480 800 2000 3000 " + " ".join(b64encode(blob).decode("ascii") for blob in [header] + frames)

Path("codec-vectors.txt").write_text("".join(encode(tag) + "\n" for tag in ("avc", "hevc")), encoding="ascii")
