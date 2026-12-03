using System;
using System.Collections.Generic;
using System.Threading;

namespace OsNet.Drivers.Amd.Memory
{
    /// <summary>
    /// Who a <see cref="GpuMemory"/> is charged to (GPU-Device-Plan.md R13b): the driver, the Vulkan backend's own state, or
    /// an app. A block is charged when its heap hands it out and credited when it is disposed, so memory that is never given
    /// back (a teardown that could not stop the GPU's work) stays charged to its owner.
    /// </summary>
    public sealed class GpuMemoryAccount
    {
        private long _carveOut, _system, _blocks;

        internal GpuMemoryAccount(string name, int app)
        {
            Name = name;
            App = app;
        }

        /// <summary>The app's name, or what the driver's own memory is for.</summary>
        public string Name { get; }

        /// <summary>The app's id; 0 for the driver's own accounts.</summary>
        public int App { get; }

        public ulong CarveOutBytes => (ulong)Interlocked.Read(ref _carveOut);

        public ulong SystemBytes => (ulong)Interlocked.Read(ref _system);

        public long Blocks => Interlocked.Read(ref _blocks);

        internal void Charge(GpuMemoryKind kind, ulong bytes)
        {
            Interlocked.Add(ref kind == GpuMemoryKind.CarveOut ? ref _carveOut : ref _system, (long)bytes);
            Interlocked.Increment(ref _blocks);
        }

        internal void Credit(GpuMemoryKind kind, ulong bytes)
        {
            Interlocked.Add(ref kind == GpuMemoryKind.CarveOut ? ref _carveOut : ref _system, -(long)bytes);
            Interlocked.Decrement(ref _blocks);
        }

        /// <summary>One line: <c>NAME: carve-out N, system N, N blocks</c>.</summary>
        public string Describe()
            => $"{(App != 0 ? $"app {App} ({Name})" : Name)}: carve-out {Size(CarveOutBytes)}, system {Size(SystemBytes)}, {Blocks} blocks";

        /// <summary>KiB below 10 MiB, MiB with a decimal above.</summary>
        public static string Size(ulong bytes) => bytes < 10UL << 20 ? $"{bytes >> 10} KiB" : $"{bytes / 1048576.0:F1} MiB";
    }

    /// <summary>
    /// Every <see cref="GpuMemoryAccount"/> of one driver instance, shared by its two heaps: the driver's own, and one per
    /// name or app asked for. Accounts are never removed, so a holder's account stays the one listed.
    /// </summary>
    public sealed class GpuMemoryAccounts
    {
        private readonly Lock _lock = new Lock();
        private readonly List<GpuMemoryAccount> _accounts = [];

        public GpuMemoryAccounts() => _accounts.Add(Driver = new GpuMemoryAccount("the driver", 0));

        /// <summary>What a heap charges when the caller names no account: the driver's rings, firmware, tables and display.</summary>
        public GpuMemoryAccount Driver { get; }

        /// <summary>The account of app <paramref name="app"/> (named <paramref name="name"/> when first asked), or for <paramref name="app"/> 0, the account named <paramref name="name"/>.</summary>
        public GpuMemoryAccount For(int app, string name)
        {
            lock (_lock)
            {
                foreach (GpuMemoryAccount account in _accounts)
                {
                    if (app != 0 ? account.App == app : account.App == 0 && account.Name == name)
                        return account;
                }
                var made = new GpuMemoryAccount(name ?? $"app {app}", app);
                _accounts.Add(made);
                return made;
            }
        }

        /// <summary>The accounts holding memory now, the driver's first.</summary>
        public IReadOnlyList<GpuMemoryAccount> Holding()
        {
            var holding = new List<GpuMemoryAccount>();
            lock (_lock)
            {
                foreach (GpuMemoryAccount account in _accounts)
                {
                    if (account.Blocks != 0)
                        holding.Add(account);
                }
            }
            return holding;
        }

        /// <summary>The lines <c>gpu amd status</c> and the admin service show: a header, then an indented line per account holding memory.</summary>
        public IEnumerable<string> Describe()
        {
            IReadOnlyList<GpuMemoryAccount> holding = Holding();
            ulong carveOut = 0, system = 0;
            foreach (GpuMemoryAccount account in holding)
            {
                carveOut += account.CarveOutBytes;
                system += account.SystemBytes;
            }
            yield return $"memory by owner: carve-out {GpuMemoryAccount.Size(carveOut)}, system {GpuMemoryAccount.Size(system)} allocated";
            foreach (GpuMemoryAccount account in holding)
                yield return "  " + account.Describe();
        }
    }
}
