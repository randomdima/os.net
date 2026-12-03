namespace OsNet.Apps
{
    /// <summary>The machine's state for a status view (System-UI-Plan.md U5.1), sampled when asked; the host keeps nothing per caller.</summary>
    public interface ISystemStatus
    {
        SystemStatus Sample();
    }

    /// <summary>One sample of <see cref="ISystemStatus"/>. Counters run from boot: a rate is the difference of two samples.</summary>
    public sealed class SystemStatus
    {
        /// <summary>
        /// Unique to this start of the host, 32 hexadecimal digits: a reboot or a reload of the nucleus gives a new one, and
        /// so does the host started again from the recovery shell (Remote-Diagnostics-Plan.md §3.5).
        /// </summary>
        public string BootId { get; init; }

        public long UptimeNanoseconds { get; init; }

        public int Processors { get; init; }

        /// <summary>Time all processors together spent busy (not halted) since boot.</summary>
        public long BusyNanoseconds { get; init; }

        public long ContextSwitches { get; init; }

        /// <summary>Physical memory the nucleus manages, and how much of it is free now.</summary>
        public long MemoryBytes { get; init; }

        public long MemoryFreeBytes { get; init; }

        /// <summary>Bytes the managed heap's live and not yet collected objects take (<c>GC.GetTotalMemory</c>).</summary>
        public long HeapBytes { get; init; }

        /// <summary>Garbage collections since boot, of any generation.</summary>
        public int Collections { get; init; }

        /// <summary>Whether a network interface has an address, and that address in dotted form (null without).</summary>
        public bool NetworkUp { get; init; }

        public string NetworkAddress { get; init; }

        /// <summary>
        /// The running image's build ID, its boot entry's <c>image.build=</c>: a hash of the nucleus, its modules, the data
        /// disk's files and the command line, stamped by the build (Remote-Diagnostics-Plan.md A8); null for an image built
        /// before the stamp.
        /// </summary>
        public string ImageBuild { get; init; }

        /// <summary>
        /// The commit the running image was built from, its boot entry's <c>image.source=</c>, with <c>+dirty</c> when the
        /// tree had uncommitted changes; null for an image built before that stamp.
        /// </summary>
        public string ImageSource { get; init; }

        /// <summary>Reloads since the firmware started the machine (<c>reload.boot=</c>): 0 for the bootloader's own image, the stick's on the device.</summary>
        public int ReloadBoot { get; init; }

        /// <summary>The trial this boot was reloaded with, in seconds; 0 for none.</summary>
        public int TrialSeconds { get; init; }

        /// <summary>Whole seconds left before the trial resets the machine; -1 when not on trial (confirmed, or none).</summary>
        public int TrialSecondsLeft { get; init; }
    }
}
