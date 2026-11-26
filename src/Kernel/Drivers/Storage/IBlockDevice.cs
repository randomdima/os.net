using System;

namespace OsNet.Kernel.Drivers.Storage
{
    /// <summary>A disk: fixed-size sectors, read and written in whole sectors.</summary>
    internal interface IBlockDevice
    {
        int SectorSize { get; }
        ulong SectorCount { get; }

        /// <summary>Reads <c>destination.Length / SectorSize</c> sectors starting at <paramref name="sector"/>.</summary>
        void Read(ulong sector, Span<byte> destination);

        /// <summary>Writes <c>source.Length / SectorSize</c> sectors starting at <paramref name="sector"/>.</summary>
        void Write(ulong sector, ReadOnlySpan<byte> source);
    }
}
