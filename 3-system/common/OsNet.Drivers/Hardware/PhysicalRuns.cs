namespace OsNet.Drivers.Hardware
{
    /// <summary>[<see cref="Physical"/>, + <see cref="Length"/>): physically contiguous memory behind part of a virtual range.</summary>
    public readonly record struct PhysicalRun(ulong Physical, ulong Length);

    /// <summary>
    /// The physical memory behind memory the CPU already has (<c>OsNetCap_PhysicalRuns</c>): how a driver gives a device a
    /// pinned GC array, which never moves and whose pages the GC heap never unmaps (OS-Plan.md D72).
    /// </summary>
    public static unsafe class PhysicalRuns
    {
        /// <summary>
        /// The runs behind [<paramref name="address"/>, + <paramref name="bytes"/>), in order, adjacent pages merged; null
        /// if any of it is unmapped or is not RAM (a device's memory, the kernel image).
        /// </summary>
        /// <remarks>One walk of the kernel's page tables per call: meant for a block taken once, not per allocation.</remarks>
        public static PhysicalRun[] Of(void* address, ulong bytes)
        {
            int count = Nucleus.PhysicalRuns(address, bytes, null, 0);
            if (count < 0)
                return null;
            ulong[] pairs = new ulong[2 * count];
            fixed (ulong* runs = pairs)
            {
                if (Nucleus.PhysicalRuns(address, bytes, runs, count) != count)
                    return null;
            }
            var result = new PhysicalRun[count];
            for (int i = 0; i < count; i++)
                result[i] = new PhysicalRun(pairs[2 * i], pairs[2 * i + 1]);
            return result;
        }
    }
}
