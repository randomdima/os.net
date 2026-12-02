using System;
using System.Threading;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Registers
{
    /// <summary>
    /// The GPU's registers by resolved address, as amdgpu's <c>RREG32</c>/<c>WREG32</c> reach them
    /// (<c>amdgpu_reg_access.c</c> <c>amdgpu_device_rreg()</c>): through BAR 5 when the register lies inside it, else
    /// through NBIO's <c>PCIE_INDEX2</c>/<c>PCIE_DATA2</c> pair with the register's byte address
    /// (<c>amdgpu_device_indirect_rreg()</c>), one access at a time.
    /// </summary>
    public sealed class AmdMmio
    {
        private readonly IRegisterSpace _bar;
        private readonly Lock _indirect = new Lock();
        private readonly Register _index, _data, _portIndex, _portData;

        /// <param name="bar">BAR 5, the registers, <paramref name="barLength"/> bytes of it.</param>
        public AmdMmio(IRegisterSpace bar, uint barLength, NbioRegisters nbio)
        {
            _bar = bar;
            BarLength = barLength;
            _index = nbio?.BIF_BX0_PCIE_INDEX2 ?? Register.Absent;
            _data = nbio?.BIF_BX0_PCIE_DATA2 ?? Register.Absent;
            _portIndex = nbio?.BIF_BX_PF0_RSMU_INDEX ?? Register.Absent;
            _portData = nbio?.BIF_BX_PF0_RSMU_DATA ?? Register.Absent;
        }

        /// <summary>
        /// A register of NBIO's PCIe port space, which amdgpu reaches through the RSMU index/data pair with its byte address
        /// (<c>RREG32_PCIE_PORT</c>: <c>amdgpu_device_pcie_port_rreg()</c>, <c>nbio_v7_7_get_pcie_port_index_offset()</c>).
        /// </summary>
        public uint ReadPort(Register register)
        {
            lock (_indirect)
            {
                SelectPort(register);
                return _bar.Read32((uint)_portData.ByteOffset);
            }
        }

        /// <summary><c>amdgpu_device_pcie_port_wreg()</c>: the index, read back, the data, read back.</summary>
        public void WritePort(Register register, uint value)
        {
            lock (_indirect)
            {
                SelectPort(register);
                _bar.Write32((uint)_portData.ByteOffset, value);
                _bar.Read32((uint)_portData.ByteOffset);
            }
        }

        private void SelectPort(Register register)
        {
            if (!register.IsPresent || !IsDirect(_portIndex) || !IsDirect(_portData) || register.ByteOffset > uint.MaxValue)
                throw new InvalidOperationException($"register {register} is not reachable through the RSMU_INDEX/DATA pair");
            _bar.Write32((uint)_portIndex.ByteOffset, (uint)register.ByteOffset);
            _bar.Read32((uint)_portIndex.ByteOffset);
        }

        public uint BarLength { get; }

        public bool IsDirect(Register register) => register.IsPresent && register.ByteOffset + 4 <= BarLength;

        /// <exception cref="InvalidOperationException">The register is absent, or beyond the BAR with no index pair to reach it.</exception>
        public uint Read(Register register)
        {
            if (IsDirect(register))
                return _bar.Read32((uint)register.ByteOffset);
            lock (_indirect)
            {
                SelectIndirect(register);
                return _bar.Read32((uint)_data.ByteOffset);
            }
        }

        public void Write(Register register, uint value)
        {
            if (IsDirect(register))
            {
                _bar.Write32((uint)register.ByteOffset, value);
                return;
            }
            lock (_indirect)
            {
                SelectIndirect(register);
                _bar.Write32((uint)_data.ByteOffset, value);
                _bar.Read32((uint)_data.ByteOffset);
            }
        }

        private void SelectIndirect(Register register)
        {
            if (!register.IsPresent)
                throw new InvalidOperationException("the register is absent in this IP version, or its base is not in the discovery table");
            if (!IsDirect(_index) || !IsDirect(_data) || register.ByteOffset > uint.MaxValue)
                throw new InvalidOperationException($"register {register} is beyond BAR 5 and the PCIE_INDEX2/DATA2 pair is not reachable");
            _bar.Write32((uint)_index.ByteOffset, (uint)register.ByteOffset);
            _bar.Read32((uint)_index.ByteOffset);
        }
    }
}
