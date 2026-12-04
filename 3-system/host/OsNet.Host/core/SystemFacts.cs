using System;
using System.Text;

namespace OsNet.Host
{
    /// <summary>How <see cref="SystemInformationService"/> reads CPUID and PCI class codes, apart from the machine so it is tested on stock .NET.</summary>
    internal static class SystemFacts
    {
        /// <summary>The vendor from leaf 0 (EBX, EDX, ECX).</summary>
        public static string Vendor(uint ebx, uint edx, uint ecx) => Text(ebx, edx, ecx);

        /// <summary>The brand string from leaves 0x80000002–4, each as EAX, EBX, ECX, EDX: NUL-ended, padded with spaces either side.</summary>
        public static string Brand(ReadOnlySpan<uint> registers)
        {
            string text = Text(registers);
            int nul = text.IndexOf('\0');
            return (nul < 0 ? text : text.Substring(0, nul)).Trim();
        }

        /// <summary>Family, model and stepping from leaf 1's EAX, the extended fields added as the vendors' manuals say.</summary>
        public static (int Family, int Model, int Stepping) Signature(uint eax)
        {
            int baseFamily = (int)(eax >> 8) & 0xF, model = (int)(eax >> 4) & 0xF;
            int family = baseFamily == 0xF ? baseFamily + ((int)(eax >> 20) & 0xFF) : baseFamily;
            if (baseFamily is 0x6 or 0xF)
                model += ((int)(eax >> 16) & 0xF) << 4;
            return (family, model, (int)eax & 0xF);
        }

        /// <summary>A PCI base class in words (the PCI Code and ID Assignment specification's names, shortened).</summary>
        public static string PciKind(int classCode) => (classCode >> 16) switch
        {
            0x00 => "unclassified",
            0x01 => "storage controller",
            0x02 => "network controller",
            0x03 => "display controller",
            0x04 => "multimedia controller",
            0x05 => "memory controller",
            0x06 => "bridge",
            0x07 => "communication controller",
            0x08 => "system peripheral",
            0x09 => "input controller",
            0x0A => "docking station",
            0x0B => "processor",
            0x0C => (classCode >> 8 & 0xFF) == 0x03 ? "USB controller" : "serial bus controller",
            0x0D => "wireless controller",
            0x0E => "intelligent controller",
            0x0F => "satellite controller",
            0x10 => "encryption controller",
            0x11 => "signal processing controller",
            0x12 => "processing accelerator",
            0x13 => "non-essential instrumentation",
            _ => "other",
        };

        private static string Text(params ReadOnlySpan<uint> registers)
        {
            var text = new StringBuilder(registers.Length * 4);
            foreach (uint register in registers)
            {
                for (int shift = 0; shift < 32; shift += 8)
                    text.Append((char)(byte)(register >> shift));
            }
            return text.ToString();
        }
    }
}
