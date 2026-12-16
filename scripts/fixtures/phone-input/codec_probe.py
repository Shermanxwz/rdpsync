#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Run the production probe on an emulator, validating actual encoded access units."""
import base64
from hosted_device import adb, await_system

await_system()

jar = "/data/local/tmp/rdpsync-codec-v1.jar"
adb("push", "codec.jar", jar)
try:
    command = f"CLASSPATH={jar} app_process / com.rdpsync.probe.CodecProbe 480 800"
    seen = set()
    for flag in (" fixture", ""):
        rows = adb("shell", command + flag, timeout=12)
        for line in rows.splitlines():
            if not line.startswith("RDC1 "):
                continue
            parts = line.split(" ")
            assert len(parts) == 16 and parts[1] in ("avc", "hevc") and parts[3:5] == ["480", "800"]
            assert 0 < int(parts[5]) <= int(parts[6])
            assert parts[2] == "1" or flag
            data = [base64.b64decode(x, validate=True) for x in parts[7:]]
            assert all(data) and sum(map(len, data)) <= 24 * 1024
            print("Sample", parts[1:7], "config and picture lengths", list(map(len, data)))
            seen.add(parts[1])
    assert "avc" in seen, "Missing real MediaCodec output"
except Exception:
    print(adb("logcat", "-d", "-t", "160", "-s", "MediaCodec:V", "CCodec:V", "ACodec:V",
              "CCodecBufferChannel:V", "Codec2Client:V", "AndroidRuntime:E", "*:S")[-5000:])
    raise
finally:
    adb("shell", "rm", "-f", jar)
