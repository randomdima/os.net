#!/usr/bin/env python3
"""Summarises a profile from a serial log (dotnet build -t:Kernel -p:Profile=1, -t:NetBench -p:Profile=1) by category and function.

    profile-report.py <serial.log> <osnet-kernel.elf> [--top=N]

Reads the sampled stacks ("profile-stack: COUNT | FRAME | FRAME | FRAME"; kernel addresses are resolved with
llvm-symbolizer, JIT-compiled methods arrive named), puts each sample's innermost frame in a category (CATEGORIES:
JIT-compiled code, runtime helpers, GC, the JIT, the engine, locks, ...), and sums them per function at each depth:
where the CPU was, its caller, and the caller's caller. Percentages are of busy samples (all but the idle loop's halt).
"""
import collections
import re
import subprocess
import sys

IDLE = ("osnet_enable_interrupts_and_halt", "osnet_halt_forever")

# Innermost frame -> category, first match wins (Runtime-Perf-Plan.md S0). Kernel symbols are ILC's mangled names,
# RyuJIT's and the GC's are C++.
CATEGORIES = [
    ("JIT-compiled code", r"^\[jit\] "),
    ("allocation (helpers, slow path)", r"^RhpNew|^RhNew|GcEnvironment__Allocate|GcHeap__Allocate|AllocateObject"),
    ("GC (collection, roots, suspension)", r"gc_heap|GCHeap|^WKS::|^SVR::|GCToEEInterface|GCToOSInterface|CFinalize|HndScan|^Ref_|_Runtime_Gc|card_table"),
    ("runtime helpers (dispatch, casts, barriers, statics, EH)",
     r"^Rhp|^Rh[A-Z]|TypeCast__|_Execution_Statics__|GenericVirtualLookup|VirtualInvokeStub|Unwinding_|ExceptionHandling|^osnet_jit_"),
    ("locks and spinning", r"KernelLock|SpinLock|^osnet_pause$|^osnet_(save|restore)_flags|InterruptGuard|Threading_Lock__|Monitor__|WaitQueue|_Synchronization"),
    ("JIT compiler (RyuJIT)", r"^JitCompileMethod$|::|\("),
    ("engine (JIT host, type system, metadata, code cache, loading)",
     r"^OsNet_TypeSystem_|^OsNet_Compiler_|^OsNet_MetadataTransform|^System_Reflection_Metadata_|_Kernel_Execution_"),
    ("kernel memory (native and code heaps, frames, copies)", r"NativeHeap|CodeHeap|PhysicalMemory|KernelAddressSpace|PageTables|MemoryOps|^osnet_mem|^mem(move|set|cpy)$"),
    ("scheduler, interrupts, timer", r"Scheduler|PoolScheduling|_Threading_|Interrupt|_Time_|LocalApic|_Smp_|^osnet_thread|^osnet_isr|^osnet_interrupt|IoApic|Tlb"),
    ("log and console", r"Diagnostics_Log|Serial|_Console_"),
    ("kernel-world CoreLib (collections, strings)", r"^S_P_CoreLib_|^System_"),
    ("code-heap stubs (precode, call counting)", r"^\?\?$"),
]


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
        print("profile-report: no profile in the log (run with -p:Profile=1)")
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

    rules = [(title, re.compile(pattern)) for title, pattern in CATEGORIES]

    def category(function):
        return next((title for title, rule in rules if rule.search(function)), "other")

    levels = [collections.Counter() for _ in range(3)]
    categories = collections.Counter()
    uncategorised = collections.Counter()
    idle = 0
    for count, frames in stacks:
        names = [name(level, f) for level, f in enumerate(frames)]
        if names[0] in IDLE:
            idle += count
            continue
        for level, n in enumerate(names):
            levels[level][n] += count
        categories[category(names[0])] += count
        if category(names[0]) == "other":
            uncategorised[names[0]] += count
    busy = max(total - idle, 1)
    print(f"{total} samples: {idle} idle, {busy} busy\n")
    print("## By category (innermost frame)\n")
    print("| samples | % busy | category |")
    print("|---:|---:|---|")
    for title, count in categories.most_common():
        print(f"| {count} | {100 * count / busy:.1f} | {title} |")
    if uncategorised:
        print(f"\nOther: {', '.join(f'`{f[:80]}` {c}' for f, c in uncategorised.most_common(5))}")
    print()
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
