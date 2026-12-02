using System;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Tools.AmdShaders;

/// <summary>A register's value as the stream left it: who wrote it last (the queue's preamble or the command buffer) and Mesa's name for it.</summary>
internal sealed record CapturedRegister(RegisterSpace Space, uint Offset, uint Value, string Name, bool FromPreamble);

/// <summary>
/// The capture's work packet and the registers as they stood when it was issued; <paramref name="OtherWork"/> counts the
/// work packets of another kind RADV issued for itself before it (a depth image's metadata initialised by a dispatch).
/// </summary>
internal sealed record CapturedWork(byte Opcode, uint[] Body, IReadOnlyDictionary<(RegisterSpace, uint), CapturedRegister> Registers, int OtherWork);

/// <summary>
/// Replays a submission's PM4 type-3 packets (the generated <see cref="Pm4.Opcode"/>s) to the register state at its one
/// work packet of the expected kind: every SET_*_REG write, last one wins, following INDIRECT_BUFFER calls into the IBs
/// they name.
/// </summary>
internal static class Pm4Replay
{
    /// <summary>The GFX11 register-pair packets (Mesa's <c>sid.h</c>), which RADV uses only on discrete GFX11 parts and GFX12: refused.</summary>
    private const byte SetContextRegPairs = 0xB8, SetContextRegPairsPacked = 0xB9, SetShRegPairs = 0xBA, SetShRegPairsPacked = 0xBB,
        SetUconfigRegPairs = 0xBC;
    /// <summary>A one-dword NOP (<c>PKT3_NOP_PAD</c>).</summary>
    private const uint NopPad = 0xFFFF1000;

    public static CapturedWork Run(Submission submission, byte expected)
    {
        var registers = new Dictionary<(RegisterSpace, uint), CapturedRegister>();
        var work = new CapturedWork[1];
        int other = 0;
        foreach (IndirectBuffer buffer in submission.Buffers)
        {
            bool preamble = buffer.Title.StartsWith("Preamble", StringComparison.Ordinal);
            if (!preamble && !buffer.Title.StartsWith("Main", StringComparison.Ordinal))
                throw new FormatException($"{submission.Pipeline}: an IB titled '{buffer.Title}'");
            Execute(submission.Pipeline, buffer, preamble, registers, expected, work, ref other);
        }
        return work[0] is { } found ? found with { OtherWork = other } : throw new FormatException($"{submission.Pipeline}: the stream has no dispatch or draw");
    }

    private static void Execute(string pipeline, IndirectBuffer buffer, bool preamble, Dictionary<(RegisterSpace, uint), CapturedRegister> registers,
        byte expected, CapturedWork[] work, ref int other)
    {
        List<uint> d = buffer.Dwords;
        int call = 0;
        int i = 0;
        while (i < d.Count)
        {
            uint header = d[i];
            if (header == NopPad || header >> 30 == 2)
            {
                i++;
                continue;
            }
            if (header >> 30 != 3)
                throw new FormatException($"{pipeline}: a type-{header >> 30} packet header {header:x8} in {buffer.Title}");
            byte opcode = (byte)(header >> 8);
            int count = (int)((header >> 16) & 0x3FFF) + 1;
            if (i + 1 + count > d.Count)
                throw new FormatException($"{pipeline}: packet {opcode:x2} runs past its IB");
            int body = i + 1;
            switch (opcode)
            {
                case Pm4.Opcode.SET_SH_REG:
                case Pm4.Opcode.SET_SH_REG_INDEX:
                    Set(RegisterSpace.Sh, body, count);
                    break;
                case Pm4.Opcode.SET_CONTEXT_REG:
                case Pm4.Opcode.SET_CONTEXT_REG_INDEX:
                    Set(RegisterSpace.Context, body, count);
                    break;
                case Pm4.Opcode.SET_UCONFIG_REG:
                case Pm4.Opcode.SET_UCONFIG_REG_INDEX:
                    Set(RegisterSpace.Uconfig, body, count);
                    break;
                case Pm4.Opcode.SET_CONFIG_REG:
                case SetContextRegPairs:
                case SetContextRegPairsPacked:
                case SetShRegPairs:
                case SetShRegPairsPacked:
                case SetUconfigRegPairs:
                    throw new FormatException($"{pipeline}: packet {opcode:x2}, which the conversion does not read, in {buffer.Title}");
                case Pm4.Opcode.INDIRECT_BUFFER:
                    // A chained IB's dwords follow in the dump as this one's; a called one was dumped as nested.
                    if ((d[body + 2] & (1u << 20)) == 0)
                    {
                        if (call >= buffer.Calls.Count || buffer.Calls[call].After != body + 3)
                            throw new FormatException($"{pipeline}: an IB called from {buffer.Title} was not dumped (is RADV_DEBUG=allbos set?)");
                        Execute(pipeline, buffer.Calls[call++].Buffer, preamble, registers, expected, work, ref other);
                    }
                    break;
                case Pm4.Opcode.DISPATCH_DIRECT:
                case Pm4.Opcode.DRAW_INDEX_AUTO:
                    if (preamble)
                        throw new FormatException($"{pipeline}: work in the preamble");
                    if (opcode != expected)
                    {
                        other++;
                        break;
                    }
                    if (work[0] != null)
                        throw new FormatException($"{pipeline}: a second {opcode:x2} packet");
                    work[0] = new CapturedWork(opcode, d.GetRange(body, count).ToArray(), new Dictionary<(RegisterSpace, uint), CapturedRegister>(registers), 0);
                    break;
                default:
                    if (opcode is Pm4.Opcode.DRAW_INDEX_2 or Pm4.Opcode.DRAW_INDIRECT or Pm4.Opcode.DISPATCH_INDIRECT)
                        throw new FormatException($"{pipeline}: work packet {opcode:x2}, which the capture never records");
                    break;
            }
            i = body + count;
        }
        if (call != buffer.Calls.Count)
            throw new FormatException($"{pipeline}: {buffer.Calls.Count - call} nested IBs in {buffer.Title} that no packet called");

        void Set(RegisterSpace space, int body, int count)
        {
            uint first = d[body] & 0xFFFF;
            for (int r = 1; r < count; r++)
            {
                uint offset = first + (uint)(r - 1);
                registers[(space, offset)] = new CapturedRegister(space, offset, d[body + r], buffer.Names[body + r], preamble);
            }
        }
    }
}
