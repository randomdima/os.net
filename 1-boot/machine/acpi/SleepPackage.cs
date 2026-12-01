using System;

namespace OsNet.Kernel.Platform.Acpi
{
    /// <summary>
    /// A narrow reader of one AML object, <c>\_S5</c> (ACPI 6.5 §7.4.2): the SLP_TYP values that put the machine into
    /// soft-off, without an AML interpreter (Hardware-Plan.md §3.3). Hardware-free, so stock .NET tests it.
    /// </summary>
    /// <remarks>
    /// It finds <c>Name (_S5, Package () {…})</c>, at the root or not, and reads its first elements when they are integer
    /// constants (§20.2.3). Anything else (a method, a reference, a computed value) is refused: power-off then halts.
    /// A Name nested in an If is found as if it were not, which is the common firmware form (<c>If (SS5) { Name … }</c>).
    /// </remarks>
    internal static class SleepPackage
    {
        private const byte NameOp = 0x08;
        private const byte RootChar = 0x5C;
        private const byte PackageOp = 0x12;
        private const byte ZeroOp = 0x00, OneOp = 0x01, OnesOp = 0xFF;
        private const byte BytePrefix = 0x0A, WordPrefix = 0x0B, DWordPrefix = 0x0C, QWordPrefix = 0x0E;
        /// <summary>SLP_TYPx is three bits of PM1x_CNT.</summary>
        private const ulong MaxSleepType = 7;

        /// <summary>The SLP_TYPa and SLP_TYPb of <c>\_S5</c> in <paramref name="aml"/>, a definition block's AML after its header.</summary>
        public static bool TryReadS5(ReadOnlySpan<byte> aml, out byte typeA, out byte typeB)
        {
            typeA = typeB = 0;
            for (int at = 0; at + 6 <= aml.Length; at++)
            {
                if (aml[at] != NameOp)
                    continue;
                int name = aml[at + 1] == RootChar ? at + 2 : at + 1;
                if (name + 5 > aml.Length || aml[name] != '_' || aml[name + 1] != 'S' || aml[name + 2] != '5' || aml[name + 3] != '_')
                    continue;
                if (aml[name + 4] == PackageOp && TryReadPackage(aml[(name + 5)..], out typeA, out typeB))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// After PackageOp: PkgLength, NumElements, elements (§20.2.5.4). Two or more elements are SLP_TYPa and SLP_TYPb;
        /// a single element carries both, a in its low byte and b in the next (the ACPI 1.0 form).
        /// </summary>
        private static bool TryReadPackage(ReadOnlySpan<byte> aml, out byte typeA, out byte typeB)
        {
            typeA = typeB = 0;
            if (!TryReadPackageLength(aml, out int lengthBytes, out int packageLength) || packageLength > aml.Length || lengthBytes >= packageLength)
                return false;
            ReadOnlySpan<byte> package = aml[lengthBytes..packageLength];
            int count = package[0];
            int at = 1;
            if (count == 0 || !TryReadInteger(package, ref at, out ulong first))
                return false;
            ulong second;
            if (count == 1)
            {
                second = first >> 8 & 0xFF;
                first &= 0xFF;
            }
            else if (!TryReadInteger(package, ref at, out second))
                return false;
            if (first > MaxSleepType || second > MaxSleepType)
                return false;
            typeA = (byte)first;
            typeB = (byte)second;
            return true;
        }

        /// <summary>PkgLength (§20.2.4): bits 7–6 of the lead byte count the bytes that follow; the length includes itself.</summary>
        private static bool TryReadPackageLength(ReadOnlySpan<byte> aml, out int lengthBytes, out int length)
        {
            length = 0;
            lengthBytes = 0;
            if (aml.IsEmpty)
                return false;
            byte lead = aml[0];
            int following = lead >> 6;
            lengthBytes = 1 + following;
            if (aml.Length < lengthBytes)
                return false;
            if (following == 0)
            {
                length = lead & 0x3F;
                return true;
            }
            length = lead & 0x0F;
            for (int i = 0; i < following; i++)
                length |= aml[1 + i] << (4 + 8 * i);
            return true;
        }

        /// <summary>A constant integer element (ComputationalData, §20.2.3); false for anything else.</summary>
        private static bool TryReadInteger(ReadOnlySpan<byte> package, ref int at, out ulong value)
        {
            value = 0;
            if (at >= package.Length)
                return false;
            byte op = package[at++];
            int bytes;
            switch (op)
            {
                case ZeroOp:
                    return true;
                case OneOp:
                    value = 1;
                    return true;
                case OnesOp:
                    value = ulong.MaxValue;
                    return true;
                case BytePrefix: bytes = 1; break;
                case WordPrefix: bytes = 2; break;
                case DWordPrefix: bytes = 4; break;
                case QWordPrefix: bytes = 8; break;
                default:
                    return false;
            }
            if (at + bytes > package.Length)
                return false;
            for (int i = 0; i < bytes; i++)
                value |= (ulong)package[at + i] << (8 * i);
            at += bytes;
            return true;
        }
    }
}
