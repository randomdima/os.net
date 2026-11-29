using OsNet.Kernel.Runtime.Unwinding;

namespace OsNet.Kernel.HostTests;

public sealed unsafe class CallFrameInfoTests
{
    [Theory]
    [InlineData(new byte[] { 0x02 }, 2UL)]
    [InlineData(new byte[] { 0x7F }, 127UL)]
    [InlineData(new byte[] { 0x80, 0x01 }, 128UL)]
    [InlineData(new byte[] { 0xE5, 0x8E, 0x26 }, 624485UL)]
    public void ReadsUleb(byte[] encoded, ulong expected)
    {
        fixed (byte* start = encoded)
        {
            byte* p = start;
            Assert.Equal(expected, CallFrameInfo.ReadUleb(ref p));
            Assert.Equal(encoded.Length, (int)(p - start));
        }
    }

    [Theory]
    [InlineData(new byte[] { 0x02 }, 2L)]
    [InlineData(new byte[] { 0x7E }, -2L)]
    [InlineData(new byte[] { 0x78 }, -8L)]
    [InlineData(new byte[] { 0xFF, 0x00 }, 127L)]
    [InlineData(new byte[] { 0x80, 0x7F }, -128L)]
    public void ReadsSleb(byte[] encoded, long expected)
    {
        fixed (byte* start = encoded)
        {
            byte* p = start;
            Assert.Equal(expected, CallFrameInfo.ReadSleb(ref p));
            Assert.Equal(encoded.Length, (int)(p - start));
        }
    }

    /// <summary>CIE and FDE programs shaped like ILC's (push rbp; push rbx; sub rsp, 8), as llvm-dwarfdump shows them.</summary>
    private static FrameDescription Describe(byte* cie, int cieLength, byte* fde, int fdeLength) => new()
    {
        PcBegin = 0x1000,
        PcEnd = 0x1080,
        CieInstructions = cie,
        CieInstructionsEnd = cie + cieLength,
        Instructions = fde,
        InstructionsEnd = fde + fdeLength,
        CodeAlignment = 1,
        DataAlignment = -8,
        ReturnAddressRegister = DwarfRegister.ReturnAddress,
    };

    private static readonly byte[] CieProgram = { 0x0C, 0x07, 0x08, 0x90, 0x01 };   // def_cfa rsp+8; offset rip, 1*-8
    private static readonly byte[] FdeProgram =
    {
        0x41, 0x0E, 0x10, 0x86, 0x02,       // advance 1; def_cfa_offset 16; offset rbp at cfa-16
        0x41, 0x0E, 0x18, 0x83, 0x03,       // advance 1; def_cfa_offset 24; offset rbx at cfa-24
        0x44, 0x0E, 0x20,                   // advance 4; def_cfa_offset 32
        0x00, 0x00,                         // nop padding
    };

    [Theory]
    [InlineData(0x1000UL, 8L, false, false)]
    [InlineData(0x1001UL, 16L, true, false)]
    [InlineData(0x1004UL, 24L, true, true)]
    [InlineData(0x1006UL, 32L, true, true)]
    [InlineData(0x1050UL, 32L, true, true)]
    public void ComputesRowsAlongThePrologue(ulong pc, long cfaOffset, bool rbpSaved, bool rbxSaved)
    {
        fixed (byte* cie = CieProgram)
        fixed (byte* fde = FdeProgram)
        {
            FrameDescription description = Describe(cie, CieProgram.Length, fde, FdeProgram.Length);
            UnwindRow row;
            Assert.True(CallFrameInfo.ComputeRow(&description, pc, &row));
            Assert.Equal(DwarfRegister.Rsp, row.CfaRegister);
            Assert.Equal(cfaOffset, row.CfaOffset);
            Assert.True(row.IsSaved(DwarfRegister.ReturnAddress));
            Assert.Equal(-8L, row.SavedOffsets[DwarfRegister.ReturnAddress]);
            Assert.Equal(rbpSaved, row.IsSaved(DwarfRegister.Rbp));
            Assert.Equal(rbxSaved, row.IsSaved(DwarfRegister.Rbx));
            if (rbpSaved)
                Assert.Equal(-16L, row.SavedOffsets[DwarfRegister.Rbp]);
            if (rbxSaved)
                Assert.Equal(-24L, row.SavedOffsets[DwarfRegister.Rbx]);
        }
    }

    [Fact]
    public void RememberAndRestoreStateRoundTrip()
    {
        byte[] program =
        {
            0x41, 0x0E, 0x10, 0x86, 0x02,   // @1: cfa 16, rbp saved
            0x0A,                           // remember_state
            0x41, 0x0E, 0x08, 0xC6,         // @2: epilogue: cfa 8, restore rbp
            0x41, 0x0B,                     // @3: restore_state -> cfa 16, rbp saved
        };
        fixed (byte* cie = CieProgram)
        fixed (byte* fde = program)
        {
            FrameDescription description = Describe(cie, CieProgram.Length, fde, program.Length);
            UnwindRow row;
            Assert.True(CallFrameInfo.ComputeRow(&description, 0x1002, &row));
            Assert.Equal(8L, row.CfaOffset);
            Assert.False(row.IsSaved(DwarfRegister.Rbp));
            Assert.True(CallFrameInfo.ComputeRow(&description, 0x1003, &row));
            Assert.Equal(16L, row.CfaOffset);
            Assert.True(row.IsSaved(DwarfRegister.Rbp));
        }
    }

    [Fact]
    public void RejectsUnsupportedOpcodes()
    {
        byte[] program = { 0x10, 0x06, 0x00 };   // DW_CFA_expression: not emitted by ILC or clang here
        fixed (byte* cie = CieProgram)
        fixed (byte* fde = program)
        {
            FrameDescription description = Describe(cie, CieProgram.Length, fde, program.Length);
            UnwindRow row;
            Assert.False(CallFrameInfo.ComputeRow(&description, 0x1000, &row));
        }
    }

    /// <summary>
    /// RyuJIT CFI for <c>push rbp; mov rbp, rsp; push rbx</c> at offsets 0, 1, 4: as ILC's DwarfFde translates it,
    /// CFI_REL_OFFSET counts from the CFA's base, and each code applies from its own offset on.
    /// </summary>
    [Fact]
    public void InterpretsJitCfiCodes()
    {
        JitCfiCode* codes = stackalloc JitCfiCode[]
        {
            new JitCfiCode { CodeOffset = 1, Opcode = JitCfiCode.AdjustCfaOffset, DwarfRegister = -1, Offset = 8 },
            new JitCfiCode { CodeOffset = 1, Opcode = JitCfiCode.RelOffset, DwarfRegister = DwarfRegister.Rbp, Offset = 0 },
            new JitCfiCode { CodeOffset = 4, Opcode = JitCfiCode.DefCfaRegister, DwarfRegister = DwarfRegister.Rbp, Offset = 0 },
            new JitCfiCode { CodeOffset = 5, Opcode = JitCfiCode.RelOffset, DwarfRegister = DwarfRegister.Rbx, Offset = -8 },
        };
        var description = new FrameDescription { PcBegin = 0x1000, PcEnd = 0x1040, JitCfi = codes, JitCfiCount = 4 };
        UnwindRow row;

        Assert.True(CallFrameInfo.ComputeRow(&description, 0x1000, &row));
        Assert.Equal(DwarfRegister.Rsp, row.CfaRegister);
        Assert.Equal(8, row.CfaOffset);
        Assert.Equal(-8, row.SavedOffsets[DwarfRegister.ReturnAddress]);
        Assert.False(row.IsSaved(DwarfRegister.Rbp));

        Assert.True(CallFrameInfo.ComputeRow(&description, 0x1001, &row));
        Assert.Equal(16, row.CfaOffset);
        Assert.Equal(-16, row.SavedOffsets[DwarfRegister.Rbp]);

        Assert.True(CallFrameInfo.ComputeRow(&description, 0x1020, &row));
        Assert.Equal(DwarfRegister.Rbp, row.CfaRegister);
        Assert.Equal(16, row.CfaOffset);
        Assert.Equal(-24, row.SavedOffsets[DwarfRegister.Rbx]);
    }
}
