#!/usr/bin/env python3
"""The GPU harness's host side (GPU-Plan.md V5): reference images, their comparison, and performance baselines.

    gpu_harness.py preflight                 exit 0 when Venus can run here, 77 (skip) with the reason otherwise
    gpu_harness.py references [SCENE...]     renders reference images on the host's own Vulkan driver (4-apps/graphics/tests/reference)
    gpu_harness.py compare ACTUAL SCENE      compares an image (PPM or PNG) with a scene's reference
    gpu_harness.py baseline record [FILE]    makes a run's measurements (build/gpu-harness/measured.json) the baseline
    gpu_harness.py self-test                 checks the comparison, the PNG codec and the baseline rules (dotnet build -t:Unit)

common/tests/system-test.py --venus imports it: it captures each scene off screen, from the swapchain and from the scanout,
compares them as they arrive, and judges the run's measurements against 4-apps/graphics/tests/harness/gpu-baseline.json.

References are rendered by the same app assemblies the guest runs, on stock .NET with the host's Vulkan driver (RADV on
the GPU Venus forwards to), from the same SPIR-V, off screen with --frame and --size: the guest's images must then match
a renderer that shares none of the front end, the encoder or virglrenderer. They are regenerated only on purpose.
"""
import glob
import hashlib
import json
import os
import platform
import re
import shutil
import struct
import subprocess
import sys
import time
import zlib
from collections import namedtuple
from pathlib import Path

ROOT = str(next(p for p in Path(__file__).resolve().parents if (p / "global.json").exists()))
REFERENCE_DIR = os.path.join(ROOT, "4-apps/graphics/tests/reference")
BASELINE_FILE = os.path.join(ROOT, "4-apps/graphics/tests/harness/gpu-baseline.json")
OUTPUT_DIR = os.path.join(ROOT, "build/gpu-harness")
SKIP = 77

# The screen size the harness sets before showing a scene, and the size of every reference.
WIDTH, HEIGHT = 640, 400


class Tolerance(namedtuple("Tolerance", "threshold radius budget")):
    """
    How far an image may be from its reference. A pixel differs when a channel is more than `threshold` away. A
    differing pixel is excused when, within `radius` pixels, the reference has a pixel within `threshold` of it and
    the image has one within `threshold` of the reference's: an edge moved by up to `radius`, as rasterisation rules,
    interpolation precision or a different GPU move it, without a thin feature appearing or vanishing. At most
    `budget` (a fraction of all pixels) may differ unexcused.
    """


EXACT = Tolerance(threshold=0, radius=0, budget=0.0)
RASTER = Tolerance(threshold=2, radius=1, budget=0.0005)

# An app's still frame (--frame), or Blazor Native's viewer (htmlview) with one of its reference pages (from its samples package).
Scene = namedtuple("Scene", "app frame tolerance page", defaults=[None])

# Each scene's still frame (--frame) and how closely the guest must match its reference.
SCENES = {
    "triangle": Scene("triangle", 40, RASTER),
    "cubes": Scene("cubes", 50, RASTER),
    # Q4.28 fixed point with exact products: every pixel is reproducible.
    "mandelbrot": Scene("mandelbrot", 240, EXACT),
    "text3d": Scene("text3d", 90, RASTER),
    # Linear filtering of a magnified texture: a GPU's sub-texel precision moves values, not edges.
    "textures": Scene("textures", 60, RASTER),
    # The UI engine (UI-Engine-Plan.md U1.9): reference pages laid out at the harness's size, glyphs from the atlas.
    "page-text": Scene("htmlview", None, RASTER, "02-text"),
    "page-flex": Scene("htmlview", None, RASTER, "03-flex"),
    "page-panel": Scene("htmlview", None, RASTER, "04-panel"),
    # PNGs decoded through the guest's own inflate (the System.IO.Compression shim), sampled at and off their sizes.
    "page-images": Scene("htmlview", None, RASTER, "07-images"),
}

# Each app's project directory under build/bin.
APP_DIRS = {"triangle": "Triangle", "cubes": "Cubes", "mandelbrot": "Mandelbrot", "text3d": "Text3D", "textures": "Textures", "htmlview": "HtmlView"}

# Where the guest's data disk keeps the reference pages (the build's disk image, common/build/image.targets; the fonts are beside the apps).
GUEST_PAGES = "/disk/pages/"
# Blazor Native's samples, as 4-apps/ui/samples unpacks them: htmlview with its fonts beside it, and the pages.
BLAZOR_NATIVE_SAMPLES = os.path.join(ROOT, "build/bin/Samples/Release/net11.0")
HOST_PAGES = os.path.join(BLAZOR_NATIVE_SAMPLES, "pages") + os.sep


def scene_arguments(name):
    """
    The arguments every rendering of a scene shares: its still frame, or its page on the guest's disk (the size is the
    screen's, or --size off screen).
    """
    scene = SCENES[name]
    return f"{GUEST_PAGES}{scene.page}.html" if scene.page else f"--frame {scene.frame}"


# ---- Images: binary PPM (what the apps write) and PNG (what the repository keeps), 8-bit RGB.

def read_ppm(path):
    with open(path, "rb") as f:
        data = f.read()
    # The header ends with one whitespace byte; the pixels may start with more (a dark blue's 0x0D).
    header = re.match(rb"P6\s+(\d+)\s+(\d+)\s+255\s", data)
    if not header:
        raise ValueError(f"{path}: not a binary 8-bit PPM")
    width, height, pixels = int(header.group(1)), int(header.group(2)), data[header.end():]
    if len(pixels) < width * height * 3:
        raise ValueError(f"{path}: {len(pixels)} bytes of pixels, {width}x{height} needs {width * height * 3}")
    return width, height, pixels[:width * height * 3]


def _paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    return a if pa <= pb and pa <= pc else b if pb <= pc else c


def write_png(path, width, height, pixels):
    """RGB, each row with the filter whose output has the smallest sum of magnitudes (libpng's heuristic)."""
    stride = width * 3
    previous = bytes(stride)
    rows = []
    for y in range(height):
        row = pixels[y * stride:(y + 1) * stride]
        candidates = [bytes(row),
                      bytes((row[i] - (row[i - 3] if i >= 3 else 0)) & 255 for i in range(stride)),
                      bytes((row[i] - previous[i]) & 255 for i in range(stride)),
                      bytes((row[i] - ((row[i - 3] if i >= 3 else 0) + previous[i]) // 2) & 255 for i in range(stride)),
                      bytes((row[i] - _paeth(row[i - 3] if i >= 3 else 0, previous[i], previous[i - 3] if i >= 3 else 0)) & 255 for i in range(stride))]
        best = min(range(5), key=lambda f: sum(b if b < 128 else 256 - b for b in candidates[f]))
        rows.append(bytes([best]) + candidates[best])
        previous = row

    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))

    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(b"".join(rows), 9)) + chunk(b"IEND", b""))


def read_png(path):
    """8-bit RGB or RGBA, not interlaced (what write_png and common tools write); returns RGB."""
    with open(path, "rb") as f:
        data = f.read()
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError(f"{path}: not a PNG")
    at, idat, header = 8, [], None
    while at < len(data):
        length, kind = struct.unpack(">I4s", data[at:at + 8])
        body = data[at + 8:at + 8 + length]
        if kind == b"IHDR":
            header = struct.unpack(">IIBBBBB", body)
        elif kind == b"IDAT":
            idat.append(body)
        at += 12 + length
    width, height, depth, colour, _, _, interlace = header
    if depth != 8 or colour not in (2, 6) or interlace:
        raise ValueError(f"{path}: only 8-bit RGB or RGBA without interlacing is read")
    channels = 3 if colour == 2 else 4
    stride = width * channels
    raw = zlib.decompress(b"".join(idat))
    out = bytearray()
    previous = bytearray(stride)
    for y in range(height):
        kind, row = raw[y * (stride + 1)], bytearray(raw[y * (stride + 1) + 1:(y + 1) * (stride + 1)])
        for i in range(stride):
            a = row[i - channels] if i >= channels else 0
            c = previous[i - channels] if i >= channels else 0
            row[i] = (row[i] + (0, a, previous[i], (a + previous[i]) // 2, _paeth(a, previous[i], c))[kind]) & 255
        out += row if channels == 3 else b"".join(row[x * 4:x * 4 + 3] for x in range(width))
        previous = row
    return width, height, bytes(out)


def read_image(path):
    return read_png(path) if path.endswith(".png") else read_ppm(path)


def pixels_digest(pixels):
    return hashlib.sha256(pixels).hexdigest()


# ---- Comparison.

Comparison = namedtuple("Comparison", "passed summary differing unexcused max_difference mean_difference")


def compare(actual, reference, tolerance):
    """Compares two (width, height, RGB) images within `tolerance`; returns a Comparison and a per-pixel verdict map."""
    (width, height, a), (rw, rh, r) = actual, reference
    if (width, height) != (rw, rh):
        return Comparison(False, f"size {width}x{height}, reference {rw}x{rh}", 0, 0, 0, 0.0), None
    t, radius = tolerance.threshold, tolerance.radius
    stride = width * 3
    verdict = bytearray(width * height)               # 0 same, 1 differs but excused, 2 differs
    differing = unexcused = max_difference = total = 0

    def close(x, y, image, pixel):
        return all(abs(image[(y * width + x) * 3 + c] - pixel[c]) <= t for c in range(3))

    def near(x, y, image, pixel):
        return any(close(nx, ny, image, pixel)
                   for ny in range(max(0, y - radius), min(height, y + radius + 1))
                   for nx in range(max(0, x - radius), min(width, x + radius + 1)))

    for y in range(height):
        row_a, row_r = a[y * stride:(y + 1) * stride], r[y * stride:(y + 1) * stride]
        if row_a == row_r:
            continue
        for x in range(width):
            pa, pr = row_a[x * 3:x * 3 + 3], row_r[x * 3:x * 3 + 3]
            if pa == pr:
                continue
            difference = max(abs(pa[c] - pr[c]) for c in range(3))
            total += sum(abs(pa[c] - pr[c]) for c in range(3))
            max_difference = max(max_difference, difference)
            if difference <= t:
                continue
            differing += 1
            if radius and near(x, y, r, pa) and near(x, y, a, pr):
                verdict[y * width + x] = 1
            else:
                verdict[y * width + x] = 2
                unexcused += 1
    pixels = width * height
    passed = unexcused <= tolerance.budget * pixels
    summary = (f"{differing} pixels differ by more than {t} ({differing * 100 / pixels:.3f}%), {unexcused} not excused by a"
               f" {radius}-pixel shift (budget {int(tolerance.budget * pixels)}); max difference {max_difference},"
               f" mean {total / (pixels * 3):.4f}")
    return Comparison(passed, summary, differing, unexcused, max_difference, total / (pixels * 3)), verdict


def write_difference(path, actual, reference, verdict):
    """The reference at a quarter of its brightness, differing pixels yellow where excused and red where not."""
    width, height, r = reference
    out = bytearray(len(r))
    for i in range(width * height):
        v = verdict[i] if verdict else 2
        out[i * 3:i * 3 + 3] = (255, 0, 0) if v == 2 else (255, 255, 0) if v == 1 else bytes(c // 4 for c in r[i * 3:i * 3 + 3])
    write_png(path, width, height, bytes(out))


def reference_path(scene):
    return os.path.join(REFERENCE_DIR, scene + ".png")


def check_capture(capture, scene, actual_path, output_dir=OUTPUT_DIR):
    """
    Compares a captured image with its scene's reference. Returns a list of failures (empty when it matches); on a
    mismatch, the image, the reference and a difference map go to `output_dir` as <capture>.{actual,reference,diff}.png.
    """
    try:
        actual = read_image(actual_path)
        reference = read_png(reference_path(scene))
    except (OSError, ValueError) as e:
        return [f"{capture}: {e}"]
    result, verdict = compare(actual, reference, SCENES[scene].tolerance)
    print(f"gpu-harness: {capture} against {os.path.relpath(reference_path(scene), ROOT)}: {result.summary}: "
          f"{'matches' if result.passed else 'DIFFERS'}")
    if result.passed:
        return []
    os.makedirs(output_dir, exist_ok=True)
    stem = os.path.join(output_dir, capture)
    write_png(stem + ".actual.png", *actual)
    shutil.copyfile(reference_path(scene), stem + ".reference.png")
    write_difference(stem + ".diff.png", actual, reference, verdict)
    print(f"gpu-harness: wrote {os.path.relpath(stem, ROOT)}.actual.png, .reference.png and .diff.png")
    return [f"{capture} differs from its reference: {result.summary}"]


# ---- Reference rendering on the host.

def host_vulkan_device():
    """The discrete GPU's name and driver as the host's Vulkan loader reports them (vulkaninfo), or None."""
    try:
        summary = subprocess.run(["vulkaninfo", "--summary"], capture_output=True, text=True, timeout=60).stdout
    except (OSError, subprocess.TimeoutExpired):
        return None
    for block in re.split(r"^GPU\d+:$", summary, flags=re.M)[1:]:
        fields = dict(re.findall(r"^\s*(\w+)\s*=\s*(.+?)\s*$", block, re.M))
        if fields.get("deviceType") == "PHYSICAL_DEVICE_TYPE_DISCRETE_GPU":
            return {"device": fields.get("deviceName"), "driver": f"{fields.get('driverName')} {fields.get('driverInfo')}",
                    "vulkan": fields.get("apiVersion")}
    return None


def render_references(names):
    """Renders each scene with its app on stock .NET and the host's Vulkan driver, and writes the PNGs and their manifest."""
    device = host_vulkan_device()
    if device is None:
        print("gpu-harness: no discrete Vulkan GPU on the host (vulkaninfo): references are rendered by the host's own driver")
        return 1
    manifest_path = os.path.join(REFERENCE_DIR, "references.json")
    manifest = {"scenes": {}}
    if os.path.exists(manifest_path):
        with open(manifest_path) as f:
            manifest = json.load(f)
    work = os.path.join(ROOT, "build/gpu-reference")
    os.makedirs(REFERENCE_DIR, exist_ok=True)
    failures = 0
    for name in names:
        scene = SCENES[name]
        build = (os.path.join(BLAZOR_NATIVE_SAMPLES, "apps", APP_DIRS[scene.app]) if scene.page
                 else os.path.join(ROOT, "build/bin", APP_DIRS[scene.app], "Release", "net11.0"))
        if not os.path.exists(os.path.join(build, scene.app + ".dll")):
            print(f"gpu-harness: {name}: {scene.app}.dll is not built; run `dotnet build` first")
            return 1
        # The app's own build, run on stock .NET: its framework references (not copied, the guest has them) beside it,
        # and no deps.json, so the host loads whatever is in the directory.
        app_dir = os.path.join(work, name)
        shutil.rmtree(app_dir, ignore_errors=True)
        shutil.copytree(build, app_dir)
        for framework in ("OsNet.Runtime", "OsNet.Abstractions"):
            shutil.copy(os.path.join(ROOT, "build/bin", framework, "Release", "net11.0", framework + ".dll"), app_dir)
        os.remove(os.path.join(app_dir, scene.app + ".deps.json"))
        dump = os.path.join(work, name + ".ppm")
        arguments = f"1 --offscreen {scene_arguments(name)} --size {WIDTH}x{HEIGHT} --dump {dump}"
        run = subprocess.run(["dotnet", scene.app + ".dll"] + arguments.replace(GUEST_PAGES, HOST_PAGES).split(), cwd=app_dir,
                             capture_output=True, text=True, timeout=300)
        output = run.stdout + run.stderr
        if run.returncode != 0 or not os.path.exists(dump):
            print(f"gpu-harness: {name}: {scene.app} exited with {run.returncode}:\n{output}")
            failures += 1
            continue
        width, height, pixels = read_ppm(dump)
        write_png(reference_path(name), width, height, pixels)
        manifest["scenes"][name] = {"command": f"{scene.app} {arguments.replace(dump, 'FILE')}", "size": [width, height],
                                    "sha256": pixels_digest(pixels), "renderer": device}
        print(f"gpu-harness: {name}: {os.path.relpath(reference_path(name), ROOT)} ({os.path.getsize(reference_path(name)) // 1024} KiB) "
              f"by {device['device']}, {device['driver']}")
    manifest["size"] = [WIDTH, HEIGHT]
    with open(manifest_path, "w") as f:
        json.dump(manifest, f, indent=2, sort_keys=True)
        f.write("\n")
    return 1 if failures else 0


# ---- Preflight.

def preflight():
    """Whether this host can run the Venus tests: None if so, else why not."""
    if not os.access("/dev/kvm", os.W_OK):
        return "no KVM (/dev/kvm is missing or not writable)"
    nodes = [n for n in sorted(glob.glob("/dev/dri/renderD*")) if os.access(n, os.R_OK | os.W_OK)]
    if not nodes:
        return "no GPU render node (/dev/dri/renderD*) to open"
    try:
        devices = subprocess.run(["qemu-system-x86_64", "-device", "virtio-gpu-gl-pci,help"], capture_output=True, text=True, timeout=30).stdout
        displays = subprocess.run(["qemu-system-x86_64", "-display", "help"], capture_output=True, text=True, timeout=30).stdout
    except (OSError, subprocess.TimeoutExpired) as e:
        return f"no usable qemu-system-x86_64 ({e})"
    if "venus=" not in devices:
        return "QEMU's virtio-gpu-gl-pci has no Venus (its `venus` property is missing)"
    if "egl-headless" not in displays:
        return "QEMU has no egl-headless display"
    return None


# ---- Host load: what else keeps the host's GPU and CPUs busy while the guest measures.

def amdgpu_busy_files():
    """gpu_busy_percent of each GPU with one, the largest VRAM first (the discrete card Venus uses)."""
    cards = []
    for busy in glob.glob("/sys/class/drm/card[0-9]*/device/gpu_busy_percent"):
        device = os.path.dirname(busy)
        try:
            with open(os.path.join(device, "mem_info_vram_total")) as f:
                vram = int(f.read())
        except (OSError, ValueError):
            vram = 0
        cards.append((vram, busy))
    return [busy for _, busy in sorted(set(cards), reverse=True)]


def _cpu_times():
    with open("/proc/stat") as f:
        fields = [int(v) for v in f.readline().split()[1:]]
    idle = fields[3] + fields[4]
    return sum(fields), idle


class HostLoad:
    """Samples the host GPU's busy percentage and the host CPUs' use."""

    def __init__(self):
        self.files = amdgpu_busy_files()

    def gpu_busy(self):
        try:
            with open(self.files[0]) as f:
                return int(f.read())
        except (IndexError, OSError, ValueError):
            return None

    def measure(self, seconds=1.0, interval=0.1):
        """Mean host GPU busy % and CPU use % over `seconds` (with the guest idle, this is everyone else's load)."""
        samples = []
        total0, idle0 = _cpu_times()
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            busy = self.gpu_busy()
            if busy is not None:
                samples.append(busy)
            time.sleep(interval)
        total1, idle1 = _cpu_times()
        cpu = 100.0 * (1 - (idle1 - idle0) / max(total1 - total0, 1))
        return {"gpu_busy_percent": round(sum(samples) / len(samples), 1) if samples else None, "cpu_percent": round(cpu, 1)}


def quiet(load, needs="gpu"):
    """Whether a metric measured under `load` is comparable with a baseline: the host's CPUs, and for "gpu" its GPU, mostly idle."""
    if load is None:
        return False
    gpu = load["gpu_busy_percent"]
    return load["cpu_percent"] <= QUIET_CPU_PERCENT and (needs != "gpu" or gpu is None or gpu <= QUIET_GPU_PERCENT)


QUIET_GPU_PERCENT = 10
QUIET_CPU_PERCENT = 50


# ---- Environment.

def _version(command, pattern):
    try:
        out = subprocess.run(command, capture_output=True, text=True, timeout=30).stdout
    except (OSError, subprocess.TimeoutExpired):
        return None
    match = re.search(pattern, out)
    return match.group(1) if match else None


def environment():
    """What the measurements depend on. The first four must match a baseline's for its latencies to be judged."""
    device = host_vulkan_device() or {}
    with open("/proc/cpuinfo") as f:
        cpu = next((line.split(":", 1)[1].strip() for line in f if line.startswith("model name")), None)
    return {
        "host_gpu": device.get("device"),
        "driver": device.get("driver"),
        "qemu": _version(["qemu-system-x86_64", "--version"], r"version (\S+)"),
        "virglrenderer": _version(["rpm", "-q", "--qf", "%{VERSION}", "virglrenderer"], r"^(\d[\w.]*)$")
                         or _version(["pkg-config", "--modversion", "virglrenderer"], r"^(\S+)"),
        "kernel": platform.release(),
        "cpu": cpu,
        "cpus": os.cpu_count(),
        "commit": _version(["git", "-C", ROOT, "rev-parse", "--short", "HEAD"], r"^(\w+)"),
    }


MATCHING_ENVIRONMENT = ("host_gpu", "driver", "qemu", "virglrenderer")


# ---- Baselines: what the Venus run measures, where in its output, and how far it may move.

class Metric(namedtuple("Metric", "name step pattern unit better ratio slack quiet")):
    """
    A measurement read from the output of the step whose command starts with `step`. It regresses when it is worse
    than the baseline by more than `ratio` times plus `slack` (in `unit`). It is judged only when what it depends on
    (`quiet`: "gpu" for the host's GPU and CPUs, "cpu" for its CPUs alone) was quiet before the step: a host saturating
    its GPU slows every frame and every fence, FIFO pacing included, without anything in the guest regressing.
    """


METRICS = [
    Metric("ring0_submit_fence_ms", "gpu bench3d", r"submit and fence, blocking: median ([\d.]+) ms", "ms", "lower", 1.5, 0.03, "cpu"),
    Metric("venus_command_reply_ms", "gpu bench3d", r"venus command and reply: median ([\d.]+) ms", "ms", "lower", 1.5, 0.03, "cpu"),
    Metric("submit_call_ms", "run vkcompute bench", r"vkQueueSubmit call \(empty command buffer\): median ([\d.]+) ms", "ms", "lower", 1.5, 0.02, "gpu"),
    Metric("fence_round_trip_ms", "run vkcompute bench", r"vkQueueSubmit \+ fence \(empty command buffer\): median ([\d.]+) ms", "ms", "lower", 1.5, 0.03, "gpu"),
    Metric("dispatch_round_trip_ms", "run vkcompute bench", r"record \+ submit \+ fence \(one dispatch\): median ([\d.]+) ms", "ms", "lower", 1.5, 0.03, "gpu"),
    Metric("copy_device_gib_s", "run vkcompute bench", r"copy 64 MiB device-local to device-local: ([\d.]+) GiB/s", "GiB/s", "higher", 1.5, 0, "gpu"),
    Metric("copy_readback_gib_s", "run vkcompute bench", r"copy 16 MiB device-local to host-visible: ([\d.]+) GiB/s", "GiB/s", "higher", 1.5, 0, "gpu"),
    # Each a few synchronous round trips; a host-visible allocation adds its blob (Tech-Debt.md S39).
    Metric("host_visible_buffer_ms", "run vkcompute memory", r"host-visible 4 KiB buffer: create\+allocate\+bind\+map median ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "cpu"),
    Metric("host_visible_free_ms", "run vkcompute memory", r"host-visible 4 KiB buffer: .*?free\+destroy median ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "cpu"),
    Metric("device_local_buffer_ms", "run vkcompute memory", r"device-local 4 KiB buffer: create\+allocate\+bind median ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "cpu"),
    Metric("frame_app_thread_ms", "run triangle 3 --check", r"triangle: frame \d+: acquire [\d.]+ ms, record ([\d.]+) ms, submit ([\d.]+) ms, present ([\d.]+) ms",
           "ms", "lower", 1.5, 0.05, "gpu"),
    Metric("frame_interval_ms", "run triangle 3 --check", r"swapchain 1280x800 \(blob scanout\): \d+ frames shown, interval ([\d.]+) ms", "ms", "lower", 1.0, 0.6, "gpu"),
    Metric("frame_interval_sd_ms", "run triangle 3 --check", r"swapchain 1280x800 \(blob scanout\): .*?interval [\d.]+ ms \(sd ([\d.]+)", "ms", "lower", 2.0, 0.5, "gpu"),
    Metric("present_to_shown_ms", "run triangle 3 --check", r"swapchain 1280x800 \(blob scanout\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.0, 3.0, "gpu"),
    Metric("show_ms", "run triangle 3 --check", r"swapchain 1280x800 \(blob scanout\): .*?show ([\d.]+) ms", "ms", "lower", 2.0, 0.5, "gpu"),
    # A frame on an idle swapchain: shown as soon as it is rendered (Tech-Debt.md S41).
    Metric("present_to_shown_on_change_ms", "run triangle 3 --every 100", r"swapchain 1280x800 \(blob scanout\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.5, 1.0, "gpu"),
    Metric("present_to_shown_mailbox_ms", "run triangle 3 --mailbox", r"swapchain 1280x800 \(blob scanout, mailbox\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.5, 1.0, "gpu"),
    Metric("mailbox_interval_ms", "run triangle 3 --mailbox", r"swapchain 1280x800 \(blob scanout, mailbox\): .*?interval ([\d.]+) ms", "ms", "lower", 1.0, 0.6, "gpu"),
    # The GPU's own time per frame, from timestamps around each frame's commands (GPU-Perf-Plan.md F0).
    Metric("gpu_frame_cubes_ms", "run cubes 3 --check", r"cubes: frame \d+: .*?, gpu ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "gpu"),
    Metric("gpu_frame_text3d_ms", "run text3d 3 --check", r"text3d: frame \d+: .*?, gpu ([\d.]+) ms", "ms", "lower", 1.5, 0.2, "gpu"),
    # A continuous app that waits for each frame to be shown before drawing the next (GPU-Perf-Plan.md F3).
    Metric("present_to_shown_paced_ms", "run triangle 3 --paced", r"swapchain 1280x800 \(blob scanout\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.5, 1.0, "gpu"),
    # Presents that say what changed (GPU-Perf-Plan.md F4): the triangle's square, about half the screen.
    Metric("show_damage_ms", "run triangle 3 --damage", r"swapchain 1280x800 \(blob scanout\): .*?show ([\d.]+) ms", "ms", "lower", 2.0, 0.5, "gpu"),
    Metric("copy_path_damage_rows_ms", "run triangle 3 --damage", r"swapchain 1280x800 \(copy\): .*?copying rows ([\d.]+) ms", "ms", "lower", 2.0, 0.2, "gpu"),
    Metric("copy_path_rows_ms", "run triangle 3 --check", r"swapchain 1280x800 \(copy\): .*?copying rows ([\d.]+) ms", "ms", "lower", 2.0, 0.2, "gpu"),
]


def measure(metric, output):
    """The metric's value in a step's output: the last match (a steady report); several groups add up. None if absent."""
    matches = re.findall(metric.pattern, output)
    if not matches:
        return None
    last = matches[-1]
    return round(sum(float(g) for g in (last if isinstance(last, tuple) else (last,))), 4)


def describe(metric):
    """The metric's rule in words, kept beside its baseline value."""
    worse = f"above {metric.ratio}x the baseline + {metric.slack} {metric.unit}" if metric.better == "lower" \
        else f"below the baseline / {metric.ratio} - {metric.slack} {metric.unit}"
    when = f"judged when the host's GPU was at most {QUIET_GPU_PERCENT}% and its CPUs {QUIET_CPU_PERCENT}% busy before the step" \
        if metric.quiet == "gpu" else f"judged when the host's CPUs were at most {QUIET_CPU_PERCENT}% busy before the step"
    return f"regresses {worse}; {when}; from `{metric.step}`"


def judge(metric, value, baseline_value):
    """None when within bounds, else what is wrong."""
    if metric.better == "lower":
        limit = baseline_value * metric.ratio + metric.slack
        return None if value <= limit else f"{value} {metric.unit}, more than {limit:.3f} (baseline {baseline_value})"
    limit = baseline_value / metric.ratio - metric.slack
    return None if value >= limit else f"{value} {metric.unit}, less than {limit:.3f} (baseline {baseline_value})"


def judge_run(measured, baseline):
    """Judges a run's measurements against a baseline; returns (failures, notes). Nothing is judged when a metric is missing from either."""
    failures, notes = [], []
    differing = [k for k in MATCHING_ENVIRONMENT if baseline["environment"].get(k) != measured["environment"].get(k)]
    if differing:
        notes.append("environment differs from the baseline's (" + ", ".join(
            f"{k}: {baseline['environment'].get(k)} -> {measured['environment'].get(k)}" for k in differing)
            + "): only the always-judged metrics count; record a new baseline (`dotnet build -t:GpuBaseline`)")
    for metric in METRICS:
        entry, base = measured["metrics"].get(metric.name), baseline["metrics"].get(metric.name)
        if entry is None or base is None:
            continue
        load = entry.get("host_load") or {}
        if differing or not quiet(entry.get("host_load"), metric.quiet):
            why = "environment differs" if differing else "host load not measured" if not load \
                else f"host GPU {load.get('gpu_busy_percent')}% busy, CPUs {load.get('cpu_percent')}%"
            notes.append(f"{metric.name}: {entry['value']} {metric.unit} (baseline {base['value']}): not judged, {why}")
            continue
        problem = judge(metric, entry["value"], base["value"])
        if problem:
            failures.append(f"{metric.name} regressed: {problem}")
        else:
            notes.append(f"{metric.name}: {entry['value']} {metric.unit} (baseline {base['value']}): ok")
    return failures, notes


def record_baseline(path):
    with open(path) as f:
        measured = json.load(f)
    loud = [name for name, entry in measured["metrics"].items() if not entry.get("quiet", False)]
    missing = [m.name for m in METRICS if m.name not in measured["metrics"]]
    if (loud or missing) and os.environ.get("FORCE") != "1":
        print("gpu-harness: not recorded: " + "; ".join(
            ([f"the host was busy while measuring {', '.join(loud)}"] if loud else [])
            + ([f"the run did not measure {', '.join(missing)} (a full `dotnet build -t:VenusTest` does)"] if missing else []))
            + "; measure again, or FORCE=1")
        return 1
    for metric in METRICS:
        if metric.name in measured["metrics"]:
            measured["metrics"][metric.name]["rule"] = describe(metric)
    with open(BASELINE_FILE, "w") as f:
        json.dump(measured, f, indent=2, sort_keys=True)
        f.write("\n")
    print(f"gpu-harness: {os.path.relpath(BASELINE_FILE, ROOT)} now holds the run of {measured['recorded']} "
          f"({len(measured['metrics'])} metrics, {measured['environment']['host_gpu']}, {measured['environment']['driver']})")
    return 0


def self_test():
    """The comparison, the PNG codec and the baseline rules on synthetic images and numbers (part of `dotnet build -t:Unit`)."""
    import tempfile
    width, height = 64, 40

    def image(edge, line=True, noise=0):
        pixels = bytearray()
        for y in range(height):
            for x in range(width):
                colour = (200, 40, 40) if x < edge else (16, 18, 28)
                if line and x == 50:
                    colour = (250, 250, 250)                    # a 1-pixel feature
                pixels += bytes(min(255, c + noise) for c in colour)
        return width, height, bytes(pixels)

    reference = image(20)
    checks = {
        "identical images match exactly": compare(reference, reference, EXACT)[0].passed,
        "a rounding difference passes RASTER, not EXACT": compare(image(20, noise=1), reference, RASTER)[0].passed
                                                          and not compare(image(20, noise=1), reference, EXACT)[0].passed,
        "an edge moved by a pixel is excused": compare(image(21), reference, RASTER)[0].passed,
        "an edge moved by three pixels is not": not compare(image(23), reference, RASTER)[0].passed,
        "a missing 1-pixel line is not excused": not compare(image(20, line=False), reference, RASTER)[0].passed,
        "a size mismatch fails": not compare((width - 1, height, reference[2][:(width - 1) * height * 3]), reference, RASTER)[0].passed,
    }
    with tempfile.TemporaryDirectory() as work:
        path = os.path.join(work, "round-trip.png")
        write_png(path, *image(20, noise=7))
        checks["PNG round trip"] = read_png(path) == image(20, noise=7)
    metric = Metric("m", "s", r"m ([\d.]+)", "ms", "lower", 1.5, 0.03, "gpu")
    rate = Metric("r", "s", r"r ([\d.]+)", "GiB/s", "higher", 1.5, 0, "cpu")
    environment_ = {k: "x" for k in MATCHING_ENVIRONMENT}
    base = {"environment": environment_, "metrics": {"m": {"value": 0.1}, "r": {"value": 30.0}}}

    def run(m, r, gpu_busy, env=environment_):
        load = {"gpu_busy_percent": gpu_busy, "cpu_percent": 5}
        return {"environment": env, "metrics": {"m": {"value": m, "host_load": load}, "r": {"value": r, "host_load": load}}}

    saved = METRICS[:]
    METRICS[:] = [metric, rate]
    try:
        checks["measure reads the last match"] = measure(metric, "m 0.2\nm 0.12\n") == 0.12
        checks["a quiet run within bounds passes"] = judge_run(run(0.17, 21.0, 3), base)[0] == []
        checks["a quiet regression fails"] = len(judge_run(run(0.2, 19.0, 3), base)[0]) == 2
        checks["a busy GPU excuses only what depends on it"] = len(judge_run(run(5.0, 1.0, 90), base)[0]) == 1
        checks["another driver is not judged"] = judge_run(run(5.0, 1.0, 3, dict(environment_, driver="y")), base)[0] == []
    finally:
        METRICS[:] = saved
    failed = [name for name, ok in checks.items() if not ok]
    print(f"gpu-harness: self-test: {len(checks) - len(failed)} of {len(checks)} checks pass" + (f"; FAILED: {failed}" if failed else ""))
    return 1 if failed else 0


def main():
    args = sys.argv[1:]
    if not args:
        print(__doc__)
        return 2
    if args[0] == "preflight":
        reason = preflight()
        if reason:
            print(f"venus-test: SKIPPED: {reason}. The Venus tests need KVM, a host GPU's render node and QEMU with Venus (GPU-Plan.md §5.1).")
            return SKIP
        return 0
    if args[0] == "references":
        names = args[1:] or list(SCENES)
        unknown = [n for n in names if n not in SCENES]
        if unknown:
            print(f"gpu-harness: no scene {unknown}; scenes: {', '.join(SCENES)}")
            return 2
        return render_references(names)
    if args[0] == "self-test":
        return self_test()
    if args[0] == "compare" and len(args) == 3:
        return 1 if check_capture(os.path.basename(args[1]).split(".")[0], args[2], args[1]) else 0
    if args[0] == "baseline" and len(args) in (2, 3) and args[1] == "record":
        return record_baseline(args[2] if len(args) == 3 else os.path.join(OUTPUT_DIR, "measured.json"))
    print(__doc__)
    return 2


if __name__ == "__main__":
    sys.exit(main())
