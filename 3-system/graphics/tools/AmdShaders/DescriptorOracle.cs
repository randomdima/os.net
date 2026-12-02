using System;
using System.Globalization;
using System.Linq;
using OsNet.Drivers.Amd.Shaders;
using Vortice.Vulkan;

namespace OsNet.Tools.AmdShaders;

/// <summary>
/// RADV's image and sampler descriptors (GPU-Device-Plan.md R10's oracle for the backend's T# and S#), one line each in
/// <c>key=value</c> form: the census's formats (GPU-Shader-Census.md §2) linear and optimal at several sizes, an array
/// viewed whole and by layer, component mappings, compressed images; its samplers and their neighbours; and combined
/// image samplers. Printed by <see cref="Capture.Descriptors"/> after the storage buffers.
/// </summary>
internal static class DescriptorOracle
{
    private sealed record ImageCase(VkFormat Format, VkImageTiling Tiling, uint Width, uint Height, VkImageUsageFlags Usage,
        uint Layers = 1, VkImageViewType View = VkImageViewType.Image2D, uint BaseLayer = 0, uint LayerCount = 1, string Map = "iiii");

    private const VkImageUsageFlags Texture = VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst;
    /// <summary>A texture also written by shaders; storage is left out where RADV does not offer it for the format.</summary>
    private const VkImageUsageFlags Written = Texture | VkImageUsageFlags.Storage;

    private static readonly ImageCase[] Images =
    [
        new(VkFormat.B8G8R8A8Unorm, VkImageTiling.Linear, 640, 400, Written),
        new(VkFormat.B8G8R8A8Unorm, VkImageTiling.Optimal, 640, 400, Written),
        new(VkFormat.B8G8R8A8Unorm, VkImageTiling.Optimal, 640, 400, VkImageUsageFlags.Sampled | VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc),
        new(VkFormat.B8G8R8A8Unorm, VkImageTiling.Optimal, 333, 77, Written),
        new(VkFormat.B8G8R8A8Unorm, VkImageTiling.Linear, 1, 1, Written),
        new(VkFormat.B8G8R8A8Unorm, VkImageTiling.Linear, 1920, 1080, Texture),
        new(VkFormat.B8G8R8A8Unorm, VkImageTiling.Optimal, 2560, 1600, Texture),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Linear, 256, 256, Written),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Optimal, 256, 256, Written),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Optimal, 64, 64, Written),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Optimal, 4, 4, Texture),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Optimal, 1, 1, Written),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Linear, 333, 77, Written),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Optimal, 64, 64, Written, View: VkImageViewType.Image2DArray),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Optimal, 64, 64, Written, Map: "bgr1"),
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Optimal, 64, 64, Texture, Map: "1r0i"),
        new(VkFormat.R8Unorm, VkImageTiling.Optimal, 2048, 2048, Texture, 2, VkImageViewType.Image2DArray, 0, 2),
        new(VkFormat.R8Unorm, VkImageTiling.Optimal, 2048, 2048, Texture, 2, VkImageViewType.Image2DArray, 1, 1),
        new(VkFormat.R8Unorm, VkImageTiling.Optimal, 2048, 2048, Texture, 2, VkImageViewType.Image2D, 1, 1),
        new(VkFormat.R8Unorm, VkImageTiling.Linear, 64, 64, Written),
        new(VkFormat.R8Unorm, VkImageTiling.Optimal, 333, 77, Written),
        new(VkFormat.R8Unorm, VkImageTiling.Optimal, 333, 77, Texture, Map: "111r"),
        new(VkFormat.D32Sfloat, VkImageTiling.Optimal, 640, 400, Texture),
        new(VkFormat.D32Sfloat, VkImageTiling.Optimal, 64, 64, Texture, Map: "rrr1"),
        new(VkFormat.B8G8R8A8Srgb, VkImageTiling.Optimal, 64, 64, Texture),
        new(VkFormat.R8G8B8A8Srgb, VkImageTiling.Optimal, 64, 64, Texture),
        new(VkFormat.R8G8B8A8Srgb, VkImageTiling.Linear, 64, 64, Texture),
        // Compressed by RADV, DCC and TC-compatible HTILE: the backend does not compress (AmdImageDescriptorTests' mask).
        new(VkFormat.R8G8B8A8Unorm, VkImageTiling.Optimal, 1024, 1024, VkImageUsageFlags.Sampled | VkImageUsageFlags.ColorAttachment),
        new(VkFormat.D32Sfloat, VkImageTiling.Optimal, 640, 400, VkImageUsageFlags.Sampled | VkImageUsageFlags.DepthStencilAttachment),
    ];

    /// <summary>The census's samplers (TexturesScene's, the UI's) and their neighbours: every standard border colour, compare, anisotropy, clamped LODs.</summary>
    private static readonly SamplerDescription[] Samplers =
    [
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToEdge, VkBorderColor.FloatOpaqueBlack),
        Sampler(VkFilter.Nearest, VkSamplerAddressMode.ClampToEdge, VkBorderColor.FloatTransparentBlack),
        Sampler(VkFilter.Nearest, VkSamplerAddressMode.Repeat, VkBorderColor.FloatOpaqueBlack),
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToBorder, VkBorderColor.FloatTransparentBlack),
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToBorder, VkBorderColor.IntTransparentBlack),
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToBorder, VkBorderColor.FloatOpaqueBlack),
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToBorder, VkBorderColor.IntOpaqueBlack),
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToBorder, VkBorderColor.FloatOpaqueWhite),
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToBorder, VkBorderColor.IntOpaqueWhite),
        Sampler(VkFilter.Nearest, VkSamplerAddressMode.MirroredRepeat, VkBorderColor.FloatOpaqueWhite),
        Sampler(VkFilter.Nearest, VkSamplerAddressMode.MirrorClampToEdge, VkBorderColor.FloatOpaqueWhite),
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToBorder, VkBorderColor.FloatOpaqueWhite) with
            { CompareEnable = true, CompareOp = (uint)VkCompareOp.LessOrEqual },
        Sampler(VkFilter.Nearest, VkSamplerAddressMode.ClampToEdge, VkBorderColor.FloatOpaqueBlack) with
            { CompareEnable = true, CompareOp = (uint)VkCompareOp.Greater },
        Sampler(VkFilter.Linear, VkSamplerAddressMode.Repeat, VkBorderColor.FloatOpaqueBlack) with
            { MipmapMode = (uint)VkSamplerMipmapMode.Linear, AnisotropyEnable = true, MaxAnisotropy = 16, MaxLod = 1000 },
        Sampler(VkFilter.Linear, VkSamplerAddressMode.Repeat, VkBorderColor.FloatOpaqueBlack) with
            { MagFilter = (uint)VkFilter.Nearest, AnisotropyEnable = true, MaxAnisotropy = 4.5f, MipLodBias = 1.5f, MinLod = 1, MaxLod = 8 },
        Sampler(VkFilter.Linear, VkSamplerAddressMode.Repeat, VkBorderColor.FloatOpaqueBlack) with { AnisotropyEnable = true, MaxAnisotropy = 1 },
        Sampler(VkFilter.Nearest, VkSamplerAddressMode.Repeat, VkBorderColor.FloatOpaqueBlack) with { MaxAnisotropy = 8 },
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToEdge, VkBorderColor.FloatOpaqueBlack) with
            { MipmapMode = (uint)VkSamplerMipmapMode.Linear, MipLodBias = -2.25f, MinLod = 0.3f, MaxLod = 3.5f },
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToEdge, VkBorderColor.FloatOpaqueBlack) with { MipLodBias = 40, MinLod = 20, MaxLod = 20 },
        Sampler(VkFilter.Linear, VkSamplerAddressMode.ClampToEdge, VkBorderColor.FloatOpaqueBlack) with { MipLodBias = -40, MinLod = -1, MaxLod = 15.999f },
        Sampler(VkFilter.Nearest, VkSamplerAddressMode.ClampToEdge, VkBorderColor.FloatOpaqueBlack) with { UnnormalizedCoordinates = true },
    ];

    public static void Print(RadvLayouts layouts)
    {
        foreach (ImageCase c in Images)
        {
            VkImageUsageFlags usage = c.Usage;
            if (!layouts.StorageImageSupported(c.Format, c.Tiling))
                usage &= ~VkImageUsageFlags.Storage;
            RadvImage image = layouts.Image(c.Format, c.Tiling, c.Width, c.Height, c.Layers, usage, c.View, c.BaseLayer, c.LayerCount, Mapping(c.Map), null);
            Console.WriteLine($"sampled-image {Keys(c, usage, image)}: {Words(image.Sampled)}");
            if (image.Storage != null)
                Console.WriteLine($"storage-image {Keys(c, usage, image)}: {Words(image.Storage)}");
        }
        foreach (SamplerDescription s in Samplers)
            Console.WriteLine($"sampler {Keys(s)}: {Words(layouts.SamplerWords(s))}");
        foreach ((ImageCase c, SamplerDescription s) in ((ImageCase, SamplerDescription)[])[
                     (Images.Single(i => i is { Format: VkFormat.R8G8B8A8Unorm, Width: 64, Map: "iiii", View: VkImageViewType.Image2D }), Samplers[0]),
                     (Images[0], Samplers[2])])
        {
            RadvImage image = layouts.Image(c.Format, c.Tiling, c.Width, c.Height, c.Layers, c.Usage, c.View, c.BaseLayer, c.LayerCount, Mapping(c.Map), s);
            Console.WriteLine($"combined-image-sampler {Keys(c, c.Usage, image)} {Keys(s)}: {Words(image.Combined)}");
        }
    }

    private static SamplerDescription Sampler(VkFilter filter, VkSamplerAddressMode address, VkBorderColor border) => new SamplerDescription
    {
        MagFilter = (uint)filter,
        MinFilter = (uint)filter,
        MipmapMode = (uint)VkSamplerMipmapMode.Nearest,
        AddressModeU = (uint)address,
        AddressModeV = (uint)address,
        AddressModeW = (uint)address,
        BorderColor = (uint)border,
    };

    /// <summary><c>i</c> identity, <c>0</c>, <c>1</c>, <c>r</c>, <c>g</c>, <c>b</c>, <c>a</c> per component, as AmdImageDescriptorTests reads them.</summary>
    private static VkComponentMapping Mapping(string map)
    {
        static VkComponentSwizzle One(char c) => (VkComponentSwizzle)"i01rgba".IndexOf(c);
        return new VkComponentMapping(One(map[0]), One(map[1]), One(map[2]), One(map[3]));
    }

    /// <summary>
    /// The case's keys, and the swizzle mode and pipe-bank XOR RADV chose, read back from its words (SW_MODE, and
    /// BASE_ADDRESS's bits below the image's address) so that the backend's builder is given the same.
    /// </summary>
    private static string Keys(ImageCase c, VkImageUsageFlags usage, RadvImage image)
    {
        uint[] words = image.Sampled;
        uint mode = (words[3] >> 20) & 0x1F;
        uint xor = words[0] ^ (uint)(image.Address >> 8);
        if ((image.Address & 0xFF) != 0 || (xor & 3) != 0)
            throw new InvalidOperationException($"image at 0x{image.Address:x}: word 0 is 0x{words[0]:x8}, not a 256-byte address with a GFX11 tile swizzle");
        string view = c.View == VkImageViewType.Image2D ? "2d" : "2d-array";
        return string.Create(CultureInfo.InvariantCulture,
            $"format={(uint)c.Format} tiling={(c.Tiling == VkImageTiling.Linear ? "linear" : "optimal")} size={c.Width}x{c.Height} layers={c.Layers} usage=0x{(uint)usage:x} view={view} layer={c.BaseLayer}+{c.LayerCount} map={c.Map} address=0x{image.Address:x16} mode={mode} xor={xor >> 2}");
    }

    private static string Keys(SamplerDescription s) => string.Create(CultureInfo.InvariantCulture,
        $"flags={s.Flags} mag={s.MagFilter} min={s.MinFilter} mip={s.MipmapMode} u={s.AddressModeU} v={s.AddressModeV} w={s.AddressModeW} bias={s.MipLodBias:R} anisotropy={(s.AnisotropyEnable ? 1 : 0)} max-anisotropy={s.MaxAnisotropy:R} compare={(s.CompareEnable ? 1 : 0)} op={s.CompareOp} min-lod={s.MinLod:R} max-lod={s.MaxLod:R} border={s.BorderColor} unnormalized={(s.UnnormalizedCoordinates ? 1 : 0)}");

    private static string Words(uint[] words) => string.Join(' ', words.Select(w => w.ToString("x8", CultureInfo.InvariantCulture)));
}
