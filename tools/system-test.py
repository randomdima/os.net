#!/usr/bin/env python3
"""Boots the normal os.net image and drives its shells over serial (OS-Plan.md section 7, system tests).

    system-test.py <image.iso> [--uefi] [--smp=N] [--timeout=SECONDS] [--log=FILE] [--disk=FILE] [--keep-disk-writes]
                   [--only=COMMAND,...] [--bench] [--isolation-bench] [--commands=CMD;CMD...] [--pcap=FILE]

Boot reaches the system host's shell. Each step sends a command at a prompt and checks the reply; the steps
crash the host's shell until the host gives up, drive the nucleus's recovery shell, start the host again from
there, and power off through the host. --only runs just the steps whose command starts with one of the given
prefixes (for iterating on one step). The run passes only if every check holds and `poweroff` makes QEMU exit
through isa-debug-exit with the success status.

--keep-disk-writes lets the guest change the disk image (by default its writes are discarded): a later run then starts
with what this one left, such as the host's JIT code cache. --pcap records the guest's network traffic. --bench measures instead (`make net-bench`, with the echo server running): boot time to the host's shell, `net bench`
against the echo server, and HTTP latency and throughput of apps/Web through the port forward. --isolation-bench
measures isolated apps (OS-Plan.md P9): start times of the same app trusted and isolated, and the per-call cost of a
copying proxy against a forwarding one; the nucleus log has each universe's memory as it is unloaded.
"""
import http.client
import os
import select
import socket
import subprocess
import statistics
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request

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


def query_web(host_port):
    """ASP.NET Core (apps/Web) through the port forward: the root page, JSON, then /quit stops the host."""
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


def web_bench(host_port, sequential=200, connections=8, seconds=10):
    """Latency of requests one at a time on a kept-alive connection, then throughput of several at once. Returns failures."""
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
        http_get(host_port, "/quit")
    except OSError as e:
        return [f"web bench: {e}"]
    return []


BENCH_STEPS = [
    ("run net bench", ["net exited with 0"]),
    ("gc reset", ["gc: "]),
    ("run web", ["web exited with 0"], PROMPT, (b"web: listening on port", web_bench)),
    ("gc", ["gc: "]),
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
    ("devices", ["1af4:1042 class 01.00.00  virtio-blk disk0", "1af4:1041 class 02.00.00  virtio-net net0"]),
    ("keys:echo typed on ps2 42", ["typed on ps2 42"]),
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
    ("run httpd", ["GET /status", "GET /quit", "httpd exited with 3"], PROMPT, (b"listening on port", query_httpd)),
    ("run web", ["web: stopped after 3 requests", "web exited with 0"], PROMPT, (b"web: listening on port", query_web)),
    ("run generichost", ["generichost: started in", "Hello, os.net (3 of 3)", "Stopping after 3 greetings",
                         "generichost: stopped", "generichost: 3 greetings", "generichost exited with 3"]),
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
    ("ls /disk", ["docs/", "readme.txt", "52 B"]),
    ("cat /disk/readme.txt", ["os.net data disk", "Read through virtio-blk and FAT32."]),
    ("cat /disk/missing.txt", ["cat: "]),
    ("run primes", ["on {smp} CPUs", "parallel:", "primes exited with 0"]),
    ("run diskhello", ["Hello from diskhello, loaded from the disk!", "diskhello exited with 7"]),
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

OVMF_CANDIDATES = ["/usr/share/edk2/ovmf/OVMF.stateless.fd", "/usr/share/ovmf/OVMF.fd", "/usr/share/qemu/OVMF.fd"]


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    options = dict(a[2:].split("=", 1) if "=" in a else (a[2:], "1") for a in sys.argv[1:] if a.startswith("--"))
    if len(args) != 1:
        print(__doc__)
        return 2
    timeout = float(options.get("timeout", "120"))
    smp = options.get("smp", "4")

    monitor_path = os.path.join(tempfile.mkdtemp(prefix="osnet-system-test-"), "monitor.sock")
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        host_port = probe.getsockname()[1]
    command = ["qemu-system-x86_64", "-machine", "q35", "-cpu", "max", "-m", "512M", "-smp", smp, "-cdrom", args[0], "-boot", "order=d",
               "-display", "none", "-monitor", f"unix:{monitor_path},server=on,wait=off", "-serial", "stdio", "-no-reboot",
               "-device", "isa-debug-exit,iobase=0xf4,iosize=0x04",
               "-netdev", f"user,id=net0,hostfwd=tcp:127.0.0.1:{host_port}-:{HTTPD_GUEST_PORT}", "-device", "virtio-net-pci,netdev=net0,disable-legacy=on"]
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

    started = time.monotonic()
    qemu = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    deadline = started + timeout
    transcript = bytearray()
    # Written as it arrives, so a hung step can be inspected while the run waits.
    log = open(options["log"], "wb") if "log" in options else None

    def read_until(marker, give_up_at=None):
        """Output up to `marker`; None on timeout, exit, or (if given) `give_up_at` appearing first."""
        start = len(transcript)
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

    def type_keys(text):
        """Types `text` and Enter on the PS/2 keyboard through QEMU's monitor (sendkey), not the serial port."""
        nonlocal monitor
        if monitor is None:
            monitor = socket.socket(socket.AF_UNIX)
            monitor.connect(monitor_path)
            monitor.settimeout(10)
            read_prompt(monitor)                            # the banner
        names = {" ": "spc", ".": "dot", "-": "minus", "/": "slash"}
        for key in [names.get(c, c) for c in text] + ["ret"]:
            monitor.sendall(f"sendkey {key} 20\n".encode())
            read_prompt(monitor)                            # keys go one at a time

    def send(line):
        if line.startswith("keys:"):
            type_keys(line[len("keys:"):])
            return
        qemu.stdin.write(line.encode() + b"\r")
        qemu.stdin.flush()

    steps = BENCH_STEPS if "bench" in options else ISOLATION_BENCH_STEPS if "isolation-bench" in options else STEPS
    if "commands" in options:                       # ad hoc commands, ';'-separated, each only waiting for the prompt
        steps = [(command, []) for command in options["commands"].split(";")]
    if "only" in options:
        prefixes = tuple(options["only"].split(","))
        steps = [s for s in steps if s[0].startswith(prefixes)]
    failures = []
    if read_until(PROMPT) is None:
        failures.append("no host shell prompt after boot")
    else:
        print(f"system-test: host shell prompt {time.monotonic() - started:.1f} s after QEMU started")
        for step, expected, *rest in steps:
            prompt = rest[0] if rest else PROMPT
            action = rest[1] if len(rest) > 1 else None
            expected = [e.format(smp=smp) for e in expected]
            send(step)
            output = ""
            if action is not None:
                marker, run = action
                before = read_until(marker, give_up_at=prompt)
                if before is None:
                    failures.append(f"{step!r}: no {marker!r}")
                    break
                action_failures = [f"{step!r}: {f}" for f in run(host_port)]
                failures += action_failures
                if action_failures:
                    break                   # the app may never return to the prompt: dump threads now
                output = before
            after = read_until(prompt)
            output = None if after is None else output + after
            if output is None:
                failures.append(f"{step!r}: no prompt after the command")
                break
            # "!text" must not appear.
            missing = [e for e in expected if (e[1:] in output if e.startswith("!") else e not in output)]
            for measured in (line for line in output.splitlines() if line.strip().startswith(("diskbench: ", "netbench: ", "gc: ", "greetclient: "))
                             or ("isolation-bench" in options or "commands" in options) and " exited with " in line):
                print(f"system-test: {measured.strip()}")
            print(f"system-test: {step!r} {'ok' if not missing else 'FAILED'}")
            if missing:
                failures.append(f"{step!r}: missing {missing}")

    if not failures:
        send("poweroff")
    else:
        # Ctrl+\ makes the kernel dump every thread's stack into the log, for diagnosing a hang.
        if qemu.poll() is None:
            deadline = time.monotonic() + 20         # first let the app report what failed
            read_until(b"\0never")
            qemu.stdin.write(b"\x1c")
            qemu.stdin.flush()
            deadline = time.monotonic() + 10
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
    if not failures and status != 33:
        failures.append(f"QEMU exit status {status}, expected 33 (isa-debug-exit success)")

    if log:
        log.write(rest)
        log.close()
    for failure in failures:
        print("system-test: FAIL:", failure)
    print("system-test:", "PASS" if not failures else "FAIL")
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
