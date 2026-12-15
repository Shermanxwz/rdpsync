# SPDX-License-Identifier: MIT
"""Exercise the packaged WPF video and mouse paths on a disposable Windows runner."""
import ctypes
from ctypes import wintypes
import json
import os
import queue
from pathlib import Path
import socket
import struct
import subprocess
import sys
import threading
import time

WINDOW = "RdpSync - hosted mobile display"
CYCLES = 3
SHA = b"aea4e731b690f0b444819751217358e8793095c05283d640f010b5a22335cd45"


def gesture(drag, enter=False):
    # Confine OS input to the named foreground window on the disposable runner.
    user = ctypes.windll.user32
    user.FindWindowW.restype = wintypes.HWND
    user.GetForegroundWindow.restype = wintypes.HWND
    hwnd = user.FindWindowW(None, WINDOW)
    if not hwnd:
        raise RuntimeError("Missing fixture window")
    handle = wintypes.HWND(hwnd)
    user.SetForegroundWindow(handle)
    bounds = wintypes.RECT()
    assert user.GetClientRect(handle, ctypes.byref(bounds))
    origin = wintypes.POINT(0, 0)
    assert user.ClientToScreen(handle, ctypes.byref(origin))
    x = origin.x + bounds.right // 2
    y = origin.y + bounds.bottom * (7 if drag else 5) // 10
    assert user.SetCursorPos(x, y)
    time.sleep(.04)
    assert user.GetForegroundWindow() == hwnd
    if enter:
        # Start a right click on the phone and release in the WPF side margin.
        # Both Android back events must survive loss of the normal hit target.
        user.mouse_event(8, 0, 0, 0, 0)
        try:
            time.sleep(.04)
            assert user.GetForegroundWindow() == hwnd
            assert user.SetCursorPos(origin.x + 20, y)
            time.sleep(.04)
        finally:
            user.mouse_event(16, 0, 0, 0, 0)
        assert user.SetCursorPos(x, y)
        time.sleep(.04)
        assert user.GetForegroundWindow() == hwnd
        # Enqueue a physical Enter down/up while the remote display is held.
        user.keybd_event(0x0d, 0x1c, 0, 0)
        try:
            time.sleep(.04)
        finally:
            user.keybd_event(0x0d, 0x1c, 2, 0)
        assert user.GetForegroundWindow() == hwnd
    user.mouse_event(2, 0, 0, 0, 0)
    try:
        time.sleep(.035)
        if drag:
            for index in range(1, 21):
                assert user.GetForegroundWindow() == hwnd
                assert user.SetCursorPos(x, y - round(bounds.bottom * index / 50))
                time.sleep(.014)
    finally:
        user.mouse_event(4, 0, 0, 0, 0)
    time.sleep(.08)


def segments(data):
    # Each burst represents three pictures delivered in the same TCP read.
    offset = 0
    group = None
    while offset < len(data):
        flags, size = struct.unpack_from(">QI", data, offset)
        if flags >> 63:
            group = []
            yield group
            size = 0
        end = offset + 12 + size
        group.append((data[offset:end], flags >> 62 == 0))
        offset = end
    assert offset == len(data)


def stream_video(send, client, done, ready, held, released):
    # Materialize each Session before scheduling the next one.
    data = (Path(os.environ["RUNNER_TEMP"]) / "rdpsync-remote-video.bin").read_bytes()
    groups = list(segments(data))
    assert len(groups) == 4
    send(b"WRTE", client, b"CI Phone".ljust(64, b"\0") + b"h264")
    for index, frames in enumerate(groups * CYCLES):
        batch = bytearray()
        count = 0
        start = time.monotonic()
        for data, picture in frames:
            batch += data
            if not picture:
                continue
            count += 1
            if count % 3 == 0:
                send(b"WRTE", client, batch)
                batch.clear()
                if count == 3:
                    ready[index].set()
                if index % 4 == 1 and count == 12:
                    # Keep the same SSH transport open. Release this burst only once the
                    # WPF client has sent the entire drag, including a translated UP.
                    held[index // 4].set()
                    assert released[index // 4].wait(4), "Control blocked by missing video"
                # A congested 30 fps source drains at 20 fps for one segment.
                # The live WPF controller must react on the original control socket.
                delivery = 20 if index == 2 else 30
                time.sleep(max(0, start + count / delivery - time.monotonic()))
        assert count == 60 and not batch
    done.set()


def drive_mouse(ready, held):
    for index, event in enumerate(ready):
        assert event.wait(8), "Missing H.264 session"
        if index % 4 == 1:
            assert held[index // 4].wait(3)
        time.sleep(.78 if index == 0 else .48)
        gesture(True, enter=index % 4 == 1)
        gesture(False)


def read_exact(f, size):
    data = f.read(size)
    if len(data) != size:
        raise EOFError()
    return data


def run_peer(listener, report):
    peer, _ = listener.accept()
    with peer, peer.makefile("rb") as inp:
        peer.settimeout(25)
        peer.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        write = threading.Lock()
        done = threading.Event()
        receipts = queue.Queue()
        ready = [threading.Event() for _ in range(4 * CYCLES)]
        held = [threading.Event() for _ in range(CYCLES)]
        released = [threading.Event() for _ in range(CYCLES)]
        failures = []
        workers = []
        streams = {}
        video = control = None
        touch = bytearray()
        drags, taps, path, keys, back = [], [], [], [], []
        ime, switches, commits = [1], [], []
        requests = []
        policies = []
        tunes = []
        stat = bytearray()

        def send(code, client=0, buf=b""):
            n = int.from_bytes(code, "little")
            a, b = (client + 100, client)
            if code == b"CNXN":
                a, b = (0x01000001, 1 << 20)
            header = struct.pack("<6I", n, a, b, len(buf), sum(buf), n ^ 0xffffffff)
            with write:
                peer.sendall(header + buf)

        def worker(func, *args):
            def main():
                try:
                    func(*args)
                except Exception as exc:
                    failures.append(repr(exc))
            t = threading.Thread(target=main, daemon=True)
            t.start()
            workers.append(t)

        def delayed_receipts():
            while True:
                request = receipts.get()
                if request is None:
                    return
                due, client = request
                time.sleep(max(0, due - time.monotonic()))
                send(b"OKAY", client)

        worker(delayed_receipts)
        try:
            while True:
                code, client, _, size, _, _ = struct.unpack("<4s5I", read_exact(inp, 24))
                assert size <= 4 * 1024 * 1024
                data = read_exact(inp, size)
                if code == b"CNXN":
                    send(b"CNXN", buf=b"device::features=shell_v2\0")
                elif code == b"OPEN":
                    dest = data.rstrip(b"\0")
                    streams[client] = dest
                    send(b"OKAY", client)
                    if dest.startswith(b"shell:"):
                        if b"app_process" in dest:
                            continue
                        if dest.startswith(b"shell:rdpsync_hardware="):
                            assert dest.startswith(b"shell:rdpsync_hardware=1\n")
                            assert b"dumpsys input " in dest and b"KeyboardType:" in dest
                            assert ime[-1] == 1
                            ime.append(0)
                            send(b"WRTE", client, b"H")
                            continue
                        if b"key=show_ime_with_hard_keyboard" in dest:
                            requests.append(ime[-1])
                            send(b"WRTE", client, b"OK")
                            send(b"CLSE", client)
                            continue
                        response = SHA + b"\n" if b"sha256sum" in dest else (
                            b"fixture\n__SEP__\n0\n__SEP__\n8\n__SEP__\nc2.test.avc.encoder\n"
                            b"__SEP__\n1\n__SEP__\nPhysical size: 480x968\n__WM__\nPhysical density: 240\n")
                        send(b"WRTE", client, response)
                        send(b"CLSE", client)
                    elif dest.startswith(b"localabstract:scrcpy_"):
                        if video is None:
                            video = client
                            send(b"WRTE", client, b"\0")
                        else:
                            assert control is None
                            control = client
                            worker(stream_video, send, video, done, ready, held, released)
                            worker(drive_mouse, ready, held)
                    else:
                        assert dest == b"sync:"
                elif code == b"WRTE":
                    if client == control:
                        receipts.put((time.monotonic() + .085, client))
                    else:
                        send(b"OKAY", client)
                    if streams[client].startswith(b"shell:rdpsync_hardware="):
                        assert data in (b"stop\n", b"keep\n", b"verify\n")
                        if data == b"stop\n":
                            ime.append(1)
                            send(b"WRTE", client, b"D")
                            send(b"CLSE", client)
                        else:
                            send(b"WRTE", client, b"R")
                        continue
                    if streams[client] == b"sync:":
                        stat.extend(data)
                        if len(stat) >= 8 and len(stat) >= 8 + struct.unpack_from("<I", stat, 4)[0]:
                            cmd = stat[:4]
                            stat.clear()
                            if cmd == b"STAT":
                                send(b"WRTE", client, struct.pack("<4sIII", b"STAT", 0o100644, 225760, 1))
                    elif client == control:
                        touch.extend(data)
                        while touch:
                            if touch[0] in (0x71, 0x72):
                                policies.append(touch.pop(0))
                                continue
                            if touch[0] == 0x70:
                                if len(touch) < 8:
                                    break
                                rate, cap, fps = struct.unpack_from(">IHB", touch, 1)
                                assert 100_000 <= rate <= 50_000_000
                                assert (cap, fps) == (0, 0) or (256 <= cap <= 4096 and 5 <= fps <= 120)
                                tunes.append((rate, cap, fps))
                                del touch[:8]
                                continue
                            if touch[0] in (12, 14):
                                size = 3
                                if touch[0] == 12:
                                    if len(touch) < 8 or len(touch) < 10 + touch[7]:
                                        break
                                    size = 10 + touch[7] + struct.unpack_from(">H", touch, 8 + touch[7])[0]
                                if len(touch) < size:
                                    break
                                assert struct.unpack_from(">H", touch, 1)[0] == 1
                                if touch[0] == 12:
                                    assert touch[10 + touch[7]:size].startswith(bytes.fromhex("05 01 09 06"))
                                switches.append(touch[0])
                                del touch[:size]
                                continue
                            if touch[0] in (1, 9):
                                start = 5 if touch[0] == 1 else 14
                                if len(touch) < start:
                                    break
                                end = start + struct.unpack_from(">I", touch, start - 4)[0]
                                if len(touch) < end:
                                    break
                                commits.append((touch[0], touch[start:end].decode()))
                                del touch[:end]
                                continue
                            if touch[0] == 4:
                                if len(touch) < 2:
                                    break
                                back.append(touch[1])
                                del touch[:2]
                                continue
                            if touch[0] == 0:
                                if len(touch) < 14:
                                    break
                                _, action, keycode, repeat, meta = struct.unpack_from(">BBiii", touch)
                                del touch[:14]
                                cycle = len(keys) // 2
                                assert held[cycle].is_set() and not released[cycle].is_set()
                                assert (keycode, repeat, meta) == (66, 0, 0)
                                keys.append(action)
                                continue
                            assert touch[0] == 2
                            if len(touch) < 32:
                                break
                            kind, action, _, x, y, w, h, pressure, _, _ = struct.unpack_from(">BBqiiHHHii", touch)
                            del touch[:32]
                            assert kind == 2 and (w, h) in ((480, 968), (816, 544))
                            assert abs(x / w - .5) < .04 and 0 <= y < h, (x, y, w, h)
                            if action == 0:
                                assert not path and pressure > 0
                            elif action == 2:
                                assert path
                            else:
                                assert action == 1 and path and not pressure
                                if len(path) > 2:
                                    assert path[0] - y / h > .25
                                    drags.append([w, h, len(path) + 1])
                                    if len(drags) % 4 == 2:
                                        cycle = len(drags) // 4
                                        assert held[cycle].is_set()
                                        assert back == [0, 1] * (cycle + 1), "Lost Back release outside image"
                                        assert keys == [0, 1] * (cycle + 1), "Lost Enter down/up while video was held"
                                        released[cycle].set()
                                else:
                                    taps.append([w, h])
                                path.clear()
                                continue
                            path.append(y / h)
                elif code == b"CLSE" and client == control:
                    break
        except (EOFError, ConnectionResetError):
            pass
        receipts.put(None)
        for t in workers:
            t.join(2)
        result = dict(drags=drags, taps=taps, live_tunes=tunes, complete=done.is_set(), errors=failures,
                      keyboard_policy=policies, keyboard_switches=switches, remote_requests=requests, ime_values=ime, text_types=[kind for kind, _ in commits],
                      control_during_pause=sum(x.is_set() for x in released), enter_actions=keys, back_actions=back)
        print("WPF control capture", result, flush=True)
        report.write_text(json.dumps(result))
        assert done.is_set() and all(x.is_set() for x in released) and not failures and not path and not touch
        assert any(cap == fps == 0 for rate, cap, fps in tunes), "No live bitrate response under video pressure"
        assert requests == [1], "Expected one explicit remote request after restoration"
        assert policies == [0x71, 0x72, 0x71], "Unexpected keyboard policy"
        assert switches == [12, 14, 12] and ime == [1, 0, 1, 0, 1], "Keyboard lease not restored"
        assert commits == [(9, "拼音🙂"), (1, "A4!")], "Unexpected text commits"
        assert keys == back == [0, 1] * CYCLES
        assert len(drags) == len(taps) == 4 * CYCLES
        assert [d[:2] for d in drags] == taps == [[480, 968], [480, 968], [816, 544], [480, 968]] * CYCLES


def main():
    assert os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
    assert os.environ.get("GITHUB_ACTIONS") == "true" and os.environ.get("RUNNER_OS") == "Windows"
    ctypes.windll.user32.SetProcessDPIAware()
    app, folder, report = sys.argv[1:]
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        listener.settimeout(220)
        env = dict(os.environ, RDPSYNC_TEST_PHONE_PORT=str(listener.getsockname()[1]))
        command = ["pwsh", "-NoProfile", "-File", "windows/fixtures/rdp/Run-DesktopFixture.ps1",
                   "-App", app, "-DataDir", folder, "-ReportDir", report]
        failures = []

        def serve():
            try:
                run_peer(listener, Path(report) / "phone-input.json")
            except Exception as exc:
                failures.append(exc)

        t = threading.Thread(target=serve, daemon=True)
        t.start()
        rc = subprocess.run(command, env=env, timeout=300).returncode
        t.join(4)
        if failures:
            raise failures[0]
        assert rc == 0 and not t.is_alive(), (rc, t.is_alive())


if __name__ == "__main__":
    main()
