using OsNet.Apps;
using OsNet.Host;

namespace OsNet.Kernel.HostTests;

/// <summary>What the host's monitoring contracts compute apart from the machine (Desktop-Plan.md DT5): CPUID's names, PCI kinds, the status history.</summary>
public sealed class SystemMonitoringTests
{
    [Fact]
    public void VendorAndBrandAreCpuidsText()
    {
        // "AuthenticAMD" as leaf 0 gives it: EBX "Auth", EDX "enti", ECX "cAMD".
        Assert.Equal("AuthenticAMD", SystemFacts.Vendor(0x68747541, 0x69746E65, 0x444D4163));
        uint[] brand = Registers("  AMD Ryzen 9 7940HS w/ Radeon 780M Graphics     ".PadRight(48, '\0'));
        Assert.Equal("AMD Ryzen 9 7940HS w/ Radeon 780M Graphics", SystemFacts.Brand(brand));
        Assert.Equal("", SystemFacts.Brand(new uint[12]));
    }

    [Theory]
    [InlineData(0x00A70F52u, 0x19, 0x75, 2)]        // AMD family 19h model 75h: base family F, extended family and model
    [InlineData(0x000906EAu, 6, 0x9E, 10)]          // Intel family 6 takes the extended model too
    [InlineData(0x00000F41u, 0xF, 4, 1)]            // family F with no extended family
    [InlineData(0x00010571u, 5, 7, 1)]              // family 5 ignores the extended model field
    public void SignatureAddsTheExtendedFieldsAsTheManualsSay(uint eax, int family, int model, int stepping)
        => Assert.Equal((family, model, stepping), SystemFacts.Signature(eax));

    [Theory]
    [InlineData(0x030000, "display controller")]
    [InlineData(0x020000, "network controller")]
    [InlineData(0x0C0330, "USB controller")]
    [InlineData(0x0C0500, "serial bus controller")]
    [InlineData(0xFF0000, "other")]
    public void PciClassesHaveKinds(int classCode, string kind) => Assert.Equal(kind, SystemFacts.PciKind(classCode));

    [Fact]
    public async Task HistoryKeepsTheNewestOldestFirstAndWakesAWaiter()
    {
        var history = new StatusHistory(capacity: 3);
        Assert.Empty(history.Read());
        long version = history.Version;
        Task next = history.WaitForChangeAsync(version);
        Assert.False(next.IsCompleted);
        for (int second = 1; second <= 5; second++)
            history.Add(new SystemStatus { UptimeNanoseconds = second * 1_000_000_000L });
        await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, history.Version);
        Assert.Equal(new[] { 3L, 4L, 5L }, history.Read().Select(sample => sample.UptimeNanoseconds / 1_000_000_000L));
        Assert.Equal(new[] { 5L }, history.Read(4_000_000_000L).Select(sample => sample.UptimeNanoseconds / 1_000_000_000L));
        Assert.Empty(history.Read(5_000_000_000L));
        Assert.True(history.WaitForChangeAsync(version).IsCompleted);
        using var cancel = new CancellationTokenSource();
        Task waiting = history.WaitForChangeAsync(history.Version, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    private static uint[] Registers(string text)
    {
        var registers = new uint[text.Length / 4];
        for (int i = 0; i < registers.Length; i++)
            registers[i] = (uint)(text[i * 4] | text[i * 4 + 1] << 8 | text[i * 4 + 2] << 16 | text[i * 4 + 3] << 24);
        return registers;
    }
}
