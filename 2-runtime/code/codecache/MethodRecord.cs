using System.Collections.Generic;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace OsNet.Kernel.Execution.Caching
{
    /// <summary>One block the JIT allocated for a method (hot code, read-only data), at its address in this boot.</summary>
    internal struct CodeChunk
    {
        public nint Start;
        public uint Size;
        public uint Alignment;
        public CorJitAllocMemFlag Flags;
    }

    /// <summary>
    /// A relocation in a method's chunks: to a symbol, or (<see cref="Symbol"/> null) to an offset in one of the method's
    /// own chunks (jump tables, read-only data).
    /// </summary>
    internal struct CacheReloc
    {
        public int Chunk;
        public uint Offset;
        public CorInfoReloc Type;
        public int Addend;
        public CacheSymbol Symbol;
        public int TargetChunk;
        public uint TargetOffset;

        /// <summary>The bytes the relocation writes.</summary>
        public int Width => Type == CorInfoReloc.DIRECT ? 8 : 4;
    }

    /// <summary>
    /// What the cache keeps of a compiled method: its chunks (live code), relocations by symbol, unwind and EH data, GC
    /// info, and the modules its code depends on. Written into a unit on export.
    /// </summary>
    internal sealed unsafe class MethodRecord
    {
        public MethodDesc Method;
        /// <summary>Optimized code (tier 1, or optimized from the start); else tier 0.</summary>
        public bool Optimized;
        public CodeChunk[] Chunks;
        public CacheReloc[] Relocs;
        public JitFrames.Region[] Regions;
        public CORINFO_EH_CLAUSE[] Clauses;
        /// <summary>Per clause, the type a typed catch catches; null for other clauses.</summary>
        public TypeDesc[] CaughtTypes;
        public byte* GcInfo;
        public uint GcInfoSize;
        public EcmaModule[] Modules;
        /// <summary>The unit the code was linked from; null if the JIT compiled it in this boot.</summary>
        public CacheUnit Origin;
        /// <summary>Why the code cannot be cached (it names something the cache cannot); null if it can.</summary>
        public string Uncacheable;
        /// <summary>The frames' registration (<see cref="JitFrames.Register"/>): what freeing the code unregisters.</summary>
        public int FrameMethod;
        public nint[] Lsdas;

        /// <summary>The hot code chunk, where the method starts.</summary>
        public byte* Code
        {
            get
            {
                foreach (CodeChunk chunk in Chunks)
                {
                    if ((chunk.Flags & CorJitAllocMemFlag.CORJIT_ALLOCMEM_HOT_CODE) != 0)
                        return (byte*)chunk.Start;
                }
                return (byte*)Chunks[0].Start;
            }
        }
    }

    /// <summary>
    /// What the compilation in progress on a thread hands out and relocates, so its code can be cached: each address a
    /// callback returned and the symbol behind it, and the modules whose metadata the compilation consulted.
    /// </summary>
    internal sealed unsafe class CompileRecorder
    {
        private static long s_nextSite;

        public readonly Dictionary<nint, CacheSymbol> Targets = new Dictionary<nint, CacheSymbol>();
        public readonly List<CodeChunk> Chunks = new List<CodeChunk>();
        public readonly List<CacheReloc> Relocs = new List<CacheReloc>();
        public readonly HashSet<EcmaModule> Modules = new HashSet<EcmaModule>();
        private readonly HashSet<object> _visited = new HashSet<object>();
        /// <summary>Why the code cannot be cached; null while it can.</summary>
        public string Uncacheable;
        public uint GcInfoSize;

        public void Reset()
        {
            Targets.Clear();
            Chunks.Clear();
            Relocs.Clear();
            Modules.Clear();
            _visited.Clear();
            Uncacheable = null;
            GcInfoSize = 0;
        }

        public void Note(void* address, SymbolKind kind, object payload, long number = 0)
            => Targets[(nint)address] = new CacheSymbol(kind, payload, number);

        /// <summary>A target each call site gets its own of (a dispatch cell).</summary>
        public void NotePerSite(void* address, SymbolKind kind, MethodDesc method)
            => Targets[(nint)address] = new CacheSymbol(kind, method, System.Threading.Interlocked.Increment(ref s_nextSite));

        /// <summary>A relocation the JIT reported: at <paramref name="offset"/> in chunk <paramref name="chunk"/>.</summary>
        public void Relocation(int chunk, uint offset, CorInfoReloc type, void* target, int addend)
        {
            var reloc = new CacheReloc { Chunk = chunk, Offset = offset, Type = type, Addend = addend };
            if (FindChunk((nint)target, out reloc.TargetChunk, out reloc.TargetOffset))
            {
            }
            else if (Targets.TryGetValue((nint)target, out CacheSymbol symbol))
            {
                reloc.Symbol = symbol;
            }
            else if (CodeCache.InKernelImage((nint)target))
            {
                reloc.Symbol = new CacheSymbol(SymbolKind.KernelAddress, null, (long)target);
            }
            else
            {
                Uncacheable ??= "relocation to an unnamed address 0x" + ((ulong)target).ToString("x");
                return;
            }
            Relocs.Add(reloc);
        }

        private bool FindChunk(nint address, out int chunk, out uint offset)
        {
            for (int i = 0; i < Chunks.Count; i++)
            {
                if (address >= Chunks[i].Start && address < Chunks[i].Start + Chunks[i].Size)
                {
                    chunk = i;
                    offset = (uint)(address - Chunks[i].Start);
                    return true;
                }
            }
            chunk = -1;
            offset = 0;
            return false;
        }

        /// <summary>The modules an entity the JIT asked about is defined in, or built from: its code depends on their metadata.</summary>
        public void Depend(object entity)
        {
            if (entity == null || !_visited.Add(entity))
                return;
            switch (entity)
            {
                case EcmaType ecma:
                    Modules.Add(ecma.Module);
                    break;
                case InstantiatedType instantiated:
                    Depend(instantiated.GetTypeDefinition());
                    foreach (TypeDesc argument in instantiated.Instantiation)
                        Depend(argument);
                    break;
                case ParameterizedType parameterized:
                    Depend(parameterized.ParameterType);
                    break;
                case FunctionPointerType pointer:
                    Depend(pointer.Signature);
                    break;
                case TypeDesc type:
                    if (type.Context.SystemModule is EcmaModule system)
                        Modules.Add(system);
                    break;
                case MethodDesc method:
                    Depend(method.OwningType);
                    foreach (TypeDesc argument in method.Instantiation)
                        Depend(argument);
                    if (method.GetTypicalMethodDefinition() is EcmaMethod definition)
                        Modules.Add(definition.Module);
                    break;
                case FieldDesc field:
                    Depend(field.OwningType);
                    Depend(field.FieldType);
                    break;
                case MethodIL il:
                    Depend(il.OwningMethod);
                    break;
                case MethodSignature signature:
                    Depend(signature.ReturnType);
                    for (int i = 0; i < signature.Length; i++)
                        Depend(signature[i]);
                    break;
                case LocalVariableDefinition[] locals:
                    foreach (LocalVariableDefinition local in locals)
                        Depend(local.Type);
                    break;
            }
        }
    }
}
