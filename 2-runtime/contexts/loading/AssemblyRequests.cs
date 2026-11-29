using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Assemblies a load context cannot find itself, asked of the host (Tech-Debt S26): the nucleus does not read the disk
    /// (D23). A thread that meets an unknown name, mid-compilation or in reflection, posts it and waits; the host's resolver
    /// thread (<c>OsNetHost_WaitAssemblyRequest</c>) reads the assembly, provides it to a context and answers.
    /// </summary>
    /// <remarks>
    /// One request at a time. The waiter may hold engine locks the resolver's own code could need (a type being built), so
    /// a request gives up after <see cref="TimeoutMilliseconds"/>: the assembly is then not found, and nothing hangs.
    /// </remarks>
    internal static unsafe class AssemblyRequests
    {
        private const ulong TimeoutMilliseconds = 30_000;

        private static readonly System.Threading.Lock s_serial = new System.Threading.Lock();
        private static readonly KernelEvent s_requested = new KernelEvent(autoReset: true);
        private static readonly KernelEvent s_answered = new KernelEvent(autoReset: true);
        private static volatile ThreadControlBlock* s_resolver;
        private static int s_context;
        private static string s_name;
        private static int s_found;
        private static volatile bool s_pending;

        /// <summary>Asks the host for <paramref name="simpleName"/> on behalf of <paramref name="context"/>; true if it provided something.</summary>
        public static bool Ask(LoadContext context, string simpleName)
        {
            ThreadControlBlock* resolver = s_resolver;
            if (resolver == null || resolver == Scheduler.Current)
                return false;
            lock (s_serial)
            {
                s_context = context.Id;
                s_name = simpleName;
                s_found = 0;
                s_pending = true;
                s_answered.Reset();
                s_requested.Set();
                bool answered = s_answered.Wait(TimeoutMilliseconds);
                s_pending = false;
                if (!answered)
                    Diagnostics.Log.WriteLine("os.net: no answer from the host for assembly " + simpleName);
                return answered && s_found != 0;
            }
        }

        /// <summary>
        /// OsNetHost_WaitAssemblyRequest: waits up to <paramref name="milliseconds"/> for a request; the calling thread is the
        /// host's resolver from now on.
        /// </summary>
        /// <returns>The name's length (written up to <paramref name="capacity"/>), its context in <paramref name="context"/>; -1 if none came.</returns>
        public static int Wait(int* context, char* buffer, int capacity, int milliseconds)
        {
            s_resolver = Scheduler.Current;
            if (!s_requested.Wait((ulong)milliseconds) || !s_pending)
                return -1;
            string name = s_name;
            *context = s_context;
            for (int i = 0; i < name.Length && i < capacity; i++)
                buffer[i] = name[i];
            return name.Length;
        }

        /// <summary>OsNetHost_AnswerAssemblyRequest: the request is served; <paramref name="found"/> is nonzero if an image was provided.</summary>
        public static void Answer(int found)
        {
            s_found = found;
            s_answered.Set();
        }

        /// <summary>OsNetHost_StopAssemblyRequests: the host is stopping; later requests are not asked.</summary>
        public static void Stop() => s_resolver = null;
    }
}
