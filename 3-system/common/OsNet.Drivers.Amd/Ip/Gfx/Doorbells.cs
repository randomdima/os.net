using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// The doorbell aperture (BAR 2): an engine takes a queue's new write pointer from a write to the queue's doorbell
    /// (<c>amdgpu_doorbell.h</c>; <c>WDOORBELL64</c>).
    /// </summary>
    public interface IDoorbells
    {
        /// <summary>Writes <paramref name="value"/> at the doorbell <paramref name="dwordIndex"/> dwords into the aperture, in one 64-bit store.</summary>
        void Ring64(uint dwordIndex, ulong value);
    }

    /// <summary>The doorbell BAR's first page, uncached, as amdgpu maps it (<c>amdgpu_doorbell_init()</c>): every kernel doorbell os.net rings lies in it.</summary>
    public sealed class MmioDoorbells(MmioRegion page) : IDoorbells
    {
        public const uint MappedBytes = 4096;

        public void Ring64(uint dwordIndex, ulong value) => page.Write64Single(dwordIndex * 4, value);
    }

    /// <summary>
    /// amdgpu's kernel doorbell assignment on SOC21, in 64-bit doorbells (<c>amdgpu_doorbell.h</c>
    /// <c>enum AMDGPU_NAVI10_DOORBELL_ASSIGNMENT</c>, <c>soc21.c</c> <c>soc21_init_doorbell_index()</c>; an enum, so ported
    /// by hand, GPU-Device-Bringup.md §6). A ring's doorbell is the dword index, twice these
    /// (<c>gfx_v11_0_compute_ring_init()</c>, <c>sdma_v6_0_sw_init()</c>: "get DWORD offset").
    /// </summary>
    public static class DoorbellIndex
    {
        public const uint Kiq = 0x000, MecRing0 = 0x003, UserqueueEnd = 0x08A, GfxRing0 = 0x08B, GfxUserqueueEnd = 0x0FF, SdmaEngine0 = 0x100;

        /// <summary><c>soc21_init_doorbell_index()</c>'s <c>sdma_doorbell_range</c>: 64-bit doorbells per SDMA engine.</summary>
        public const uint SdmaRange = 20;

        /// <summary>A 64-bit doorbell's dword index.</summary>
        public static uint Dword(uint index) => index << 1;
    }
}
