using OsNet.Host;
using OsNet.Host.Apps;

namespace OsNet.Kernel.HostTests;

/// <summary>The host's supervision decisions (Remote-Diagnostics-Plan.md A7): the network's silences and an app's health checks.</summary>
public sealed class SupervisionTests
{
    private const long Start = 5_000, Reset = 30_000, Unreachable = 300_000;

    [Fact]
    public void A_silence_resets_the_interface_then_again_after_as_long_then_the_machine()
    {
        var watch = new ReachabilityWatch(Start, Reset, Unreachable);
        Assert.Equal(ReachabilityWatch.Action.None, watch.Decide(Start + Reset - 1, -1, judged: true));
        Assert.Equal(ReachabilityWatch.Action.ResetInterface, watch.Decide(Start + Reset, -1, judged: true));
        Assert.Equal(ReachabilityWatch.Action.None, watch.Decide(Start + Reset + 1000, -1, judged: true));
        Assert.Equal(ReachabilityWatch.Action.ResetInterface, watch.Decide(Start + 2 * Reset, -1, judged: true));
        Assert.Equal(ReachabilityWatch.Action.ResetMachine, watch.Decide(Start + Unreachable, -1, judged: true));
        Assert.Equal(Unreachable, watch.SilentMilliseconds);
    }

    [Fact]
    public void Proof_starts_the_silence_again()
    {
        var watch = new ReachabilityWatch(Start, Reset, Unreachable);
        Assert.Equal(ReachabilityWatch.Action.ResetInterface, watch.Decide(Start + Reset, -1, judged: true));
        long proof = Start + Reset + 2000;
        Assert.Equal(ReachabilityWatch.Action.None, watch.Decide(proof + Reset - 1, proof, judged: true));
        Assert.Equal(ReachabilityWatch.Action.ResetInterface, watch.Decide(proof + Reset, proof, judged: true));
        Assert.Equal(ReachabilityWatch.Action.None, watch.Decide(proof + Unreachable - 1, proof + Unreachable - 1, judged: true));
    }

    [Fact]
    public void Nothing_to_probe_is_not_judged_and_zero_turns_a_reset_off()
    {
        Assert.Equal(ReachabilityWatch.Action.None, new ReachabilityWatch(Start, Reset, Unreachable).Decide(Start + Unreachable, -1, judged: false));
        var noMachineReset = new ReachabilityWatch(Start, Reset, 0);
        Assert.Equal(ReachabilityWatch.Action.ResetInterface, noMachineReset.Decide(Start + 10 * Unreachable, -1, judged: true));
        Assert.Equal(ReachabilityWatch.Action.None, new ReachabilityWatch(Start, 0, 0).Decide(Start + 10 * Unreachable, -1, judged: true));
    }

    [Theory]
    [InlineData("admin", "admin", 0, null)]
    [InlineData("admin@8081/health", "admin", 8081, "/health")]
    [InlineData("admin@8081", "admin", 8081, "/")]
    public void Supervised_apps_are_named_with_an_optional_health_check(string spec, string name, int port, string path)
    {
        SupervisedApp app = SupervisedApp.Parse(spec);
        Assert.Equal((name, port, path), (app.Name, app.Port, app.Path));
        Assert.Equal(port == 0 ? name : $"{name}@{port}{path}", app.ToString());
    }

    [Theory]
    [InlineData("@8081/health")]
    [InlineData("admin@port/health")]
    [InlineData("admin@70000")]
    [InlineData("")]
    public void Malformed_specs_are_refused(string spec) => Assert.Null(SupervisedApp.Parse(spec));

    [Fact]
    public void Health_checks_wait_for_the_grace_then_three_failures_in_a_row_restart()
    {
        SupervisedApp app = SupervisedApp.Parse("admin@8081/health");
        app.Running(7, 0);
        Assert.True(app.Seen);
        Assert.False(app.ProbeDue(SupervisedApp.GraceSeconds * 1000 - 1));
        Assert.True(app.ProbeDue(SupervisedApp.GraceSeconds * 1000));
        Assert.False(app.ProbeDue(SupervisedApp.GraceSeconds * 1000 + 1));
        Assert.True(app.ProbeDue((SupervisedApp.GraceSeconds + SupervisedApp.ProbeSeconds) * 1000));
        Assert.False(app.Checked(healthy: false));
        Assert.False(app.Checked(healthy: false));
        Assert.False(app.Checked(healthy: true));
        Assert.False(app.Checked(healthy: false));
        Assert.False(app.Checked(healthy: false));
        Assert.True(app.Checked(healthy: false));

        app.Running(8, 100_000);
        Assert.Equal(0, app.Failures);
        Assert.False(app.ProbeDue(100_000 + SupervisedApp.GraceSeconds * 1000 - 1));
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\n", true)]
    [InlineData("HTTP/1.1 404 Not Found\r\n", true)]
    [InlineData("HTTP/1.1 500 Internal Server Error\r\n", false)]
    [InlineData("HTTP/1.1 503 Service Unavailable\r\n", false)]
    [InlineData("", false)]
    [InlineData("garbage", false)]
    public void A_server_that_answers_below_500_is_healthy(string answer, bool healthy)
        => Assert.Equal(healthy, SupervisedApp.Healthy(answer));

    [Fact]
    public void An_app_without_a_health_check_is_never_probed()
    {
        SupervisedApp app = SupervisedApp.Parse("admin");
        app.Running(1, 0);
        Assert.False(app.ProbeDue(long.MaxValue / 2));
    }
}
