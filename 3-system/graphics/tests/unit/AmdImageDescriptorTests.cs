using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// GPU-Device-Plan.md R10's image and sampler descriptors (<see cref="ImageDescriptor"/>, <see cref="SamplerDescriptor"/>)
    /// against RADV's own, AmdDescriptors.txt (made by <c>amd-shaders descriptors</c> on the drm-shim), and against the
    /// immutable samplers' words in the image's bundle.
    /// </summary>
    /// <remarks>
    /// One mask, named <see cref="ImageDescriptor.Word6CompressionMask"/>: RADV compresses an attachment large enough
    /// (DCC above 512x512, TC-compatible HTILE for depth) and then fills WORD6's compression fields and WORD7 with the
    /// metadata's address. The backend does not compress, so those lines are compared without them; every other word and
    /// field of theirs is compared, and no other line may set them.
    /// </remarks>
    public class AmdImageDescriptorTests
    {
        private const uint GbAddrConfig780M = 0x242;
        private const uint UsageAttachments = 0x10 | 0x20;

        private sealed record Line(string Kind, Dictionary<string, string> Keys, uint[] Words);

        private static IEnumerable<Line> Lines(string kind)
        {
            foreach (string line in File.ReadAllLines(Path.Combine(AmdFirmwareTests.RepositoryRoot(), "3-system", "graphics", "tests", "unit", "AmdDescriptors.txt")))
            {
                if (!line.StartsWith(kind + " ", StringComparison.Ordinal))
                    continue;
                string[] halves = line.Split(": ");
                string[] head = halves[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var keys = head.Skip(1).Select(k => k.Split('=')).ToDictionary(k => k[0], k => k[1]);
                uint[] words = halves[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => Convert.ToUInt32(w, 16)).ToArray();
                yield return new Line(head[0], keys, words);
            }
        }

        private static uint Number(string text) => text.StartsWith("0x", StringComparison.Ordinal)
            ? Convert.ToUInt32(text, 16) : uint.Parse(text, CultureInfo.InvariantCulture);

        private static float Real(string text) => float.Parse(text, CultureInfo.InvariantCulture);

        private static ImageViewDescription View(Dictionary<string, string> k)
        {
            static uint Component(char c) => (uint)"i01rgba".IndexOf(c);
            string[] size = k["size"].Split('x'), layer = k["layer"].Split('+');
            string map = k["map"];
            return new ImageViewDescription
            {
                Address = Convert.ToUInt64(k["address"], 16),
                SwizzleMode = (AddrSwizzleMode)Number(k["mode"]),
                PipeBankXor = Number(k["xor"]),
                Format = Number(k["format"]),
                Width = Number(size[0]),
                Height = Number(size[1]),
                ArrayLayers = Number(k["layers"]),
                ViewType = k["view"] == "2d" ? ImageDescriptor.ViewType2D : ImageDescriptor.ViewType2DArray,
                BaseLayer = Number(layer[0]),
                LayerCount = Number(layer[1]),
                Components = new ComponentMapping(Component(map[0]), Component(map[1]), Component(map[2]), Component(map[3])),
            };
        }

        private static SamplerDescription Sampler(Dictionary<string, string> k) => new SamplerDescription
        {
            Flags = Number(k["flags"]),
            MagFilter = Number(k["mag"]),
            MinFilter = Number(k["min"]),
            MipmapMode = Number(k["mip"]),
            AddressModeU = Number(k["u"]),
            AddressModeV = Number(k["v"]),
            AddressModeW = Number(k["w"]),
            MipLodBias = Real(k["bias"]),
            AnisotropyEnable = k["anisotropy"] == "1",
            MaxAnisotropy = Real(k["max-anisotropy"]),
            CompareEnable = k["compare"] == "1",
            CompareOp = Number(k["op"]),
            MinLod = Real(k["min-lod"]),
            MaxLod = Real(k["max-lod"]),
            BorderColor = Number(k["border"]),
            UnnormalizedCoordinates = k["unnormalized"] == "1",
        };

        /// <summary>RADV's words with a compressed image's metadata fields cleared; refused for an image RADV cannot have compressed.</summary>
        private static uint[] Uncompressed(Line line)
        {
            uint[] words = (uint[])line.Words.Clone();
            if ((words[6] & ImageDescriptor.Word6CompressionEnable) == 0)
                return words;
            Assert.True((Number(line.Keys["usage"]) & UsageAttachments) != 0, $"RADV compressed an image that is no attachment: {line.Kind} {string.Join(' ', line.Keys)}");
            words[6] &= ~ImageDescriptor.Word6CompressionMask;
            words[7] = 0;
            return words;
        }

        [Fact]
        public void ImageDescriptorsAreRadvs()
        {
            var surfaces = new Gfx11Surfaces(GbAddrConfig780M);
            Span<uint> words = stackalloc uint[ImageDescriptor.Dwords];
            int sampled = 0, storage = 0, compressed = 0, linear = 0;
            var modes = new HashSet<AddrSwizzleMode>();
            foreach (Line line in Lines("sampled-image").Concat(Lines("storage-image")))
            {
                ImageViewDescription view = View(line.Keys);
                ImageDescriptor.Build(view, words);
                uint[] radv = Uncompressed(line);
                Assert.True(radv.AsSpan().SequenceEqual(words), $"{line.Kind} {string.Join(' ', line.Keys)}: RADV {Hex(radv)}, built {Hex(words.ToArray())}");

                // RADV's choice of mode is one the port of addrlib lays out, at an address its tiles line up with.
                SurfaceLayout layout = surfaces.Layout(view.SwizzleMode, ImageFormats.Get(view.Format).BytesPerElement, view.Width, view.Height, view.ArrayLayers);
                Assert.Equal(0UL, view.Address % layout.BaseAlignment);
                Assert.Equal(0u, view.PipeBankXor);

                modes.Add(view.SwizzleMode);
                compressed += radv.AsSpan().SequenceEqual(line.Words) ? 0 : 1;
                linear += line.Keys["tiling"] == "linear" ? 1 : 0;
                if (line.Kind == "sampled-image")
                    sampled++;
                else
                    storage++;
            }
            Assert.Equal(29, sampled);
            Assert.Equal(13, storage);
            Assert.Equal(2, compressed);
            Assert.Equal(12, linear);
            Assert.Equal(
                [AddrSwizzleMode.ADDR_SW_LINEAR, AddrSwizzleMode.ADDR_SW_4KB_D_X, AddrSwizzleMode.ADDR_SW_64KB_Z_X, AddrSwizzleMode.ADDR_SW_64KB_R_X],
                modes.Order());
        }

        /// <summary>RADV writes a storage view's descriptor as the sampled one's when the image is not compressed.</summary>
        [Fact]
        public void StorageViewsAreSampledViews()
        {
            Dictionary<string, uint[]> sampled = Lines("sampled-image").ToDictionary(l => string.Join(' ', l.Keys), l => l.Words);
            int pairs = 0;
            foreach (Line line in Lines("storage-image"))
            {
                Assert.Equal(sampled[string.Join(' ', line.Keys)], line.Words);
                pairs++;
            }
            Assert.Equal(13, pairs);
        }

        [Fact]
        public void SamplerDescriptorsAreRadvs()
        {
            Span<uint> words = stackalloc uint[SamplerDescriptor.Dwords];
            int samplers = 0;
            foreach (Line line in Lines("sampler"))
            {
                SamplerDescriptor.Build(Sampler(line.Keys), words);
                Assert.True(line.Words.AsSpan().SequenceEqual(words), $"sampler {string.Join(' ', line.Keys)}: RADV {Hex(line.Words)}, built {Hex(words.ToArray())}");
                samplers++;
            }
            Assert.Equal(21, samplers);
        }

        /// <summary>A combined image sampler is the image's eight words, four of zeros, and the sampler's four at byte 48 (GPU-Pipeline-Format.md §5.3).</summary>
        [Fact]
        public void CombinedImageSamplersAreRadvs()
        {
            Span<uint> words = stackalloc uint[16];
            int combined = 0;
            foreach (Line line in Lines("combined-image-sampler"))
            {
                words.Clear();
                ImageDescriptor.Build(View(line.Keys), words);
                SamplerDescriptor.Build(Sampler(line.Keys), words[12..]);
                Assert.Equal(line.Words, words.ToArray());
                combined++;
            }
            Assert.Equal(2, combined);
        }

        /// <summary>The bundle's immutable samplers, RADV's words for each binding's <see cref="SamplerDescription"/>, built again.</summary>
        [Fact]
        public void ImmutableSamplersAreTheBundles()
        {
            using Stream stream = typeof(AmdImageDescriptorTests).Assembly.GetManifestResourceStream("amd-gfx1103.pipelines")!;
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            Span<uint> words = stackalloc uint[SamplerDescriptor.Dwords];
            int samplers = 0;
            foreach (AmdPipeline pipeline in PipelineBundle.Read(bytes.ToArray()).Pipelines)
            {
                PipelineDescription description = pipeline.DescribedAs();
                for (int set = 0; set < pipeline.SetLayouts.Count; set++)
                {
                    foreach (DescriptorBindingLayout binding in pipeline.SetLayouts[set].Bindings.Where(b => b.ImmutableSamplerWords.Length != 0))
                    {
                        IReadOnlyList<SamplerDescription> immutable = description.SetLayouts[set].Bindings.Single(b => b.Binding == binding.Binding).ImmutableSamplers;
                        for (int i = 0; i < immutable.Count; i++)
                        {
                            SamplerDescriptor.Build(immutable[i], words);
                            Assert.Equal(binding.ImmutableSamplerWords.AsSpan(i * SamplerDescriptor.Dwords, SamplerDescriptor.Dwords).ToArray(), words.ToArray());
                            samplers++;
                        }
                    }
                }
            }
            Assert.True(samplers >= 1, "the bundle has no immutable sampler (textures' quad has one)");
        }

        /// <summary>RADV's CB_COLOR0_INFO for the samples' B8G8R8A8_UNORM target and DB_Z_INFO's format for D32_SFLOAT, from amd-shaders' captures (0x0002880a, Z_32_FLOAT).</summary>
        [Fact]
        public void TargetFormatsAreRadvs()
        {
            ImageFormat colour = ImageFormats.Get(ImageFormats.VkFormatB8G8R8A8Unorm);
            Assert.Equal(0x80Au, colour.ColorFormat | colour.ColorNumberType << 8 | colour.ColorSwap << 11);
            Assert.False(colour.IsDepth);
            ImageFormat depth = ImageFormats.Get(ImageFormats.VkFormatD32Sfloat);
            Assert.Equal(ImageFormats.Z32Float, depth.DepthFormat);
            Assert.Equal(ImageFormats.ColorInvalid, depth.ColorFormat);
            Assert.True(depth.IsDepth);
        }

        [Fact]
        public void RefusesWhatItDoesNotBuild()
        {
            var view = new ImageViewDescription
            {
                Address = 0x1_0000, SwizzleMode = AddrSwizzleMode.ADDR_SW_64KB_R_X, Format = ImageFormats.VkFormatR8G8B8A8Unorm, Width = 64, Height = 64,
                ArrayLayers = 1, ViewType = ImageDescriptor.ViewType2D, LayerCount = 1,
            };
            var words = new uint[ImageDescriptor.Dwords];
            ImageDescriptor.Build(view, words);
            Assert.Throws<NotSupportedException>(() => ImageDescriptor.Build(view with { Format = 97 }, words));
            Assert.Throws<NotSupportedException>(() => ImageDescriptor.Build(view with { ViewType = 3, ArrayLayers = 6, LayerCount = 6 }, words));
            Assert.Throws<ArgumentException>(() => ImageDescriptor.Build(view with { Address = 0x1_0080 }, words));
            Assert.Throws<ArgumentException>(() => ImageDescriptor.Build(view with { Address = 0x1_0000_0000_0000 }, words));
            Assert.Throws<ArgumentException>(() => ImageDescriptor.Build(view with { LayerCount = 2 }, words));
            Assert.Throws<ArgumentException>(() => ImageDescriptor.Build(view with { Width = 16385 }, words));
            Assert.Throws<ArgumentException>(() => ImageDescriptor.Build(view with { Components = new ComponentMapping(7, 0, 0, 0) }, words));
            Assert.Throws<ArgumentException>(() => ImageDescriptor.Build(view with { SwizzleMode = AddrSwizzleMode.ADDR_SW_LINEAR, PipeBankXor = 1 }, words));

            var sampler = new SamplerDescription { AddressModeU = 3, AddressModeV = 3, AddressModeW = 3, BorderColor = 4 };
            var samplerWords = new uint[SamplerDescriptor.Dwords];
            SamplerDescriptor.Build(sampler, samplerWords);
            Assert.Throws<NotSupportedException>(() => SamplerDescriptor.Build(sampler with { BorderColor = 1000287003 }, samplerWords));
            SamplerDescriptor.Build(sampler with { AddressModeU = 2, AddressModeV = 2, AddressModeW = 2, BorderColor = 1000287003 }, samplerWords);
            Assert.Throws<NotSupportedException>(() => SamplerDescriptor.Build(sampler with { Flags = 4 }, samplerWords));
            Assert.Throws<NotSupportedException>(() => SamplerDescriptor.Build(sampler with { MagFilter = 1000015000 }, samplerWords));
            Assert.Throws<NotSupportedException>(() => SamplerDescriptor.Build(sampler with { AddressModeV = 5 }, samplerWords));
        }

        private static string Hex(uint[] words) => string.Join(' ', words.Select(w => w.ToString("x8", CultureInfo.InvariantCulture)));
    }
}
