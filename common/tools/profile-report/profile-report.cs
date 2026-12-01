#!/usr/bin/env -S dotnet run --file
// Summarises a profile from a serial log (dotnet build -t:Kernel -p:Profile=1, -t:NetBench -p:Profile=1) by category and
// function.
//
//   common/tools/profile-report/profile-report.cs <serial.log> <osnet-kernel.elf> [--top=N]
//
// Reads the sampled stacks ("profile-stack: COUNT | FRAME | FRAME | FRAME"; kernel addresses are resolved with
// llvm-symbolizer, JIT-compiled methods arrive named), puts each sample's innermost frame in a category (Categories:
// JIT-compiled code, runtime helpers, GC, the JIT, the engine, locks, ...), and sums them per function at each depth:
// where the CPU was, its caller, and the caller's caller. Percentages are of busy samples (all but the idle loop's halt).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

const string Usage = "usage: profile-report.cs <serial.log> <osnet-kernel.elf> [--top=N]";
string[] idleFunctions = ["osnet_enable_interrupts_and_halt", "osnet_halt_forever"];

// Innermost frame -> category, first match wins (Runtime-Perf-Plan.md S0). Kernel symbols are ILC's mangled names,
// RyuJIT's and the GC's are C++.
(string Title, Regex Rule)[] categories =
[
    ("JIT-compiled code", new(@"^\[jit\] ")),
    ("allocation (helpers, slow path)", new("^RhpNew|^RhNew|GcEnvironment__Allocate|GcHeap__Allocate|AllocateObject")),
    ("GC (collection, roots, suspension)", new("gc_heap|GCHeap|^WKS::|^SVR::|GCToEEInterface|GCToOSInterface|CFinalize|HndScan|^Ref_|_Runtime_Gc|card_table")),
    ("runtime helpers (dispatch, casts, barriers, statics, EH)",
     new("^Rhp|^Rh[A-Z]|TypeCast__|_Execution_Statics__|GenericVirtualLookup|VirtualInvokeStub|Unwinding_|ExceptionHandling|^osnet_jit_")),
    ("locks and spinning", new(@"KernelLock|SpinLock|^osnet_pause$|^osnet_(save|restore)_flags|InterruptGuard|Threading_Lock__|Monitor__|WaitQueue|_Synchronization")),
    ("JIT compiler (RyuJIT)", new(@"^JitCompileMethod$|::|\(")),
    ("engine (JIT host, type system, metadata, code cache, loading)",
     new("^OsNet_TypeSystem_|^OsNet_Compiler_|^OsNet_MetadataTransform|^System_Reflection_Metadata_|_Kernel_Execution_")),
    ("kernel memory (native and code heaps, frames, copies)", new("NativeHeap|CodeHeap|PhysicalMemory|KernelAddressSpace|PageTables|MemoryOps|^osnet_mem|^mem(move|set|cpy)$")),
    ("scheduler, interrupts, timer", new("Scheduler|PoolScheduling|_Threading_|Interrupt|_Time_|LocalApic|_Smp_|^osnet_thread|^osnet_isr|^osnet_interrupt|IoApic|Tlb")),
    ("log and console", new("Diagnostics_Log|Serial|_Console_")),
    ("kernel-world CoreLib (collections, strings)", new("^S_P_CoreLib_|^System_")),
    ("code-heap stubs (precode, call counting)", new(@"^\?\?$")),
];

string[] positional = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();
var options = args.Where(a => a.StartsWith("--", StringComparison.Ordinal) && a.Contains('='))
    .Select(a => a[2..].Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
if (positional.Length != 2)
{
    Console.WriteLine(Usage);
    return 2;
}
int top = int.Parse(options.GetValueOrDefault("top", "40"), CultureInfo.InvariantCulture);
var ascii = Encoding.GetEncoding("us-ascii", EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("�"));
string log = File.ReadAllText(positional[0], ascii);

var header = Regex.Match(log, @"^profile: (\d+) samples$", RegexOptions.Multiline);
if (!header.Success)
{
    Console.WriteLine("profile-report: no profile in the log (run with -p:Profile=1)");
    return 1;
}
long total = long.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
var stacks = Regex.Matches(log, @"^profile-stack: (\d+) \| (.+)$", RegexOptions.Multiline)
    .Select(m => (Count: long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Frames: m.Groups[2].Value.Split(" | ")))
    .ToList();

// Resolve every kernel address once. Frames after the first are return addresses: look up the byte before.
var lookups = stacks.SelectMany(s => s.Frames.Select((Frame, Level) => (Level, Frame)))
    .Where(f => f.Frame.StartsWith("0x", StringComparison.Ordinal)).Distinct()
    .OrderBy(f => f.Level).ThenBy(f => f.Frame, StringComparer.Ordinal).ToList();
string symbolizerInput = string.Join('\n', lookups.Select(f => f.Level == 0
    ? f.Frame
    : "0x" + (ulong.Parse(f.Frame[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) - 1).ToString("x", CultureInfo.InvariantCulture)));
string[] symbolized = Symbolize(positional[1], symbolizerInput);
var resolved = new Dictionary<(int, string), string>();
for (int i = 0; i < lookups.Count && 2 * i < symbolized.Length; i++)
    resolved[lookups[i]] = symbolized[2 * i];                   // GNU style: function, then file:line

var levels = new[] { new Counter(), new Counter(), new Counter() };
var byCategory = new Counter();
var uncategorised = new Counter();
long idle = 0;
foreach (var (count, frames) in stacks)
{
    string[] names = frames.Select((frame, level) => Name(level, frame)).ToArray();
    if (idleFunctions.Contains(names[0]))
    {
        idle += count;
        continue;
    }
    for (int level = 0; level < names.Length && level < levels.Length; level++)
        levels[level].Add(names[level], count);
    string category = Category(names[0]);
    byCategory.Add(category, count);
    if (category == "other")
        uncategorised.Add(names[0], count);
}

long busy = Math.Max(total - idle, 1);
var output = new StringBuilder();
output.Append($"{total} samples: {idle} idle, {busy} busy\n\n");
output.Append("## By category (innermost frame)\n\n");
output.Append("| samples | % busy | category |\n|---:|---:|---|\n");
foreach (var (title, count) in byCategory.MostCommon())
    output.Append($"| {count} | {Percent(count)} | {title} |\n");
if (uncategorised.Any)
    output.Append($"\nOther: {string.Join(", ", uncategorised.MostCommon().Take(5).Select(e => $"`{Clip(e.Key, 80)}` {e.Count}"))}\n");
output.Append('\n');
string[] titles = ["Where the CPU was", "Caller", "Caller's caller"];
for (int level = 0; level < levels.Length; level++)
{
    output.Append($"## {titles[level]}\n\n");
    output.Append("| samples | % busy | function |\n|---:|---:|---|\n");
    foreach (var (function, count) in levels[level].MostCommon().Take(top))
        output.Append($"| {count} | {Percent(count)} | `{Clip(function, 150)}` |\n");
    output.Append('\n');
}
Console.Out.Write(output.ToString());
return 0;

string Name(int level, string frame) =>
    frame.StartsWith("jit:", StringComparison.Ordinal) ? "[jit] " + frame[4..] : resolved.GetValueOrDefault((level, frame), frame);

string Category(string function) => categories.FirstOrDefault(c => c.Rule.IsMatch(function)).Title ?? "other";

string Percent(long count) => (100.0 * count / busy).ToString("F1", CultureInfo.InvariantCulture);

static string Clip(string text, int length) => text.Length > length ? text[..length] : text;

static string[] Symbolize(string elf, string input)
{
    var start = new ProcessStartInfo("llvm-symbolizer")
    {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
    };
    foreach (string argument in new[] { "--obj=" + elf, "--functions=linkage", "--no-inlines", "--output-style=GNU" })
        start.ArgumentList.Add(argument);
    using var symbolizer = Process.Start(start)!;
    var reading = symbolizer.StandardOutput.ReadToEndAsync();
    symbolizer.StandardInput.Write(input);
    symbolizer.StandardInput.Close();
    string text = reading.GetAwaiter().GetResult();
    symbolizer.WaitForExit();
    if (symbolizer.ExitCode != 0)
        throw new InvalidOperationException($"llvm-symbolizer exited {symbolizer.ExitCode}");
    return text.Split('\n') is [.. var lines, ""] ? lines : text.Split('\n');
}

/// <summary>Python's collections.Counter as used here: most common first, ties in first-seen order.</summary>
sealed class Counter
{
    private readonly Dictionary<string, long> counts = new(StringComparer.Ordinal);
    private readonly List<string> order = [];

    public bool Any => order.Count > 0;

    public void Add(string key, long count)
    {
        if (!counts.TryAdd(key, count))
            counts[key] += count;
        else
            order.Add(key);
    }

    public IEnumerable<(string Key, long Count)> MostCommon() =>
        order.Select(k => (k, counts[k])).OrderByDescending(e => e.Item2);
}
