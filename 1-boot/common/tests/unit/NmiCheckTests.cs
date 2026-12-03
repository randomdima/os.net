using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The NMI check's clock and rule (Remote-Diagnostics-Plan.md A10): the core counter's event select and its period, the
/// overflow test the NMI makes, and when a check is late.
/// </summary>
public sealed class NmiCheckTests
{
    [Fact]
    public void The_event_is_unhalted_cycles_in_every_mode_with_an_interrupt()
        => Assert.Equal(0x0053_0076UL, CycleCounterBits.EventSelect);

    [Theory]
    [InlineData(1UL)]
    [InlineData(3_000_000_000UL)]
    [InlineData((1UL << 47) - 1)]
    public void A_preloaded_counter_overflows_after_exactly_its_cycles(ulong cycles)
    {
        ulong counter = CycleCounterBits.Preload(cycles);
        Assert.False(CycleCounterBits.Overflowed(counter));
        Assert.False(CycleCounterBits.Overflowed((counter + cycles - 1) & CycleCounterBits.CounterMask));
        Assert.True(CycleCounterBits.Overflowed((counter + cycles) & CycleCounterBits.CounterMask));
    }

    [Fact]
    public void The_cleared_top_bit_is_the_overflow()
    {
        Assert.True(CycleCounterBits.Overflowed(0));
        Assert.False(CycleCounterBits.Overflowed(CycleCounterBits.CounterTopBit));
    }

    [Theory]
    [InlineData(0UL, 100UL, 10UL, false)]       // never: not watched yet
    [InlineData(80UL, 100UL, 10UL, true)]
    [InlineData(90UL, 100UL, 10UL, false)]      // exactly the timeout
    [InlineData(101UL, 100UL, 10UL, false)]     // written by another CPU after this one read the TSC
    public void A_check_is_late_only_past_the_timeout(ulong at, ulong now, ulong timeout, bool late)
        => Assert.Equal(late, WatchdogPolicy.Late(at, now, timeout));

    /// <summary>
    /// The window in which an NMI without an overflow is taken for the counter's own, late, stays a small part of the
    /// period between a CPU's counter NMIs (about a second): an NMI from elsewhere (QEMU's monitor) mostly still dumps.
    /// </summary>
    [Fact]
    public void The_late_counter_window_is_a_small_part_of_a_period()
        => Assert.InRange(WatchdogPolicy.LateCounterNmiMilliseconds, 1UL, 1000UL / 4);
}
