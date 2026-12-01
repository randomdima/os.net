#!/usr/bin/env python3
"""Boots the normal os.net image and drives its shells over serial (OS-Plan.md section 7, system tests).

    system-test.py <image.iso> [--uefi] [--smp=N] [--timeout=SECONDS] [--log=FILE] [--disk=FILE] [--keep-disk-writes]
                   [--only=COMMAND,...] [--bench [--profile]] [--isolation-bench] [--gpu] [--venus[=HOSTMEM]] [--commands=CMD;CMD...]
                   [--pcap=FILE] [--capture=DIR]

Boot reaches the system host's shell. Each step sends a command at a prompt and checks the reply; the steps
crash the host's shell until the host gives up, drive the nucleus's recovery shell, start the host again from
there, and power off through the host. --only runs just the steps whose command starts with one of the given
prefixes (for iterating on one step). The run passes only if every check holds and `poweroff` makes QEMU exit
through isa-debug-exit with the success status.

--keep-disk-writes lets the guest change the disk image (by default its writes are discarded): a later run then starts
with what this one left, such as the host's JIT code cache. --pcap records the guest's network traffic. --bench measures instead (`dotnet build -t:NetBench`, with the echo server running): boot time to the host's shell, `net bench`
against the echo server, and HTTP latency and throughput of 4-apps/web/Web through the port forward; with --profile, the nucleus's
sampling profiler covers 4-apps/web/Web's warmed-up load instead (`dotnet build -t:NetBench -p:Profile=1`; common/tools/profile-report.py reads the log). --isolation-bench
measures isolated apps (OS-Plan.md P9): start times of the same app trusted and isolated, and the per-call cost of a
copying proxy against a forwarding one; the nucleus log has each universe's memory as it is unloaded. --gpu boots with
virtio-vga instead of the standard VGA and checks the virtio-gpu driver (GPU-Plan.md V1): the console and a test image
on its scanout through QEMU's screendump, the cursor, a mode change requested through QEMU's VNC server as a resized
client window would, and present timings (`dotnet build -t:GpuTest`). --venus boots with virtio-gpu-gl (blob resources, Venus,
a host-visible region of HOSTMEM, default 1G; egl-headless) and checks the 3D plumbing (GPU-Plan.md V2): capsets, a
Venus round trip, a blob written and read back through its mapping, submission timings, the Vulkan samples against the
CPU, the demos with their first frames checked, the Vulkan timings (GPU-Plan.md V3), a swapchain's frames on the screen
(V4), and that a restarted host finds no context or blob left (`dotnet build -t:VenusTest`; needs KVM and a host GPU). It also
runs the GPU harness (V5, 4-apps/graphics/tests/harness/gpu_harness.py): each scene at the harness's screen size, compared with its reference
image as the app read it back off screen and from its swapchain (the apps write them to the data disk, so the run keeps
the disk's writes) and as the scanout shows it; and the run's measurements, written to build/gpu-harness/measured.json
with the host's load before each, judged against 4-apps/graphics/tests/harness/gpu-baseline.json. It exits 77 (skipped) when the device offers
no Venus capset.
"""
import atexit
import collections
import datetime
import glob
import http.client
import json
import os
import re
import select
import socket
import struct
import subprocess
import statistics
import sys
import tempfile
import threading
import time
import types
import urllib.error
import urllib.request
from pathlib import Path

ROOT = str(next(p for p in Path(__file__).resolve().parents if (p / "global.json").exists()))
sys.path.insert(0, os.path.dirname(os.path.join(ROOT, "4-apps/graphics/tests/harness/gpu_harness.py")))
sys.dont_write_bytecode = True                      # no __pycache__ beside the harness
import gpu_harness  # noqa: E402  (-I keeps its folder off the path)

PROMPT = b"os.net> "

RECOVERY_PROMPT = b"recovery> "

HTTPD_GUEST_PORT = 8080


def http_get(host_port, path):
    started = time.monotonic()
    try:
        with urllib.request.urlopen(f"http://127.0.0.1:{host_port}{path}", timeout=120) as response:
            return response.read().decode()
    except urllib.error.HTTPError as e:
        raise OSError(f"{e} after {time.monotonic() - started:.1f} s, body {e.read()[:500]!r}") from e


def query_httpd(machine):
    """Host to guest through QEMU's port forward: two pages, then /quit ends the app. Returns failures."""
    host_port = machine.host_port
    failures = []
    for path in ["/", "/status"]:
        try:
            body = http_get(host_port, path)
        except OSError as e:
            failures.append(f"GET {path}: {e}")
            continue
        print(f"system-test: GET {path} -> {body.strip()!r}")
        if f"Hello from os.net httpd: {path}" not in body:
            failures.append(f"GET {path}: unexpected body {body!r}")
    try:
        http_get(host_port, "/quit")
    except OSError as e:
        failures.append(f"GET /quit: {e}")
    return failures


def query_web(machine):
    """ASP.NET Core (4-apps/web/Web) through the port forward: the root page, JSON, then /quit stops the host."""
    host_port = machine.host_port
    failures = []
    for path, expected in [("/", "Hello from ASP.NET Core on os.net (request 1"), ("/json", '"os":"os.net"')]:
        try:
            body = http_get(host_port, path)
        except OSError as e:
            failures.append(f"GET {path}: {e}")
            continue
        print(f"system-test: GET {path} -> {body.strip()!r}")
        if expected not in body:
            failures.append(f"GET {path}: unexpected body {body!r}")
    try:
        body = http_get(host_port, "/quit")
        if body != "stopping":
            failures.append(f"GET /quit: unexpected body {body!r}")
    except OSError as e:
        failures.append(f"GET /quit: {e}")
    return failures


def web_bench(machine, sequential=200, connections=8, seconds=10, quit=True):
    """Latency of requests one at a time on a kept-alive connection, then throughput of several at once; then /quit ends the app
    unless not to. Returns failures."""
    host_port = machine.host_port

    def connect():
        return http.client.HTTPConnection("127.0.0.1", host_port, timeout=120)

    def get(connection, path="/"):
        connection.request("GET", path)
        response = connection.getresponse()
        body = response.read()
        if response.status != 200:
            raise OSError(f"GET {path}: status {response.status}")
        return body

    try:
        connection = connect()
        started = time.monotonic()
        get(connection)
        first = time.monotonic() - started
        for _ in range(20):                 # tier-up and warm caches before timing
            get(connection)
        times = []
        for _ in range(sequential):
            started = time.monotonic()
            get(connection)
            times.append((time.monotonic() - started) * 1000)
        connection.close()
        times.sort()
        print(f"system-test: bench: http first request {first * 1000:.0f} ms; sequential median {statistics.median(times):.2f} ms,"
              f" p90 {times[len(times) * 9 // 10]:.2f} ms over {sequential}")

        counts = [0] * connections
        errors = []
        stop_at = time.monotonic() + seconds

        def worker(index):
            try:
                c = connect()
                while time.monotonic() < stop_at:
                    get(c, "/json")
                    counts[index] += 1
                c.close()
            except OSError as e:
                errors.append(str(e))

        threads = [threading.Thread(target=worker, args=(i,)) for i in range(connections)]
        started = time.monotonic()
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        elapsed = time.monotonic() - started
        print(f"system-test: bench: http {sum(counts) / elapsed:.0f} requests/s over {connections} connections for {elapsed:.1f} s")
        if errors:
            return [f"concurrent GET: {errors[0]}"]
        if quit:
            http_get(host_port, "/quit")
    except OSError as e:
        return [f"web bench: {e}"]
    return []


HTTP_LOAD = os.path.join(ROOT, "build/bin/HttpLoad/Release/net11.0/http-load.dll")


def http_load(machine, connections, seconds, rate=None, warmup=1, path="/json"):
    """3-system/io/network/tools/HttpLoad against 4-apps/web/Web: its result line, parsed (requests_s, p50, p90, p99, p999, max in ms, client_cpu %)."""
    command = ["dotnet", HTTP_LOAD, f"--port={machine.host_port}", f"--path={path}", f"--connections={connections}",
               f"--seconds={seconds}", f"--warmup={warmup}"] + ([f"--rate={rate}"] if rate else [])
    result = subprocess.run(command, capture_output=True, text=True, timeout=seconds + warmup + 120)
    line = next((l for l in result.stdout.splitlines() if l.startswith("http-load: GET")), None)
    if result.returncode != 0 or line is None:
        raise OSError(f"http-load: {(result.stdout + result.stderr).strip()[-300:]}")
    def number(pattern):
        return float(re.search(pattern, line).group(1))
    return {"line": line, "requests_s": number(r": ([\d.]+) requests/s"), "p50": number(r"p50 ([\d.]+) ms"), "p90": number(r"p90 ([\d.]+) ms"),
            "p99": number(r"p99 ([\d.]+) ms"), "p999": number(r"p99\.9 ([\d.]+) ms"), "max": number(r"max ([\d.]+) ms"),
            "requests": number(r"(\d+) requests,"), "client_cpu": number(r"client CPU ([\d.]+)%")}


def guest_cpu(machine):
    """The nucleus's counters through the host shell's `cpu`: (busy ms on all CPUs, switches, wake IPIs, timer interrupts), zeros without it."""
    output, _ = machine.shell("cpu")
    line = next((l for l in (output or "").splitlines() if "cpu: " in l and " busy " in l), None)
    if line is None:
        return 0.0, 0.0, 0.0, 0.0                   # an image without the command: no guest figures
    counts = {}
    for part in line.split("cpu: ", 1)[1].split(",")[3:]:
        name, value = part.strip().rsplit(" ", 1)
        counts[name] = float(value)
    busy = float(line.split(" busy ", 1)[1].split(" ms", 1)[0])
    return busy, counts["switches"], counts["wake IPIs"], counts["timer interrupts"]


def qemu_cpu_seconds(machine):
    """User and system time of the QEMU process (every vCPU and I/O thread) on the host."""
    with open(f"/proc/{machine.qemu_pid}/stat") as f:
        fields = f.read().rsplit(")", 1)[1].split()
    return (int(fields[11]) + int(fields[12])) / os.sysconf("SC_CLK_TCK")


def web_load_bench(machine):
    """
    4-apps/web/Web (started in the background) under 3-system/io/network/tools/HttpLoad (Runtime-Perf-Plan.md R35): the first request after it
    listens, latency one request at a time, then eight connections in a closed loop and a fixed 5,000 requests/s, each
    with the guest's busy CPU time and QEMU's host CPU time per request. Returns failures.
    """
    if machine.read_until(b"web: listening on port", start=machine.transcript.rfind(b"started web")) is None:
        return ["web did not start listening"]
    try:
        started = time.monotonic()
        http_get(machine.host_port, "/")
        print(f"system-test: bench: http first request {(time.monotonic() - started) * 1000:.0f} ms")
        http_load(machine, connections=8, seconds=5, warmup=0)                          # tier-up and warm caches
        busy_before, _, _, timer_before = guest_cpu(machine)
        host_before = qemu_cpu_seconds(machine)
        time.sleep(5)
        host_after = qemu_cpu_seconds(machine)
        busy_after, _, _, timer_after = guest_cpu(machine)
        print(f"system-test: bench: idle (web listening) 5 s: guest busy {(busy_after - busy_before) / 5:.1f} ms/s, "
              f"QEMU host CPU {(host_after - host_before) * 1000 / 5:.1f} ms/s, {(timer_after - timer_before) / 5:.0f} timer interrupts/s")
        one = http_load(machine, connections=1, seconds=5)
        print(f"system-test: bench: http sequential p50 {one['p50']:.3f} ms, p90 {one['p90']:.3f} ms, p99 {one['p99']:.3f} ms, "
              f"{one['requests_s']:.0f} requests/s")
        for name, connections, rate in (("closed loop, 8 connections", 8, None), ("5000 requests/s, 8 connections", 8, 5000)):
            busy_before, switches_before, ipis_before, _ = guest_cpu(machine)
            host_before = qemu_cpu_seconds(machine)
            r = http_load(machine, connections=connections, seconds=10, rate=rate)
            host_after = qemu_cpu_seconds(machine)
            busy_after, switches_after, ipis_after, _ = guest_cpu(machine)
            # The two `cpu` commands and the warm-up second around the measured window add a little guest CPU time.
            requests = max(r["requests"], 1)
            print(f"system-test: bench: http {name}: {r['requests_s']:.0f} requests/s, p50 {r['p50']:.3f} ms, p90 {r['p90']:.3f} ms, "
                  f"p99 {r['p99']:.3f} ms, p99.9 {r['p999']:.3f} ms, max {r['max']:.3f} ms; guest busy "
                  f"{(busy_after - busy_before) * 1000 / requests:.1f} us/request, QEMU host CPU {(host_after - host_before) * 1e6 / requests:.1f} us/request, "
                  f"{(switches_after - switches_before) / requests:.2f} switches and {(ipis_after - ipis_before) / requests:.2f} wake IPIs per request; "
                  f"client CPU {r['client_cpu']:.0f}%")
    except (OSError, ValueError, AttributeError, subprocess.TimeoutExpired) as e:
        return [f"web load bench: {e}"]
    return []


def web_profile_load(machine):
    """The profiled window's load: 3-system/io/network/tools/HttpLoad's closed loop when built, else the Python client. Returns failures."""
    if not os.path.exists(HTTP_LOAD):
        return web_bench(machine, quit=False)
    try:
        rate = int(os.environ.get("OSNET_PROFILE_RATE", "0")) or None       # e.g. 5000: an offered load instead of a closed loop
        r = http_load(machine, connections=8, seconds=10, warmup=0, rate=rate)
        print(f"system-test: bench: http {f'{rate} requests/s' if rate else 'closed loop'}, 8 connections (profiled): {r['requests_s']:.0f} requests/s, "
              f"p50 {r['p50']:.3f} ms, p99 {r['p99']:.3f} ms")
    except (OSError, ValueError, AttributeError, subprocess.TimeoutExpired) as e:
        return [f"web profile load: {e}"]
    return []


def web_warm(machine, seconds=5):
    """Waits for 4-apps/web/Web (started in the background) to answer, then loads it until its code has tiered up. Returns failures."""
    give_up_at = time.monotonic() + 300
    while True:
        try:
            http_get(machine.host_port, "/")
            break
        except OSError as e:
            if time.monotonic() > give_up_at:
                return [f"web did not answer: {e}"]
            time.sleep(0.5)
    stop_at = time.monotonic() + seconds
    try:
        while time.monotonic() < stop_at:
            http_get(machine.host_port, "/json")
    except OSError as e:
        return [f"web warm-up: {e}"]
    return []


def web_quit(machine):
    try:
        http_get(machine.host_port, "/quit")
    except OSError as e:
        return [f"GET /quit: {e}"]
    time.sleep(2)                       # the app ends and is unloaded before the next step reads the GC's statistics
    return []


CONSOLE_FOREGROUND = (0xD0, 0xD0, 0xD0)       # OsNet.Drivers.Display.TextScreen's colours
CONSOLE_BACKGROUND = (0x10, 0x14, 0x18)
COLOUR_BARS = [(255, 255, 255), (255, 255, 0), (0, 255, 255), (0, 255, 0), (255, 0, 255), (255, 0, 0), (0, 0, 255), (0, 0, 0)]


def screendump(machine):
    """The guest's screen through QEMU's monitor: (width, height, RGB bytes)."""
    path = os.path.join(machine.work, "screen.ppm")
    if os.path.exists(path):
        os.remove(path)
    reply = machine.monitor(f"screendump {path}")
    if not os.path.exists(path):
        raise OSError(f"no screen dump: {reply.strip().splitlines()[-2:]!r}")
    with open(path, "rb") as f:
        data = f.read()
    try:
        return gpu_harness.read_ppm(path)
    except ValueError as e:
        raise OSError(f"screendump: {e}") from e


def check_console(width, height):
    """The screen has the console's size and colours: mostly background, with text in the foreground colour."""
    def check(machine):
        try:
            w, h, pixels = screendump(machine)
        except OSError as e:
            return [f"screendump: {e}"]
        stride = 3 * 7                              # every 7th pixel
        sampled = len(pixels) // stride
        foreground = sum(1 for i in range(0, len(pixels), stride) if tuple(pixels[i:i + 3]) == CONSOLE_FOREGROUND)
        background = sum(1 for i in range(0, len(pixels), stride) if tuple(pixels[i:i + 3]) == CONSOLE_BACKGROUND)
        print(f"system-test: screen {w}x{h}: {background * 100 // sampled}% background, {foreground * 1000 // sampled / 10}% text")
        failures = []
        if (w, h) != (width, height):
            failures.append(f"screen is {w}x{h}, expected {width}x{height}")
        if background < sampled // 2 or foreground == 0:
            failures.append("the screen does not look like the console")
        return failures
    return check


def check_pattern(machine):
    """The colour bars `gpu pattern` shows, sampled in the middle of each bar."""
    try:
        w, h, pixels = screendump(machine)
    except OSError as e:
        return [f"screendump: {e}"]
    failures = []
    for i, expected in enumerate(COLOUR_BARS):
        x = (2 * i + 1) * w // (2 * len(COLOUR_BARS))
        offset = 3 * ((h // 2) * w + x)
        if tuple(pixels[offset:offset + 3]) != expected:
            failures.append(f"bar {i} at x={x}: {tuple(pixels[offset:offset + 3])}, expected {expected}")
    print(f"system-test: colour bars on the {w}x{h} screen: {'ok' if not failures else 'wrong'}")
    return failures


VNC_ALPHA_CURSOR = -314


def vnc_framebuffer(machine, cursor=None):
    """
    The screen as QEMU's VNC server has it: (width, height, RGB bytes). With egl-headless, QEMU reads a GL scanout (a
    texture, or a dma-buf it imported: a blob scanned out in place) back into the console's surface on every flush, so
    this sees what a display would, where screendump cannot ("no surface").

    The guest's cursor is not in it: QEMU sends the cursor's image apart, to clients that ask for it, and never its
    position. With `cursor` (a dict) the client asks (the alpha-cursor pseudo-encoding), and the dict gets the image
    QEMU last sent: hot_x, hot_y, width, height, and its pixels as 0xAARRGGBB ints.
    """
    with socket.socket(socket.AF_UNIX) as vnc:
        vnc.settimeout(10)
        vnc.connect(machine.vnc_path)

        def receive(count):
            data = bytearray()
            while len(data) < count:
                chunk = vnc.recv(min(count - len(data), 1 << 20))
                if not chunk:
                    raise OSError("the VNC server closed the connection")
                data += chunk
            return bytes(data)

        receive(12)
        vnc.sendall(b"RFB 003.008\n")
        types = receive(receive(1)[0])
        if 1 not in types:
            raise OSError(f"no 'None' security type in {list(types)}")
        vnc.sendall(b"\x01")
        if struct.unpack(">I", receive(4))[0] != 0:
            raise OSError("security handshake failed")
        vnc.sendall(b"\x01")                                    # ClientInit: shared
        width, height = struct.unpack(">HH", receive(4))
        receive(16)
        receive(struct.unpack(">I", receive(4))[0])             # name
        # 32-bit little-endian pixels, red in bits 16-23, green 8-15, blue 0-7; raw encoding only.
        vnc.sendall(struct.pack(">BxxxBBBBHHHBBBxxx", 0, 32, 24, 0, 1, 255, 255, 255, 16, 8, 0))
        if cursor is None:
            vnc.sendall(struct.pack(">BxHi", 2, 1, 0))
        else:
            vnc.sendall(struct.pack(">BxHii", 2, 2, 0, VNC_ALPHA_CURSOR))
        vnc.sendall(struct.pack(">BBHHHH", 3, 0, 0, 0, width, height))
        pixels = bytearray(width * height * 3)
        covered = 0
        while covered < width * height:
            kind = receive(1)[0]
            if kind != 0:
                raise OSError(f"VNC: unexpected message {kind}")
            receive(1)
            for _ in range(struct.unpack(">H", receive(2))[0]):
                x, y, w, h, encoding = struct.unpack(">HHHHi", receive(12))
                if encoding == VNC_ALPHA_CURSOR and cursor is not None:
                    if struct.unpack(">i", receive(4))[0] != 0:
                        raise OSError("VNC: the cursor's pixels are not raw")
                    cursor.update(hot_x=x, hot_y=y, width=w, height=h, pixels=struct.unpack(f"<{w * h}I", receive(w * h * 4)))
                    continue
                if encoding != 0:
                    raise OSError(f"VNC: unexpected encoding {encoding}")
                data = receive(w * h * 4)
                for row in range(h):
                    for column in range(w):
                        b, g, r = data[(row * w + column) * 4:(row * w + column) * 4 + 3]
                        at = ((y + row) * width + x + column) * 3
                        pixels[at:at + 3] = bytes((r, g, b))
                covered += w * h
        return width, height, bytes(pixels)


def check_cursor_vnc(machine):
    """The arrow the host shows at the pointer, as QEMU's VNC server got it: 64x64, its hot spot at the tip."""
    cursor = {}
    try:
        vnc_framebuffer(machine, cursor)
    except OSError as e:
        return [f"VNC: {e}"]
    if not cursor:
        return ["VNC: no cursor image"]
    pixel = lambda x, y: cursor["pixels"][y * cursor["width"] + x]
    found = (cursor["hot_x"], cursor["hot_y"], cursor["width"], cursor["height"], pixel(0, 0), pixel(1, 2), pixel(40, 40))
    expected = (0, 0, 64, 64, 0xFF000000, 0xFFFFFFFF, 0)
    print(f"system-test: cursor on VNC: hot spot {found[0]},{found[1]}, {found[2]}x{found[3]}: {'ok' if found == expected else 'wrong'}")
    return [] if found == expected else [f"VNC cursor (hot x, hot y, width, height, tip, inside, outside) {found}, expected {expected}"]


def click_at(x, y, width=1280, height=800):
    """An action: the tablet to screen pixel (x, y) (QEMU's absolute axes span 0-32767) and a left click there."""
    def click(machine):
        try:
            machine.input_events([{"type": "abs", "data": {"axis": "x", "value": round(x * 32767 / (width - 1))}},
                                  {"type": "abs", "data": {"axis": "y", "value": round(y * 32767 / (height - 1))}}])
            machine.input_events([{"type": "btn", "data": {"down": True, "button": "left"}}])
            machine.input_events([{"type": "btn", "data": {"down": False, "button": "left"}}])
        except (OSError, RuntimeError, ValueError) as e:
            return [f"QMP input: {e}"]
        return []
    return click


def check_states_vnc(machine):
    """
    An action on htmlview showing 08-states.html at 1280x800 (Interaction-Plan.md U3.1): through VNC, the card's padding
    turns its hover colour when the tablet moves onto it, and the button its :active colour while the left button is
    held over it; then a click is released there.
    """
    def pixel(x, y):
        width, _, pixels = vnc_framebuffer(machine)
        return tuple(pixels[(y * width + x) * 3:(y * width + x) * 3 + 3])

    def move(x, y, events=()):
        machine.input_events([{"type": "abs", "data": {"axis": "x", "value": round(x * 32767 / 1279)}},
                              {"type": "abs", "data": {"axis": "y", "value": round(y * 32767 / 799)}}, *events])
        time.sleep(0.5)                                         # a frame is drawn on change, at the display's rate

    def button(down):
        return {"type": "btn", "data": {"down": down, "button": "left"}}

    failures = []
    try:
        time.sleep(0.5)
        checks = [("card at rest", (250, 25), (0xFF, 0xFF, 0xFF))]
        found = [pixel(250, 25)]
        move(20, 20)
        checks.append(("card hovered", (250, 25), (0xEE, 0xF4, 0xFB)))
        found.append(pixel(250, 25))
        move(40, 62)
        checks.append(("button hovered", (35, 62), (0x25, 0x5A, 0x88)))
        found.append(pixel(35, 62))
        move(40, 62, [button(True)])
        checks.append(("button held", (35, 62), (0x1B, 0x42, 0x66)))
        found.append(pixel(35, 62))
        move(40, 62, [button(False)])
    except (OSError, RuntimeError, ValueError) as e:
        return [f"states: {e}"]
    for (what, at, expected), got in zip(checks, found):
        print(f"system-test: {what} at {at}: {got}, expected {expected}")
        if max(abs(a - b) for a, b in zip(got, expected)) > 2:
            failures.append(f"{what}: pixel {at} is {got}, not {expected}")
    return failures


def navigate_by_keys_and_click(machine):
    """
    An action on htmlview showing 08-states.html (Interaction-Plan.md U3.2): Tab focuses its link and Enter follows it,
    Alt+Left comes back, and a click on the link with the tablet follows it again; each load is awaited in the output.
    """
    def key(name, down):
        return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": name}}}

    def press(*names):
        machine.input_events([key(n, True) for n in names])
        machine.input_events([key(n, False) for n in reversed(names)])

    start = machine.transcript.rfind(b"first frame presented")

    def loaded(page, count):
        marker = f"htmlview: loaded /disk/pages/{page}".encode()
        deadline = time.monotonic() + 20
        while machine.transcript.count(marker, start) < count:
            if time.monotonic() > deadline or machine.read_until(b"\n", start=len(machine.transcript)) is None:
                raise RuntimeError(f"no {marker.decode()!r} ({count})")

    try:
        press("tab")
        press("ret")
        loaded("01-boxes.html", 1)
        press("alt", "left")
        loaded("08-states.html", 1)
        machine.input_events([{"type": "abs", "data": {"axis": "x", "value": round(60 * 32767 / 1279)}},
                              {"type": "abs", "data": {"axis": "y", "value": round(188 * 32767 / 799)}}])
        machine.input_events([{"type": "btn", "data": {"down": True, "button": "left"}}])
        machine.input_events([{"type": "btn", "data": {"down": False, "button": "left"}}])
        loaded("01-boxes.html", 2)
    except (OSError, RuntimeError, ValueError) as e:
        return [f"navigation: {e}"]
    return []


def check_scroll_vnc(machine):
    """
    An action on htmlview showing 09-scroll.html at 1280x800 (Interaction-Plan.md U3.3), read back through VNC: a wheel
    notch over the list moves it 60 px (a pixel that was on the third row is on the fourth), and End with the pointer
    off the list scrolls the page to its green end.
    """
    def pixel(x, y):
        width, _, pixels = vnc_framebuffer(machine)
        return tuple(pixels[(y * width + x) * 3:(y * width + x) * 3 + 3])

    def events(*items):
        machine.input_events(list(items))
        time.sleep(0.5)

    def move(x, y):
        return [{"type": "abs", "data": {"axis": "x", "value": round(x * 32767 / 1279)}},
                {"type": "abs", "data": {"axis": "y", "value": round(y * 32767 / 799)}}]

    def key(name, down):
        return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": name}}}

    try:
        time.sleep(0.5)
        # The list's content starts at y 57; row k (33 px with its border) is odd-coloured for even k. y 125 is 2 px into
        # the third row, and 60 px further down is the fourth.
        checks = [("third row", (200, 125), (0xEE, 0xF4, 0xFB)), ("page middle", (600, 750), (0xF4, 0xF5, 0xF7))]
        found = [pixel(200, 125), pixel(600, 750)]
        events(*move(200, 125))
        events({"type": "btn", "data": {"down": True, "button": "wheel-down"}}, {"type": "btn", "data": {"down": False, "button": "wheel-down"}})
        checks.append(("fourth row after a notch", (200, 125), (0xFF, 0xFF, 0xFF)))
        found.append(pixel(200, 125))
        events(*move(900, 600))
        events(key("end", True), key("end", False))
        checks.append(("the end after End", (600, 750), (0x16, 0xA3, 0x4A)))
        found.append(pixel(600, 750))
    except (OSError, RuntimeError, ValueError) as e:
        return [f"scroll: {e}"]
    failures = []
    for (what, at, expected), got in zip(checks, found):
        print(f"system-test: {what} at {at}: {got}, expected {expected}")
        if max(abs(a - b) for a, b in zip(got, expected)) > 2:
            failures.append(f"{what}: pixel {at} is {got}, not {expected}")
    return failures


def check_forms_vnc(machine):
    """
    An action on htmlview showing 10-forms.html at 1280x800 (Interaction-Plan.md U3.4): a click on the checkbox fills it
    (its :checked style, read back through VNC), and a click on the "Large" label checks its radio button.
    """
    def pixel(x, y):
        width, _, pixels = vnc_framebuffer(machine)
        return tuple(pixels[(y * width + x) * 3:(y * width + x) * 3 + 3])

    def click(x, y):
        machine.input_events([{"type": "abs", "data": {"axis": "x", "value": round(x * 32767 / 1279)}},
                              {"type": "abs", "data": {"axis": "y", "value": round(y * 32767 / 799)}}])
        machine.input_events([{"type": "btn", "data": {"down": True, "button": "left"}}])
        machine.input_events([{"type": "btn", "data": {"down": False, "button": "left"}}])
        time.sleep(0.5)

    try:
        time.sleep(0.5)
        before = pixel(24, 174)
        click(24, 174)
        after = pixel(24, 174)
        click(120, 202)
    except (OSError, RuntimeError, ValueError) as e:
        return [f"forms: {e}"]
    print(f"system-test: checkbox at (24, 174): {before}, then {after}")
    failures = []
    if before != (0xFF, 0xFF, 0xFF) or max(abs(a - b) for a, b in zip(after, (0x2E, 0x6D, 0xA4))) > 2:
        failures.append(f"checkbox: {before} then {after}, expected white then (46, 109, 164)")
    return failures


def type_into_field(machine):
    """
    An action on htmlview showing 10-forms.html (Interaction-Plan.md U3.5): a click at the end of the Name field, " Jr"
    typed on the virtio keyboard, and Tab, which commits the edit (htmlview prints the change).
    """
    def key(name, down):
        return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": name}}}

    try:
        time.sleep(0.5)
        machine.input_events([{"type": "abs", "data": {"axis": "x", "value": round(285 * 32767 / 1279)}},
                              {"type": "abs", "data": {"axis": "y", "value": round(29 * 32767 / 799)}}])
        machine.input_events([{"type": "btn", "data": {"down": True, "button": "left"}}])
        machine.input_events([{"type": "btn", "data": {"down": False, "button": "left"}}])
        for names in (["spc"], ["shift", "j"], ["r"], ["tab"]):
            machine.input_events([key(n, True) for n in names])
            machine.input_events([key(n, False) for n in reversed(names)])
        time.sleep(0.5)
    except (OSError, RuntimeError, ValueError) as e:
        return [f"typing: {e}"]
    return []


def drive_settings(machine, app="settings"):
    """
    An action on the settings sample (Components-Plan.md U4.1, or its Razor twin of U4.4), by keyboard only: Tab and Space switch the dark theme on,
    three Tabs and Space make the text larger, Tab into the name (its text selected) and "Ann" typed over it, Tab and
    Enter save. Then the page's background is the dark theme's, read back through VNC.
    """
    def key(name, down):
        return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": name}}}

    def press(*names):
        machine.input_events([key(n, True) for n in names])
        machine.input_events([key(n, False) for n in reversed(names)])

    try:
        time.sleep(0.5)
        for names in (["tab"], ["spc"], ["tab"], ["tab"], ["tab"], ["spc"], ["tab"], ["shift", "a"], ["n"], ["n"], ["tab"], ["ret"]):
            press(*names)
        time.sleep(0.5)
        width, _, pixels = vnc_framebuffer(machine)
    except (OSError, RuntimeError, ValueError) as e:
        return [f"{app}: {e}"]
    background = tuple(pixels[(5 * width + 5) * 3:(5 * width + 5) * 3 + 3])
    print(f"system-test: {app} background at (5, 5): {background}")
    return [] if background == (0x11, 0x18, 0x27) else [f"{app}: the background is {background}, not the dark theme's (17, 24, 39)"]


def drive_tasks(machine):
    """
    An action on the tasklist sample (Components-Plan.md U4.2), by keyboard: a task typed into the new-task field and added
    with Enter, "bu" typed into the filter (the list is made anew as it is typed), and the first shown task's × pressed.
    Then, for input-to-presented latency (U4.5), the filter is reached again and a "y" typed and deleted ten times, each
    key 120 ms after the last, so every one gets a frame of its own.
    """
    def key(name, down):
        return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": name}}}

    try:
        time.sleep(0.5)
        for name in ["tab", "b", "u", "y", "spc", "m", "i", "l", "k", "ret", "tab", "tab", "b", "u", "tab", "ret"]:
            machine.input_events([key(name, True)])
            machine.input_events([key(name, False)])
        time.sleep(0.3)
        for name in ["tab", "tab", "tab"] + ["y", "backspace"] * 10:
            machine.input_events([key(name, True)])
            machine.input_events([key(name, False)])
            time.sleep(0.12)
        time.sleep(0.5)
    except (OSError, RuntimeError, ValueError) as e:
        return [f"tasks: {e}"]
    return []


def drive_uidemo(machine):
    """
    A walk through Blazor Native's apps/UiDemo by keyboard: Tab to the tab strip, the arrows through all six tabs and Home back, 4 to the
    widgets; there the first switch toggled with Space, a toast shown with Enter (and read through VNC in the bottom right
    corner), the dialog opened with Enter and closed with Escape.
    """
    def key(name, down):
        return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": name}}}

    def press(*names):
        for name in names:
            machine.input_events([key(name, True)])
            machine.input_events([key(name, False)])
            time.sleep(0.15)

    try:
        time.sleep(0.5)
        press("tab", "right", "right", "right", "right", "right", "home", "4")
        time.sleep(0.3)
        press("tab", "tab", "tab", "tab", "spc")                    # past the three accordion headers to the first switch
        press("tab", "tab", "tab", "tab", "tab", "tab", "ret")      # the other switches, the two sliders, then Show a toast
        time.sleep(0.6)
        width, _, pixels = vnc_framebuffer(machine)
        press("tab", "ret")
        time.sleep(0.4)
        press("esc")
        time.sleep(0.4)
    except (OSError, RuntimeError, ValueError) as e:
        return [f"uidemo: {e}"]
    failures = []
    for name, (x, y), expected in (("header", (5, 5), (0x11, 0x18, 0x27)), ("toast", (1280 - 30, 800 - 24), (0x11, 0x18, 0x27))):
        got = tuple(pixels[(y * width + x) * 3:(y * width + x) * 3 + 3])
        print(f"system-test: uidemo {name} at ({x}, {y}): {got}")
        if got != expected:
            failures.append(f"uidemo: the {name} at ({x}, {y}) is {got}, not {expected}")
    return failures


def drive_desktop(machine):
    """
    An action on the system UI (System-UI-Plan.md U5.2), by keyboard: Tab into the filter, "hello" and Enter start hello
    (which ends by itself); the filter emptied, "greets" and Enter start greetserver; Tab past its launch button to its
    Stop, and Enter stops it. The terminal (U5.4) runs "run hello" and shows hello's output. Settings (U5.5): the light
    theme, the keyboard layouts de and us. Then (U5.3) "triangle 3" takes the screen from the desktop and gives it back when it ends,
    read through VNC; Ctrl+Alt+Backspace takes it from the desktop, and the console is shown.
    """
    def key(name, down):
        return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": name}}}

    def press(*names):
        for name in names:
            machine.input_events([key(name, True)])
            machine.input_events([key(name, False)])

    try:
        time.sleep(0.5)
        press("tab", "h", "e", "l", "l", "o", "ret")
        time.sleep(2)
        press(*["backspace"] * 5, "g", "r", "e", "e", "t", "s", "ret")
        time.sleep(2)
        press("tab", "tab", "tab", "ret")                  # past the command field (tabindex 2) and the launch button
        time.sleep(2)
        # U5.4: the terminal (tabindex 2) runs a command and an app, whose output it shows.
        press("tab", "tab", "r", "u", "n", "spc", "h", "e", "l", "l", "o", "ret")
        time.sleep(2)
        for _ in range(5):                                  # bursts of about 30 lines, for the frame timings
            press("h", "e", "l", "p", "ret")
            time.sleep(0.5)
        # U5.5: from the command field, past greetserver's launch button to the light theme (Space), then the keyboard
        # layouts de and us (Enter each); then status ticks alone for a while.
        press("tab", "tab", "spc", "tab", "ret", "tab", "ret")
        time.sleep(5)
        # U5.3: the screen handed to a Vulkan sample, which ends by itself and gives it back; then Ctrl+Alt+Backspace
        # takes it from the desktop, and the console is shown. Tab wraps from the last control to the filter.
        press("tab", "tab", "t", "r", "i", "a", "n", "g", "l", "e", "spc", "3", "ret")
        time.sleep(7)
        width, _, pixels = vnc_framebuffer(machine)
        header = tuple(pixels[(5 * width + 5) * 3:(5 * width + 5) * 3 + 3])
        print(f"system-test: desktop header at (5, 5) after the sample: {header}")
        machine.input_events([key("ctrl", True), key("alt", True), key("backspace", True)])
        machine.input_events([key("backspace", False), key("alt", False), key("ctrl", False)])
        time.sleep(2)
        failures = [] if header == (0xE2, 0xE8, 0xF0) else [f"desktop: (5, 5) is {header} after the sample, not the light theme's header (226, 232, 240)"]
        return failures + check_console_vnc(1280, 800)(machine)
    except (OSError, RuntimeError, ValueError) as e:
        return [f"desktop: {e}"]


def check_console_vnc(width, height):
    """As check_console, through VNC: the console is shown again on a GL scanout."""
    def check(machine):
        try:
            w, h, pixels = vnc_framebuffer(machine)
        except OSError as e:
            return [f"VNC: {e}"]
        stride = 3 * 7
        sampled = len(pixels) // stride
        foreground = sum(1 for i in range(0, len(pixels), stride) if tuple(pixels[i:i + 3]) == CONSOLE_FOREGROUND)
        background = sum(1 for i in range(0, len(pixels), stride) if tuple(pixels[i:i + 3]) == CONSOLE_BACKGROUND)
        print(f"system-test: screen {w}x{h} through VNC: {background * 100 // sampled}% background, {foreground * 1000 // sampled / 10}% text")
        failures = []
        if (w, h) != (width, height):
            failures.append(f"screen is {w}x{h}, expected {width}x{height}")
        if background < sampled // 2 or foreground == 0:
            failures.append("the screen does not look like the console")
        return failures
    return check


# 4-apps/graphics/raster/Triangle's background, and the colour at the screen's centre: the triangle turns about it, so its corners'
# weights there, and the colour, stay (red 3/7, green and blue 2/7 each).
TRIANGLE_BACKGROUND = (0x0D, 0x0D, 0x1A)
TRIANGLE_CENTRE = (109, 73, 73)


def check_triangle_on_screen(machine):
    """The turning triangle as the display shows it (a swapchain image scanned out in place): background in the corners, its mix in the centre."""
    time.sleep(1)                                               # past the first frames
    try:
        w, h, pixels = vnc_framebuffer(machine)
    except OSError as e:
        return [f"VNC: {e}"]

    def at(x, y):
        return tuple(pixels[3 * (y * w + x):3 * (y * w + x) + 3])

    failures = []
    for corner in [(0, 0), (w - 1, 0), (0, h - 1), (w - 1, h - 1)]:
        if any(abs(a - b) > 2 for a, b in zip(at(*corner), TRIANGLE_BACKGROUND)):
            failures.append(f"corner {corner} is {at(*corner)}, not the background {TRIANGLE_BACKGROUND}")
    centre = at(w // 2, h // 2)
    if any(abs(a - b) > 12 for a, b in zip(centre, TRIANGLE_CENTRE)):
        failures.append(f"the centre is {centre}, not the triangle's mix {TRIANGLE_CENTRE}")
    print(f"system-test: the screen through VNC, {w}x{h}: centre {centre}, corner {at(0, 0)}: {'the triangle' if not failures else 'wrong'}")
    return failures


def vnc_resize(width, height):
    """
    Asks for a new screen size through QEMU's VNC server (RFB 3.8, no authentication): a client that supports the
    ExtendedDesktopSize pseudo-encoding sends SetDesktopSize, which QEMU passes to the display as a resized window would.
    """
    def resize(machine):
        try:
            with socket.socket(socket.AF_UNIX) as vnc:
                vnc.settimeout(10)
                vnc.connect(machine.vnc_path)

                def receive(count):
                    data = b""
                    while len(data) < count:
                        chunk = vnc.recv(count - len(data))
                        if not chunk:
                            raise OSError("the VNC server closed the connection")
                        data += chunk
                    return data

                receive(12)
                vnc.sendall(b"RFB 003.008\n")
                types = receive(receive(1)[0])
                if 1 not in types:
                    return [f"VNC: no 'None' security type in {list(types)}"]
                vnc.sendall(b"\x01")
                if struct.unpack(">I", receive(4))[0] != 0:
                    return ["VNC: security handshake failed"]
                vnc.sendall(b"\x01")                                    # ClientInit: shared
                receive(4 + 16)                                         # size, pixel format
                receive(struct.unpack(">I", receive(4))[0])             # name
                vnc.sendall(struct.pack(">BxHii", 2, 2, 0, -308))       # SetEncodings: raw, ExtendedDesktopSize
                vnc.sendall(struct.pack(">BxHHBxIHHHHI", 251, width, height, 1, 0, 0, 0, width, height, 0))
                time.sleep(1)                                           # let QEMU read it before the connection closes
        except OSError as e:
            return [f"VNC: {e}"]
        print(f"system-test: asked for {width}x{height} through VNC")
        return []
    return resize


def wait_for(marker, since):
    """Before a step: `marker` in the console after `since` (a background app's readiness)."""
    def wait(machine):
        start = machine.transcript.rfind(since)
        return [] if machine.read_until(marker, start=max(start, 0)) is not None else [f"no {marker.decode()!r}"]
    return wait


def expect_lines(since, until, lines):
    """After a step: a background app's output from `since` to `until` holds each of `lines`."""
    def check(machine):
        start = max(machine.transcript.rfind(since), 0)
        if machine.read_until(until, start=start) is None:
            return [f"no {until.decode()!r}"]
        output = machine.transcript[start:].decode("utf-8", "replace")
        return [f"no {line!r}" for line in lines if line not in output]
    return check


def inject_virtio_input(machine):
    """Before a step: the tablet to (16384, 8192), the mouse by (5, -3), a click, the wheel down, a, then Shift+a."""
    def key(name, down):
        return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": name}}}
    def button(name, down):
        return {"type": "btn", "data": {"down": down, "button": name}}
    # Each device reports on a thread of its own, so events of two devices have no order: the next waits for the last.
    def arrived(line):
        start = max(machine.transcript.rfind(b"started inputecho"), 0)
        if machine.read_until(line, start=start) is None:
            raise RuntimeError(f"no {line.decode()!r}")
    try:
        machine.input_events([{"type": "abs", "data": {"axis": "x", "value": 16384}}, {"type": "abs", "data": {"axis": "y", "value": 8192}}])
        arrived(b"inputecho: PointerMove 640,200")
        machine.input_events([{"type": "rel", "data": {"axis": "x", "value": 5}}, {"type": "rel", "data": {"axis": "y", "value": -3}}])
        arrived(b"inputecho: PointerMove 645,197")
        machine.input_events([button("left", True)])
        machine.input_events([button("left", False)])
        machine.input_events([button("wheel-down", True), button("wheel-down", False)])
        for events in ([key("a", True)], [key("a", False)], [key("shift", True)], [key("a", True)], [key("a", False)], [key("shift", False)]):
            machine.input_events(events)
    except (OSError, RuntimeError, ValueError) as e:
        return [f"QMP input: {e}"]
    return []


def inject_input_probe(machine):
    """
    Before a step: a key, relative and absolute motion, a button and the wheel, through QMP. The key is Shift: without a
    virtio keyboard it reaches the PS/2 one, and a printing key would land in the line the step types over serial.
    """
    try:
        machine.input_events([{"type": "key", "data": {"down": True, "key": {"type": "qcode", "data": "shift"}}},
                              {"type": "key", "data": {"down": False, "key": {"type": "qcode", "data": "shift"}}}])
        machine.input_events([{"type": "rel", "data": {"axis": "x", "value": 5}}, {"type": "rel", "data": {"axis": "y", "value": -3}}])
        machine.input_events([{"type": "abs", "data": {"axis": "x", "value": 16384}}, {"type": "abs", "data": {"axis": "y", "value": 8192}},
                              {"type": "btn", "data": {"down": True, "button": "left"}}, {"type": "btn", "data": {"down": False, "button": "left"}},
                              {"type": "btn", "data": {"down": True, "button": "wheel-down"}}, {"type": "btn", "data": {"down": False, "button": "wheel-down"}}])
    except (OSError, RuntimeError, ValueError) as e:
        return [f"QMP input: {e}"]
    return []


def ensure_mode(width, height):
    """Before a step: the screen at `width`x`height`, asked for through VNC (as a resized window would) if it is not."""
    def ensure(machine):
        output, failures = machine.shell("gpu")
        if failures or output is None:
            return failures or ["no prompt after `gpu`"]
        if f"display 0 asks for {width}x{height}" in output:
            return []
        output, failures = machine.shell("gpu wait-mode 20", b"gpu: waiting for a mode change", vnc_resize(width, height))
        if not failures and (output is None or f"gpu: mode {width}x{height} after" not in output):
            failures = [f"the screen did not change to {width}x{height}"]
        return failures
    return ensure


def measure_host_load(machine):
    """Before a measuring step, with the guest idle at the prompt: how busy the host's GPU and CPUs are without it."""
    machine.load = machine.host_load.measure()
    print(f"system-test: host load before the step: GPU {machine.load['gpu_busy_percent']}% busy, CPUs {machine.load['cpu_percent']}%")
    return []


def capture_scanout(scene):
    """While a scene is on the screen: the scanout as QEMU's display shows it, kept for comparing after the step."""
    def capture(machine):
        time.sleep(1)                                           # past the first frames; every frame is the same still
        try:
            width, height, pixels = vnc_framebuffer(machine)
        except OSError as e:
            return [f"VNC: {e}"]
        with open(os.path.join(machine.captures, f"{scene}.scanout.ppm"), "wb") as f:
            f.write(f"P6\n{width} {height}\n255\n".encode() + pixels)
        return []
    return capture


def compare_scene(scene, kinds):
    """
    After a scene's step: its captures compared with its reference. "scanout" was captured through VNC; the others are
    frames the app read back and wrote to the data disk (/disk/harness), copied out of the disk image with mtools.
    """
    def compare(machine):
        failures = []
        for kind in kinds:
            capture = f"{scene}.{kind}"
            path = os.path.join(machine.captures, capture + ".ppm")
            if kind != "scanout":
                if os.path.exists(path):
                    os.remove(path)
                copy = subprocess.run(["mcopy", "-n", "-o", "-i", machine.disk, f"::/harness/{capture}.ppm", path], capture_output=True, text=True)
                if copy.returncode != 0:
                    failures.append(f"{capture}: not copied from the disk: {copy.stderr.strip()}")
                    continue
            failures += gpu_harness.check_capture(capture, scene, path, machine.captures)
        return failures
    return compare


# (command, substrings that must appear ("!text": must not) in its output, prompt that follows, (output marker, host
# action), host hook before the command, host hook after its prompt). The action runs once the marker is printed; each
# returns a list of failures.
Step = collections.namedtuple("Step", "command expected prompt action before after", defaults=[PROMPT, None, None, None])


def harness_steps():
    """
    The GPU harness's scenes (GPU-Plan.md V5): each shown still on a screen of the references' size, its swapchain image
    read back and its scanout captured, then rendered off screen; all three compared with the scene's reference.
    """
    size = f"{gpu_harness.WIDTH}x{gpu_harness.HEIGHT}"
    steps = []
    for name, scene in gpu_harness.SCENES.items():
        arguments = gpu_harness.scene_arguments(name)
        # The samples draw every frame and report what steady frames allocate; the viewer draws one frame and then idles.
        steady = [] if scene.page else [" 0 B allocated over the "]
        steps.append(Step(f"run {scene.app} 3 {arguments} --dump /disk/harness/{name}.swapchain.ppm",
                          [f"{size} on", "on the screen", "frame written to", *steady, f"{scene.app} exited with 0"],
                          action=(b"on the screen", capture_scanout(name)), before=ensure_mode(gpu_harness.WIDTH, gpu_harness.HEIGHT),
                          after=compare_scene(name, ["swapchain", "scanout"])))
        steps.append(Step(f"run {scene.app} 1 --offscreen {arguments} --size {size} --dump /disk/harness/{name}.offscreen.ppm",
                          ["off screen", "frame written to", f"{scene.app} exited with 0"], after=compare_scene(name, ["offscreen"])))
    return steps


# Input-Plan.md I0: the virtio keyboard, mouse and tablet every system test's machine has (common/tools/qemu.sh attaches the same).
INPUT_DEVICES = ["virtio-keyboard-pci,disable-legacy=on", "virtio-mouse-pci,disable-legacy=on", "virtio-tablet-pci,disable-legacy=on"]

# virtio-gpu's default mode is 1280x800 (QEMU's xres/yres); SeaBIOS gives Limine's framebuffer (VGA) 1024x768.
GPU_STEPS = [
    ("devices", ["1af4:1050 class 03.00.00  virtio-gpu gpu0"]),
    ("gpu", ["display 0 asks for 1280x800", "edid: preferred 1280x800", "scanout 0: 1280x800", "mode changes, 0 errors", "errors 0,"]),
    ("echo screen", ["screen"], PROMPT, (b"\nscreen", check_console(1280, 800))),
    ("gpu pattern 3", ["gpu: pattern on screen 1280x800", "gpu: pattern done"], PROMPT, (b"gpu: pattern on screen", check_pattern)),
    ("echo screen", ["screen"], PROMPT, (b"\nscreen", check_console(1280, 800))),
    ("gpu cursor", ["gpu: cursor defined and moved 20 times; all consumed, 0 dropped"]),
    ("gpu cursor hide", ["gpu: cursor hidden"]),
    # Input-Plan.md I1, I2: the input port delivers to the app that holds the screen: a key and a click posted from the
    # shell (I1), then the virtio tablet, mouse and keyboard through QMP (I2; the tablet's middle is the screen's, 1280x800).
    ("start inputecho 30 --count 16", ["started inputecho"]),
    Step("input send key 0x04 a", ["input: key 04 sent"], before=wait_for(b"inputecho: listening with the screen", since=b"started inputecho")),
    ("input send click 10 20", ["input: click at 10,20 sent"]),
    Step("input", ["events delivered", "cursor: arrow at 645,197, 1 images and 1 moves sent"], before=inject_virtio_input,
         after=expect_lines(since=b"started inputecho", until=b"inputecho: 16 events, 0 dropped", lines=[
             "inputecho: KeyDown code 04 key Character text a", "inputecho: KeyUp code 04", "inputecho: PointerMove 10,20",
             "inputecho: ButtonDown Left at 10,20", "inputecho: ButtonUp Left at 10,20",
             "inputecho: PointerMove 640,200", "inputecho: PointerMove 645,197", "inputecho: ButtonDown Left at 645,197",
             "inputecho: ButtonUp Left at 645,197", "inputecho: Wheel 0,1 at 645,197", "inputecho: KeyDown code 04 key Character text a modifiers None",
             "inputecho: KeyUp code 04 key Character modifiers None", "inputecho: KeyDown code e1 key Shift modifiers Shift",
             "inputecho: KeyDown code 04 key Character text A modifiers Shift", "inputecho: KeyUp code e1 key Shift modifiers None"])),
    # Input-Plan.md I5: the cursor follows the pointer (its position is the host's word: VNC never sends it), its image as
    # the display got it.
    ("echo cursor", ["cursor"], PROMPT, (b"\ncursor", check_cursor_vnc)),
    # Input-Plan.md I4: the German layout through the virtio keyboard into the console (Y and Z swapped, Shift+2 a quote);
    # Caps Lock on the keyboard's LED (a status report the device takes), and off again.
    ("input layout de", ["input: layout de"]),
    ("keys:echo yz{shift-2}", ['\nzy"\n']),
    ("keys:echo a{caps_lock}", ["\na\n"]),
    ("input", ["layout de, locks CapsLock", "keyboard: QEMU Virtio Keyboard", "1 LED reports"]),
    ("keys:{caps_lock}echo b", ["\nb\n"]),
    ("input layout us", ["input: layout us"]),
    ("input", ["layout us, locks None", "2 LED reports"]),
    # The present path allocates nothing (GPU-Plan.md section 4.5a).
    ("gpu bench", ["gpu: bench: full-screen present", "over 100; 0 B allocated", "gpu: bench: one text row present", "over 200; 0 B allocated",
                   "gpu: bench: draw and present", "over 50; 0 B allocated"]),
    ("gpu wait-mode 20", ["gpu: mode 1152x720 after"], PROMPT, (b"gpu: waiting for a mode change", vnc_resize(1152, 720))),
    ("gpu", ["display 0 asks for 1152x720", "edid: preferred 1152x720", "scanout 0: 1152x720", "1 mode changes, 0 errors", "errors 0,"]),
    ("echo screen", ["screen"], PROMPT, (b"\nscreen", check_console(1152, 720))),
    ("gpu", ["errors 0,"]),
    # Stopping the host resets the device, which hands the screen back to the VGA side and the nucleus's console.
    ("recovery", ["recovery shell"], RECOVERY_PROMPT),
    ("echo screen", ["screen"], RECOVERY_PROMPT, (b"\nscreen", check_console(1024, 768))),
    ("init", ["starting OsNet.Host", "Shell ready", "os.net shell."]),
    ("gpu", ["scanout 0: 1152x720", "0 mode changes, 0 errors"]),
    ("echo screen", ["screen"], PROMPT, (b"\nscreen", check_console(1152, 720))),
]

# No VGA with virtio-gpu-gl: boot and the recovery shell are on serial only. The console's scanout is a GL texture, which
# QEMU's screendump cannot read ("no surface"); its presents and errors are checked through `gpu` instead.
VENUS_STEPS = [
    ("devices", ["1af4:1050 class 03.80.00  virtio-gpu gpu0"]),
    ("gpu", ["display 0 asks for 1280x800", "scanout 0: 1280x800", "errors 0,", "3D: context-init yes, blobs yes, capsets", "venus",
             "host-visible: {hostmem} MiB ({hostmem} MiB free) in BAR", "64-bit, prefetchable", "contexts 0, blobs 0"]),
    ("gpu caps", ["capset 4 venus: version", "venus: wire format", "blob id 0 yes"]),
    ("gpu venus", ["vkEnumerateInstanceVersion 1.", "(from the blob); reply blob", "(WriteBack)"]),
    ("gpu blob", ["(4096 KiB, WriteBack) written at 0x0, read back at 0x1000: all bytes match"]),
    # Submitting allocates nothing (GPU-Plan.md section 4.5a).
    Step("gpu bench3d", ["gpu: bench: submit and fence, blocking: median", "over 500; 0 B allocated", "gpu: bench: submit and fence, awaitable polled",
                         "over 400; 0 B allocated", "gpu: bench: submit and fence, awaited: median", "gpu: bench: venus command and reply: median",
                         "over 300; 0 B allocated", "gpu: bench: blob map and unmap: median", "over 200; 0 B allocated"], before=measure_host_load),
    ("gpu", ["errors 0,", "contexts 0, blobs 0", "({hostmem} MiB free)"]),
    # Vulkan through an unmodified binding (GPU-Plan.md V3): the samples against the CPU and the Vulkan baselines, which
    # allocate nothing per iteration; the GPU's Mandelbrot zoom on a swapchain (since V5) with its first frame checked
    # against the CPU, and the 3D text with its first frame's "O" found.
    ("run vkcompute all", ["vkcompute: add 1048576 floats: matches the CPU", "vkcompute: reduce 1048576 uints", ": matches",
                           "every pixel matches the CPU", "vkcompute: all samples match the CPU", "vkcompute exited with 0"]),
    Step("run vkcompute bench 1000", ["vkcompute bench: vkQueueSubmit call (empty command buffer): median", "vkcompute bench: vkQueueSubmit + fence (empty command buffer): median",
                                      "vkcompute bench: record + submit + fence (one dispatch): median",
                                      "vkcompute bench: copy 64 MiB device-local to device-local:", "vkcompute bench: copy 16 MiB device-local to host-visible:",
                                      " 0 B allocated over ", "vkcompute exited with 0"], before=measure_host_load),
    # What a small buffer with memory of its own costs, and 4096 host-visible ones held at once, each a blob (Tech-Debt.md S39).
    Step("run vkcompute memory 200", ["vkcompute memory: host-visible 4 KiB buffer: create+allocate+bind+map median",
                                      "vkcompute memory: device-local 4 KiB buffer: create+allocate+bind median",
                                      "buffers 1025-4096 held at once:", "vkcompute memory: 4096 freed in", "vkcompute exited with 0",
                                      "!held at once failed"], before=measure_host_load),
    ("run mandelbrot 3 --check", ["on the screen", "the first frame matches the CPU", " 0 B allocated over the ", "vulkan: swapchain 1280x800 (blob scanout)",
                                  " 0 errors", "mandelbrot exited with 0"]),
    # The samples on the screen report the GPU's time per frame from timestamp queries (GPU-Perf-Plan.md F0).
    Step("run text3d 3 --check", ["on the screen", " 0 B allocated over the ", "the first frame shows the word where it belongs", "vulkan: swapchain 1280x800 (blob scanout)",
                                  ", gpu ", " 0 errors", "text3d exited with 0"], before=measure_host_load),
    # Graphics and presentation (GPU-Plan.md V4): a graphics pipeline with dynamic rendering, presented through a
    # VK_KHR_display swapchain whose images the scanout shows in place; its first frame read back and checked, nothing
    # allocated per frame; then the same off screen.
    Step("run triangle 3 --check", ["on the screen", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                    "vulkan: swapchain 1280x800 (blob scanout)", " 0 errors", "triangle exited with 0"], PROMPT,
         (b"on the screen, 3 images", check_triangle_on_screen), before=measure_host_load),
    # Depth, indexed and instanced draws, and blending (V5).
    Step("run cubes 3 --check", ["on the screen", "the first frame shows the cubes in depth under the band", " 0 B allocated over the ",
                                 "vulkan: swapchain 1280x800 (blob scanout)", ", gpu ", " 0 errors", "cubes exited with 0"], before=measure_host_load),
    # Show when ready (Tech-Debt.md S41): a frame drawn on change meets an idle swapchain and is shown as soon as it is
    # rendered; MAILBOX keeps the newest present, the app unpaced and the display at its rate.
    Step("run triangle 3 --every 100 --check", ["a frame every 100 ms", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                                "vulkan: swapchain 1280x800 (blob scanout): ", " 0 errors", "triangle exited with 0"], before=measure_host_load),
    Step("run triangle 3 --mailbox --check", ["on the screen, 3 images, mailbox", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                              "vulkan: swapchain 1280x800 (blob scanout, mailbox): ", " replaced, interval ", " 0 errors", "triangle exited with 0"],
         before=measure_host_load),
    # Presents that say what changed, shown in place (GPU-Perf-Plan.md F4): the flush covers the triangle's square.
    Step("run triangle 3 --damage --check", ["on the screen, 3 images, damage", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                             "vulkan: swapchain 1280x800 (blob scanout): ", " 0 errors", "triangle exited with 0"],
         PROMPT, (b"on the screen, 3 images", check_triangle_on_screen), before=measure_host_load),
    # Just in time (GPU-Perf-Plan.md F3): each frame waits until the one before it is shown (VK_KHR_present_wait), so it is
    # seen about a refresh after it is drawn, not two.
    Step("run triangle 3 --paced --check", ["on the screen, 3 images, paced", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                            "vulkan: swapchain 1280x800 (blob scanout): ", " 0 errors", "triangle exited with 0"], before=measure_host_load),
    # Samplers, sampled and storage images, an upload through vkCmdCopyBufferToImage (Tech-Debt.md S38).
    ("run textures 3 --check", ["on the screen", "the palette filtered, tiled and the pattern sampled where they belong", " 0 B allocated over the ",
                                "vulkan: swapchain 1280x800 (blob scanout)", " 0 errors", "textures exited with 0"]),
    ("echo screen", ["screen"], PROMPT, (b"\nscreen", check_console_vnc(1280, 800))),
    # Input-Plan.md I5: a click on the page, through the tablet, reported with the element under it (the first box: body's
    # margin 16 px, the box 200x40).
    Step("run htmlview /disk/pages/01-boxes.html 3", ["on the screen", "htmlview: click Left at 100,30 on div.row.fixed", "htmlview exited with 0"],
         PROMPT, (b"on the screen", click_at(100, 30))),
    ("input", ["cursor: arrow at 100,30"]),
    # Interaction-Plan.md U3.1: hover and active styles follow the tablet, read back through VNC; the click goes to the button.
    Step("run htmlview /disk/pages/08-states.html 5", ["on the screen", "htmlview: click Left at 40,62 on div#button.button", "htmlview: input to presented: median ",
                                                      "htmlview exited with 0"],
         PROMPT, (b"first frame presented", check_states_vnc)),
    # Interaction-Plan.md U3.3: the wheel scrolls the list under the pointer, End the page, read back through VNC.
    Step("run htmlview /disk/pages/09-scroll.html 5", ["on the screen", "htmlview exited with 0"], PROMPT, (b"first frame presented", check_scroll_vnc)),
    # Interaction-Plan.md U3.4: a checkbox checked by a click, a radio button through its label.
    Step("run htmlview /disk/pages/10-forms.html 5", ["on the screen", "htmlview: change on input#terms.tick: checked",
                                                     "htmlview: change on input#large.dot: checked", "htmlview exited with 0"],
         PROMPT, (b"first frame presented", check_forms_vnc)),
    # Interaction-Plan.md U3.5: typing into a field with the keyboard, committed by Tab.
    Step("run htmlview /disk/pages/10-forms.html 4", ["on the screen", "htmlview: change on input#name.field: value 'Jane Doe Jr'", "htmlview exited with 0"],
         PROMPT, (b"first frame presented", type_into_field)),
    # Interaction-Plan.md U3.6: continuous motion (spinning, pulsing, colour-cycling) at the display's rate through blob
    # scanout. The engine allocates nothing per frame (AnimationTests); the viewer's two input-port calls a frame allocate
    # through the app proxies' App.Current switch (Tech-Debt.md S49), so the step only shows the figure.
    # The display's rate is its EDID's (GPU-Perf-Plan.md F2: about 75 Hz under egl-headless), which the FIFO baselines judge.
    Step("run htmlview /disk/pages/motion.html 4", ["on the screen", " frames in 4.", " B allocated per frame after the first second",
                                                   "vulkan: swapchain 1280x800 (blob scanout): ", "frames shown, interval 1", " 0 errors",
                                                   "htmlview: frame on the app thread (update to presented): median ", "htmlview exited with 0"],
         before=measure_host_load),
    # Components-Plan.md U4.1: a C# app on the UI host, driven by keyboard: its handlers switch the theme, resize, save.
    Step("run settings 5", ["on the screen", "settings: theme dark", "settings: saved Ann, 18 px, dark, notifications on", "settings exited with 0"],
         PROMPT, (b"first frame presented", drive_settings)),
    # Components-Plan.md U4.2: a list made in code: added to, filtered as typed, an item removed.
    Step("run tasklist 8", ["on the screen", "tasklist: added buy milk; shown 5 of 5", "tasklist: filter 'bu'; shown 2 of 5: Buy bread, buy milk",
                            "tasklist: removed Buy bread; shown 1 of 4: buy milk", "tasklist exited with 0"], PROMPT, (b"first frame presented", drive_tasks)),
    # System-UI-Plan.md U5.2: the system UI starts an app that ends, and one that it stops, all by keys.
    Step("run desktop 30", ["desktop: ", " apps installed", "on the screen", "desktop: started hello as ", "desktop: hello (", ") ended with 0",
                           "desktop: started greetserver as ", "desktop: stopped greetserver (",
                           "desktop: terminal: [prompt] run hello", "desktop: terminal: Hello from IL on os.net!", "desktop: terminal:   hello exited with 0",
                           "desktop: status: up ", "desktop: settings: theme light, layout us (saved)", "desktop: settings: theme light, layout de (saved)",
                           "desktop: settings: theme light, layout us (saved)", "desktop: started triangle as ",
                           "screen: handed from desktop (", "screen: back to desktop (", "screen: desktop (", ") loses the screen", "desktop exited with "],
         PROMPT, (b"first frame presented", drive_desktop)),
    # Components-Plan.md U4.4: the settings panel as a Razor component, by the same keys and to the same pixels.
    Step("run razorsettings 6", ["razorsettings: first render ", "on the screen", "razorsettings: theme dark",
                                 "razorsettings: saved Ann, 18 px, dark, notifications on", "razorsettings: last event ", "razorsettings exited with 0"],
         PROMPT, (b"first frame presented", lambda machine: drive_settings(machine, "razorsettings"))),
    # Blazor Native's apps/UiDemo: a tab panel of examples, walked by keys: every tab, a switch, a toast seen on the screen, a dialog.
    Step("run uidemo 10", ["uidemo: first render ", "on the screen", "uidemo: tab Form", "uidemo: tab Data", "uidemo: tab Widgets",
                           "uidemo: tab Events", "uidemo: tab Scrolling", "uidemo: tab Dashboard", "uidemo: Wi-Fi off", "uidemo: toast 1", "uidemo: dialog cancelled",
                           "uidemo: last event ", "uidemo exited with 0"], PROMPT, (b"first frame presented", drive_uidemo)),
    # Components-Plan.md U4.3: the same list as a Razor component in the engine's DOM, by the same keys.
    Step("run razortasks 8", ["razortasks: first render ", "on the screen", "razortasks: added buy milk; shown 5 of 5",
                              "razortasks: filter 'bu'; shown 2 of 5: Buy bread, buy milk", "razortasks: removed Buy bread; shown 1 of 4: buy milk",
                              "razortasks: last event ", "razortasks exited with 0"], PROMPT, (b"first frame presented", drive_tasks)),
    # Interaction-Plan.md U3.2: links followed from the keyboard (Tab, Enter) and the tablet, and back through the history.
    Step("run htmlview /disk/pages/08-states.html 8", ["on the screen", "htmlview: loaded /disk/pages/01-boxes.html in ",
                                                      "htmlview: loaded /disk/pages/08-states.html in ", "htmlview: click Left at 60,188 on a#link",
                                                      "htmlview exited with 0"],
         PROMPT, (b"first frame presented", navigate_by_keys_and_click)),
    ("run triangle 1 --check --offscreen", ["off screen", "the first frame shows the triangle where it belongs", "triangle exited with 0"]),
    # The V3 way, for comparison: the swapchain copies each frame into the screen's 2D resource and presents it.
    ("gpu present copy", ["copy their images"]),
    Step("run triangle 3 --check", ["on the screen", "the first frame shows the triangle where it belongs", "vulkan: swapchain 1280x800 (copy)", " 0 errors",
                                    "triangle exited with 0"], before=measure_host_load),
    # Presents that say what changed (GPU-Perf-Plan.md F4): the copy takes only the triangle's square, and the screen read
    # through VNC is still the triangle's.
    Step("run triangle 3 --damage --check", ["on the screen, 3 images, damage", "the first frame shows the triangle where it belongs",
                                             "vulkan: swapchain 1280x800 (copy)", "% of the image)", " 0 errors", "triangle exited with 0"],
         PROMPT, (b"on the screen, 3 images", check_triangle_on_screen), before=measure_host_load),
    ("gpu present blob", ["scan their images out in place"]),
    # A resized window while the triangle runs: the swapchain becomes suboptimal and the app makes one of the new size.
    ("start triangle 0", ["started triangle"]),
    ("gpu wait-mode 20", ["gpu: mode 1152x720 after"], PROMPT, (b"gpu: waiting for a mode change", vnc_resize(1152, 720))),
    ("stop triangle", ["stopped with 0", "vulkan: swapchain 1152x720 (blob scanout)"]),
    ("echo screen", ["screen"], PROMPT, (b"\nscreen", check_console_vnc(1152, 720))),
    ("gpu wait-mode 20", ["gpu: mode 1280x800 after"], PROMPT, (b"gpu: waiting for a mode change", vnc_resize(1280, 800))),
    # The harness (GPU-Plan.md V5): every scene against its reference image.
    *harness_steps(),
    ("gpu", ["errors 0,", "contexts 0, blobs 0", "({hostmem} MiB free)", "vulkan on venus: instances 0, objects 0"]),
    # A host stopped with contexts and blobs live: the device reset releases them, and the restarted host's driver starts clean.
    ("recovery", ["recovery shell"], RECOVERY_PROMPT),
    ("init", ["starting OsNet.Host", "Shell ready", "os.net shell."]),
    ("gpu", ["errors 0,", "contexts 0, blobs 0", "submissions 0"]),
    ("gpu venus", ["vkEnumerateInstanceVersion 1."]),
]

BENCH_STEPS = [
    ("run net bench", ["net exited with 0"]),
    ("gc reset", ["gc: "]),
    ("run web", ["web exited with 0"], PROMPT, (b"web: listening on port", web_bench)),
    ("gc", ["gc: "]),
]

# --bench with 3-system/io/network/tools/HttpLoad built (`dotnet build -t:NetBench`): 4-apps/web/Web in the background, so the shell can read the nucleus's CPU
# counters around each load (Runtime-Perf-Plan.md R35).
HTTP_LOAD_BENCH_STEPS = [
    ("run net bench", ["net exited with 0"]),
    ("gc reset", ["gc: "]),
    ("start web", ["started web"]),
    Step("cpu", [], before=web_load_bench),
    ("stop web", ["stopped with"]),
    ("gc", ["gc: "]),
]

# --bench --profile: the nucleus's sampling profiler over 4-apps/web/Web's steady state only (Runtime-Perf-Plan.md S0): the app
# runs in the background, warmed up before the window opens; the window closes before it stops.
PROFILE_BENCH_STEPS = [
    ("gc reset", ["gc: "]),
    ("start web", ["started web"]),
    Step("profile start", ["profiling"], before=web_warm),
    Step("profile report", ["profile written"], before=lambda machine: web_profile_load(machine)),
    Step("gc", ["gc: "], before=web_quit),
]

ISOLATION_BENCH_STEPS = [
    ("start greetserver", ["started greetserver"]),          # exported while hello runs below
    ("run hello", ["hello exited with 0"]),
    ("run hello", ["hello exited with 0"]),
    ("run -i hello", ["hello exited with 0"]),
    ("run -i hello", ["hello exited with 0"]),
    ("run -i hello", ["hello exited with 0"]),
    ("run greetclient bench 10000", ["us per call (forwarding proxy)"]),
    ("run greetclient bench 10000", ["us per call (forwarding proxy)"]),
    ("run -i greetclient bench 10000", ["us per call (copying proxy)"]),
    ("run -i greetclient bench 10000", ["us per call (copying proxy)"]),
    ("stop greetserver", ["stopped with"]),
    ("gc", ["gc: "]),
]

# (command, substrings that must appear ("!text": must not) in its output[, prompt that follows[, (output marker, host action)]])
# A host action runs once the marker is printed and returns a list of failures.
STEPS = [
    ("help", ["apps", "recovery", "poweroff"]),
    ("echo system test 123", ["system test 123"]),
    ("config Shell", ["Shell:MaxFailures = 2"]),
    ("uptime", ["up ", " s"]),
    ("devices", ["1af4:1042 class 01.00.00  virtio-blk disk0", "1af4:1041 class 02.00.00  virtio-net net0", "1af4:1052 class 09"]),
    # Input-Plan.md I0: QMP reaches each virtio-input device; nothing in the guest reads them yet.
    Step("echo input", ["input"], before=inject_input_probe),
    ("keys:echo typed on ps2 42", ["typed on ps2 42"]),
    # Input-Plan.md I3: the PS/2 keyboard through the host's input service into the line editor, with its editing keys.
    ("keys:echo 13{left}2{end}4", ["1234"]),
    ("keys:echo 1x23{left}{left}{left}{delete}", ["123\n"]),
    # Caps Lock on the PS/2 keyboard's LEDs (Set LEDs, which the keyboard acknowledges), and off again.
    ("keys:echo a{caps_lock}", ["\na\n"]),
    ("input", ["locks CapsLock", "ps2 keyboard: 1 LED reports"]),
    ("keys:{caps_lock}echo b", ["\nb\n"]),
    ("input", ["locks None", "ps2 keyboard: 2 LED reports"]),
    ("apps", ["hello", "fault", "diskhello", "web", "csc", "!Microsoft.", "!OsNet.", "!missinglib"]),
    ("run smoke", ["smoke exited with 0"]),
    ("run objects", ["objects exited with 0"]),
    ("run hello", ["Hello from IL on os.net!", "42", "hello exited with 0"]),
    ("run threads", ["threads exited with 0"]),
    ("run tasks", ["tasks exited with 0"]),
    ("jitcache", ["jitcache: on; linked", "boot (shared): "]),
    ("net", ["address 10.0.2.15 mask 255.255.255.0 gateway 10.0.2.2"]),
    ("ping 10.0.2.2", ["reply from 10.0.2.2: seq 1", "reply from 10.0.2.2: seq 3"]),
    ("ping 127.0.0.1", ["reply from 127.0.0.1: seq 1"]),
    ("host localhost", ["localhost has address 127.0.0.1"]),
    ("run httpd", ["GET /status", "GET /quit", "httpd: served 3 requests", "httpd exited with 0"], PROMPT, (b"listening on port", query_httpd)),
    ("run web", ["web: stopped after 3 requests", "web exited with 0"], PROMPT, (b"web: listening on port", query_web)),
    ("run generichost", ["generichost: started in", "Hello, os.net (3 of 3)", "Stopping after 3 greetings",
                         "generichost: stopped", "generichost: 3 greetings", "generichost exited with 0"]),
    ("run fault", ["Unhandled exception: System.InvalidOperationException: deliberate failure",
                   "at OsNet.Apps.Fault.Program.Fail(System.Int32)", "fault exited with 255"]),
    ("run fault thread", ["Unhandled exception on thread", "(doomed) of app fault: System.InvalidOperationException: deliberate failure",
                          "fault: main thread continues after its thread failed", "fault exited with 255"]),
    ("run fault pool", ["Unhandled exception on thread", "of app fault: System.InvalidOperationException", "fault exited with 255"]),
    ("run -i hello", ["Hello from IL on os.net!", "42", "hello exited with 0"]),
    ("run -i fault thread", ["of app fault: System.InvalidOperationException: deliberate failure", "fault exited with 255"]),
    ("start leaky", ["started leaky as"]),
    ("ps", ["NAME", "leaky", "Running"]),
    ("stop leaky", ["leaky (", ") stopped with"]),
    ("ps", ["NAME", "!Running"]),
    ("run nosuchapp", ["no app named 'nosuchapp'"]),
    ("time", [" UTC"]),
    ("ls /disk", ["docs/", "readme.txt", f"{os.path.getsize(os.path.join(ROOT, '4-apps/dev/disk/readme.txt'))} B"]),
    ("cat /disk/readme.txt", ["os.net data disk", "Read through virtio-blk and FAT32."]),
    ("cat /disk/missing.txt", ["cat: "]),
    ("run primes", ["on {smp} CPUs", "parallel:", "primes exited with 0"]),
    ("run diskhello", ["Hello from diskhello, loaded from the disk!", "diskhello: a greeter says found by name, diskhello", "diskhello exited with 7"]),
    # Again, once the first run's context is gone: by name it gets this run's type, not the first's (freed) one.
    ("run diskhello", ["Hello from diskhello, loaded from the disk!", "diskhello: a greeter says found by name, diskhello", "diskhello exited with 7"]),
    ("run diskbench", ["diskbench: 4096 KiB in 4 KiB reads", "diskbench: 4096 KiB in 1024 KiB reads", "diskbench exited with 0"]),
    ("nonsense", ["unknown command: nonsense"]),
    ("exit", ["os.net shell. Type 'help' for commands."]),
    ("crash", ["The shell failed; restarting it", "shell crash requested", "os.net shell. Type 'help' for commands."]),
    ("crash", ["The shell failed 2 times within 60 s", "OsNet.Host exited with 1; recovery shell", "os.net recovery shell"],
     RECOVERY_PROMPT),
    ("help", ["poweroff", "threads", "init"], RECOVERY_PROMPT),
    ("echo system test 123", ["system test 123"], RECOVERY_PROMPT),
    ("mem", ["KiB free of", "collections"], RECOVERY_PROMPT),
    ("gc", ["freed", "live"], RECOVERY_PROMPT),
    ("threads", ["threads,", "context switches"], RECOVERY_PROMPT),
    ("uptime", ["up ", " s"], RECOVERY_PROMPT),
    ("pci", ["8086:29c0", "1af4:1042", "1af4:1041"], RECOVERY_PROMPT),
    ("run hello", ["Hello from IL on os.net!", "hello exited with 0"], RECOVERY_PROMPT),
    ("nonsense", ["unknown command: nonsense"], RECOVERY_PROMPT),
    ("init", ["starting OsNet.Host", "Shell ready", "os.net shell."]),
    ("echo back in the host", ["back in the host"]),
    ("ping 10.0.2.2", ["reply from 10.0.2.2: seq 1"]),
]

def judge_measurements(results, captures):
    """
    The run's measurements (4-apps/graphics/tests/harness/gpu_harness.py METRICS), each with the host's load before its step, written to
    measured.json in `captures` and judged against the baseline. Returns the regressions.
    """
    metrics = {}
    for metric in gpu_harness.METRICS:
        for command, output, load in results:
            value = gpu_harness.measure(metric, output) if command.startswith(metric.step) else None
            if value is not None:
                metrics[metric.name] = {"value": value, "unit": metric.unit, "host_load": load,
                                        "quiet": gpu_harness.quiet(load, metric.quiet)}
                break
    if not metrics:
        return []
    measured = {"recorded": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%d %H:%M UTC"),
                "environment": gpu_harness.environment(), "metrics": metrics}
    with open(os.path.join(captures, "measured.json"), "w") as f:
        json.dump(measured, f, indent=2, sort_keys=True)
        f.write("\n")
    if not os.path.exists(gpu_harness.BASELINE_FILE):
        print("system-test: no baseline yet (4-apps/graphics/tests/harness/gpu-baseline.json): `dotnet build -t:GpuBaseline` records this run's")
        return []
    with open(gpu_harness.BASELINE_FILE) as f:
        baseline = json.load(f)
    failures, notes = gpu_harness.judge_run(measured, baseline)
    for note in notes:
        print(f"system-test: baseline: {note}")
    for failure in failures:
        print(f"system-test: baseline: {failure}")
    return [f"baseline: {f}" for f in failures]


OVMF_CANDIDATES = ["/usr/share/edk2/ovmf/OVMF.stateless.fd", "/usr/share/ovmf/OVMF.fd", "/usr/share/qemu/OVMF.fd"]


def mebibytes(size):
    """QEMU's size suffixes (M, G) as MiB; None stays None."""
    if size is None:
        return None
    units = {"M": 1, "G": 1024, "T": 1024 * 1024}
    return int(size[:-1]) * units[size[-1].upper()] if size[-1].upper() in units else int(size) >> 20


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    options = dict(a[2:].split("=", 1) if "=" in a else (a[2:], "1") for a in sys.argv[1:] if a.startswith("--"))
    if len(args) != 1:
        print(__doc__)
        return 2
    timeout = float(options.get("timeout", "120"))
    smp = options.get("smp", "4")
    hostmem = options.get("venus", "1") if "venus" in options else None
    hostmem = "1G" if hostmem == "1" else hostmem

    work = tempfile.mkdtemp(prefix="osnet-system-test-")
    monitor_path = os.path.join(work, "monitor.sock")
    vnc_path = os.path.join(work, "vnc.sock")
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        host_port = probe.getsockname()[1]
    machine = "q35,memory-backend=ram" if hostmem else "q35"
    command = ["qemu-system-x86_64", "-machine", machine, "-cpu", "max", "-m", "512M", "-smp", smp, "-cdrom", args[0], "-boot", "order=d",
               "-display", "egl-headless" if hostmem else "none", "-monitor", f"unix:{monitor_path},server=on,wait=off", "-serial", "stdio", "-no-reboot",
               "-device", "isa-debug-exit,iobase=0xf4,iosize=0x04",
               "-netdev", f"user,id=net0,hostfwd=tcp:127.0.0.1:{host_port}-:{HTTPD_GUEST_PORT}", "-device", "virtio-net-pci,netdev=net0,disable-legacy=on"]
    qmp_path = os.path.join(work, "qmp.sock")
    command += ["-qmp", f"unix:{qmp_path},server=on,wait=off"]
    # Without a GPU the suite tests the PS/2 keyboard: QEMU gives keys to the last keyboard the guest enabled, which a
    # virtio keyboard would be (Input-Plan.md I3). The GPU suites test the virtio keyboard.
    for device in INPUT_DEVICES:
        if "gpu" in options or hostmem or "keyboard" not in device:
            command += ["-device", device]
    command += ["-accel", "kvm"] if os.access("/dev/kvm", os.W_OK) else ["-accel", "tcg"]
    if "pcap" in options:
        command += ["-object", f"filter-dump,id=dump0,netdev=net0,file={options['pcap']}"]
    if "disk" in options:
        snapshot = "" if "keep-disk-writes" in options else ",snapshot=on"
        command += ["-drive", f"file={options['disk']},if=none,id=disk0,format=raw{snapshot}",
                    "-device", "virtio-blk-pci,drive=disk0,disable-legacy=on"]
    if "uefi" in options:
        firmware = os.environ.get("OVMF") or next((p for p in OVMF_CANDIDATES if os.path.exists(p)), None)
        if firmware is None:
            print("system-test: no OVMF firmware found; set OVMF=<path>")
            return 2
        command += ["-bios", firmware]
    if "gpu" in options:
        command += ["-vga", "none", "-device", "virtio-vga,disable-legacy=on", "-vnc", f"unix:{vnc_path}"]
    if hostmem:
        command += ["-object", "memory-backend-memfd,id=ram,size=512M", "-vga", "none", "-d", "guest_errors", "-vnc", f"unix:{vnc_path}",
                    "-device", f"virtio-gpu-gl-pci,blob=true,venus=true,hostmem={hostmem}"]

    started = time.monotonic()
    # QEMU's own messages (and the host's Mesa, through its render server) go to a file of their own: in the serial stream
    # a host line can split a guest marker (Tech-Debt T22).
    stderr_path = options["log"] + ".qemu-stderr" if "log" in options else os.path.join(work, "qemu-stderr.log")
    qemu_stderr = open(stderr_path, "wb")
    qemu = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=qemu_stderr)
    qemu_stderr.close()
    atexit.register(lambda: qemu.poll() is None and qemu.kill())      # a failing hook must not leave QEMU running
    deadline = started + timeout
    transcript = bytearray()
    # Written as it arrives, so a hung step can be inspected while the run waits.
    log = open(options["log"], "wb") if "log" in options else None

    def read_until(marker, give_up_at=None, start=None):
        """
        Output from `start` (default: what is not read yet) up to what was read when `marker` appeared; None on timeout,
        exit, or (if given) `give_up_at` appearing first.
        """
        start = len(transcript) if start is None else start
        while marker not in transcript[start:]:
            if give_up_at is not None and give_up_at in transcript[start:]:
                return None
            remaining = deadline - time.monotonic()
            if remaining <= 0 or qemu.poll() is not None:
                return None
            ready, _, _ = select.select([qemu.stdout], [], [], min(remaining, 0.5))
            if ready:
                chunk = os.read(qemu.stdout.fileno(), 4096)
                if not chunk:
                    return None
                transcript.extend(chunk)
                if log:
                    log.write(chunk)
                    log.flush()
        return transcript[start:].decode("ascii", "replace").replace("\r", "")

    monitor = None

    def read_prompt(connection):
        reply = b""
        while not reply.endswith(b"(qemu) "):
            chunk = connection.recv(4096)
            if not chunk:
                raise OSError("the QEMU monitor closed")
            reply += chunk
        return reply

    def monitor_command(line):
        """Runs a command on QEMU's human monitor and returns its reply."""
        nonlocal monitor
        if monitor is None:
            monitor = socket.socket(socket.AF_UNIX)
            monitor.connect(monitor_path)
            monitor.settimeout(10)
            read_prompt(monitor)                            # the banner
        monitor.sendall(line.encode() + b"\n")
        return read_prompt(monitor).decode("ascii", "replace")

    qmp_state = {}

    def qmp(command, **arguments):
        """A QMP command's answer (the "return" object); the connection is made, and capabilities negotiated, on first use."""
        connection = qmp_state.get("socket")
        if connection is None:
            connection = socket.socket(socket.AF_UNIX)
            connection.connect(qmp_path)
            connection.settimeout(10)
            reader = connection.makefile("rb")
            json.loads(reader.readline())                   # the greeting
            qmp_state.update(socket=connection, reader=reader)
            qmp("qmp_capabilities")
        connection.sendall(json.dumps({"execute": command, "arguments": arguments} if arguments else {"execute": command}).encode() + b"\n")
        while True:
            reply = json.loads(qmp_state["reader"].readline())
            if "return" in reply:
                return reply["return"]
            if "error" in reply:
                raise RuntimeError(f"QMP {command}: {reply['error']}")
            # events ({"event": ...}) arrive in between and are skipped

    def report_virtio_gpu_queues():
        """
        How far QEMU took and answered the virtio-gpu queues (control, cursor): a show that never completes (Tech-Debt S44,
        S48) is either a command QEMU never took or one it took and never answered.
        """
        try:
            for device in qmp("x-query-virtio"):
                if "gpu" not in device.get("name", ""):
                    continue
                for queue, name in ((0, "control"), (1, "cursor")):
                    state = qmp("x-query-virtio-queue-status", path=device["path"], queue=queue)
                    print(f"system-test: {device['name']} {name} queue: avail {state.get('shadow-avail-idx')}, taken "
                          f"{state.get('last-avail-idx')}, answered {state.get('used-idx')}, in use {state.get('inuse')}")
        except (OSError, RuntimeError, ValueError) as e:
            print(f"system-test: virtio queue status: {e}")

    def input_events(events):
        """
        QMP input-send-event: key, btn, rel and abs events (Input-Plan.md I0). QEMU routes each kind to its most recently
        activated handler: a virtio-input device once the guest enables it, else the PS/2 keyboard. (Its `device`
        argument names a display console, not an input device, and aborts QEMU without a display.)
        """
        return qmp("input-send-event", events=events)

    def type_keys(text):
        """
        Types `text` and Enter on the keyboard through QEMU's monitor (sendkey), not the serial port. "{name}" is a key
        by QEMU's name: {left}, {home}, {delete}.
        """
        names = {" ": "spc", ".": "dot", "-": "minus", "/": "slash"}
        keys = []
        for token in re.findall(r"\{[a-z_0-9-]+\}|.", text):
            keys.append(token[1:-1] if token.startswith("{") else names.get(token, token))
        for key in keys + ["ret"]:
            monitor_command(f"sendkey {key} 20")            # keys go one at a time

    def send(line):
        if line.startswith("keys:"):
            type_keys(line[len("keys:"):])
            return
        qemu.stdin.write(line.encode() + b"\r")
        qemu.stdin.flush()

    def shell(line, marker=None, action=None):
        """A command at the host shell's prompt, from a host hook: its output (None without a prompt) and the action's failures."""
        send(line)
        started = len(transcript)
        action_failures = []
        if marker is not None:
            if read_until(marker, give_up_at=PROMPT) is None:
                return None, [f"{line!r}: no {marker!r}"]
            action_failures = action(machine)
        return read_until(PROMPT, start=started), action_failures

    captures = options.get("capture", gpu_harness.OUTPUT_DIR)
    machine = types.SimpleNamespace(host_port=host_port, work=work, vnc_path=vnc_path, monitor=monitor_command, input_events=input_events, shell=shell,
                                    read_until=read_until, transcript=transcript, qemu_pid=qemu.pid,
                                    disk=options.get("disk"), captures=captures, host_load=gpu_harness.HostLoad(), load=None)
    bench_steps = BENCH_STEPS if "python-client" in options or not os.path.exists(HTTP_LOAD) else HTTP_LOAD_BENCH_STEPS
    steps = (PROFILE_BENCH_STEPS if "profile" in options else bench_steps) if "bench" in options else ISOLATION_BENCH_STEPS if "isolation-bench" in options \
        else GPU_STEPS if "gpu" in options else VENUS_STEPS if hostmem else STEPS
    if "commands" in options:                       # ad hoc commands, ';'-separated, each only waiting for the prompt
        steps = [(command, []) for command in options["commands"].split(";")]
    if "only" in options:
        prefixes = tuple(options["only"].split(","))
        steps = [s for s in steps if s[0].startswith(prefixes)]
    if hostmem:
        os.makedirs(captures, exist_ok=True)
        for stale in glob.glob(os.path.join(captures, "*.p[pn]m")) + glob.glob(os.path.join(captures, "*.png")):
            os.remove(stale)
    failures = []
    results = []                                    # (command, output, host load before it) of each step that finished
    skipped = None
    if read_until(PROMPT) is None:
        failures.append("no host shell prompt after boot")
    else:
        print(f"system-test: host shell prompt {time.monotonic() - started:.1f} s after QEMU started")
        if hostmem:
            capsets, _ = shell("gpu caps")
            if capsets is not None and "venus" not in capsets:
                skipped = "the virtio-gpu device offers no Venus capset (virglrenderer without Venus, or no render server)"
                steps = []
        for step in (s if isinstance(s, Step) else Step(*s) for s in steps):
            command, prompt, action = step.command, step.prompt, step.action
            expected = [e.format(smp=smp, hostmem=mebibytes(hostmem)) for e in step.expected]
            if step.before is not None:
                before_failures = [f"{command!r}: before it: {f}" for f in step.before(machine)]
                failures += before_failures
                if before_failures:
                    break
            send(command)
            output = ""
            after_marker = None
            if action is not None:
                marker, run = action
                started = len(transcript)
                before = read_until(marker, give_up_at=prompt)
                if before is None:
                    failures.append(f"{command!r}: no {marker!r}")
                    break
                # The prompt may have arrived in the same read as the marker: look for it from the marker on.
                after_marker = transcript.index(marker, started) + len(marker)
                action_failures = [f"{command!r}: {f}" for f in run(machine)]
                failures += action_failures
                if action_failures:
                    break                   # the app may never return to the prompt: dump threads now
                output = transcript[started:after_marker].decode("ascii", "replace").replace("\r", "")
            after = read_until(prompt, start=after_marker)
            output = None if after is None else output + after
            if output is None:
                failures.append(f"{command!r}: no prompt after the command")
                break
            # "!text" must not appear.
            missing = [e for e in expected if (e[1:] in output if e.startswith("!") else e not in output)]
            for measured in (line for line in output.splitlines() if line.strip().startswith(("diskbench: ", "netbench: ", "gc: ", "greetclient: ", "gpu: bench: ",
                                                                                             "vkcompute bench: ", "vkcompute memory: ", "mandelbrot: frame ", "text3d: frame ", "triangle: frame ",
                                                                                             "cubes: frame ", "textures: frame ", "vulkan: swapchain "))
                             or ("isolation-bench" in options or "commands" in options) and " exited with " in line):
                print(f"system-test: {measured.strip()}")
            print(f"system-test: {command!r} {'ok' if not missing else 'FAILED'}")
            if missing:
                failures.append(f"{command!r}: missing {missing}")
            results.append((command, output, machine.load))
            machine.load = None
            if step.after is not None:
                failures += [f"{command!r}: {f}" for f in step.after(machine)]

    if not failures:
        send("poweroff")
    else:
        # An NMI makes every CPU print its state and every thread's stack from its NMI handler, which works when no thread
        # can run (Tech-Debt T20); the kernel then dumps the threads again with JIT-compiled frames named, if threads run.
        if qemu.poll() is None:
            deadline = time.monotonic() + 20         # first let the app report what failed
            read_until(b"\0never")
            try:
                monitor_command("nmi")
            except OSError as e:
                print(f"system-test: nmi: {e}")
            if "gpu" in options or hostmem:
                report_virtio_gpu_queues()
            deadline = time.monotonic() + 15
            read_until(b"\0never")
        qemu.kill()                         # no clean shutdown to wait for after a failed step
    try:
        status = qemu.wait(timeout=max(deadline - time.monotonic(), 1))
    except subprocess.TimeoutExpired:
        qemu.kill()
        status = None
        failures.append("QEMU did not exit")
    rest = qemu.stdout.read() or b""
    transcript.extend(rest)
    if not failures and status == -11 and hostmem and b"os.net: powering off" in transcript:
        # Host Mesa's GL driver crashes destroying QEMU's virgl context at exit once the device was reset (the restart
        # step); the guest had powered off. GPU-Plan.md V2.
        print("system-test: QEMU crashed at exit (SIGSEGV) after the guest powered off: the known virgl teardown crash, not a failure")
    elif not failures and status != 33:
        failures.append(f"QEMU exit status {status}, expected 33 (isa-debug-exit success)")

    if log:
        log.write(rest)
        log.close()
    if skipped:
        print(f"venus-test: SKIPPED: {skipped}")
        return gpu_harness.SKIP if not failures else 1
    if hostmem and results:
        failures += judge_measurements(results, captures)
    for failure in failures:
        print("system-test: FAIL:", failure)
    if failures and os.path.getsize(stderr_path):
        with open(stderr_path, "rb") as stderr:
            tail = stderr.read().decode("utf-8", "replace").splitlines()[-5:]
        print(f"system-test: QEMU's stderr ({stderr_path}), last lines:", *tail, sep="\n  ")
    print("system-test:", "PASS" if not failures else "FAIL")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
