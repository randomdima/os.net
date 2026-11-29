using System;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Devices
{
    /// <summary>A disk: fixed-size sectors, read and written in whole sectors.</summary>
    /// <remarks>
    /// Requests may be in flight concurrently, from any number of threads. The synchronous methods block the calling
    /// thread until the device completes; the asynchronous ones do not hold a thread while it works.
    /// </remarks>
    public interface IBlockDevice
    {
        int SectorSize { get; }
        ulong SectorCount { get; }

        /// <summary>Reads <c>destination.Length / SectorSize</c> sectors starting at <paramref name="sector"/>.</summary>
        void Read(ulong sector, Span<byte> destination);

        /// <summary>Writes <c>source.Length / SectorSize</c> sectors starting at <paramref name="sector"/>.</summary>
        void Write(ulong sector, ReadOnlySpan<byte> source);

        ValueTask ReadAsync(ulong sector, Memory<byte> destination, CancellationToken cancellationToken = default);

        ValueTask WriteAsync(ulong sector, ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default);
    }
}
