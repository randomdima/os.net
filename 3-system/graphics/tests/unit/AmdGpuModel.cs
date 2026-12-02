using System.Collections.Generic;
using System.Reflection;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The driver's model of the 780M (<see cref="SimulatedGpu"/>) with the device's 512 MiB carve-out, and what only the
    /// tests afford: the graphics core's registers found by reflection over the generated class, so an access to one
    /// while the core is powered down is counted (<see cref="SimulatedGpu.UnpoweredAccesses"/>).
    /// </summary>
    internal sealed class AmdGpuModel : SimulatedGpu
    {
        public new const ulong CarveOutBytes = 512UL << 20;

        private readonly HashSet<uint> _graphicsCore;

        public AmdGpuModel()
            : base(512) => _graphicsCore = AddressesOf(Regs.Gc);

        protected override bool IsGraphicsCore(uint address) => _graphicsCore != null && _graphicsCore.Contains(address);

        /// <summary>Every register address a block's generated class defines: its fields, and each family's units.</summary>
        public static HashSet<uint> AddressesOf(object registers) => [.. NamesOf(registers).Keys];

        /// <summary><see cref="AddressesOf"/> with each address's register name.</summary>
        public static Dictionary<uint, string> NamesOf(object registers)
        {
            var addresses = new Dictionary<uint, string>();
            foreach (FieldInfo field in registers.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (field.GetValue(registers) is Register r && r.IsPresent)
                    addresses.TryAdd(r.Address, field.Name);
            }
            foreach (MethodInfo method in registers.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.ReturnType != typeof(Register) || method.GetParameters().Length != 1)
                    continue;
                int count = (int)registers.GetType().GetProperty(method.Name + "_Count")!.GetValue(registers);
                for (int unit = 0; unit < count; unit++)
                {
                    var r = (Register)method.Invoke(registers, [unit]);
                    if (r.IsPresent)
                        addresses.TryAdd(r.Address, $"{method.Name}({unit})");
                }
            }
            return addresses;
        }
    }
}
