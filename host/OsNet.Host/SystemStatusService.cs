using System;
using OsNet.Apps;
using OsNet.Network;

namespace OsNet.Host
{
    /// <summary>The host's <see cref="ISystemStatus"/>: the nucleus's CPU and memory counters, the managed heap's, the network stack's address.</summary>
    internal sealed class SystemStatusService(NetworkStack network) : ISystemStatus
    {
        public SystemStatus Sample()
        {
            Nucleus.CpuValues(out ulong up, out int processors, out ulong idle, out ulong switches);
            Nucleus.Memory(out ulong managed, out ulong free, out _);
            bool networkUp = network.HasInterface && network.Address != 0;
            return new SystemStatus
            {
                UptimeNanoseconds = (long)up,
                Processors = processors,
                BusyNanoseconds = (long)Math.Max(0, (double)up * processors - idle),
                ContextSwitches = (long)switches,
                MemoryBytes = (long)managed,
                MemoryFreeBytes = (long)free,
                HeapBytes = GC.GetTotalMemory(forceFullCollection: false),
                Collections = GC.CollectionCount(0),
                NetworkUp = networkUp,
                NetworkAddress = networkUp ? IPv4.Format(network.Address) : null,
            };
        }
    }
}
