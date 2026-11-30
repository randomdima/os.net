using System;
using Vortice.Vulkan;

namespace OsNet.Samples.Vulkan;

/// <summary>
/// GPU timestamps (vkCmdWriteTimestamp, core since Vulkan 1.0) in a ring of slots, one per frame a renderer keeps in
/// flight. A slot's results are read before the slot is next begun: the frame that wrote them has finished by then, so
/// reading never waits.
/// </summary>
internal sealed unsafe class Timestamps : IDisposable
{
    private readonly Gpu _gpu;
    private readonly VkQueryPool _pool;
    private readonly int _perSlot;
    private readonly bool[] _written;
    private readonly ulong _mask;

    private Timestamps(Gpu gpu, int slots, int perSlot)
    {
        (_gpu, _perSlot) = (gpu, perSlot);
        _written = new bool[slots];
        _mask = gpu.TimestampValidBits >= 64 ? ulong.MaxValue : (1ul << (int)gpu.TimestampValidBits) - 1;
        var info = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = (uint)(slots * perSlot) };
        VkQueryPool pool;
        Gpu.Check(gpu.Api.vkCreateQueryPool(&info, null, &pool), "vkCreateQueryPool");
        _pool = pool;
    }

    /// <summary>Timestamps for <paramref name="slots"/> slots of <paramref name="perSlot"/>; null where the queue has none.</summary>
    /// <remarks>Also null where the driver lacks the entry points: os.net's front end has null ones for what it does not forward.</remarks>
    public static Timestamps TryCreate(Gpu gpu, int slots, int perSlot)
    {
        if (gpu.TimestampValidBits == 0 || gpu.TimestampPeriod <= 0
            || gpu.Api.vkCreateQueryPool_ptr == null || gpu.Api.vkDestroyQueryPool_ptr == null || gpu.Api.vkCmdResetQueryPool_ptr == null
            || gpu.Api.vkCmdWriteTimestamp_ptr == null || gpu.Api.vkGetQueryPoolResults_ptr == null)
            return null;
        return new Timestamps(gpu, slots, perSlot);
    }

    /// <summary>Reads <paramref name="slot"/>'s results from its last use into <paramref name="ticks"/>, if they are all there; true when read.</summary>
    /// <remarks>A round trip to the host on os.net's Venus front end: kept out of a frame's timed sections.</remarks>
    public bool TryRead(int slot, Span<ulong> ticks)
    {
        if (!_written[slot])
            return false;
        fixed (ulong* results = ticks)
            return _gpu.Api.vkGetQueryPoolResults(_pool, (uint)(slot * _perSlot), (uint)_perSlot, (nuint)(_perSlot * sizeof(ulong)), results,
                sizeof(ulong), VkQueryResultFlags.Bit64) == VkResult.Success;
    }

    /// <summary>Records the reset of <paramref name="slot"/>'s queries for this use.</summary>
    public void Begin(VkCommandBuffer commands, int slot)
    {
        _gpu.Api.vkCmdResetQueryPool(commands, _pool, (uint)(slot * _perSlot), (uint)_perSlot);
        _written[slot] = true;
    }

    /// <summary>Writes query <paramref name="query"/> of <paramref name="slot"/> once the work before it has passed <paramref name="stage"/>.</summary>
    public void Write(VkCommandBuffer commands, int slot, int query, VkPipelineStageFlags stage)
        => _gpu.Api.vkCmdWriteTimestamp(commands, stage, _pool, (uint)(slot * _perSlot + query));

    /// <summary>The time between two ticks, across the counter's wrap.</summary>
    public double Milliseconds(ulong from, ulong to) => ((to - from) & _mask) * (double)_gpu.TimestampPeriod / 1e6;

    public void Dispose() => _gpu.Api.vkDestroyQueryPool(_pool, null);
}
