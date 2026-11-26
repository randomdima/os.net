#!/usr/bin/env python3
"""Boots the normal os.net image and drives the kernel shell over serial (OS-Plan.md section 9, layer 4).

    system-test.py <image.iso> [--uefi] [--timeout=SECONDS] [--log=FILE] [--disk=FILE]

Each step waits for the shell prompt, sends a command, and checks the reply. The run passes only if every
check holds and `poweroff` makes QEMU exit through isa-debug-exit with the success status.
"""
import os
import select
import socket
import subprocess
import sys
import time
import urllib.request

PROMPT = b"os.net> "

IL_PROMPT = b"il> "

HTTPD_GUEST_PORT = 8080


def http_get(host_port, path):
    with urllib.request.urlopen(f"http://127.0.0.1:{host_port}{path}", timeout=120) as response:
        return response.read().decode()


def query_httpd(host_port):
    """Host to guest through QEMU's port forward: two pages, then /quit ends the app. Returns failures."""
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


# (command, substrings that must appear in its output[, prompt that follows[, (output marker, host action)]])
# A host action runs once the marker is printed and returns a list of failures.
STEPS = [
    ("help", ["poweroff", "threads"]),
    ("echo system test 123", ["system test 123"]),
    ("mem", ["KiB free of", "collections"]),
    ("gc", ["freed", "live"]),
    ("threads", ["threads,", "context switches"]),
    ("uptime", ["up ", " s"]),
    ("pci", ["8086:29c0", "1af4:1042", "1af4:1041"]),
    ("net", ["address 10.0.2.15", "gateway 10.0.2.2"]),
    ("ping 10.0.2.2", ["reply from 10.0.2.2: seq 1"]),
    ("host localhost", ["localhost has address 127.0.0.1"]),
    ("run smoke", ["smoke exited with 0"]),
    ("run objects", ["objects exited with 0"]),
    ("run hello", ["Hello from IL on os.net!", "42", "hello exited with 0"]),
    ("run threads", ["threads exited with 0"]),
    ("run tasks", ["tasks exited with 0"]),
    ("run httpd", ["GET /status", "GET /quit", "httpd exited with 3"], PROMPT, (b"listening on port", query_httpd)),
    ("run shell", ["os.net IL shell"], IL_PROMPT),
    ("apps", ["hello", "shell", "tasks", "diskhello"], IL_PROMPT),
    ("run hello", ["Hello from IL on os.net!", "hello exited with 0"], IL_PROMPT),
    ("run fault", ["Unhandled exception: System.InvalidOperationException: deliberate failure",
                   "at OsNet.Apps.Fault.Program.Fail(System.Int32)", "fault exited with 255"], IL_PROMPT),
    ("time", [" UTC"], IL_PROMPT),
    ("ls /disk", ["docs/", "readme.txt", "52 B"], IL_PROMPT),
    ("cat /disk/readme.txt", ["os.net data disk", "Read through virtio-blk and FAT32."], IL_PROMPT),
    ("cat /disk/missing.txt", ["cat: "], IL_PROMPT),
    ("run primes", ["on 4 CPUs", "parallel:", "primes exited with 0"], IL_PROMPT),
    ("run diskhello", ["Hello from diskhello, loaded from the disk!", "diskhello exited with 7"], IL_PROMPT),
    ("exit", ["shell exited with 0"]),
    ("nonsense", ["unknown command: nonsense"]),
]

OVMF_CANDIDATES = ["/usr/share/edk2/ovmf/OVMF.stateless.fd", "/usr/share/ovmf/OVMF.fd", "/usr/share/qemu/OVMF.fd"]


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    options = dict(a[2:].split("=", 1) if "=" in a else (a[2:], "1") for a in sys.argv[1:] if a.startswith("--"))
    if len(args) != 1:
        print(__doc__)
        return 2
    timeout = float(options.get("timeout", "120"))

    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        host_port = probe.getsockname()[1]
    command = ["qemu-system-x86_64", "-machine", "q35", "-cpu", "max", "-m", "512M", "-smp", "4", "-cdrom", args[0], "-boot", "order=d",
               "-display", "none", "-monitor", "none", "-serial", "stdio", "-no-reboot",
               "-device", "isa-debug-exit,iobase=0xf4,iosize=0x04",
               "-netdev", f"user,id=net0,hostfwd=tcp:127.0.0.1:{host_port}-:{HTTPD_GUEST_PORT}", "-device", "virtio-net-pci,netdev=net0,disable-legacy=on"]
    command += ["-accel", "kvm"] if os.access("/dev/kvm", os.W_OK) else ["-accel", "tcg"]
    if "disk" in options:
        command += ["-drive", f"file={options['disk']},if=none,id=disk0,format=raw,snapshot=on",
                    "-device", "virtio-blk-pci,drive=disk0,disable-legacy=on"]
    if "uefi" in options:
        firmware = os.environ.get("OVMF") or next((p for p in OVMF_CANDIDATES if os.path.exists(p)), None)
        if firmware is None:
            print("system-test: no OVMF firmware found; set OVMF=<path>")
            return 2
        command += ["-bios", firmware]

    qemu = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    deadline = time.monotonic() + timeout
    transcript = bytearray()

    def read_until(marker):
        start = len(transcript)
        while marker not in transcript[start:]:
            remaining = deadline - time.monotonic()
            if remaining <= 0 or qemu.poll() is not None:
                return None
            ready, _, _ = select.select([qemu.stdout], [], [], min(remaining, 0.5))
            if ready:
                chunk = os.read(qemu.stdout.fileno(), 4096)
                if not chunk:
                    return None
                transcript.extend(chunk)
        return transcript[start:].decode("ascii", "replace").replace("\r", "")

    def send(line):
        qemu.stdin.write(line.encode() + b"\r")
        qemu.stdin.flush()

    failures = []
    if read_until(PROMPT) is None:
        failures.append("no shell prompt after boot")
    else:
        for step, expected, *rest in STEPS:
            prompt = rest[0] if rest else PROMPT
            action = rest[1] if len(rest) > 1 else None
            send(step)
            output = ""
            if action is not None:
                marker, run = action
                before = read_until(marker)
                if before is None:
                    failures.append(f"{step!r}: no {marker!r}")
                    break
                failures += [f"{step!r}: {f}" for f in run(host_port)]
                output = before
            after = read_until(prompt)
            output = None if after is None else output + after
            if output is None:
                failures.append(f"{step!r}: no prompt after the command")
                break
            missing = [e for e in expected if e not in output]
            print(f"system-test: {step!r} {'ok' if not missing else 'FAILED'}")
            if missing:
                failures.append(f"{step!r}: missing {missing}")

    if not failures:
        send("poweroff")
    else:
        qemu.kill()                         # no clean shutdown to wait for after a failed step
    try:
        status = qemu.wait(timeout=max(deadline - time.monotonic(), 1))
    except subprocess.TimeoutExpired:
        qemu.kill()
        status = None
        failures.append("QEMU did not exit")
    transcript.extend(qemu.stdout.read() or b"")
    if not failures and status != 33:
        failures.append(f"QEMU exit status {status}, expected 33 (isa-debug-exit success)")

    if "log" in options:
        with open(options["log"], "wb") as log:
            log.write(bytes(transcript))
    for failure in failures:
        print("system-test: FAIL:", failure)
    print("system-test:", "PASS" if not failures else "FAIL")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
