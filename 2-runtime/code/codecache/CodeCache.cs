using System;
using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Execution.Caching
{
    /// <summary>
    /// The persistent JIT code cache (OS-Plan.md P8, §3.12): code is compiled relocatable, its relocations are recorded by
    /// symbol, and a later boot links it instead of compiling the method again.
    /// </summary>
    /// <remarks>
    /// <para>Every compilation is recorded (<see cref="MethodRecord"/>), so any load context can be exported as an image
    /// (<see cref="Export"/>). Images are attached per context: the boot image's own for the shared context (the ramdisk's
    /// <c>/system/osnet.jitcache</c>, made at image build time), and those the host reads from the disk (<see cref="Import"/>).
    /// The prestub asks the context's units before the JIT (<see cref="TryLink"/>).</para>
    /// <para>An image is refused whole when the kernel build, the JIT's instruction sets or the GC configuration differ; a
    /// method, when a module it depends on changed or something it names no longer resolves. Either way the JIT compiles.</para>
    /// <para>Kernel command line: <c>jitcache=off</c> links nothing (cold measurements), <c>jitcache-trace</c> logs what is
    /// refused, <c>jitcache.train</c> boots once to make the boot image's cache (no tiering; the host exports and powers off).</para>
    /// </remarks>
    internal static unsafe class CodeCache
    {
        /// <summary>The ramdisk file holding the shared context's code for the boot set.</summary>
        public const string BootImageName = "osnet.jitcache";

        /// <summary>
        /// The GC contract cached code relies on: NativeAOT's card-marking write barriers (with software write watch and card
        /// bundles), called by symbol, and conservative stack roots. Changes to either bump it.
        /// </summary>
        public const uint GcConfiguration = 0x0001_0001;

        public static bool Enabled { get; private set; } = true;
        public static bool Training { get; private set; }
        public static bool Trace { get; private set; }

        /// <summary>Methods linked from a unit, and methods the JIT compiled, since boot.</summary>
        public static long Linked, Compiled;

        private static long s_nextSite;
        private static byte[] s_engineId;
        private static uint s_isa;
        private static nint s_kernelStart, s_kernelEnd;

        /// <summary>Held while an export reads live code, and while retired code is freed.</summary>
        public static readonly System.Threading.Lock CodeLock = new System.Threading.Lock();

        [RuntimeImport("osnet_build_id"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void BuildId(byte** start, byte** end);

        [RuntimeImport("osnet_kernel_bounds"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void KernelBounds(byte** start, byte** end);

        /// <summary>From the kernel command line; before any compilation.</summary>
        public static void Configure()
        {
            Enabled = Boot.CommandLine.Option("jitcache") != "off";
            Training = Boot.CommandLine.HasFlag("jitcache.train");
            Trace = Boot.CommandLine.HasFlag("jitcache-trace");

            byte* start, end;
            BuildId(&start, &end);
            // An ELF note: name size, descriptor size, type, "GNU\0", then the descriptor (the SHA-1 lld writes).
            if (end - start < 16 + 20 || *(uint*)start != 4 || *(uint*)(start + 4) != 20)
                Panic.Halt("kernel image has no 20-byte build id");
            s_engineId = new ReadOnlySpan<byte>(start + 16, 20).ToArray();
            KernelBounds(&start, &end);
            s_kernelStart = (nint)start;
            s_kernelEnd = (nint)end;
            InstructionSetFlags isa = JitHost.InstructionSets;
            s_isa = (uint)Fnv.Hash((byte*)&isa, sizeof(InstructionSetFlags));
        }

        /// <summary>The kernel's build id: the engine's identity, which cached code is keyed to.</summary>
        public static ReadOnlySpan<byte> EngineId => s_engineId;

        public static uint IsaFingerprint => s_isa;

        public static bool InKernelImage(nint address) => address >= s_kernelStart && address < s_kernelEnd;

        public static long NextSite() => System.Threading.Interlocked.Increment(ref s_nextSite);

        /// <summary>Attaches the boot image's cache to the shared context, read in place from the ramdisk.</summary>
        public static void AttachBootImage(LoadContext shared)
        {
            Boot.LimineFile* file = Boot.BootModules.Find(BootImageName);
            if (file == null || !Enabled)
                return;
            CacheUnit unit = Attach(shared, "boot", file->Address, (long)file->Size);
            if (unit != null)
                Log.WriteLine("jitcache: boot accepted: " + unit.MethodCount.ToString() + " methods");     // whether a CPU takes it is Tech-Debt E37
        }

        /// <summary>
        /// OsNetHost_CodeCacheImport: attaches a copy of an image the host read to context <paramref name="id"/>.
        /// </summary>
        /// <returns>The number of methods it holds; -1 if refused (wrong engine, corrupt), -2 if caching is off or the context is gone.</returns>
        public static int Import(int id, char* name, int nameLength, byte* image, int length)
        {
            LoadContext context = LoadContext.Find(id);
            if (!Enabled || context == null || length <= 0)
                return -2;
            CacheUnit unit = Attach(context, new string(name, 0, nameLength), new ReadOnlySpan<byte>(image, length));
            return unit?.MethodCount ?? -1;
        }

        /// <summary>Attaches a copy of <paramref name="image"/> to <paramref name="context"/>, which owns the copy; null if refused.</summary>
        public static CacheUnit Attach(LoadContext context, string name, ReadOnlySpan<byte> image)
        {
            var copy = (byte*)context.Track(Memory.NativeHeap.Allocate((ulong)image.Length));
            image.CopyTo(new Span<byte>(copy, image.Length));
            return Attach(context, name, copy, image.Length);
        }

        private static CacheUnit Attach(LoadContext context, string name, byte* image, long length)
        {
            CacheUnit unit;
            try
            {
                byte* payload = CacheImage.Open(image, length, context.Universe.CacheKey, out int payloadLength);
                unit = new CacheUnit(name, context, payload, payloadLength);
            }
            catch (CacheFormatException e)
            {
                Log.WriteLine("jitcache: " + name + " refused: " + e.Message);
                return null;
            }
            ContextCache cache = context.Cache;
            lock (cache.Lock)
                cache.Units.Add(unit);
            if (Trace)
                Log.WriteLine("jitcache: " + name + ": " + unit.MethodCount.ToString() + " methods for " + context.Name);
            return unit;
        }

        /// <summary>Links <paramref name="method"/>'s code from one of <paramref name="owner"/>'s units, if one has it.</summary>
        public static bool TryLink(MethodDesc method, LoadContext owner, out void* code, out bool optimized)
        {
            code = null;
            optimized = false;
            if (!Enabled)
                return false;
            ContextCache cache = owner.Cache;
            CacheUnit[] units;
            lock (cache.Lock)
            {
                if (cache.Units.Count == 0)
                    return false;
                units = cache.Units.ToArray();
            }
            owner.BeginUse();
            try
            {
                foreach (CacheUnit unit in units)
                {
                    if (!unit.TryLink(method, owner, out MethodRecord record))
                        continue;
                    Keep(record, owner);
                    System.Threading.Interlocked.Increment(ref Linked);
                    code = record.Code;
                    optimized = record.Optimized;
                    return true;
                }
                return false;
            }
            finally
            {
                owner.EndUse();
            }
        }

        /// <summary>The method's current code, for a later export; replaces what it had (its tier-0 code, once optimized).</summary>
        public static void Keep(MethodRecord record, LoadContext owner)
        {
            ContextCache cache = owner.Cache;
            lock (cache.Lock)
                cache.Records[record.Method] = record;
        }

        /// <summary>The record of <paramref name="method"/>'s current code in <paramref name="owner"/>; null if none.</summary>
        public static MethodRecord RecordOf(MethodDesc method, LoadContext owner)
        {
            ContextCache cache = owner.Cache;
            lock (cache.Lock)
                return cache.Records.TryGetValue(method, out MethodRecord record) ? record : null;
        }

        /// <summary>What an export holds.</summary>
        public enum Scope
        {
            /// <summary>Every method the context has code for (an app's unit; the boot image's when training).</summary>
            All,
            /// <summary>The shared context's methods that the boot image's unit does not hold: the disk's shared unit.</summary>
            BeyondBootImage,
        }

        /// <summary>
        /// OsNetHost_CodeCacheExport: an image of context <paramref name="id"/>'s code, in native memory the host frees with
        /// <see cref="FreeExport"/>.
        /// </summary>
        /// <param name="ifChanged">Nonzero: return 0 when the methods are those of the last export of this scope.</param>
        /// <returns>The image's length; 0 if unchanged or empty; -2 if the context is gone.</returns>
        public static int Export(int id, int scope, int ifChanged, byte** image)
        {
            *image = null;
            LoadContext context = LoadContext.Find(id);
            if (context == null)
                return -2;
            *image = Export(context, (Scope)scope, ifChanged != 0, out int length);
            return length;
        }

        /// <summary>OsNetHost_CodeCacheFree.</summary>
        public static void FreeExport(byte* image) => Memory.NativeHeap.Free(image);

        /// <returns>A copy of the image; null if <paramref name="ifChanged"/> and nothing changed, or there is nothing to export.</returns>
        public static byte[] Export(LoadContext context, Scope scope, bool ifChanged)
        {
            byte* image = Export(context, scope, ifChanged, out int length);
            if (image == null)
                return null;
            byte[] copy = new ReadOnlySpan<byte>(image, length).ToArray();
            FreeExport(image);
            return copy;
        }

        /// <returns>The image in native memory (<see cref="FreeExport"/>); null and 0 if unchanged, empty or the context is gone.</returns>
        public static byte* Export(LoadContext context, Scope scope, bool ifChanged, out int length)
        {
            length = 0;
            try
            {
                context.BeginUse();         // its code stays while it is read
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            try
            {
                return ExportInUse(context, scope, ifChanged, out length);
            }
            finally
            {
                context.EndUse();
            }
        }

        private static byte* ExportInUse(LoadContext context, Scope scope, bool ifChanged, out int length)
        {
            length = 0;
            ContextCache cache = context.Cache;
            var records = new List<MethodRecord>();
            int fingerprint = 0;
            lock (CodeLock)
            {
                lock (cache.Lock)
                {
                    foreach (MethodRecord record in cache.Records.Values)
                    {
                        if (record.Uncacheable != null || scope == Scope.BeyondBootImage && record.Origin != null && record.Origin.Name == "boot")
                            continue;
                        records.Add(record);
                        fingerprint = fingerprint * 31 + record.GetHashCode();
                    }
                    if (records.Count == 0 || ifChanged && cache.LastExport.TryGetValue(scope, out int last) && last == fingerprint)
                        return null;
                    cache.LastExport[scope] = fingerprint;
                }
                ulong started = Time.Tsc.NanosecondsSinceBoot;
                byte* image = CacheImage.Write(records, out length, out int written, out int skipped);
                if (Trace)
                    Log.WriteLine("jitcache: exported " + written.ToString() + " methods of " + context.Name + " (" + (length / 1024).ToString()
                    + " KiB) in " + ((Time.Tsc.NanosecondsSinceBoot - started) / 1_000_000).ToString() + " ms; " + skipped.ToString() + " not cacheable");
                return image;
            }
        }

        /// <summary>OsNetHost_CodeCacheActivity: methods linked or compiled since boot; unchanged while the engine is quiet.</summary>
        public static long Activity() => System.Threading.Volatile.Read(ref Linked) + System.Threading.Volatile.Read(ref Compiled);

        /// <summary>OsNetHost_CodeCacheStats: one line of counts, into <paramref name="buffer"/>.</summary>
        public static int Statistics(char* buffer, int capacity)
        {
            var text = new System.Text.StringBuilder();
            text.Append("jitcache: ").Append(Enabled ? "on" : "off").Append("; linked ").Append(Linked).Append(", compiled ").Append(Compiled)
                .Append(", tier-0 freed ").Append(RetiredCode.FreedMethods).Append(" (").Append(RetiredCode.FreedBytes / 1024).Append(" KiB)");
            foreach (LoadContext context in AllContexts())
            {
                ContextCache cache = context.Cache;
                lock (cache.Lock)
                {
                    foreach (CacheUnit unit in cache.Units)
                    {
                        text.Append("; ").Append(unit.Name).Append(" (").Append(context.Name).Append("): ").Append(unit.Linked)
                            .Append(" of ").Append(unit.MethodCount).Append(" linked");
                        if (unit.Rejected != 0)
                            text.Append(", ").Append(unit.Rejected).Append(" refused");
                    }
                }
            }
            string line = text.ToString();
            int length = Math.Min(line.Length, capacity);
            line.AsSpan(0, length).CopyTo(new Span<char>(buffer, length));
            return line.Length;
        }

        private static IEnumerable<LoadContext> AllContexts()
        {
            yield return ExecutionEngine.Context.Shared;
            foreach (LoadContext context in LoadContext.Collectible())
                yield return context;
        }

        // ---- symbols and relocations ----

        /// <summary>Where <paramref name="symbol"/> is in this boot, creating what it names if needed.</summary>
        /// <exception cref="CacheFormatException">It no longer means what it meant (a method now bound differently).</exception>
        public static nint Resolve(CacheSymbol symbol, LoadContext owner)
        {
            switch (symbol.Kind)
            {
                case SymbolKind.MethodTable:
                    return (nint)RuntimeTypes.Get((TypeDesc)symbol.Payload);
                case SymbolKind.MethodEntry:
                    return (nint)MethodEntryPoints.EntryPoint((MethodDesc)symbol.Payload);
                case SymbolKind.NativeTarget:
                {
                    var method = (MethodDesc)symbol.Payload;
                    return NativeBinding.IsNative(method) ? (nint)NativeBinding.Target(method)
                        : throw new CacheFormatException("no longer bound natively: " + method.ToString());
                }
                case SymbolKind.InterfaceCell:
                    return (nint)JitHost.NewInterfaceDispatchCell((MethodDesc)symbol.Payload, owner);
                case SymbolKind.GenericVirtualCell:
                    return (nint)JitHost.NewGenericVirtualCell((MethodDesc)symbol.Payload, owner);
                case SymbolKind.Helper:
                    return (nint)JitHost.HelperAddress(owner.Universe, (CorInfoHelpFunc)symbol.Number);
                case SymbolKind.StringLiteral:
                    return JitHost.StringLiteralHandle(owner.Universe, (string)symbol.Payload);
                case SymbolKind.StaticField:
                    return (nint)Statics.FieldAddress((FieldDesc)symbol.Payload);
                case SymbolKind.StaticBase:
                    return Statics.TryGetInlineInitialization((TypeDesc)symbol.Payload, symbol.Number == 1, out _, out void* staticBase) && staticBase != null
                        ? (nint)staticBase
                        : throw new CacheFormatException("no statics base: " + symbol.Payload.ToString());
                case SymbolKind.MethodHandle:
                case SymbolKind.FieldHandle:
                    return JitHost.HandleOf(symbol.Payload);
                case SymbolKind.KernelAddress:
                    return InKernelImage((nint)symbol.Number) ? (nint)symbol.Number : throw new CacheFormatException("not in the kernel image");
                default:
                    throw new CacheFormatException("bad symbol kind");
            }
        }

        /// <summary>Writes a relocation's value: at <paramref name="writable"/>, the alias of <paramref name="location"/>.</summary>
        public static void Apply(byte* location, byte* writable, void* target, CorInfoReloc type, int addend)
        {
            switch (type)
            {
                case CorInfoReloc.DIRECT:
                    *(ulong*)writable = (ulong)((byte*)target + addend);
                    break;
                case CorInfoReloc.RELATIVE32:
                    long delta = (long)target + addend - ((long)location + sizeof(int));
                    if (delta != (int)delta)
                        Panic.Halt("JIT rel32 relocation out of range");
                    *(int*)writable = (int)delta;
                    break;
                default:
                    Panic.Halt("unsupported JIT relocation type");
                    break;
            }
        }
    }

    /// <summary>A load context's cache state: the units attached to it and the records of its methods' code.</summary>
    internal sealed class ContextCache
    {
        public readonly System.Threading.Lock Lock = new System.Threading.Lock();
        public readonly List<CacheUnit> Units = new List<CacheUnit>();
        public readonly Dictionary<MethodDesc, MethodRecord> Records = new Dictionary<MethodDesc, MethodRecord>();
        public readonly Dictionary<CodeCache.Scope, int> LastExport = new Dictionary<CodeCache.Scope, int>();
    }
}
