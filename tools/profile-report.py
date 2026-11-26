#!/usr/bin/env python3
"""Summarises a profile from a serial log (make test PROFILE=1) by function.

    profile-report.py <serial.log> <osnet-kernel.elf> [--top=N]

Reads the sampled stacks ("profile-stack: COUNT | FRAME | FRAME | FRAME"; kernel addresses are resolved with
llvm-symbolizer, JIT-compiled methods arrive named) and sums them per function at each depth: where the CPU was,
its caller, and the caller's caller. Percentages are of busy samples (all but the idle loop's halt).
"""
import collections
import re
import subprocess
import sys

IDLE = ("osnet_enable_interrupts_and_halt", "osnet_halt_forever")


def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    options = dict(a[2:].split("=", 1) for a in sys.argv[1:] if a.startswith("--") and "=" in a)
    if len(args) != 2:
        print(__doc__)
        return 2
    top = int(options.get("top", "40"))
    log = open(args[0], encoding="ascii", errors="replace").read()

    header = re.search(r"^profile: (\d+) samples$", log, re.M)
    if header is None:
        print("profile-report: no profile in the log (run with PROFILE=1)")
        return 1
    total = int(header.group(1))
    stacks = [(int(count), frames.split(" | "))
              for count, frames in re.findall(r"^profile-stack: (\d+) \| (.+)$", log, re.M)]

    # Resolve every kernel address once. Frames after the first are return addresses: look up the byte before.
    lookups = sorted({(level, f) for _, frames in stacks for level, f in enumerate(frames) if f.startswith("0x")})
    symbolizer = subprocess.run(["llvm-symbolizer", f"--obj={args[1]}", "--functions=linkage", "--no-inlines",
                                 "--output-style=GNU"],
                                input="\n".join(f if level == 0 else hex(int(f, 16) - 1) for level, f in lookups),
                                capture_output=True, text=True, check=True)
    resolved = dict(zip(lookups, symbolizer.stdout.splitlines()[0::2]))   # GNU style: function, then file:line

    def name(level, frame):
        if frame.startswith("jit:"):
            return "[jit] " + frame[4:]
        return resolved.get((level, frame), frame)

    levels = [collections.Counter() for _ in range(3)]
    idle = 0
    for count, frames in stacks:
        names = [name(level, f) for level, f in enumerate(frames)]
        if names[0] in IDLE:
            idle += count
            continue
        for level, n in enumerate(names):
            levels[level][n] += count
    busy = max(total - idle, 1)
    print(f"{total} samples: {idle} idle, {busy} busy\n")
    for title, counts in zip(["Where the CPU was", "Caller", "Caller's caller"], levels):
        print(f"## {title}\n")
        print("| samples | % busy | function |")
        print("|---:|---:|---|")
        for function, count in counts.most_common(top):
            print(f"| {count} | {100 * count / busy:.1f} | `{function[:150]}` |")
        print()
    return 0


if __name__ == "__main__":
    sys.exit(main())
