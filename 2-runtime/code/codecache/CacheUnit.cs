using System;
using System.Collections.Generic;
using Internal.JitInterface;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace OsNet.Kernel.Execution.Caching
{
    /// <summary>
    /// One cache image attached to a load context: the boot image's, or one the host read from the disk. Its methods are
    /// found by their encoded identity and linked on first call (<see cref="TryLink"/>).
    /// </summary>
    /// <remarks>
    /// <para>Image layout (<see cref="CacheImage"/> writes it): a fixed header (<see cref="CacheImage.HeaderBytes"/>), then the
    /// payload: modules (name, MVID), symbols (kind and the encoded entity, length-prefixed), methods (length-prefixed:
    /// identity, flags, dependencies, chunks, call-site cells, relocations, unwind regions, EH clauses, GC info).</para>
    /// <para>A module is checked against its MVID when first used; a method that depends on a module that changed, or names
    /// something that no longer resolves, is compiled instead. Resolved symbols are memoized, except call-site cells.</para>
    /// </remarks>
    internal sealed unsafe class CacheUnit
    {
        private readonly byte* _payload;
        private readonly int _length;
        private readonly Modules _modules;
        private readonly int[] _symbolOffsets;
        private readonly CacheSymbol[] _symbols;
        private readonly nint[] _resolved;
        private readonly Dictionary<ulong, int> _methods = new Dictionary<ulong, int>();
        /// <summary>The metadata definitions of the unit's methods: module index + 1 in the high half, token in the low.</summary>
        private readonly HashSet<long> _definitions = new HashSet<long>();
        /// <summary>Methods whose identity hashes collide with an earlier one's: searched after <see cref="_methods"/>.</summary>
        private readonly List<(ulong Hash, int Offset)> _collisions = new List<(ulong, int)>();

        public readonly string Name;
        public readonly LoadContext Context;
        public int MethodCount => _methods.Count + _collisions.Count;
        public int Linked;
        public int Rejected;

        /// <exception cref="CacheFormatException">The payload's structure is broken.</exception>
        public CacheUnit(string name, LoadContext context, byte* payload, int length)
        {
            Name = name;
            Context = context;
            _payload = payload;
            _length = length;
            var input = new ByteReader(payload, length);

            int moduleCount = input.Count(4096);
            var names = new string[moduleCount];
            var mvids = new Guid[moduleCount];
            for (int i = 0; i < moduleCount; i++)
            {
                names[i] = input.String();
                mvids[i] = new Guid(new ReadOnlySpan<byte>(input.Bytes(16), 16));
            }
            _modules = new Modules(context, names, mvids);

            int symbolCount = input.Count(1 << 24);
            _symbolOffsets = new int[symbolCount];
            _symbols = new CacheSymbol[symbolCount];
            _resolved = new nint[symbolCount];
            for (int i = 0; i < symbolCount; i++)
            {
                _symbolOffsets[i] = input.Position;
                input.Byte();
                input.Bytes(input.Count(length));
            }

            int methodCount = input.Count(1 << 24);
            for (int i = 0; i < methodCount; i++)
            {
                int bodyLength = input.Count(length);
                int start = input.Position;
                long definition = ((long)input.Count(moduleCount) << 32) | (uint)input.Unsigned();
                if (definition >> 32 != 0)
                    _definitions.Add(definition);
                int keyLength = input.Count(bodyLength);
                ulong hash = Fnv.Hash(input.Bytes(keyLength), keyLength);
                if (!_methods.TryAdd(hash, start))
                    _collisions.Add((hash, start));
                input.Position = start + bodyLength;
            }
            if (!input.AtEnd)
                throw new CacheFormatException("trailing bytes");
        }

        /// <summary>Whether a unit of <paramref name="context"/> may hold <paramref name="method"/>'s code.</summary>
        public bool Covers(LoadContext owner) => owner == Context;

        /// <summary>
        /// Links <paramref name="method"/>'s cached code into <paramref name="owner"/>: allocates its chunks, resolves its
        /// relocations and registers its frames. False if the unit does not have it or it no longer resolves.
        /// </summary>
        public bool TryLink(MethodDesc method, LoadContext owner, out MethodRecord record)
        {
            record = null;
            int body = Find(method);
            if (body < 0)
                return false;
            try
            {
                record = Link(method, owner, body);
                System.Threading.Interlocked.Increment(ref Linked);
                return true;
            }
            catch (Exception e) when (e is CacheFormatException or NotEncodableException or TypeSystemException
                                          or InvalidOperationException or InvalidCastException or BadImageFormatException
                                          or NotSupportedException or ArgumentException or MissingMethodException)
            {
                System.Threading.Interlocked.Increment(ref Rejected);
                if (CodeCache.Trace)
                    Diagnostics.Log.WriteLine("jitcache: " + Name + ": not linked " + method.ToString() + ": " + e.Message);
                return false;
            }
        }

        [ThreadStatic] private static ByteWriter t_key;

        /// <summary>The offset of the method's body (after its identity), or -1.</summary>
        /// <remarks>Asked before every compilation: a miss must cost little.</remarks>
        private int Find(MethodDesc method)
        {
            if (method.GetTypicalMethodDefinition() is EcmaMethod definition)
            {
                int module = _modules.Find(definition.Module);
                long token = (uint)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(definition.Handle);
                if (module < 0 || !_definitions.Contains(((long)(module + 1) << 32) | token))
                    return -1;
            }
            ByteWriter key = t_key ??= new ByteWriter();
            key.Clear();
            try
            {
                EntityCodec.WriteMethod(key, _modules, method);
            }
            catch (Exception e) when (e is NotEncodableException or CacheFormatException)
            {
                return -1;
            }
            ReadOnlySpan<byte> bytes = key.AsSpan();
            ulong hash = Fnv.Hash(bytes);
            if (_methods.TryGetValue(hash, out int start) && KeyMatches(start, bytes, out int body))
                return body;
            foreach ((ulong Hash, int Offset) collision in _collisions)
            {
                if (collision.Hash == hash && KeyMatches(collision.Offset, bytes, out body))
                    return body;
            }
            return -1;
        }

        private bool KeyMatches(int start, ReadOnlySpan<byte> key, out int body)
        {
            var input = new ByteReader(_payload, _length, start);
            input.Unsigned();
            input.Unsigned();
            int keyLength = input.Count(_length);
            byte* stored = input.Bytes(keyLength);
            body = input.Position;
            return new ReadOnlySpan<byte>(stored, keyLength).SequenceEqual(key);
        }

        private MethodRecord Link(MethodDesc method, LoadContext owner, int body)
        {
            var input = new ByteReader(_payload, _length, body);
            var record = new MethodRecord { Method = method, Origin = this };
            record.Optimized = (input.Byte() & 1) != 0;

            var dependencies = new EcmaModule[input.Count(4096)];
            for (int i = 0; i < dependencies.Length; i++)
                dependencies[i] = _modules.ModuleAt(input.Count(int.MaxValue));
            record.Modules = dependencies;

            // Everything is read and resolved before anything is allocated, so a method that fails leaves nothing behind.
            int chunkCount = input.Count(64);
            var chunks = new CodeChunk[chunkCount];
            var chunkBytes = new nint[chunkCount];
            for (int i = 0; i < chunkCount; i++)
            {
                chunks[i].Size = (uint)input.Count(16 << 20);
                chunks[i].Alignment = (uint)input.Count(4096);
                chunks[i].Flags = (CorJitAllocMemFlag)input.Count(255);
                chunkBytes[i] = (nint)input.Bytes((int)chunks[i].Size);
            }

            var cells = new CacheSymbol[input.Count(1 << 16)];
            for (int i = 0; i < cells.Length; i++)
            {
                CacheSymbol shared = Symbol(input.Count(_symbols.Length - 1));
                if (!shared.IsPerSite)
                    throw new CacheFormatException("a cell names a shared symbol");
                cells[i] = new CacheSymbol(shared.Kind, shared.Payload, CodeCache.NextSite());
            }

            var relocs = new CacheReloc[input.Count(1 << 20)];
            var targets = new nint[relocs.Length];
            var cellAddresses = new nint[cells.Length];
            for (int i = 0; i < relocs.Length; i++)
            {
                ref CacheReloc reloc = ref relocs[i];
                reloc.Chunk = input.Count(chunkCount - 1);
                reloc.Offset = (uint)input.Count(int.MaxValue);
                reloc.Type = (CorInfoReloc)input.Byte();
                reloc.Addend = (int)input.Signed();
                if (reloc.Type is not (CorInfoReloc.DIRECT or CorInfoReloc.RELATIVE32) || reloc.Offset + (uint)reloc.Width > chunks[reloc.Chunk].Size)
                    throw new CacheFormatException("bad relocation");
                ulong target = input.Unsigned();
                int index = (int)(target >> 2);
                switch (target & 3)
                {
                    case 0:
                        if (index >= _symbols.Length)
                            throw new CacheFormatException("bad symbol index");
                        reloc.Symbol = Symbol(index);
                        targets[i] = Resolved(index, owner);
                        break;
                    case 1:
                        if (index >= cells.Length)
                            throw new CacheFormatException("bad cell index");
                        reloc.Symbol = cells[index];
                        if (cellAddresses[index] == 0)
                            cellAddresses[index] = CodeCache.Resolve(cells[index], owner);
                        targets[i] = cellAddresses[index];
                        break;
                    case 2:
                        if (index >= chunkCount)
                            throw new CacheFormatException("bad chunk index");
                        reloc.TargetChunk = index;
                        reloc.TargetOffset = (uint)input.Count((int)chunks[index].Size);
                        break;
                    default:
                        throw new CacheFormatException("bad relocation target");
                }
            }

            var regions = new JitFrames.Region[input.Count(256)];
            var cfiBytes = new nint[regions.Length];
            for (int i = 0; i < regions.Length; i++)
            {
                regions[i].StartOffset = (uint)input.Count(16 << 20);
                regions[i].EndOffset = (uint)input.Count(16 << 20);
                regions[i].Kind = (CorJitFuncKind)input.Count(2);
                int bytes = input.Count(1 << 16);
                if (bytes % sizeof(Runtime.Unwinding.JitCfiCode) != 0)
                    throw new CacheFormatException("bad unwind codes");
                regions[i].CfiCount = bytes / sizeof(Runtime.Unwinding.JitCfiCode);
                cfiBytes[i] = (nint)input.Bytes(bytes);
            }

            var clauses = new CORINFO_EH_CLAUSE[input.Count(1 << 16)];
            var caught = new TypeDesc[clauses.Length];
            for (int i = 0; i < clauses.Length; i++)
            {
                clauses[i].Flags = (CORINFO_EH_CLAUSE_FLAGS)input.Unsigned();
                clauses[i].TryOffset = (uint)input.Unsigned();
                clauses[i].TryLength = (uint)input.Unsigned();
                clauses[i].HandlerOffset = (uint)input.Unsigned();
                clauses[i].HandlerLength = (uint)input.Unsigned();
                clauses[i].ClassTokenOrOffset = (uint)input.Unsigned();
                int type = input.Count(_symbols.Length);
                if (type != 0)
                {
                    CacheSymbol symbol = Symbol(type - 1);
                    caught[i] = symbol.Kind == SymbolKind.MethodTable ? (TypeDesc)symbol.Payload : throw new CacheFormatException("bad caught type");
                }
            }

            int gcInfoSize = input.Count(1 << 20);
            byte* gcInfo = input.Bytes(gcInfoSize);

            // Resolved: allocate, copy and relocate.
            for (int i = 0; i < chunkCount; i++)
            {
                byte* writable = owner.AllocateCode(chunks[i].Size, Math.Max(chunks[i].Alignment, 16u), out byte* executable);
                Buffer.MemoryCopy((byte*)chunkBytes[i], writable, chunks[i].Size, chunks[i].Size);
                chunks[i].Start = (nint)executable;
            }
            for (int i = 0; i < relocs.Length; i++)
            {
                CacheReloc reloc = relocs[i];
                nint target = reloc.Symbol != null ? targets[i] : chunks[reloc.TargetChunk].Start + (nint)reloc.TargetOffset;
                byte* location = (byte*)chunks[reloc.Chunk].Start + reloc.Offset;
                CodeCache.Apply(location, Runtime.Jit.CodeHeap.WritableAlias(location), (void*)target, reloc.Type, reloc.Addend);
            }
            for (int i = 0; i < regions.Length; i++)
            {
                int bytes = regions[i].CfiCount * sizeof(Runtime.Unwinding.JitCfiCode);
                var cfi = (Runtime.Unwinding.JitCfiCode*)owner.Track(Memory.NativeHeap.Allocate(bytes == 0 ? 1UL : (ulong)bytes));
                Buffer.MemoryCopy((byte*)cfiBytes[i], cfi, bytes, bytes);
                regions[i].Cfi = cfi;
            }
            byte* gcCopy = null;
            if (gcInfoSize != 0)
            {
                gcCopy = (byte*)owner.Track(Memory.NativeHeap.Allocate((ulong)gcInfoSize));
                Buffer.MemoryCopy(gcInfo, gcCopy, gcInfoSize, gcInfoSize);
            }

            record.Chunks = chunks;
            record.Relocs = relocs;
            record.Regions = regions;
            record.Clauses = clauses;
            record.CaughtTypes = caught;
            record.GcInfo = gcCopy;
            record.GcInfoSize = (uint)gcInfoSize;
            record.FrameMethod = JitFrames.Register(method, record.Code, regions, clauses, caught, gcCopy, owner, out record.Lsdas);
            return record;
        }

        /// <summary>Symbol <paramref name="index"/>, decoded once.</summary>
        private CacheSymbol Symbol(int index)
        {
            CacheSymbol symbol = System.Threading.Volatile.Read(ref _symbols[index]);
            if (symbol != null)
                return symbol;
            var input = new ByteReader(_payload, _length, _symbolOffsets[index]);
            var kind = (SymbolKind)input.Byte();
            int length = input.Count(_length);
            var body = new ByteReader(input.Bytes(length), length);
            symbol = CacheImage.ReadSymbol(kind, ref body, _modules);
            if (!body.AtEnd)
                throw new CacheFormatException("symbol has trailing bytes");
            System.Threading.Volatile.Write(ref _symbols[index], symbol);
            return symbol;
        }

        /// <summary>Symbol <paramref name="index"/>'s address in this boot, resolved once.</summary>
        private nint Resolved(int index, LoadContext owner)
        {
            nint address = System.Threading.Volatile.Read(ref _resolved[index]);
            if (address != 0)
                return address;
            address = CodeCache.Resolve(Symbol(index), owner);
            System.Threading.Volatile.Write(ref _resolved[index], address);
            return address;
        }

        /// <summary>The unit's modules, checked against their MVIDs on first use.</summary>
        private sealed class Modules : IModuleTable
        {
            private readonly LoadContext _context;
            private readonly string[] _names;
            private readonly Guid[] _mvids;
            private readonly EcmaModule[] _resolved;
            private readonly bool[] _stale;
            private readonly Dictionary<string, int> _byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            public AppTypeSystemContext Universe => _context.Universe;

            public Modules(LoadContext context, string[] names, Guid[] mvids)
            {
                _context = context;
                _names = names;
                _mvids = mvids;
                _resolved = new EcmaModule[names.Length];
                _stale = new bool[names.Length];
                for (int i = 0; i < names.Length; i++)
                {
                    if (!_byName.TryAdd(names[i], i))
                        throw new CacheFormatException("module listed twice: " + names[i]);
                }
            }

            /// <summary>Each module asked about: its index here, or -1 (not in the unit, or another module of that name).</summary>
            private readonly Dictionary<EcmaModule, int> _indexes = new Dictionary<EcmaModule, int>();

            /// <summary>The module's index here; -1 if the unit does not have it.</summary>
            public int Find(EcmaModule module) => Index(module);

            public int IndexOf(EcmaModule module)
            {
                int index = Index(module);
                return index >= 0 ? index : throw new NotEncodableException("module not in the unit");
            }

            private int Index(EcmaModule module)
            {
                lock (_indexes)
                {
                    if (_indexes.TryGetValue(module, out int known))
                        return known;
                }
                int index = -1;
                if (_byName.TryGetValue(CacheImage.NameOf(module), out int named))
                {
                    try
                    {
                        index = ModuleAt(named) == module ? named : -1;
                    }
                    catch (CacheFormatException)
                    {
                    }
                }
                lock (_indexes)
                    _indexes[module] = index;
                return index;
            }

            public EcmaModule ModuleAt(int index)
            {
                if ((uint)index >= (uint)_names.Length)
                    throw new CacheFormatException("bad module index");
                EcmaModule module = System.Threading.Volatile.Read(ref _resolved[index]);
                if (module != null)
                    return module;
                if (_stale[index])
                    throw new CacheFormatException("module changed: " + _names[index]);
                module = _context.Load(_names[index], throwIfNotFound: false);
                if (module == null || CacheImage.MvidOf(module) != _mvids[index])
                {
                    _stale[index] = true;
                    if (CodeCache.Trace)
                        Diagnostics.Log.WriteLine("jitcache: module " + _names[index] + (module == null ? " not found" : " changed"));
                    throw new CacheFormatException("module changed: " + _names[index]);
                }
                System.Threading.Volatile.Write(ref _resolved[index], module);
                return module;
            }
        }
    }
}
