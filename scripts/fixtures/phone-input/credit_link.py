#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Measure opening burst and steady video/control contention on one shaped TCP stream.
No ADB device, SSH credentials, recorded traffic or external network are involved.
The receiver accounts for earned credit like delayed_ack. This is a transport
benchmark, not a measurement of codec, display, SSH, or human interaction time.
"""
import asyncio
import json
import math
import struct
import sys
import time

PORT = 17777
CHUNK = bytes(8192)
HEADER = struct.Struct("!BI")
DURATION = 5.0


async def trial(kind, kib):
    window = kib * 1024
    # Unproven low-bandwidth links withhold all but a small working budget after OPEN.
    retain = window - 24 * 1024 if kind == "weak" else 0
    first, control, video = [], [], []
    connected = asyncio.get_running_loop().create_future()

    def accept(reader, writer):
        connected.set_result((reader, writer))

    async with await asyncio.start_server(accept, "127.0.0.1", PORT):
        inbound, requests = await asyncio.open_connection("127.0.0.1", PORT)
        commands, outbound = await connected
        t0 = time.monotonic()
        sent = {}

        async def device():
            available = window
            while True:
                while available >= len(CHUNK):
                    outbound.write(HEADER.pack(1, len(CHUNK)) + CHUNK)
                    available -= len(CHUNK)
                    await outbound.drain()
                code, value = HEADER.unpack(await commands.readexactly(HEADER.size))
                if code == 2:
                    available += value
                    assert available <= window
                else:
                    assert code == 3
                    outbound.write(HEADER.pack(3, value))
                    await outbound.drain()

        async def controls():
            for index in range(46):
                sent[index] = time.monotonic()
                requests.write(HEADER.pack(3, index))
                await requests.drain()
                await asyncio.sleep(.1)

        async def read():
            withheld = 0
            while time.monotonic() - t0 < DURATION:
                code, value = HEADER.unpack(await inbound.readexactly(HEADER.size))
                if code == 1:
                    assert value == len(CHUNK)
                    await inbound.readexactly(value)
                    video.append((time.monotonic() - t0, value))
                    held = min(value, retain - withheld)
                    withheld += held
                    if held < value:
                        requests.write(HEADER.pack(2, value - held))
                        await requests.drain()
                else:
                    assert code == 3
                    start = sent.pop(value)
                    ms = (time.monotonic() - start) * 1000
                    (first if start - t0 < 1.6 else control).append(ms)

        tasks = [asyncio.create_task(run()) for run in (device, controls)]
        try:
            await asyncio.wait_for(read(), 12)
            for task in tasks:
                if task.done():
                    task.result()
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            for writer in (requests, outbound):
                writer.close()
                await writer.wait_closed()
    assert first and len(control) >= 15 and len(video) >= 10
    bps = sum(size for when, size in video if 2 <= when < DURATION) * 8 / (DURATION - 2)
    return dict(link=kind, opening_kib=kib, first_control_ms=round(first[0], 1),
                startup_max_ms=round(max(first), 1), control_p95_ms=round(sorted(control)[math.ceil(.95 * len(control)) - 1], 1),
                steady_mbps=round(bps / 1_000_000, 3), controls=len(first) + len(control))


async def main(kind):
    results = {}
    for kib in (48, 64, 96, 128, 192, 256):
        results[kib] = await trial(kind, kib)
        print(json.dumps(results[kib]), flush=True)
    # Compare the same runner/network namespace, leaving room for scheduler jitter.
    if kind == "weak":
        assert results[48]["first_control_ms"] < results[256]["first_control_ms"] * .6, results
        assert results[48]["steady_mbps"] >= results[256]["steady_mbps"] * .8, results
    else:
        assert kind == "fast"
        assert results[192]["steady_mbps"] > results[96]["steady_mbps"] * 1.35, results


if __name__ == "__main__":
    asyncio.run(main(sys.argv[1]))
