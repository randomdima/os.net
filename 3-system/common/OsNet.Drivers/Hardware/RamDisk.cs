using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OsNet.Devices;

namespace OsNet.Drivers.Hardware
{
    /// <summary>
    /// A disk held in memory: a disk image the boot loader loaded (OsNetCap_RamDisk), read and written in place. A
    /// machine with no disk driver gets <c>/disk</c> this way (Hardware-Plan.md H4); its writes are lost at reset.
    /// </summary>
    public sealed unsafe class RamDisk : IBlockDevice
    {
        private const int SectorBytes = 512;

        private readonly byte* _data;

        /// <summary>The disk over <paramref name="bytes"/> bytes at <paramref name="data"/>, which must stay valid; a partial last sector is left out.</summary>
        public RamDisk(byte* data, ulong bytes)
        {
            _data = data;
            SectorCount = bytes / SectorBytes;
        }

        public int SectorSize => SectorBytes;
        public ulong SectorCount { get; }

        /// <summary>The disk images the boot loaded, in order.</summary>
        public static IReadOnlyList<RamDisk> FromBoot()
        {
            var disks = new List<RamDisk>();
            byte* data;
            ulong size;
            while (Nucleus.RamDisk(disks.Count, &data, &size) == 0)
                disks.Add(new RamDisk(data, size));
            return disks;
        }

        public void Read(ulong sector, Span<byte> destination)
            => new ReadOnlySpan<byte>(At(sector, destination.Length), destination.Length).CopyTo(destination);

        public void Write(ulong sector, ReadOnlySpan<byte> source)
            => source.CopyTo(new Span<byte>(At(sector, source.Length), source.Length));

        public ValueTask ReadAsync(ulong sector, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            Read(sector, destination.Span);
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteAsync(ulong sector, ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            Write(sector, source.Span);
            return ValueTask.CompletedTask;
        }

        private byte* At(ulong sector, int bytes)
        {
            if (bytes % SectorBytes != 0)
                throw new ArgumentException("RAM disk: transfers are whole sectors");
            if (sector > SectorCount || (ulong)(bytes / SectorBytes) > SectorCount - sector)
                throw new ArgumentOutOfRangeException(nameof(sector), "RAM disk: beyond the end of the disk");
            return _data + sector * SectorBytes;
        }
    }

    public static class RamDiskServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the boot's disk images as <see cref="IBlockDevice"/>s named after the block devices already registered
        /// (<c>disk0</c> on a machine whose PCI disks found none), so call it after <c>AddPciDevices</c>.
        /// </summary>
        public static IServiceCollection AddRamDisks(this IServiceCollection services)
        {
            int next = services.Count(d => d.IsKeyedService && d.ServiceType == typeof(IBlockDevice));
            foreach (RamDisk disk in RamDisk.FromBoot())
            {
                string name = "disk" + next++;
                services.AddKeyedSingleton<IBlockDevice>(name, disk);
                services.AddSingleton<IBlockDevice>(disk);
            }
            return services;
        }
    }
}
