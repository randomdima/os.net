using System.Collections.Generic;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Display
{
    /// <summary>
    /// The outputs the firmware drives, read from DCN's digital encoders (DIGs): which are enabled, their signal (DIG_BE_CNTL's
    /// <c>DIG_MODE</c>, as <c>enc1_setup()</c> in <c>dcn10_link_encoder.c</c> writes it), the front end each feeds from and
    /// that front end's timing generator, and a DisplayPort encoder's lanes. Reads only.
    /// </summary>
    public static class DcnOutput
    {
        /// <summary>One line per enabled encoder; "no encoder enabled" when none is.</summary>
        public static IEnumerable<string> Describe(IRegisterSpace mmio, DcnRegisters dcn)
        {
            bool any = false;
            for (int dig = 0; dig < dcn.DIG_DIG_BE_EN_CNTL_Count && dig < dcn.DIG_DIG_BE_CNTL_Count; dig++)
            {
                if ((Read(mmio, dcn.DIG_DIG_BE_EN_CNTL(dig)) & DcnRegisters.DIG_DIG_BE_EN_CNTL__DIG_ENABLE_MASK) == 0)
                    continue;
                any = true;
                uint back = Read(mmio, dcn.DIG_DIG_BE_CNTL(dig));
                uint mode = Field.Get(back, DcnRegisters.DIG_DIG_BE_CNTL__DIG_MODE_MASK, DcnRegisters.DIG_DIG_BE_CNTL__DIG_MODE__SHIFT);
                uint frontEnds = Field.Get(back, DcnRegisters.DIG_DIG_BE_CNTL__DIG_FE_SOURCE_SELECT_MASK, DcnRegisters.DIG_DIG_BE_CNTL__DIG_FE_SOURCE_SELECT__SHIFT);
                var line = new System.Text.StringBuilder($"output: DIG{(char)('A' + dig)} enabled, {Signal(mode)} (DIG_MODE {mode})");
                for (int fe = 0; fe < dcn.DIG_DIG_FE_CNTL_Count; fe++)
                {
                    if ((frontEnds & 1u << fe) == 0)
                        continue;
                    uint otg = Field.Get(Read(mmio, dcn.DIG_DIG_FE_CNTL(fe)), DcnRegisters.DIG_DIG_FE_CNTL__DIG_SOURCE_SELECT_MASK, DcnRegisters.DIG_DIG_FE_CNTL__DIG_SOURCE_SELECT__SHIFT);
                    line.Append($", front end {(char)('A' + fe)} from timing generator {otg}");
                }
                if (mode is 0 or 5 && dig < dcn.DP_DP_CONFIG_Count)
                    line.Append($", {Field.Get(Read(mmio, dcn.DP_DP_CONFIG(dig)), DcnRegisters.DP_DP_CONFIG__DP_UDI_LANES_MASK, DcnRegisters.DP_DP_CONFIG__DP_UDI_LANES__SHIFT) + 1} lanes");
                yield return line.ToString();
            }
            if (!any)
                yield return "output: no encoder enabled";
        }

        /// <summary><c>enc1_setup()</c>'s values: 0 DisplayPort SST, 1 LVDS, 2 DVI (TMDS), 3 HDMI (TMDS), 5 DisplayPort MST.</summary>
        public static string Signal(uint mode) => mode switch
        {
            0 => "DisplayPort", 1 => "LVDS", 2 => "DVI (TMDS)", 3 => "HDMI (TMDS)", 5 => "DisplayPort MST", _ => "an unknown signal",
        };

        private static uint Read(IRegisterSpace mmio, Register register) => mmio.Read32((uint)register.ByteOffset);
    }
}
