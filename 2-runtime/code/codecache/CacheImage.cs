using System;
using System.Collections.Generic;
using Internal.JitInterface;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace OsNet.Kernel.Execution.Caching
{
    /// <summary>
    /// The cache image format: a header that keys it to this engine, then the payload <see cref="CacheUnit"/> reads.
    /// Writes images from method records (<see cref="Write"/>) and checks them (<see cref="Open"/>).
    /// </summary>
    /// <remarks>
    /// Header, little-endian: magic, format version, header size, the kernel's build id (20 bytes), the JIT's instruction-set
    /// fingerprint, the GC configuration, the universe key's FNV-1a hash (OS-Plan.md D43), payload length and FNV-1a
    /// checksum. Any difference means the code may not run here: the image is refused whole. Code bytes are stored with every relocation site zeroed: no address of this boot
    /// (a MethodTable, a static holder, a string handle) is written out.
    /// </remarks>
    internal static unsafe class CacheImage
    {
        private const ulong Magic = 0x3130_5449_4A4E_534F;      // "OSNJIT01"
        private const uint FormatVersion = 3;
        public const int HeaderBytes = 64;

        private struct Header
        {
            public ulong Magic;
            public uint Version;
            public uint Size;
            public fixed byte Engine[20];
            public uint Isa;
            public uint Gc;
            public uint Universe;
            public ulong PayloadLength;
            public ulong Checksum;
        }

        /// <summary>Whether <paramref name="image"/>'s header names this boot's instruction sets and GC configuration (Tech-Debt E37).</summary>
        public static bool MadeForThisMachine(byte* image, long length)
            => length >= HeaderBytes && ((Header*)image)->Isa == CodeCache.IsaFingerprint && ((Header*)image)->Gc == CodeCache.GcConfiguration;

        /// <summary>The payload of a valid image for this engine and the universe keyed <paramref name="universeKey"/>.</summary>
        /// <exception cref="CacheFormatException">It is not one.</exception>
        public static byte* Open(byte* image, long length, string universeKey, out int payloadLength)
        {
            if (length < HeaderBytes)
                throw new CacheFormatException("too short");
            var header = (Header*)image;
            if (header->Magic != Magic || header->Version != FormatVersion || header->Size != HeaderBytes)
                throw new CacheFormatException("not a cache image of this format");
            ReadOnlySpan<byte> engine = CodeCache.EngineId;
            if (!new ReadOnlySpan<byte>(header->Engine, 20).SequenceEqual(engine))
                throw new CacheFormatException("made by another engine");
            if (header->Isa != CodeCache.IsaFingerprint || header->Gc != CodeCache.GcConfiguration)
                throw new CacheFormatException("made for another instruction set or GC configuration");
            if (header->Universe != KeyHash(universeKey))
                throw new CacheFormatException("made in another universe");
            if (header->PayloadLength != (ulong)(length - HeaderBytes) || header->PayloadLength > int.MaxValue)
                throw new CacheFormatException("length mismatch");
            payloadLength = (int)header->PayloadLength;
            if (Fnv.Hash(image + HeaderBytes, payloadLength) != header->Checksum)
                throw new CacheFormatException("checksum mismatch");
            return image + HeaderBytes;
        }

        public static string NameOf(EcmaModule module) => module.Assembly.GetName().Name;

        private static uint KeyHash(string key)
        {
            fixed (char* chars = key)
                return (uint)Fnv.Hash((byte*)chars, key.Length * sizeof(char));
        }

        public static Guid MvidOf(EcmaModule module)
            => module.MetadataReader.GetGuid(module.MetadataReader.GetModuleDefinition().Mvid);

        // ---- writing ----

        /// <summary>The modules an image being written names, in order of first use.</summary>
        private sealed class WriterModules(AppTypeSystemContext universe) : IModuleTable
        {
            public AppTypeSystemContext Universe => universe;

            public readonly List<EcmaModule> Modules = new List<EcmaModule>();
            private readonly Dictionary<EcmaModule, int> _indexes = new Dictionary<EcmaModule, int>();

            public int IndexOf(EcmaModule module)
            {
                if (!_indexes.TryGetValue(module, out int index))
                {
                    index = Modules.Count;
                    Modules.Add(module);
                    _indexes.Add(module, index);
                }
                return index;
            }

            public EcmaModule ModuleAt(int index) => Modules[index];
        }

        /// <summary>
        /// An image of <paramref name="records"/>, in native memory (<paramref name="length"/> bytes) the caller frees; a
        /// method whose identity, symbols or dependencies cannot be named is left out (<paramref name="skipped"/>).
        /// </summary>
        /// <remarks>
        /// The image is assembled in native memory, not the GC heap: the shared context's runs to megabytes, written when the
        /// host stops, perhaps with the heap nearly full.
        /// </remarks>
        public static byte* Write(List<MethodRecord> records, out int length, out int written, out int skipped)
        {
            var modules = new WriterModules(records.Count == 0 ? ExecutionEngine.Context : Universes.Of(records[0].Method));
            using var symbols = new ByteWriter();
            int symbolCount = 0;
            var symbolIndexes = new Dictionary<CacheSymbol, int>();
            long estimate = 0;
            foreach (MethodRecord record in records)
            {
                foreach (CodeChunk chunk in record.Chunks)
                    estimate += chunk.Size;
                estimate += 8L * record.Relocs.Length + record.GcInfoSize + 32;
            }
            using var methods = new ByteWriter((int)Math.Min(estimate, int.MaxValue / 2));
            using var body = new ByteWriter();
            using var scratch = new ByteWriter();
            written = skipped = 0;

            foreach (MethodRecord record in records)
            {
                body.Clear();
                try
                {
                    WriteMethod(body, scratch, record, modules, Index);
                }
                catch (NotEncodableException e)
                {
                    skipped++;
                    if (CodeCache.Trace)
                        Diagnostics.Log.WriteLine("jitcache: not cached " + record.Method.ToString() + ": " + e.Message);
                    continue;
                }
                methods.Unsigned((ulong)body.Length);
                methods.Append(body);
                written++;
            }

            using var front = new ByteWriter();
            front.Unsigned((ulong)modules.Modules.Count);
            Span<byte> mvid = stackalloc byte[16];
            foreach (EcmaModule module in modules.Modules)
            {
                front.String(NameOf(module));
                MvidOf(module).TryWriteBytes(mvid);
                front.Bytes(mvid);
            }
            front.Unsigned((ulong)symbolCount);
            front.Append(symbols);
            front.Unsigned((ulong)written);

            int payloadLength = front.Length + methods.Length;
            length = HeaderBytes + payloadLength;
            var start = (byte*)Memory.NativeHeap.Allocate((ulong)length);
            front.AsSpan().CopyTo(new Span<byte>(start + HeaderBytes, front.Length));
            methods.AsSpan().CopyTo(new Span<byte>(start + HeaderBytes + front.Length, methods.Length));
            var header = (Header*)start;
            *header = default;
            header->Magic = Magic;
            header->Version = FormatVersion;
            header->Size = HeaderBytes;
            CodeCache.EngineId.CopyTo(new Span<byte>(header->Engine, 20));
            header->Isa = CodeCache.IsaFingerprint;
            header->Gc = CodeCache.GcConfiguration;
            header->Universe = KeyHash(modules.Universe.CacheKey);
            header->PayloadLength = (ulong)payloadLength;
            header->Checksum = Fnv.Hash(start + HeaderBytes, payloadLength);
            return start;

            // A shared symbol's index, written on first use; per-site cells share the entry of their kind and method.
            int Index(CacheSymbol symbol)
            {
                CacheSymbol key = symbol.IsPerSite ? new CacheSymbol(symbol.Kind, symbol.Payload) : symbol;
                if (symbolIndexes.TryGetValue(key, out int index))
                    return index;
                scratch.Clear();
                WriteSymbol(scratch, key, modules);
                symbols.Byte((byte)key.Kind);
                symbols.Unsigned((ulong)scratch.Length);
                symbols.Append(scratch);
                index = symbolCount++;
                symbolIndexes.Add(key, index);
                return index;
            }
        }

        private static void WriteMethod(ByteWriter body, ByteWriter scratch, MethodRecord record, WriterModules modules, Func<CacheSymbol, int> symbolIndex)
        {
            scratch.Clear();
            EntityCodec.WriteMethod(scratch, modules, record.Method);
            // The metadata definition (module index + 1, token; 0 for a synthetic method): a unit passes over methods of
            // definitions it lacks without encoding their identity.
            if (record.Method.GetTypicalMethodDefinition() is EcmaMethod definition)
            {
                body.Unsigned((ulong)modules.IndexOf(definition.Module) + 1);
                body.Unsigned((ulong)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(definition.Handle));
            }
            else
            {
                body.Unsigned(0);
                body.Unsigned(0);
            }
            body.Unsigned((ulong)scratch.Length);
            body.Append(scratch);
            body.Byte(record.Optimized ? (byte)1 : (byte)0);

            body.Unsigned((ulong)record.Modules.Length);
            foreach (EcmaModule module in record.Modules)
                body.Unsigned((ulong)modules.IndexOf(module));

            body.Unsigned((ulong)record.Chunks.Length);
            for (int i = 0; i < record.Chunks.Length; i++)
            {
                CodeChunk chunk = record.Chunks[i];
                body.Unsigned(chunk.Size);
                body.Unsigned(chunk.Alignment);
                body.Unsigned((ulong)chunk.Flags);
                int start = body.Length;
                body.Bytes((byte*)chunk.Start, (int)chunk.Size);
                Span<byte> copy = body.AsWritableSpan().Slice(start, (int)chunk.Size);
                foreach (CacheReloc reloc in record.Relocs)
                {
                    if (reloc.Chunk == i)
                        copy.Slice((int)reloc.Offset, reloc.Width).Clear();
                }
            }

            var cells = new List<CacheSymbol>();
            foreach (CacheReloc reloc in record.Relocs)
            {
                if (reloc.Symbol is { IsPerSite: true } && !cells.Contains(reloc.Symbol))
                    cells.Add(reloc.Symbol);
            }
            body.Unsigned((ulong)cells.Count);
            foreach (CacheSymbol cell in cells)
                body.Unsigned((ulong)symbolIndex(cell));

            body.Unsigned((ulong)record.Relocs.Length);
            foreach (CacheReloc reloc in record.Relocs)
            {
                body.Unsigned((ulong)reloc.Chunk);
                body.Unsigned(reloc.Offset);
                body.Byte((byte)reloc.Type);
                body.Signed(reloc.Addend);
                if (reloc.Symbol == null)
                {
                    body.Unsigned(((ulong)reloc.TargetChunk << 2) | 2);
                    body.Unsigned(reloc.TargetOffset);
                }
                else if (reloc.Symbol.IsPerSite)
                {
                    body.Unsigned(((ulong)cells.IndexOf(reloc.Symbol) << 2) | 1);
                }
                else
                {
                    body.Unsigned((ulong)symbolIndex(reloc.Symbol) << 2);
                }
            }

            body.Unsigned((ulong)record.Regions.Length);
            foreach (JitFrames.Region region in record.Regions)
            {
                body.Unsigned(region.StartOffset);
                body.Unsigned(region.EndOffset);
                body.Unsigned((ulong)region.Kind);
                int bytes = region.CfiCount * sizeof(Runtime.Unwinding.JitCfiCode);
                body.Unsigned((ulong)bytes);
                body.Bytes((byte*)region.Cfi, bytes);
            }

            int clauses = record.Clauses?.Length ?? 0;
            body.Unsigned((ulong)clauses);
            for (int i = 0; i < clauses; i++)
            {
                CORINFO_EH_CLAUSE clause = record.Clauses[i];
                body.Unsigned((ulong)clause.Flags);
                body.Unsigned(clause.TryOffset);
                body.Unsigned(clause.TryLength);
                body.Unsigned(clause.HandlerOffset);
                body.Unsigned(clause.HandlerLength);
                body.Unsigned(clause.ClassTokenOrOffset);
                TypeDesc caught = record.CaughtTypes?[i];
                body.Unsigned(caught == null ? 0UL : (ulong)symbolIndex(new CacheSymbol(SymbolKind.MethodTable, caught)) + 1);
            }

            body.Unsigned(record.GcInfoSize);
            if (record.GcInfoSize != 0)
                body.Bytes(record.GcInfo, (int)record.GcInfoSize);
        }

        private static void WriteSymbol(ByteWriter output, CacheSymbol symbol, IModuleTable modules)
        {
            switch (symbol.Kind)
            {
                case SymbolKind.MethodTable:
                    EntityCodec.WriteType(output, modules, (TypeDesc)symbol.Payload);
                    break;
                case SymbolKind.StaticBase:
                    EntityCodec.WriteType(output, modules, (TypeDesc)symbol.Payload);
                    output.Unsigned((ulong)symbol.Number);
                    break;
                case SymbolKind.MethodEntry:
                case SymbolKind.NativeTarget:
                case SymbolKind.InterfaceCell:
                case SymbolKind.GenericVirtualCell:
                case SymbolKind.MethodHandle:
                    EntityCodec.WriteMethod(output, modules, (MethodDesc)symbol.Payload);
                    break;
                case SymbolKind.StaticField:
                case SymbolKind.FieldHandle:
                    EntityCodec.WriteField(output, modules, (FieldDesc)symbol.Payload);
                    break;
                case SymbolKind.Helper:
                case SymbolKind.KernelAddress:
                    output.Unsigned((ulong)symbol.Number);
                    break;
                case SymbolKind.StringLiteral:
                    output.String((string)symbol.Payload);
                    break;
                default:
                    throw new NotEncodableException("symbol kind " + symbol.Kind.ToString());
            }
        }

        public static CacheSymbol ReadSymbol(SymbolKind kind, ref ByteReader input, IModuleTable modules)
        {
            switch (kind)
            {
                case SymbolKind.MethodTable:
                    return new CacheSymbol(kind, EntityCodec.ReadType(ref input, modules));
                case SymbolKind.StaticBase:
                {
                    TypeDesc type = EntityCodec.ReadType(ref input, modules);
                    return new CacheSymbol(kind, type, input.Count(1));
                }
                case SymbolKind.MethodEntry:
                case SymbolKind.NativeTarget:
                case SymbolKind.InterfaceCell:
                case SymbolKind.GenericVirtualCell:
                case SymbolKind.MethodHandle:
                    return new CacheSymbol(kind, EntityCodec.ReadMethod(ref input, modules));
                case SymbolKind.StaticField:
                case SymbolKind.FieldHandle:
                    return new CacheSymbol(kind, EntityCodec.ReadField(ref input, modules));
                case SymbolKind.Helper:
                    return new CacheSymbol(kind, null, input.Count((int)CorInfoHelpFunc.CORINFO_HELP_COUNT));
                case SymbolKind.KernelAddress:
                    return new CacheSymbol(kind, null, (long)input.Unsigned());
                case SymbolKind.StringLiteral:
                    return new CacheSymbol(kind, input.String());
                default:
                    throw new CacheFormatException("bad symbol kind " + ((int)kind).ToString());
            }
        }
    }
}
