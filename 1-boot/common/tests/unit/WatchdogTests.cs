using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Platform;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The watchdogs' policy (Remote-Diagnostics-Plan.md A6): which boots run them, read from a command line as the nucleus
/// reads it (a name's first value); and the FCH watchdog's register values, which keep the reset action and the bits the
/// driver does not own.
/// </summary>
public sealed class WatchdogTests
{
    [Theory]
    [InlineData("", 0UL)]
    [InlineData("Apps.Start=admin", 0UL)]
    [InlineData("reload.boot=1 reload.trial=120", WatchdogPolicy.DefaultSeconds)]
    [InlineData("reload.boot=1 reload.trial=0", 0UL)]
    [InlineData("reload.trial=120 watchdog=off", 0UL)]
    [InlineData("watchdog=30", 30UL)]
    [InlineData("watchdog=0x1e reload.trial=60", 30UL)]
    [InlineData("watchdog=30 watchdog=off", 30UL)]
    [InlineData("watchdog=off watchdog=30", 0UL)]
    [InlineData("watchdogs=30 reload.trial=60", WatchdogPolicy.DefaultSeconds)]
    [InlineData("reload.trial=x", 0UL)]
    public void The_software_watchdog_runs_on_trial_or_when_asked(string commandLine, ulong seconds)
        => Assert.Equal(seconds, WatchdogPolicy.SoftwareSeconds(commandLine));

    [Fact]
    public void The_hardware_watchdog_outlasts_the_software_one_s_own_reset()
        => Assert.Equal(WatchdogPolicy.DefaultSeconds + WatchdogPolicy.HardwareMarginSeconds, WatchdogPolicy.HardwareSeconds(WatchdogPolicy.DefaultSeconds));

    [Theory]
    [InlineData(0x00, 0x03)]
    [InlineData(0x0C, 0x03)]
    [InlineData(0xF1, 0xF3)]
    [InlineData(0x0E, 0x03)]
    public void Decoding_turns_the_watchdog_on_at_one_second_and_keeps_the_rest(byte found, byte written)
        => Assert.Equal(written, FchWatchdogBits.DecodeByte3(found));

    [Fact]
    public void Control_values_keep_the_reset_action_and_foreign_bits()
    {
        const uint foreign = 0xFFFF_FF70;
        uint poweringOffAndFired = foreign | FchWatchdogBits.ActionPowerOff | FchWatchdogBits.Fired | FchWatchdogBits.Disabled;

        Assert.Equal(foreign | FchWatchdogBits.Disabled | FchWatchdogBits.Run, FchWatchdogBits.Running(poweringOffAndFired));
        Assert.Equal(foreign | FchWatchdogBits.Disabled | FchWatchdogBits.Run | FchWatchdogBits.Trigger, FchWatchdogBits.Feed(poweringOffAndFired));
        Assert.Equal(foreign | FchWatchdogBits.Disabled, FchWatchdogBits.Stopped(poweringOffAndFired | FchWatchdogBits.Run, clearFired: false));
        Assert.Equal(foreign | FchWatchdogBits.Disabled | FchWatchdogBits.Fired, FchWatchdogBits.Stopped(poweringOffAndFired | FchWatchdogBits.Run, clearFired: true));
    }

    [Theory]
    [InlineData(0UL, 1U)]
    [InlineData(30UL, 30U)]
    [InlineData(0xFFFFUL, 0xFFFFU)]
    [InlineData(100_000UL, 0xFFFFU)]
    public void The_count_is_whole_seconds_within_sixteen_bits(ulong seconds, uint count)
        => Assert.Equal(count, FchWatchdogBits.Count(seconds));
}
