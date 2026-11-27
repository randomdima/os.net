using System;
using System.Collections.Generic;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>What a collectible context owns, and how it is given back once the collector finds it unreferenced.</summary>
    internal sealed unsafe partial class LoadContext
    {
        private readonly System.Threading.Lock _allocLock = new System.Threading.Lock();
        private ulong _typeCursor;
        private ulong _typeEnd;
        /// <summary>(start, size) pairs, ascending: MethodTables and statics.</summary>
        private NativeList _typeChunks;
        /// <summary>(start, size) pairs: compiled code, precodes, stubs, sealed vtables.</summary>
        private NativeList _codeBlocks;
        private NativeList _nativeBlocks;
        /// <summary>Dependent handles from the keeper to the GC statics objects of the context's types.</summary>
        private NativeList _staticRoots;
        /// <summary>
        /// Published for the collector (<see cref="CollectorSnapshot"/>): the counts of code ranges and type chunks, then
        /// the code's sorted (start, end) pairs and the chunks' (start, end) pairs.
        /// </summary>
        private nint* _codeSnapshot;

        /// <summary>The object the context's statics hang off; pinned (ContextCollector).</summary>
        public void* Keeper;
        /// <summary>A strong handle to <see cref="Keeper"/> while the context lives; a long weak one once it unloads.</summary>
        public void** KeeperHandle;
        private HashSet<TypeDesc> _types = new HashSet<TypeDesc>();
        private HashSet<MethodDesc> _methods = new HashSet<MethodDesc>();
        private List<int> _handles = new List<int>();
        private List<int> _frameMethods = new List<int>();
        private int _users;
        private volatile bool _unreclaimable;
        private bool _reclaimed;

        /// <summary>Some of its type memory came from the native heap (the type heap was full): it is never collected.</summary>
        public bool Unreclaimable => _unreclaimable;

        /// <summary>
        /// Zeroed memory for the context's MethodTables and statics: from its type-heap chunks if it is collectible (freed
        /// with them), else from the native heap for good.
        /// </summary>
        public byte* AllocateTypeMemory(ulong bytes, ulong alignment = 16)
        {
            if (!IsCollectible)
                return alignment <= 16 ? (byte*)NativeHeap.AllocateZeroed(bytes) : Zero((byte*)NativeHeap.AllocateAligned(alignment, bytes), bytes);
            lock (_allocLock)
            {
                ulong start = (_typeCursor + alignment - 1) & ~(alignment - 1);
                if (_typeCursor == 0 || start + bytes > _typeEnd)
                {
                    ulong chunk = TypeHeap.AllocateChunk(bytes + alignment, out ulong size);
                    if (chunk == 0)
                    {
                        _unreclaimable = true;
                        return alignment <= 16 ? (byte*)NativeHeap.AllocateZeroed(bytes) : Zero((byte*)NativeHeap.AllocateAligned(alignment, bytes), bytes);
                    }
                    _typeChunks.Add((nint)chunk);
                    _typeChunks.Add((nint)size);
                    _typeCursor = chunk;
                    _typeEnd = chunk + size;
                    start = (_typeCursor + alignment - 1) & ~(alignment - 1);
                }
                _typeCursor = start + bytes;
                return (byte*)start;
            }
        }

        private static byte* Zero(byte* block, ulong bytes)
        {
            Runtime.MemoryOps.Zero(block, (nuint)bytes);
            return block;
        }

        /// <summary>Code-heap memory the context owns (<see cref="CodeHeap.Allocate"/>).</summary>
        public byte* AllocateCode(ulong size, ulong alignment, out byte* executable)
        {
            byte* writable = CodeHeap.Allocate(size, alignment, out executable);
            if (IsCollectible)
            {
                lock (_allocLock)
                {
                    _codeBlocks.Add((nint)executable);
                    _codeBlocks.Add((nint)size);
                }
            }
            return writable;
        }

        /// <summary>Zeroed native memory the context owns.</summary>
        public void* AllocateNative(ulong bytes) => Track(NativeHeap.AllocateZeroed(bytes));

        /// <summary>A native-heap block the context owns from now on; returned as is.</summary>
        public void* Track(void* block)
        {
            if (IsCollectible && block != null)
            {
                lock (_allocLock)
                    _nativeBlocks.Add((nint)block);
            }
            return block;
        }

        /// <summary>A GC statics object of the context: alive as long as the context's keeper is.</summary>
        public void AddStaticRoot(void* holder)
        {
            void** handle = Runtime.RuntimeServices.AllocateDependentHandle(Keeper, holder);
            lock (_allocLock)
                _staticRoots.Add((nint)handle);
        }

        public void Record(TypeDesc type)
        {
            if (IsCollectible)
            {
                lock (_allocLock)
                    _types.Add(type);
            }
        }

        public void Record(MethodDesc method)
        {
            if (IsCollectible)
            {
                lock (_allocLock)
                    _methods.Add(method);
            }
        }

        public void RecordHandle(int index)
        {
            lock (_allocLock)
                _handles.Add(index);
        }

        public void RecordFrameMethod(int index)
        {
            if (IsCollectible)
            {
                lock (_allocLock)
                    _frameMethods.Add(index);
            }
        }

        /// <summary>
        /// Brackets an engine operation that creates something the context owns (a type, statics, an entry point, a
        /// compilation): a collection does not reclaim a context in use, and a collected one is not used again.
        /// </summary>
        /// <exception cref="InvalidOperationException">The context was collected.</exception>
        public void BeginUse()
        {
            System.Threading.Interlocked.Increment(ref _users);
            if (_state == LoadContextState.Collected)
            {
                System.Threading.Interlocked.Decrement(ref _users);
                throw new InvalidOperationException("the app " + Name + " was unloaded");
            }
        }

        /// <remarks>While unloading, what the operation made is published to the collector before it may try the context again.</remarks>
        public void EndUse()
        {
            if (_state == LoadContextState.Unloading)
                PrepareForCollection();
            System.Threading.Interlocked.Decrement(ref _users);
        }

        /// <summary>
        /// For an unloading context, outside any collection: flags its MethodTables collectible (the GC then asks for the
        /// keeper of each of its objects) and publishes its code and type ranges.
        /// </summary>
        public void PrepareForCollection()
        {
            TypeDesc[] types;
            lock (_allocLock)
            {
                types = new TypeDesc[_types.Count];
                _types.CopyTo(types);
                int blocks = _codeBlocks.Count / 2;
                int chunks = _typeChunks.Count / 2;
                var snapshot = (nint*)NativeHeap.Allocate((ulong)(2 + 2 * blocks + 2 * chunks) * (ulong)sizeof(nint));
                snapshot[0] = CopyCodeRanges(snapshot + 2, blocks);
                snapshot[1] = chunks;
                nint* chunkRanges = snapshot + 2 + 2 * snapshot[0];
                for (int i = 0; i < chunks; i++)
                {
                    chunkRanges[2 * i] = _typeChunks[2 * i];
                    chunkRanges[2 * i + 1] = _typeChunks[2 * i] + _typeChunks[2 * i + 1];
                }
                nint* previous = _codeSnapshot;
                _codeSnapshot = snapshot;
                if (previous != null)
                    NativeHeap.Free(previous);
            }
            foreach (TypeDesc type in types)
            {
                nint mt = RuntimeTypes.TryGetExisting(type);
                if (mt != 0)
                    System.Threading.Interlocked.Or(ref *(uint*)mt, ContextCollector.CollectibleFlag);
            }
        }

        /// <summary>The ranges published by <see cref="PrepareForCollection"/>; read with the world stopped.</summary>
        public nint* CollectorSnapshot => _codeSnapshot;

        // ---- for the collector, with the world stopped: no allocation, no locks ----

        public bool InUse => System.Threading.Volatile.Read(ref _users) != 0;

        /// <summary>Whether <paramref name="methodTable"/> lies in the context's type chunks.</summary>
        public bool OwnsTypeMemory(nint methodTable)
        {
            int count = _typeChunks.Count;
            for (int i = 0; i + 1 < count; i += 2)
            {
                nint start = _typeChunks[i];
                if (methodTable >= start && methodTable < start + _typeChunks[i + 1])
                    return true;
            }
            return false;
        }


        /// <summary>The code blocks, sorted by address into <paramref name="ranges"/> ((start, end) pairs); their count.</summary>
        public int CopyCodeRanges(nint* ranges, int capacity)
        {
            int count = Math.Min(_codeBlocks.Count / 2, capacity);
            for (int i = 0; i < count; i++)
            {
                nint start = _codeBlocks[2 * i];
                nint end = start + _codeBlocks[2 * i + 1];
                int at = i;
                while (at > 0 && ranges[2 * (at - 1)] > start)
                {
                    ranges[2 * at] = ranges[2 * (at - 1)];
                    ranges[2 * at + 1] = ranges[2 * (at - 1) + 1];
                    at--;
                }
                ranges[2 * at] = start;
                ranges[2 * at + 1] = end;
            }
            return count;
        }

        public int CodeBlockCount => _codeBlocks.Count / 2;

        /// <summary>Called by the collector once nothing outside the context references it, with the world stopped.</summary>
        public void MarkCollected() => _state = LoadContextState.Collected;

        // ---- reclamation, on the reclaimer thread ----

        /// <summary>What reclaiming the context freed: code, type memory, native memory (bytes).</summary>
        public ulong FreedCode, FreedTypes, FreedNative;

        /// <summary>What the engine had recorded for it: types, methods, JIT-EE handles.</summary>
        public int ForgottenTypes, ForgottenMethods, ForgottenHandles;

        /// <summary>Takes the collected context out of every engine table and frees its memory.</summary>
        public void Reclaim()
        {
            if (_reclaimed || _state != LoadContextState.Collected)
                return;
            _reclaimed = true;
            List<EcmaModule> modules = Modules();
            TypeDesc[] types;
            MethodDesc[] methods;
            int[] handles;
            int[] frameMethods;
            lock (_allocLock)
            {
                types = new TypeDesc[_types.Count];
                _types.CopyTo(types);
                methods = new MethodDesc[_methods.Count];
                _methods.CopyTo(methods);
                handles = _handles.ToArray();
                frameMethods = _frameMethods.ToArray();
            }
            ForgottenTypes = types.Length;
            ForgottenMethods = methods.Length;
            ForgottenHandles = handles.Length;

            int blocks = _codeBlocks.Count / 2;
            var ranges = (nint*)NativeHeap.Allocate((ulong)(2 * Math.Max(blocks, 1)) * (ulong)sizeof(nint));
            int count = CopyCodeRanges(ranges, blocks);
            Runtime.Unwinding.FrameIterator.UnregisterDynamic(ranges, count);
            NativeHeap.Free(ranges);

            JitFrames.Forget(frameMethods);
            MethodEntryPoints.Forget(methods);
            JitHost.Forget(this, handles, methods);
            Statics.Forget(types);
            RuntimeTypes.Forget(types);
            AppReflection.Forget(this, modules);
            _typeSystem.Forget(modules, types);

            for (int i = 0; i < blocks; i++)
            {
                CodeHeap.Free((byte*)_codeBlocks[2 * i], (ulong)_codeBlocks[2 * i + 1]);
                FreedCode += (ulong)_codeBlocks[2 * i + 1];
            }
            for (int i = 0; i < _nativeBlocks.Count; i++)
            {
                FreedNative += NativeHeap.SizeOf((void*)_nativeBlocks[i]);
                NativeHeap.Free((void*)_nativeBlocks[i]);
            }
            for (int i = 0; i + 1 < _typeChunks.Count; i += 2)
            {
                TypeHeap.FreeChunk((ulong)_typeChunks[i], (ulong)_typeChunks[i + 1]);
                FreedTypes += (ulong)_typeChunks[i + 1];
            }
            lock (_lock)
            {
                foreach ((nint image, int length) in _provided.Values)
                {
                    FreedNative += (ulong)length;
                    NativeHeap.Free((void*)image);
                }
                _provided.Clear();
                _modules.Clear();
            }
            for (int i = 0; i < _staticRoots.Count; i++)
                Runtime.RuntimeServices.FreeHandle((void**)_staticRoots[i]);
            Runtime.RuntimeServices.FreeHandle(KeeperHandle);
            KeeperHandle = null;
            if (_codeSnapshot != null)
                NativeHeap.Free(_codeSnapshot);
            _codeSnapshot = null;
            _codeBlocks.Release();
            _nativeBlocks.Release();
            _typeChunks.Release();
            _staticRoots.Release();
            // The type system's caches keep this object (as its modules' resolver) after it is gone: it keeps nothing.
            lock (_allocLock)
            {
                _types = new HashSet<TypeDesc>();
                _methods = new HashSet<MethodDesc>();
                _handles = new List<int>();
                _frameMethods = new List<int>();
            }
            lock (_lock)
            {
                _modules.TrimExcess();
                _provided.TrimExcess();
            }
            Forget(this);
        }
    }
}
