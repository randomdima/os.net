using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OsNet.Samples.Vulkan;
using OsNet.Ui.Paint;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace OsNet.Ui.Vulkan
{
    /// <summary>quad.frag's instance (ui.glsl's Quad): eight vec4s.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct QuadInstance
    {
        public float X, Y, Width, Height;
        public CornerFloats RadiiX, RadiiY;
        public float Top, Right, Bottom, Left;
        public uint Colour0, Colour1, Colour2, Colour3;
        public int ClipX0, ClipY0, ClipX1, ClipY1;
        public uint Kind, FirstStop, StopCount;
        public float Opacity;
        public float StartX, StartY, EndX, EndY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CornerFloats
    {
        public float TopLeft, TopRight, BottomRight, BottomLeft;
    }

    /// <summary>glyph.frag's instance (ui.glsl's Glyph): four ivec4s.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GlyphInstance
    {
        public int X, Y, Width, Height;
        public int SourceX, SourceY, Page, Transform;
        public uint Colour;
        public float Opacity;
        public uint Unused1, Unused2;
        public int ClipX0, ClipY0, ClipX1, ClipY1;
    }

    /// <summary>image.frag's instance (ui.glsl's Picture): three vec4s.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ImageInstance
    {
        public float X, Y, Width, Height;
        public int ClipX0, ClipY0, ClipX1, ClipY1;
        public float Opacity, Transform, Unused1, Unused2;
    }

    /// <summary>
    /// ui.glsl's Transform (Interaction-Plan.md §4.8): a display-list transform's matrix and its inverse, how much it scales
    /// lengths, and the target clip in force where it was pushed; five vec4s. Entry 0 is the identity.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct TransformInstance
    {
        public float A, B, C, D;
        public float E, F, Scale, Unused0;
        public float InverseA, InverseB, InverseC, InverseD;
        public float InverseE, InverseF, Unused1, Unused2;
        public int OuterX0, OuterY0, OuterX1, OuterY1;

        public static TransformInstance Of(Affine matrix, PixelRect outer)
        {
            Affine inverse = matrix.Inverse();
            return new TransformInstance
            {
                A = matrix.A, B = matrix.B, C = matrix.C, D = matrix.D, E = matrix.E, F = matrix.F,
                Scale = MathF.Sqrt(MathF.Abs(matrix.A * matrix.D - matrix.B * matrix.C)),
                InverseA = inverse.A, InverseB = inverse.B, InverseC = inverse.C, InverseD = inverse.D, InverseE = inverse.E, InverseF = inverse.F,
                OuterX0 = Math.Max(outer.X, -(1 << 24)), OuterY0 = Math.Max(outer.Y, -(1 << 24)),
                OuterX1 = (int)Math.Min((long)outer.X + outer.Width, 1 << 24), OuterY1 = (int)Math.Min((long)outer.Y + outer.Height, 1 << 24),
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StopInstance
    {
        public float Offset;
        public uint Colour;
    }

    /// <summary>
    /// The renderer (UI-Engine-Plan.md §4.9): consumes a display list into per-kind instance arrays (quads: fills,
    /// gradients and border rings; glyphs from the atlas), cut into batches where the kind changes, and records a frame as
    /// a handful of instanced draws. Instance data goes into host-visible buffers it allocates once per frame in flight
    /// and grows by replacement; the atlas pages into one R8 array image, uploaded where they changed.
    /// </summary>
    /// <remarks>
    /// U1's simplifications: a clip is its rectangle (radii ignored); a layer multiplies its content's alpha by its
    /// opacity, which equals compositing the layer while its content does not overlap; borders are solid whatever
    /// their style.
    /// </remarks>
    public sealed unsafe class UiRenderer : IDisposable
    {
        private const int Slots = 3;                   // frames in flight (the screen's two) plus the one being recorded
        private const int InitialLayers = 4;
        private const VkFormat AtlasFormat = VkFormat.R8Unorm;

        private enum Kind : byte { Quad, Glyph, Image }

        /// <summary>Consecutive instances of one kind (and for images, one texture: an image id).</summary>
        private readonly record struct Batch(Kind Kind, int First, int Count, int Texture = -1);

        private readonly Gpu _gpu;
        private readonly IGlyphCache _glyphs;
        private Images.ImageStore _images;
        private readonly VkDescriptorSetLayout _setLayout, _imageSetLayout;
        private readonly VkPipelineLayout _layout;
        private readonly VkPipeline _quadPipeline, _glyphPipeline, _imagePipeline;
        private readonly VkRenderPass _renderPass;     // Vulkan 1.1's in place of dynamic rendering; null on 1.3
        private readonly VkDescriptorPool _pool;
        private readonly VkSampler _sampler, _linear;
        private readonly Dictionary<int, (GpuImage Image, VkDescriptorSet Set)> _textures = new Dictionary<int, (GpuImage, VkDescriptorSet)>();
        private readonly List<VkDescriptorPool> _texturePools = new List<VkDescriptorPool>();
        private int _texturePoolFree;
        private const int TexturesPerPool = 64;
        private readonly Slot[] _slots = new Slot[Slots];

        private readonly List<QuadInstance> _quads = new List<QuadInstance>();
        private readonly List<GlyphInstance> _glyphInstances = new List<GlyphInstance>();
        private readonly List<ImageInstance> _imageInstances = new List<ImageInstance>();
        private readonly List<StopInstance> _stops = new List<StopInstance>();
        private readonly List<Batch> _batches = new List<Batch>();
        private readonly List<(int X0, int Y0, int X1, int Y1)> _clips = new List<(int, int, int, int)>();
        private readonly List<float> _opacities = new List<float>();

        // Transforms (Interaction-Plan.md §4.8): the instances' table, and the entries in force (innermost last), each with
        // the clip stack's depth where it was pushed: clips inside a transform are in its coordinates.
        private readonly List<TransformInstance> _transformInstances = new List<TransformInstance>();
        private readonly List<int> _transformStack = new List<int>();
        private readonly List<DisplayTransform> _transformsInForce = new List<DisplayTransform>();

        private GpuImage _atlas;
        private int _atlasLayers;
        private bool _atlasReady;
        private int _uploadedGeneration = -1;
        private int _uploadedPages;
        private int _frame;

        // The page's list, and a window's frame drawn under it with the page's origin in it; the page's batches start at _pageBatch.
        private DisplayList _list, _windowFrame;
        private int _pageX, _pageY, _pageBatch, _listBatch;

        private sealed class Slot
        {
            public VkDescriptorSet Set;
            public GpuBuffer Quads, Stops, Glyphs, Pictures, Transforms, Staging;
            public VkFramebuffer Framebuffer;          // the render pass's, on the image the slot's frame drew into
        }

        /// <param name="images">The document's images, which image commands refer to by id; none when null.</param>
        public UiRenderer(UiDevice device, IGlyphCache glyphs, Images.ImageStore images = null)
        {
            _gpu = device.Gpu;
            _glyphs = glyphs;
            _images = images;
            Format = UiDevice.Format;

            VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[6];
            VkShaderStageFlags both = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment;
            for (int i = 0; i < 3; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding { binding = (uint)i, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = both };
            bindings[3] = new VkDescriptorSetLayoutBinding { binding = 3, descriptorType = VkDescriptorType.CombinedImageSampler, descriptorCount = 1, stageFlags = VkShaderStageFlags.Fragment };
            bindings[4] = new VkDescriptorSetLayoutBinding { binding = 4, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = both };
            bindings[5] = new VkDescriptorSetLayoutBinding { binding = 5, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = both };
            var setInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 6, pBindings = bindings };
            VkDescriptorSetLayout setLayout;
            Gpu.Check(_gpu.Api.vkCreateDescriptorSetLayout(&setInfo, null, &setLayout), "vkCreateDescriptorSetLayout");
            _setLayout = setLayout;
            var imageBinding = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.CombinedImageSampler, descriptorCount = 1, stageFlags = VkShaderStageFlags.Fragment };
            var imageSetInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &imageBinding };
            VkDescriptorSetLayout imageSetLayout;
            Gpu.Check(_gpu.Api.vkCreateDescriptorSetLayout(&imageSetInfo, null, &imageSetLayout), "vkCreateDescriptorSetLayout");
            _imageSetLayout = imageSetLayout;

            var range = new VkPushConstantRange { stageFlags = both, size = 16 };
            VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[2] { setLayout, imageSetLayout };
            var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 2, pSetLayouts = setLayouts, pushConstantRangeCount = 1, pPushConstantRanges = &range };
            VkPipelineLayout layout;
            Gpu.Check(_gpu.Api.vkCreatePipelineLayout(&layoutInfo, null, &layout), "vkCreatePipelineLayout");
            _layout = layout;

            var vertexInput = new VkPipelineVertexInputStateCreateInfo();
            // Source over in the colours' own (sRGB) space, as the references are blended.
            var blend = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = true,
                srcColorBlendFactor = VkBlendFactor.SrcAlpha,
                dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                colorBlendOp = VkBlendOp.Add,
                srcAlphaBlendFactor = VkBlendFactor.One,
                dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                alphaBlendOp = VkBlendOp.Add,
                colorWriteMask = VkColorComponentFlags.All,
            };
            if (!_gpu.Vulkan13)
                _renderPass = CreateRenderPass(Format);
            _quadPipeline = GraphicsPipelines.Create(_gpu, layout, Shaders.QuadVert, Shaders.QuadFrag, &vertexInput, blend, Format, renderPass: _renderPass);
            _glyphPipeline = GraphicsPipelines.Create(_gpu, layout, Shaders.GlyphVert, Shaders.GlyphFrag, &vertexInput, blend, Format, renderPass: _renderPass);
            // Images are premultiplied, as they are filtered: a transparent texel's colour must not bleed into its neighbours.
            var premultiplied = blend with { srcColorBlendFactor = VkBlendFactor.One };
            _imagePipeline = GraphicsPipelines.Create(_gpu, layout, Shaders.ImageVert, Shaders.ImageFrag, &vertexInput, premultiplied, Format, renderPass: _renderPass);

            var samplerInfo = new VkSamplerCreateInfo
            {
                magFilter = VkFilter.Nearest,
                minFilter = VkFilter.Nearest,
                mipmapMode = VkSamplerMipmapMode.Nearest,
                addressModeU = VkSamplerAddressMode.ClampToEdge,
                addressModeV = VkSamplerAddressMode.ClampToEdge,
                addressModeW = VkSamplerAddressMode.ClampToEdge,
            };
            VkSampler sampler;
            Gpu.Check(_gpu.Api.vkCreateSampler(&samplerInfo, null, &sampler), "vkCreateSampler");
            _sampler = sampler;
            samplerInfo.magFilter = samplerInfo.minFilter = VkFilter.Linear;
            Gpu.Check(_gpu.Api.vkCreateSampler(&samplerInfo, null, &sampler), "vkCreateSampler");
            _linear = sampler;

            VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[2];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 5 * Slots };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = Slots };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = Slots, poolSizeCount = 2, pPoolSizes = sizes };
            VkDescriptorPool pool;
            Gpu.Check(_gpu.Api.vkCreateDescriptorPool(&poolInfo, null, &pool), "vkCreateDescriptorPool");
            _pool = pool;
            CreateAtlas(InitialLayers);
            for (int i = 0; i < Slots; i++)
            {
                var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &setLayout };
                VkDescriptorSet set;
                Gpu.Check(_gpu.Api.vkAllocateDescriptorSets(&allocate, &set), "vkAllocateDescriptorSets");
                _slots[i] = new Slot { Set = set };
                Ensure(_slots[i], 256, 64, 1024, 16, 4);
            }
        }

        public VkFormat Format { get; }

        /// <summary>
        /// One colour attachment, cleared and stored, already a colour attachment when the pass begins and left one: what
        /// <see cref="Record"/>'s dynamic rendering does, as Vulkan 1.1 says it.
        /// </summary>
        private VkRenderPass CreateRenderPass(VkFormat format)
        {
            var attachment = new VkAttachmentDescription
            {
                format = format,
                samples = VkSampleCountFlags.Count1,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                stencilLoadOp = VkAttachmentLoadOp.DontCare,
                stencilStoreOp = VkAttachmentStoreOp.DontCare,
                initialLayout = VkImageLayout.ColorAttachmentOptimal,
                finalLayout = VkImageLayout.ColorAttachmentOptimal,
            };
            var reference = new VkAttachmentReference { attachment = 0, layout = VkImageLayout.ColorAttachmentOptimal };
            var subpass = new VkSubpassDescription { pipelineBindPoint = VkPipelineBindPoint.Graphics, colorAttachmentCount = 1, pColorAttachments = &reference };
            var info = new VkRenderPassCreateInfo { attachmentCount = 1, pAttachments = &attachment, subpassCount = 1, pSubpasses = &subpass };
            VkRenderPass pass;
            Gpu.Check(_gpu.Api.vkCreateRenderPass(&info, null, &pass), "vkCreateRenderPass");
            return pass;
        }

        /// <summary>Instances and batches of the list last given; what <see cref="Record"/> draws.</summary>
        public int QuadCount => _quads.Count;
        public int GlyphCount => _glyphInstances.Count;
        public int ImageCount => _imageInstances.Count;
        public int BatchCount => _batches.Count;

        /// <summary>Changes with every list given: a screen shows a new frame only when it did.</summary>
        public int Version { get; private set; }

        // ---- consuming the display list ----

        /// <summary>Turns <paramref name="list"/> into instances and batches (rasterising glyphs the atlas lacks), for every frame recorded until the next.</summary>
        public void SetDisplayList(DisplayList list)
        {
            _list = list;
            Rebuild();
        }

        /// <summary>
        /// A window's frame (a title bar and borders the app draws itself), drawn under the page with the page's origin at
        /// <paramref name="pageX"/>, <paramref name="pageY"/> in it; null for none. Pixels nothing draws are transparent then.
        /// </summary>
        public void SetWindowFrame(DisplayList frame, int pageX, int pageY)
        {
            (_windowFrame, _pageX, _pageY) = (frame, pageX, pageY);
            Rebuild();
        }

        private void Rebuild()
        {
            int generation;
            do
            {
                generation = _glyphs.Generation;
                _quads.Clear();
                _glyphInstances.Clear();
                _imageInstances.Clear();
                _stops.Clear();
                _batches.Clear();
                _transformInstances.Clear();
                _transformInstances.Add(TransformInstance.Of(Affine.Identity, new PixelRect(0, 0, 1 << 24, 1 << 24)));
                if (_windowFrame != null)
                    Build(_windowFrame);
                _pageBatch = _batches.Count;
                if (_list != null)
                    Build(_list);
            }
            while (generation != _glyphs.Generation);     // the atlas started again while glyphs were placed: place them all anew
            UploadImages();
            Version++;
        }

        /// <summary>Appends <paramref name="list"/>'s instances and batches, in its own coordinates.</summary>
        private void Build(DisplayList list)
        {
            _listBatch = _batches.Count;
            _clips.Clear();
            _opacities.Clear();
            _transformStack.Clear();
            _transformsInForce.Clear();
            _clips.Add((0, 0, list.Width, list.Height));
            _opacities.Add(1);
            foreach (DisplayCommand command in list.Commands)
            {
                (int X0, int Y0, int X1, int Y1) clip = _clips[^1];
                float opacity = _opacities[^1];
                PixelRect r = command.Rect;
                int transform = _transformStack.Count > 0 ? _transformStack[^1] : 0;
                switch (command.Kind)
                {
                    case DisplayCommandKind.Rect:
                    case DisplayCommandKind.Gradient:
                    case DisplayCommandKind.Border:
                    {
                        if (r.Right <= clip.X0 || r.X >= clip.X1 || r.Bottom <= clip.Y0 || r.Y >= clip.Y1)
                            break;
                        var quad = new QuadInstance
                        {
                            X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
                            RadiiX = new CornerFloats { TopLeft = command.Radii.TopLeft.X, TopRight = command.Radii.TopRight.X, BottomRight = command.Radii.BottomRight.X, BottomLeft = command.Radii.BottomLeft.X },
                            RadiiY = new CornerFloats { TopLeft = command.Radii.TopLeft.Y, TopRight = command.Radii.TopRight.Y, BottomRight = command.Radii.BottomRight.Y, BottomLeft = command.Radii.BottomLeft.Y },
                            ClipX0 = clip.X0, ClipY0 = clip.Y0, ClipX1 = clip.X1, ClipY1 = clip.Y1,
                            Opacity = opacity,
                            Colour0 = command.Color,
                        };
                        int quadTransform = transform;
                        if (command.Kind == DisplayCommandKind.Gradient)
                        {
                            GradientFill g = list.Gradients[command.Index];
                            quad.Kind = 1;
                            quad.FirstStop = (uint)_stops.Count;
                            quad.StopCount = (uint)g.StopCount;
                            (quad.StartX, quad.StartY, quad.EndX, quad.EndY) = (g.StartX, g.StartY, g.EndX, g.EndY);
                            for (int i = 0; i < g.StopCount; i++)
                            {
                                GradientStop stop = list.Stops[g.FirstStop + i];
                                _stops.Add(new StopInstance { Offset = stop.Offset, Colour = stop.Color });
                            }
                        }
                        else if (command.Kind == DisplayCommandKind.Border)
                        {
                            BorderSides b = list.Borders[command.Index];
                            quad.Kind = 2;
                            (quad.Top, quad.Right, quad.Bottom, quad.Left) = (b.Top, b.Right, b.Bottom, b.Left);
                            (quad.Colour0, quad.Colour1, quad.Colour2, quad.Colour3) = (b.TopColor, b.RightColor, b.BottomColor, b.LeftColor);
                        }
                        quad.Kind |= (uint)quadTransform << 8;          // ui.glsl: the kind in the low byte, the transform above it
                        _quads.Add(quad);
                        Extend(Kind.Quad, _quads.Count - 1);
                        break;
                    }
                    case DisplayCommandKind.Glyphs:
                    {
                        if (r.Right <= clip.X0 || r.X >= clip.X1 || r.Bottom <= clip.Y0 || r.Y >= clip.Y1)
                            break;
                        GlyphRun run = list.Runs[command.Index];
                        if (transform != 0 && ScaledText(_transformsInForce[^1], run, list, clip, opacity))
                            break;
                        foreach (PlacedGlyph glyph in list.GlyphsOf(run))
                        {
                            if (!_glyphs.TryGet(run.Font, glyph.Glyph, run.Size, glyph.Subpixel, out GlyphSprite sprite))
                                continue;
                            _glyphInstances.Add(new GlyphInstance
                            {
                                X = glyph.X + sprite.Left, Y = glyph.Y - sprite.Top, Width = sprite.Width, Height = sprite.Height,
                                SourceX = sprite.X, SourceY = sprite.Y, Page = sprite.Page,
                                Colour = run.Color, Opacity = opacity, Transform = transform,
                                ClipX0 = clip.X0, ClipY0 = clip.Y0, ClipX1 = clip.X1, ClipY1 = clip.Y1,
                            });
                            Extend(Kind.Glyph, _glyphInstances.Count - 1);
                        }
                        break;
                    }
                    case DisplayCommandKind.Image:
                    {
                        if (_images == null || command.Index < 0 || command.Index >= _images.Count
                            || r.Right <= clip.X0 || r.X >= clip.X1 || r.Bottom <= clip.Y0 || r.Y >= clip.Y1 || r.Width <= 0 || r.Height <= 0)
                            break;
                        _imageInstances.Add(new ImageInstance
                        {
                            X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
                            ClipX0 = clip.X0, ClipY0 = clip.Y0, ClipX1 = clip.X1, ClipY1 = clip.Y1,
                            Opacity = opacity, Transform = transform,
                        });
                        Extend(Kind.Image, _imageInstances.Count - 1, command.Index);
                        break;
                    }
                    case DisplayCommandKind.PushClip:
                        _clips.Add((Math.Max(clip.X0, r.X), Math.Max(clip.Y0, r.Y), Math.Min(clip.X1, r.Right), Math.Min(clip.Y1, r.Bottom)));
                        break;
                    case DisplayCommandKind.PopClip:
                        _clips.RemoveAt(_clips.Count - 1);
                        break;
                    case DisplayCommandKind.PushLayer:
                        _opacities.Add(opacity * command.Opacity);
                        break;
                    case DisplayCommandKind.PopLayer:
                        _opacities.RemoveAt(_opacities.Count - 1);
                        break;
                    case DisplayCommandKind.PushTransform:
                    {
                        // What follows is in the transform's coordinates: its clips start afresh, the target's go with the entry.
                        DisplayTransform t = list.Transforms[command.Index];
                        _transformInstances.Add(TransformInstance.Of(t.Matrix, t.Outer));
                        _transformStack.Add(_transformInstances.Count - 1);
                        _transformsInForce.Add(t);
                        _clips.Add((-(1 << 24), -(1 << 24), 1 << 24, 1 << 24));
                        break;
                    }
                    case DisplayCommandKind.PopTransform:
                        _transformStack.RemoveAt(_transformStack.Count - 1);
                        _transformsInForce.RemoveAt(_transformsInForce.Count - 1);
                        _clips.RemoveAt(_clips.Count - 1);
                        break;
                }
            }
        }

        /// <summary>
        /// Text under a transform that only scales uniformly and translates (a hovered card's scale(1.1)): its glyphs are
        /// rasterised at the scaled size and placed where the transform takes them, untransformed, as a browser rasterises
        /// text at its final scale. False for any other transform, whose glyphs are sampled through it instead.
        /// </summary>
        private bool ScaledText(DisplayTransform transform, GlyphRun run, DisplayList list, (int X0, int Y0, int X1, int Y1) clip, float opacity)
        {
            Affine m = transform.Matrix;
            if (MathF.Abs(m.B) > 1e-6f || MathF.Abs(m.C) > 1e-6f || MathF.Abs(m.A - m.D) > 1e-6f || m.A <= 0)
                return false;
            // The local clip mapped to the target, within the clip the transform was pushed under.
            PixelRect outer = transform.Outer;
            int x0 = Math.Max((int)MathF.Floor(m.A * clip.X0 + m.E), outer.X), y0 = Math.Max((int)MathF.Floor(m.D * clip.Y0 + m.F), outer.Y);
            int x1 = (int)Math.Min(MathF.Ceiling(Math.Min(m.A * clip.X1 + m.E, 1 << 24)), (long)outer.X + outer.Width);
            int y1 = (int)Math.Min(MathF.Ceiling(Math.Min(m.D * clip.Y1 + m.F, 1 << 24)), (long)outer.Y + outer.Height);
            float size = run.Size * m.A;
            foreach (PlacedGlyph glyph in list.GlyphsOf(run))
            {
                (float x, float y) = m.Apply(glyph.X + glyph.Subpixel / (float)PlacedGlyph.SubpixelSteps, glyph.Y);
                int quarters = (int)MathF.Floor(x * PlacedGlyph.SubpixelSteps + 0.5f), baseline = (int)MathF.Round(y);
                if (!_glyphs.TryGet(run.Font, glyph.Glyph, size, quarters & 3, out GlyphSprite sprite))
                    continue;
                _glyphInstances.Add(new GlyphInstance
                {
                    X = (quarters >> 2) + sprite.Left, Y = baseline - sprite.Top, Width = sprite.Width, Height = sprite.Height,
                    SourceX = sprite.X, SourceY = sprite.Y, Page = sprite.Page,
                    Colour = run.Color, Opacity = opacity,
                    ClipX0 = x0, ClipY0 = y0, ClipX1 = x1, ClipY1 = y1,
                });
                Extend(Kind.Glyph, _glyphInstances.Count - 1);
            }
            return true;
        }

        /// <summary>Adds instance <paramref name="index"/> of <paramref name="kind"/> to the last batch, or starts one where the kind or the texture changes.</summary>
        private void Extend(Kind kind, int index, int texture = -1)
        {
            if (_batches.Count > _listBatch && _batches[^1].Kind == kind && _batches[^1].Texture == texture)
                _batches[^1] = _batches[^1] with { Count = _batches[^1].Count + 1 };
            else
                _batches.Add(new Batch(kind, index, 1, texture));
        }

        /// <summary>
        /// Uploads the images the list draws that are not on the GPU yet, and waits: once per image, as it is first
        /// shown (U1's pages are static; images stay until the renderer goes).
        /// </summary>
        private void UploadImages()
        {
            List<int> missing = null;
            foreach (Batch batch in _batches)
            {
                if (batch.Kind == Kind.Image && !_textures.ContainsKey(batch.Texture) && !(missing?.Contains(batch.Texture) ?? false))
                    (missing ??= new List<int>()).Add(batch.Texture);
            }
            if (missing == null)
                return;
            ulong bytes = 0;
            foreach (int id in missing)
                bytes += (ulong)_images[id].Rgba.Length;
            using GpuBuffer staging = _gpu.CreateBuffer(bytes, hostVisible: true, VkBufferUsageFlags.TransferSrc);
            using CommandRecorder recorder = _gpu.CreateRecorder();
            recorder.Begin();
            ulong offset = 0;
            foreach (int id in missing)
            {
                Images.DecodedImage decoded = _images[id];
                var image = new GpuImage(_gpu, new VkExtent2D(decoded.Width, decoded.Height), VkFormat.R8G8B8A8Unorm,
                    VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, VkImageAspectFlags.Color);
                Premultiply(decoded.Rgba, new Span<byte>(staging.Mapped + offset, decoded.Rgba.Length));
                Barriers.Image(_gpu, recorder.Buffer, image.Image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite);
                var region = new VkBufferImageCopy
                {
                    bufferOffset = offset,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    imageExtent = new VkExtent3D(decoded.Width, decoded.Height, 1),
                };
                _gpu.Api.vkCmdCopyBufferToImage(recorder.Buffer, staging.Buffer, image.Image, VkImageLayout.TransferDstOptimal, 1, &region);
                Barriers.Image(_gpu, recorder.Buffer, image.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
                    VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
                offset += (ulong)decoded.Rgba.Length;
                _textures[id] = (image, TextureSet(image));
            }
            recorder.End();
            recorder.SubmitAndWait();
        }

        /// <summary>Straight RGBA to premultiplied, rounded as Skia rounds it.</summary>
        private static void Premultiply(ReadOnlySpan<byte> straight, Span<byte> premultiplied)
        {
            for (int i = 0; i < straight.Length; i += 4)
            {
                int alpha = straight[i + 3];
                for (int c = 0; c < 3; c++)
                    premultiplied[i + c] = (byte)((straight[i + c] * alpha + 127) / 255);
                premultiplied[i + 3] = (byte)alpha;
            }
        }

        /// <summary>A descriptor set for one image through the linear sampler, from pools of <see cref="TexturesPerPool"/> made as needed.</summary>
        private VkDescriptorSet TextureSet(GpuImage image)
        {
            if (_texturePoolFree == 0)
            {
                var size = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = TexturesPerPool };
                var info = new VkDescriptorPoolCreateInfo { maxSets = TexturesPerPool, poolSizeCount = 1, pPoolSizes = &size };
                VkDescriptorPool pool;
                Gpu.Check(_gpu.Api.vkCreateDescriptorPool(&info, null, &pool), "vkCreateDescriptorPool");
                _texturePools.Add(pool);
                _texturePoolFree = TexturesPerPool;
            }
            VkDescriptorSetLayout layout = _imageSetLayout;
            var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = _texturePools[^1], descriptorSetCount = 1, pSetLayouts = &layout };
            VkDescriptorSet set;
            Gpu.Check(_gpu.Api.vkAllocateDescriptorSets(&allocate, &set), "vkAllocateDescriptorSets");
            _texturePoolFree--;
            var imageInfo = new VkDescriptorImageInfo { sampler = _linear, imageView = image.View, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
            var write = new VkWriteDescriptorSet { dstSet = set, dstBinding = 0, descriptorCount = 1, descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = &imageInfo };
            _gpu.Api.vkUpdateDescriptorSets(1, &write, 0, null);
            return set;
        }

        // ---- recording a frame ----

        /// <summary>Records the frame into <paramref name="image"/> (from UNDEFINED, left as a colour attachment): atlas uploads, then the batches.</summary>
        internal void Record(VkCommandBuffer commands, VkImage image, VkImageView view, VkExtent2D extent)
        {
            Slot slot = _slots[_frame++ % Slots];
            Ensure(slot, _quads.Count, _stops.Count, _glyphInstances.Count, _imageInstances.Count, _transformInstances.Count);
            CollectionsMarshal.AsSpan(_quads).CopyTo(slot.Quads.As<QuadInstance>());
            CollectionsMarshal.AsSpan(_transformInstances).CopyTo(slot.Transforms.As<TransformInstance>());
            CollectionsMarshal.AsSpan(_imageInstances).CopyTo(slot.Pictures.As<ImageInstance>());
            CollectionsMarshal.AsSpan(_stops).CopyTo(slot.Stops.As<StopInstance>());
            CollectionsMarshal.AsSpan(_glyphInstances).CopyTo(slot.Glyphs.As<GlyphInstance>());
            UploadAtlas(commands, slot);

            Barriers.Image(_gpu, commands, image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
            VkClearValue clear = _windowFrame != null ? new VkClearValue(0f, 0f, 0f, 0f) : new VkClearValue(1f, 1f, 1f, 1f);
            if (_renderPass == VkRenderPass.Null)
            {
                var colour = new VkRenderingAttachmentInfo
                {
                    imageView = view,
                    imageLayout = VkImageLayout.ColorAttachmentOptimal,
                    loadOp = VkAttachmentLoadOp.Clear,
                    storeOp = VkAttachmentStoreOp.Store,
                    clearValue = clear,
                };
                var rendering = new VkRenderingInfo
                {
                    renderArea = new VkRect2D(0, 0, extent.width, extent.height),
                    layerCount = 1,
                    colorAttachmentCount = 1,
                    pColorAttachments = &colour,
                };
                _gpu.Api.vkCmdBeginRendering(commands, &rendering);
            }
            else
            {
                // The slot's last frame is done (Slots), and with it the framebuffer on that frame's image.
                _gpu.Api.vkDestroyFramebuffer(slot.Framebuffer, null);
                var framebufferInfo = new VkFramebufferCreateInfo { renderPass = _renderPass, attachmentCount = 1, pAttachments = &view, width = extent.width, height = extent.height, layers = 1 };
                VkFramebuffer framebuffer;
                Gpu.Check(_gpu.Api.vkCreateFramebuffer(&framebufferInfo, null, &framebuffer), "vkCreateFramebuffer");
                slot.Framebuffer = framebuffer;
                var begin = new VkRenderPassBeginInfo
                {
                    renderPass = _renderPass,
                    framebuffer = framebuffer,
                    renderArea = new VkRect2D(0, 0, extent.width, extent.height),
                    clearValueCount = 1,
                    pClearValues = &clear,
                };
                _gpu.Api.vkCmdBeginRenderPass(commands, &begin, VkSubpassContents.Inline);
            }
            GraphicsPipelines.SetViewport(_gpu, commands, extent);
            VkDescriptorSet set = slot.Set;
            _gpu.Api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Graphics, _layout, 0, 1, &set, 0, null);
            float* frame = stackalloc float[4] { extent.width, extent.height, 0, 0 };
            _gpu.Api.vkCmdPushConstants(commands, _layout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 16, frame);
            Kind bound = (Kind)255;
            int texture = -1;
            for (int i = 0; i < _batches.Count; i++)
            {
                Batch batch = _batches[i];
                if (i == _pageBatch && _windowFrame != null)
                {
                    (frame[2], frame[3]) = (_pageX, _pageY);
                    _gpu.Api.vkCmdPushConstants(commands, _layout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 16, frame);
                }
                if (batch.Kind != bound)
                {
                    _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, batch.Kind switch { Kind.Quad => _quadPipeline, Kind.Glyph => _glyphPipeline, _ => _imagePipeline });
                    bound = batch.Kind;
                }
                if (batch.Kind == Kind.Image && batch.Texture != texture)
                {
                    VkDescriptorSet imageSet = _textures[batch.Texture].Set;
                    _gpu.Api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Graphics, _layout, 1, 1, &imageSet, 0, null);
                    texture = batch.Texture;
                }
                _gpu.Api.vkCmdDraw(commands, 6, (uint)batch.Count, 0, (uint)batch.First);
            }
            if (_renderPass == VkRenderPass.Null)
                _gpu.Api.vkCmdEndRendering(commands);
            else
                _gpu.Api.vkCmdEndRenderPass(commands);
        }

        /// <summary>Gives the slot buffers for at least these many instances, replacing outgrown ones (the slot is idle), and points its set at them.</summary>
        private void Ensure(Slot slot, int quads, int stops, int glyphs, int images, int transforms)
        {
            bool changed = false;
            slot.Transforms = Grown(slot.Transforms, transforms, sizeof(TransformInstance), ref changed);
            slot.Quads = Grown(slot.Quads, quads, sizeof(QuadInstance), ref changed);
            slot.Stops = Grown(slot.Stops, stops, sizeof(StopInstance), ref changed);
            slot.Glyphs = Grown(slot.Glyphs, glyphs, sizeof(GlyphInstance), ref changed);
            slot.Pictures = Grown(slot.Pictures, images, sizeof(ImageInstance), ref changed);
            if (changed)
                WriteSet(slot);
        }

        private GpuBuffer Grown(GpuBuffer buffer, int count, int stride, ref bool changed)
        {
            ulong needed = (ulong)Math.Max(count, 1) * (ulong)stride;
            if (buffer != null && buffer.Size >= needed)
                return buffer;
            buffer?.Dispose();
            changed = true;
            ulong size = Math.Max(needed + needed / 2, (ulong)stride * 64);
            return _gpu.CreateBuffer(size, hostVisible: true, VkBufferUsageFlags.StorageBuffer);
        }

        private void WriteSet(Slot slot)
        {
            VkDescriptorBufferInfo* buffers = stackalloc VkDescriptorBufferInfo[5];
            buffers[0] = new VkDescriptorBufferInfo { buffer = slot.Quads.Buffer, range = VK_WHOLE_SIZE };
            buffers[1] = new VkDescriptorBufferInfo { buffer = slot.Stops.Buffer, range = VK_WHOLE_SIZE };
            buffers[2] = new VkDescriptorBufferInfo { buffer = slot.Glyphs.Buffer, range = VK_WHOLE_SIZE };
            buffers[3] = new VkDescriptorBufferInfo { buffer = slot.Pictures.Buffer, range = VK_WHOLE_SIZE };
            buffers[4] = new VkDescriptorBufferInfo { buffer = slot.Transforms.Buffer, range = VK_WHOLE_SIZE };
            var image = new VkDescriptorImageInfo { sampler = _sampler, imageView = _atlas.View, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
            VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[6];
            for (int i = 0; i < 3; i++)
                writes[i] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = (uint)i, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffers[i] };
            writes[3] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = 3, descriptorCount = 1, descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = &image };
            writes[4] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = 4, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffers[3] };
            writes[5] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = 5, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffers[4] };
            _gpu.Api.vkUpdateDescriptorSets(6, writes, 0, null);
        }

        // ---- the atlas ----

        private void CreateAtlas(int layers)
        {
            _atlas?.Dispose();
            _atlas = new GpuImage(_gpu, new VkExtent2D(_glyphs.PageSize, _glyphs.PageSize), AtlasFormat,
                VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, VkImageAspectFlags.Color, layers);
            _atlasLayers = layers;
            _atlasReady = false;
            _uploadedPages = 0;
        }

        /// <summary>
        /// Copies what changed in the atlas pages into the image through the slot's staging buffer: whole pages that are
        /// new (or after the atlas started again), else each page's dirty rectangle. The first use moves every layer to
        /// SHADER_READ_ONLY.
        /// </summary>
        private void UploadAtlas(VkCommandBuffer commands, Slot slot)
        {
            int pages = _glyphs.PageCount;
            if (pages > _atlasLayers)
            {
                Gpu.Check(_gpu.Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
                CreateAtlas(Math.Max(pages, _atlasLayers * 2));
                foreach (Slot s in _slots)
                {
                    if (s.Quads != null)
                        WriteSet(s);
                }
            }
            if (_uploadedGeneration != _glyphs.Generation)
            {
                _uploadedGeneration = _glyphs.Generation;
                _uploadedPages = 0;
            }

            int size = _glyphs.PageSize;
            Span<(int Page, PixelRect Rect)> regions = stackalloc (int, PixelRect)[pages];
            int count = 0;
            ulong bytes = 0;
            for (int page = 0; page < pages; page++)
            {
                PixelRect dirty = _glyphs.TakeDirty(page);
                if (page >= _uploadedPages)
                    dirty = new PixelRect(0, 0, size, size);
                if (dirty.Width <= 0 || dirty.Height <= 0)
                    continue;
                regions[count++] = (page, dirty);
                bytes += (ulong)(dirty.Width * dirty.Height);
            }
            _uploadedPages = pages;

            VkImageLayout from = _atlasReady ? VkImageLayout.ShaderReadOnlyOptimal : VkImageLayout.Undefined;
            if (count == 0)
            {
                if (!_atlasReady)
                {
                    Barriers.Image(_gpu, commands, _atlas.Image, from, VkImageLayout.ShaderReadOnlyOptimal, VkPipelineStageFlags2.None, VkAccessFlags2.None,
                        VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageAspectFlags.Color, _atlasLayers);
                    _atlasReady = true;
                }
                return;
            }
            if (slot.Staging == null || slot.Staging.Size < bytes)
            {
                slot.Staging?.Dispose();
                slot.Staging = _gpu.CreateBuffer(Math.Max(bytes, 64 * 1024), hostVisible: true, VkBufferUsageFlags.TransferSrc);
            }
            Span<byte> staging = new Span<byte>(slot.Staging.Mapped, (int)slot.Staging.Size);
            VkBufferImageCopy* copies = stackalloc VkBufferImageCopy[count];
            int offset = 0;
            for (int i = 0; i < count; i++)
            {
                (int page, PixelRect r) = regions[i];
                ReadOnlySpan<byte> pixels = _glyphs.Page(page);
                for (int row = 0; row < r.Height; row++)
                    pixels.Slice((r.Y + row) * size + r.X, r.Width).CopyTo(staging.Slice(offset + row * r.Width));
                copies[i] = new VkBufferImageCopy
                {
                    bufferOffset = (ulong)offset,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, (uint)page, 1),
                    imageOffset = new VkOffset3D(r.X, r.Y, 0),
                    imageExtent = new VkExtent3D(r.Width, r.Height, 1),
                };
                offset += r.Width * r.Height;
            }
            Barriers.Image(_gpu, commands, _atlas.Image, from, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkImageAspectFlags.Color, _atlasLayers);
            _gpu.Api.vkCmdCopyBufferToImage(commands, slot.Staging.Buffer, _atlas.Image, VkImageLayout.TransferDstOptimal, (uint)count, copies);
            Barriers.Image(_gpu, commands, _atlas.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageAspectFlags.Color, _atlasLayers);
            _atlasReady = true;
        }

        /// <summary>
        /// Another document's images (Interaction-Plan.md §4.5): the textures of the old ones are destroyed once the GPU is
        /// idle; the pipelines, the glyph atlas and the instance buffers stay.
        /// </summary>
        public void SetImages(Images.ImageStore images)
        {
            if (images == _images)
                return;
            Gpu.Check(_gpu.Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
            foreach ((GpuImage image, VkDescriptorSet _) in _textures.Values)
                image.Dispose();
            _textures.Clear();
            foreach (VkDescriptorPool pool in _texturePools)
                _gpu.Api.vkDestroyDescriptorPool(pool, null);
            _texturePools.Clear();
            _texturePoolFree = 0;
            _images = images;
        }

        public void Dispose()
        {
            _gpu.Api.vkDeviceWaitIdle();
            foreach (Slot slot in _slots)
            {
                slot?.Quads?.Dispose();
                slot?.Stops?.Dispose();
                slot?.Glyphs?.Dispose();
                slot?.Pictures?.Dispose();
                slot?.Staging?.Dispose();
            }
            _atlas?.Dispose();
            foreach ((GpuImage image, VkDescriptorSet _) in _textures.Values)
                image.Dispose();
            foreach (Slot slot in _slots)
                slot?.Transforms?.Dispose();
            // Only on the render pass's path: os.net's front end has no such functions (a null entry point), even for null handles.
            if (_renderPass != VkRenderPass.Null)
            {
                foreach (Slot slot in _slots)
                {
                    if (slot != null)
                        _gpu.Api.vkDestroyFramebuffer(slot.Framebuffer, null);
                }
                _gpu.Api.vkDestroyRenderPass(_renderPass, null);
            }
            foreach (VkDescriptorPool pool in _texturePools)
                _gpu.Api.vkDestroyDescriptorPool(pool, null);
            _gpu.Api.vkDestroyDescriptorPool(_pool, null);
            _gpu.Api.vkDestroySampler(_sampler, null);
            _gpu.Api.vkDestroySampler(_linear, null);
            _gpu.Api.vkDestroyPipeline(_imagePipeline, null);
            _gpu.Api.vkDestroyPipeline(_glyphPipeline, null);
            _gpu.Api.vkDestroyPipeline(_quadPipeline, null);
            _gpu.Api.vkDestroyPipelineLayout(_layout, null);
            _gpu.Api.vkDestroyDescriptorSetLayout(_setLayout, null);
            _gpu.Api.vkDestroyDescriptorSetLayout(_imageSetLayout, null);
        }
    }
}
