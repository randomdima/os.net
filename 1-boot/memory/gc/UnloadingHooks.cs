using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// What the collector asks of the engine's load-context unloading (2-runtime/contexts/unloading): the nucleus calls up
    /// only through these, which the engine registers when it starts.
    /// </summary>
    /// <remarks>Until then the collector runs as with no collectible types: nothing unloads, nothing has a keeper.</remarks>
    internal static unsafe class UnloadingHooks
    {
        /// <summary>The engine's side; every member is called with the world stopped, except <see cref="HasUnloading"/>.</summary>
        internal struct Callbacks
        {
            public delegate*<bool> HasUnloading;
            public delegate*<bool> HasCandidates;
            public delegate*<int, int, void> BeginCollection;
            public delegate*<int, void> Decide;
            public delegate*<void> AfterCollection;
            public delegate*<void*, void> HeapObject;
            public delegate*<void*, void*> KeeperOf;
            public delegate*<delegate*<void**, void>, void> ScanRoots;
            public delegate*<ThreadControlBlock*, void> Scanning;
            public delegate*<ulong, delegate*<void**, void>, void> NoteCodeWord;
        }

        private static Callbacks s_engine;
        private static bool s_registered;

        public static void Register(in Callbacks engine)
        {
            s_engine = engine;
            s_registered = true;
        }

        public static bool HasUnloading => s_registered && s_engine.HasUnloading();
        public static bool HasCandidates => s_registered && s_engine.HasCandidates();

        public static void BeginCollection(int condemned, int maxGeneration)
        {
            if (s_registered)
                s_engine.BeginCollection(condemned, maxGeneration);
        }

        public static void Decide(int condemned)
        {
            if (s_registered)
                s_engine.Decide(condemned);
        }

        public static void AfterCollection()
        {
            if (s_registered)
                s_engine.AfterCollection();
        }

        public static void HeapObject(void* obj)
        {
            if (s_registered)
                s_engine.HeapObject(obj);
        }

        public static void* KeeperOf(void* obj) => s_registered ? s_engine.KeeperOf(obj) : null;

        public static void ScanRoots(delegate*<void**, void> report)
        {
            if (s_registered)
                s_engine.ScanRoots(report);
        }

        public static void Scanning(ThreadControlBlock* thread)
        {
            if (s_registered)
                s_engine.Scanning(thread);
        }

        public static void NoteCodeWord(ulong word, delegate*<void**, void> report)
        {
            if (s_registered)
                s_engine.NoteCodeWord(word, report);
        }
    }
}
