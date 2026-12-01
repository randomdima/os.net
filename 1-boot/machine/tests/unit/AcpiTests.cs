using OsNet.Kernel.Platform.Acpi;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The FADT fields and the <c>\_S5</c> reader against tables built with the values firmware was seen to use: the Ryzen 7
/// 255 mini PC's (read under Windows, Hardware-Plan.md §1.1) and QEMU's q35. The device's own tables stay out of the
/// repository until Hardware-Plan.md §8 decides where its data lives.
/// </summary>
public sealed class AcpiTests
{
    /// <summary>A FADT of <paramref name="length"/> bytes with a valid header; the fields are filled by the caller.</summary>
    private static byte[] FadtTable(int length, byte revision)
    {
        var table = new byte[length];
        "FACP"u8.CopyTo(table);
        BitConverter.TryWriteBytes(table.AsSpan(4), (uint)length);
        table[8] = revision;
        return table;
    }

    private static void Put32(byte[] table, int offset, uint value) => BitConverter.TryWriteBytes(table.AsSpan(offset), value);

    private static void PutAddress(byte[] table, int offset, byte space, byte bits, byte accessSize, ulong address)
    {
        table[offset] = space;
        table[offset + 1] = bits;
        table[offset + 3] = accessSize;
        BitConverter.TryWriteBytes(table.AsSpan(offset + 4), address);
    }

    /// <summary>The device's FADT as §1.1 records it: revision 6, an SMI port as reset register, PM1 blocks at 0x800.</summary>
    private static byte[] DeviceFadt()
    {
        byte[] table = FadtTable(276, 6);
        Put32(table, 48, 0xB2);                         // SMI_CMD
        table[52] = 0xA0;                               // ACPI_ENABLE
        Put32(table, 56, 0x800);                        // PM1a_EVT_BLK
        Put32(table, 64, 0x804);                        // PM1a_CNT_BLK
        table[88] = 4;                                  // PM1_EVT_LEN
        table[89] = 2;                                  // PM1_CNT_LEN
        table[109] = 0x02;                              // IAPC_BOOT_ARCH: 8042
        Put32(table, 112, 0x0020_C5BD);                 // RESET_REG_SUP, LOW_POWER_S0_IDLE_CAPABLE, not HW_REDUCED_ACPI
        PutAddress(table, 116, 1, 8, 0, 0xB2);          // RESET_REG
        table[128] = 0xBE;                              // RESET_VALUE
        BitConverter.TryWriteBytes(table.AsSpan(140), 0x1234_5000UL);   // X_DSDT
        PutAddress(table, 148, 1, 32, 2, 0x800);        // X_PM1a_EVT_BLK
        PutAddress(table, 172, 1, 16, 2, 0x804);        // X_PM1a_CNT_BLK
        return table;
    }

    [Fact]
    public void ReadsTheDevicesResetRegisterAndSleepControl()
    {
        Assert.True(Fadt.TryParse(DeviceFadt(), out Fadt fadt));
        Assert.True(fadt.ResetSupported);
        Assert.True(fadt.ResetRegister.IsIoPort);
        Assert.Equal((0xB2UL, (byte)0xBE), (fadt.ResetRegister.Address, fadt.ResetValue));
        Assert.True(fadt.Declares8042);
        Assert.False(fadt.HardwareReduced);
        Assert.Equal((0xB2u, (byte)0xA0), (fadt.SmiCommand, fadt.AcpiEnable));
        Assert.Equal((0x804UL, (byte)16), (fadt.Pm1aControl.Address, fadt.Pm1aControl.BitWidth));
        Assert.False(fadt.Pm1bControl.IsPresent);
        Assert.False(fadt.Pm1bControl.IsIoPort);
        GenericAddress status = Fadt.StatusHalf(fadt.Pm1aEvent);
        Assert.Equal((0x800UL, (byte)16), (status.Address, status.BitWidth));
        Assert.Equal(0x1234_5000UL, fadt.Dsdt);
    }

    /// <summary>QEMU's q35 FADT is revision 3; without X_ blocks the 32-bit ones and their lengths are used.</summary>
    [Fact]
    public void FallsBackToTheLegacyBlocks()
    {
        byte[] table = FadtTable(244, 3);
        Put32(table, 40, 0x7FFE_0040);                  // DSDT, with no X_DSDT
        Put32(table, 64, 0x604);
        table[89] = 2;
        Put32(table, 112, 1u << 10);
        PutAddress(table, 116, 1, 8, 0, 0xCF9);
        table[128] = 0x0F;
        Assert.True(Fadt.TryParse(table, out Fadt fadt));
        Assert.Equal((0x604UL, (byte)16, GenericAddress.SystemIo), (fadt.Pm1aControl.Address, fadt.Pm1aControl.BitWidth, fadt.Pm1aControl.Space));
        Assert.Equal((0xCF9UL, (byte)0x0F), (fadt.ResetRegister.Address, fadt.ResetValue));
        Assert.Equal(0x7FFE_0040UL, fadt.Dsdt);
        Assert.False(fadt.Declares8042);
    }

    [Fact]
    public void RevisionOneHasNoResetRegisterOrBootArchitecture()
    {
        byte[] table = FadtTable(116, 1);
        table[109] = 0x02;                              // reserved in revision 1
        Assert.True(Fadt.TryParse(table, out Fadt fadt));
        Assert.False(fadt.ResetSupported);
        Assert.False(fadt.Declares8042);
    }

    [Fact]
    public void RefusesWhatIsNotAWholeFadt()
    {
        byte[] table = DeviceFadt();
        Assert.False(Fadt.TryParse(table.AsSpan(0, 200), out _));      // the header's length says 276
        table[0] = (byte)'X';
        Assert.False(Fadt.TryParse(table, out _));
        Assert.False(Fadt.TryParse(FadtTable(100, 1), out _));
    }

    /// <summary>QEMU's DSDT: <c>Name (_S5, Package (0x04) { Zero, Zero, Zero, Zero })</c>.</summary>
    [Fact]
    public void ReadsQemusS5()
    {
        byte[] aml = [0x10, 0x05, 0x5C, 0x00, 0x00, 0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x12, 0x06, 0x04, 0x00, 0x00, 0x00, 0x00];
        Assert.True(SleepPackage.TryReadS5(aml, out byte a, out byte b));
        Assert.Equal((0, 0), (a, b));
    }

    /// <summary>A root-scoped name with byte constants, inside an If: the common form of AMI's DSDTs.</summary>
    [Fact]
    public void ReadsARootNameWithBytePrefixesInsideAnIf()
    {
        byte[] aml =
        [
            0xA0, 0x10, 0x53, 0x53, 0x35, 0x5F,         // If (SS5_) {
            0x08, 0x5C, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x12, 0x08, 0x04, 0x0A, 0x05, 0x0A, 0x03, 0x00, 0x00,
        ];
        Assert.True(SleepPackage.TryReadS5(aml, out byte a, out byte b));
        Assert.Equal((5, 3), (a, b));
    }

    [Fact]
    public void ReadsTwoBytePackageLengthsAndTheOneElementForm()
    {
        byte[] twoBytes = [0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x12, 0x4B, 0x00, 0x04, 0x0A, 0x07, 0x0A, 0x07, 0x0A, 0x00, 0x0A, 0x00];
        Assert.True(SleepPackage.TryReadS5(twoBytes, out byte a, out byte b));
        Assert.Equal((7, 7), (a, b));

        byte[] oneElement = [0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x12, 0x05, 0x01, 0x0B, 0x07, 0x05];
        Assert.True(SleepPackage.TryReadS5(oneElement, out a, out b));
        Assert.Equal((7, 5), (a, b));
    }

    [Fact]
    public void RefusesWhatItCannotReadWithoutAml()
    {
        byte[] method = [0x14, 0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x00, 0xA4, 0x00];
        Assert.False(SleepPackage.TryReadS5(method, out _, out _));
        byte[] reference = [0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x12, 0x07, 0x02, (byte)'S', (byte)'S', (byte)'5', (byte)'A'];
        Assert.False(SleepPackage.TryReadS5(reference, out _, out _));
        byte[] tooLarge = [0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x12, 0x05, 0x02, 0x0A, 0x08, 0x00];
        Assert.False(SleepPackage.TryReadS5(tooLarge, out _, out _));
        byte[] truncated = [0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x12, 0x09, 0x04, 0x0A];
        Assert.False(SleepPackage.TryReadS5(truncated, out _, out _));
    }

    /// <summary>A name that is not a package (here a buffer's bytes that happen to spell one) does not hide the real one.</summary>
    [Fact]
    public void KeepsLookingPastAFalseMatch()
    {
        byte[] aml =
        [
            0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x11, 0x03, 0x01, 0x00,
            0x08, (byte)'_', (byte)'S', (byte)'5', (byte)'_', 0x12, 0x06, 0x04, 0x01, 0x00, 0x00, 0x00,
        ];
        Assert.True(SleepPackage.TryReadS5(aml, out byte a, out _));
        Assert.Equal(1, a);
    }

    /// <summary>
    /// A MADT with two I/O APICs, the one serving GSIs 24 and up listed first (the device's MADT has two, Hardware-Plan.md
    /// §1.1), and the usual overrides: IRQ 0 to GSI 2, IRQ 9 level-triggered and active low.
    /// </summary>
    private static byte[] TwoIoApicMadt()
    {
        var entries = new List<byte>();
        void IoApic(byte id, uint address, uint gsiBase)
        {
            entries.AddRange([1, 12, id, 0]);
            entries.AddRange(BitConverter.GetBytes(address));
            entries.AddRange(BitConverter.GetBytes(gsiBase));
        }
        void Override(byte irq, uint gsi, ushort flags)
        {
            entries.AddRange([2, 10, 0, irq]);
            entries.AddRange(BitConverter.GetBytes(gsi));
            entries.AddRange(BitConverter.GetBytes(flags));
        }
        entries.AddRange([0, 8, 0, 0, 0, 0, 0, 0]);             // a local APIC
        IoApic(34, 0xFEC0_1000, 24);
        IoApic(33, 0xFEC0_0000, 0);
        Override(0, 2, 0);
        Override(9, 9, 0x000F);
        var table = new byte[44 + entries.Count];
        "APIC"u8.CopyTo(table);
        BitConverter.TryWriteBytes(table.AsSpan(4), (uint)table.Length);
        entries.CopyTo(table, 44);
        return table;
    }

    [Fact]
    public void RoutesIsaIrqsToTheIoApicThatServesTheirGsiNotTheFirstListed()
    {
        Assert.True(MadtLayout.TryParse(TwoIoApicMadt(), out MadtLayout madt));
        Assert.Equal(2, madt.IoApicCount);
        Assert.Equal(0xFEC0_1000u, madt.IoApicAddress(0));
        Assert.Equal(24u, madt.IoApicGsiBase(0));
        Assert.Equal(1u, madt.IsaGsi(1));
        Assert.Equal(1, madt.IoApicFor(madt.IsaGsi(1)));
        Assert.Equal(2u, madt.IsaGsi(0));
        Assert.Equal(0x000F, madt.IsaFlags(9));
        Assert.Equal(0, madt.IoApicFor(30));
    }

    [Fact]
    public void RefusesATableThatIsNotAMadt()
    {
        byte[] table = TwoIoApicMadt();
        table[0] = (byte)'X';
        Assert.False(MadtLayout.TryParse(table, out _));
        Assert.False(MadtLayout.TryParse(TwoIoApicMadt().AsSpan(0, 40), out _));
    }
}
