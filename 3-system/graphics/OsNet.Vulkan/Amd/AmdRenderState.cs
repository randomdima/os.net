using System;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Vulkan.Amd
{
    /// <summary>
    /// The registers a pipeline record or the graphics queue's state marks runtime (GPU-Pipeline-Format.md §5.2), by what
    /// the backend computes them from. A name the bundle has that is not here is refused when its pipeline is created.
    /// </summary>
    internal enum RuntimeRegister : byte
    {
        // The graphics queue's state (RADV's preamble, radv_emit_graphics() and radv_queue.c's rings).
        RingTableLo, RingTableHi, CodeAddressHi, BorderColorsLo, BorderColorsHi, AttributeRingBase,
        /// <summary>A value RADV's preamble writes as a constant, marked runtime only by its name's pattern: the capture's value.</summary>
        Captured,

        // radv_emit_framebuffer_state(), radv_gfx11_emit_fb_color_state(), radv_gfx11_emit_fb_ds_state(), radv_gfx11_emit_null_ds_state().
        CbColorBase, CbColorBaseExt, CbColorView, CbColorInfo, CbColorAttrib, CbColorFdccControl, CbColorDccBase, CbColorDccBaseExt,
        CbColorAttrib2, CbColorAttrib3, CbColorInfoUnbound,
        DbRenderControl, DbCountControl, DbDepthView, DbHtileSurface, DbHtileDataBase, DbHtileDataBaseHi, DbDepthSizeXy, DbZInfo,
        DbStencilInfo, DbZBase, DbZBaseHi, DbStencilBase, DbStencilBaseHi,

        // vkCmdBeginRendering's render area (radv_CmdBeginRendering()) and radv_emit_clip_rects_state().
        WindowScissorTl, WindowScissorBr, ScreenScissorBr, CliprectRule,

        // radv_emit_viewport_state(), radv_emit_scissor_state(), radv_emit_guardband_state().
        ViewportXScale, ViewportXOffset, ViewportYScale, ViewportYOffset, ViewportZScale, ViewportZOffset, ViewportZMin, ViewportZMax,
        ViewportScissorTl, ViewportScissorBr, GuardbandVertClip, GuardbandVertDiscard, GuardbandHorzClip, GuardbandHorzDiscard, HardwareScreenOffset,
    }

    /// <summary>One runtime register of a pipeline or the queue state: where it is, and what it is computed from.</summary>
    internal readonly record struct RuntimeEntry(RegisterSpace Space, uint Offset, RuntimeRegister Kind, uint Captured);

    /// <summary>What a draw's runtime registers are computed from: the rendering's attachments and area, viewport 0, scissor 0.</summary>
    internal struct FrameState
    {
        public AmdImageView Color;
        public AmdImageView Depth;
        public VkRect2D Area;
        public VkViewport Viewport;
        public VkRect2D Scissor;
    }

    /// <summary>
    /// The render state RADV computes at draw time, for GFX11 and the backend's uncompressed images (Mesa 26.2.6
    /// <c>radv_cmd_buffer.c</c>, <c>ac_descriptors.c</c>'s <c>ac_init_cb_surface()</c>/<c>ac_init_ds_surface()</c>,
    /// <c>ac_guardband.c</c>). Field places are the generated <see cref="GcRegisters"/>'.
    /// </summary>
    internal static class AmdRenderState
    {
        private static readonly Dictionary<string, RuntimeRegister> Names = new(StringComparer.Ordinal)
        {
            ["SPI_SHADER_USER_DATA_PS_0"] = RuntimeRegister.RingTableLo,
            ["SPI_SHADER_USER_DATA_PS_1"] = RuntimeRegister.RingTableHi,
            ["SPI_SHADER_PGM_LO_GS"] = RuntimeRegister.RingTableLo,
            ["SPI_SHADER_PGM_HI_GS"] = RuntimeRegister.RingTableHi,
            ["SPI_SHADER_PGM_LO_HS"] = RuntimeRegister.RingTableLo,
            ["SPI_SHADER_PGM_HI_HS"] = RuntimeRegister.RingTableHi,
            ["SPI_SHADER_PGM_HI_LS"] = RuntimeRegister.CodeAddressHi,
            ["COMPUTE_PGM_HI"] = RuntimeRegister.CodeAddressHi,
            ["TA_BC_BASE_ADDR"] = RuntimeRegister.BorderColorsLo,
            ["TA_BC_BASE_ADDR_HI"] = RuntimeRegister.BorderColorsHi,
            ["TA_CS_BC_BASE_ADDR"] = RuntimeRegister.BorderColorsLo,
            ["TA_CS_BC_BASE_ADDR_HI"] = RuntimeRegister.BorderColorsHi,
            ["SPI_ATTRIBUTE_RING_BASE"] = RuntimeRegister.AttributeRingBase,
            // ac_init_graphics_preamble_state(): constants (the screen scissor's top left, the generic scissor at 16384,
            // viewports 1-15's depth range 0 to 1).
            ["PA_SC_SCREEN_SCISSOR_TL"] = RuntimeRegister.Captured,
            ["PA_SC_GENERIC_SCISSOR_TL"] = RuntimeRegister.Captured,
            ["PA_SC_GENERIC_SCISSOR_BR"] = RuntimeRegister.Captured,

            ["CB_COLOR0_BASE"] = RuntimeRegister.CbColorBase,
            ["CB_COLOR0_BASE_EXT"] = RuntimeRegister.CbColorBaseExt,
            ["CB_COLOR0_VIEW"] = RuntimeRegister.CbColorView,
            ["CB_COLOR0_INFO"] = RuntimeRegister.CbColorInfo,
            ["CB_COLOR0_ATTRIB"] = RuntimeRegister.CbColorAttrib,
            ["CB_COLOR0_FDCC_CONTROL"] = RuntimeRegister.CbColorFdccControl,
            ["CB_COLOR0_DCC_BASE"] = RuntimeRegister.CbColorDccBase,
            ["CB_COLOR0_DCC_BASE_EXT"] = RuntimeRegister.CbColorDccBaseExt,
            ["CB_COLOR0_ATTRIB2"] = RuntimeRegister.CbColorAttrib2,
            ["CB_COLOR0_ATTRIB3"] = RuntimeRegister.CbColorAttrib3,
            ["CB_COLOR1_INFO"] = RuntimeRegister.CbColorInfoUnbound,
            ["CB_COLOR2_INFO"] = RuntimeRegister.CbColorInfoUnbound,
            ["CB_COLOR3_INFO"] = RuntimeRegister.CbColorInfoUnbound,
            ["CB_COLOR4_INFO"] = RuntimeRegister.CbColorInfoUnbound,
            ["CB_COLOR5_INFO"] = RuntimeRegister.CbColorInfoUnbound,
            ["CB_COLOR6_INFO"] = RuntimeRegister.CbColorInfoUnbound,
            ["CB_COLOR7_INFO"] = RuntimeRegister.CbColorInfoUnbound,
            ["DB_RENDER_CONTROL"] = RuntimeRegister.DbRenderControl,
            ["DB_COUNT_CONTROL"] = RuntimeRegister.DbCountControl,
            ["DB_DEPTH_VIEW"] = RuntimeRegister.DbDepthView,
            ["DB_HTILE_SURFACE"] = RuntimeRegister.DbHtileSurface,
            ["DB_HTILE_DATA_BASE"] = RuntimeRegister.DbHtileDataBase,
            ["DB_HTILE_DATA_BASE_HI"] = RuntimeRegister.DbHtileDataBaseHi,
            ["DB_DEPTH_SIZE_XY"] = RuntimeRegister.DbDepthSizeXy,
            ["DB_Z_INFO"] = RuntimeRegister.DbZInfo,
            ["DB_STENCIL_INFO"] = RuntimeRegister.DbStencilInfo,
            ["DB_Z_READ_BASE"] = RuntimeRegister.DbZBase,
            ["DB_Z_WRITE_BASE"] = RuntimeRegister.DbZBase,
            ["DB_Z_READ_BASE_HI"] = RuntimeRegister.DbZBaseHi,
            ["DB_Z_WRITE_BASE_HI"] = RuntimeRegister.DbZBaseHi,
            ["DB_STENCIL_READ_BASE"] = RuntimeRegister.DbStencilBase,
            ["DB_STENCIL_WRITE_BASE"] = RuntimeRegister.DbStencilBase,
            ["DB_STENCIL_READ_BASE_HI"] = RuntimeRegister.DbStencilBaseHi,
            ["DB_STENCIL_WRITE_BASE_HI"] = RuntimeRegister.DbStencilBaseHi,
            ["PA_SC_WINDOW_SCISSOR_TL"] = RuntimeRegister.WindowScissorTl,
            ["PA_SC_WINDOW_SCISSOR_BR"] = RuntimeRegister.WindowScissorBr,
            ["PA_SC_SCREEN_SCISSOR_BR"] = RuntimeRegister.ScreenScissorBr,
            ["PA_SC_CLIPRECT_RULE"] = RuntimeRegister.CliprectRule,
            ["PA_CL_VPORT_XSCALE"] = RuntimeRegister.ViewportXScale,
            ["PA_CL_VPORT_XOFFSET"] = RuntimeRegister.ViewportXOffset,
            ["PA_CL_VPORT_YSCALE"] = RuntimeRegister.ViewportYScale,
            ["PA_CL_VPORT_YOFFSET"] = RuntimeRegister.ViewportYOffset,
            ["PA_CL_VPORT_ZSCALE"] = RuntimeRegister.ViewportZScale,
            ["PA_CL_VPORT_ZOFFSET"] = RuntimeRegister.ViewportZOffset,
            ["PA_SC_VPORT_ZMIN_0"] = RuntimeRegister.ViewportZMin,
            ["PA_SC_VPORT_ZMAX_0"] = RuntimeRegister.ViewportZMax,
            ["PA_SC_VPORT_SCISSOR_0_TL"] = RuntimeRegister.ViewportScissorTl,
            ["PA_SC_VPORT_SCISSOR_0_BR"] = RuntimeRegister.ViewportScissorBr,
            ["PA_CL_GB_VERT_CLIP_ADJ"] = RuntimeRegister.GuardbandVertClip,
            ["PA_CL_GB_VERT_DISC_ADJ"] = RuntimeRegister.GuardbandVertDiscard,
            ["PA_CL_GB_HORZ_CLIP_ADJ"] = RuntimeRegister.GuardbandHorzClip,
            ["PA_CL_GB_HORZ_DISC_ADJ"] = RuntimeRegister.GuardbandHorzDiscard,
            ["PA_SU_HARDWARE_SCREEN_OFFSET"] = RuntimeRegister.HardwareScreenOffset,
        };

        /// <summary>What a runtime register named <paramref name="name"/> is computed from; viewports 1-15's depth range is a constant of RADV's preamble.</summary>
        public static bool TryKind(string name, out RuntimeRegister kind)
        {
            if (Names.TryGetValue(name, out kind))
                return true;
            kind = RuntimeRegister.Captured;
            return name.StartsWith("PA_SC_VPORT_ZMIN_", StringComparison.Ordinal) || name.StartsWith("PA_SC_VPORT_ZMAX_", StringComparison.Ordinal);
        }

        /// <summary>A draw's value of a pipeline's runtime register (not the queue state's: <see cref="AmdBackend"/> fills those).</summary>
        public static uint Value(RuntimeRegister kind, in FrameState s) => kind switch
        {
            RuntimeRegister.CbColorBase => s.Color == null ? 0 : (uint)(s.Color.Image.Address >> 8),
            RuntimeRegister.CbColorBaseExt => s.Color == null ? 0 : (uint)(s.Color.Image.Address >> 40) & 0xFF,
            RuntimeRegister.CbColorView => s.Color == null ? 0 : ColorView(s.Color),
            RuntimeRegister.CbColorInfo => s.Color == null ? ColorInvalid : ColorInfo(s.Color.Image.Format),
            RuntimeRegister.CbColorAttrib => 0,
            RuntimeRegister.CbColorFdccControl => s.Color == null ? 0 : FdccControl,
            RuntimeRegister.CbColorDccBase or RuntimeRegister.CbColorDccBaseExt => 0,
            RuntimeRegister.CbColorAttrib2 => s.Color == null ? 0 : ColorAttrib2(s.Color.Image),
            RuntimeRegister.CbColorAttrib3 => s.Color == null ? 0 : ColorAttrib3(s.Color),
            RuntimeRegister.CbColorInfoUnbound => ColorInvalid,
            RuntimeRegister.DbRenderControl => s.Depth == null ? 0 : DepthRenderControl,
            RuntimeRegister.DbCountControl => 0,
            RuntimeRegister.DbDepthView => s.Depth == null ? 0 : DepthView(s.Depth),
            RuntimeRegister.DbHtileSurface or RuntimeRegister.DbHtileDataBase or RuntimeRegister.DbHtileDataBaseHi => 0,
            RuntimeRegister.DbDepthSizeXy => s.Depth == null ? 0 : DepthSize(s.Depth.Image),
            RuntimeRegister.DbZInfo => s.Depth == null ? 0 : DepthInfo(s.Depth.Image),
            RuntimeRegister.DbStencilInfo => s.Depth == null ? 0 : StencilInfo,
            RuntimeRegister.DbZBase or RuntimeRegister.DbStencilBase => s.Depth == null ? 0 : (uint)(s.Depth.Image.Address >> 8),
            RuntimeRegister.DbZBaseHi or RuntimeRegister.DbStencilBaseHi => s.Depth == null ? 0 : (uint)(s.Depth.Image.Address >> 40) & 0xFF,
            RuntimeRegister.WindowScissorTl => Xy(GcRegisters.PA_SC_WINDOW_SCISSOR_TL__TL_X_MASK, GcRegisters.PA_SC_WINDOW_SCISSOR_TL__TL_X__SHIFT,
                GcRegisters.PA_SC_WINDOW_SCISSOR_TL__TL_Y_MASK, GcRegisters.PA_SC_WINDOW_SCISSOR_TL__TL_Y__SHIFT, (uint)s.Area.offset.x, (uint)s.Area.offset.y),
            RuntimeRegister.WindowScissorBr => Xy(GcRegisters.PA_SC_WINDOW_SCISSOR_BR__BR_X_MASK, GcRegisters.PA_SC_WINDOW_SCISSOR_BR__BR_X__SHIFT,
                GcRegisters.PA_SC_WINDOW_SCISSOR_BR__BR_Y_MASK, GcRegisters.PA_SC_WINDOW_SCISSOR_BR__BR_Y__SHIFT,
                (uint)s.Area.offset.x + s.Area.extent.width, (uint)s.Area.offset.y + s.Area.extent.height),
            RuntimeRegister.ScreenScissorBr => ScreenScissor(s),
            RuntimeRegister.CliprectRule => GcRegisters.PA_SC_CLIPRECT_RULE__CLIP_RULE_MASK,
            RuntimeRegister.ViewportXScale => Float(0.5f * s.Viewport.width),
            RuntimeRegister.ViewportXOffset => Float(0.5f * s.Viewport.width + s.Viewport.x),
            RuntimeRegister.ViewportYScale => Float(0.5f * s.Viewport.height),
            RuntimeRegister.ViewportYOffset => Float(0.5f * s.Viewport.height + s.Viewport.y),
            RuntimeRegister.ViewportZScale => Float((float)((double)s.Viewport.maxDepth - s.Viewport.minDepth)),
            RuntimeRegister.ViewportZOffset => Float((float)(double)s.Viewport.minDepth),
            // Depth clamping on, depth clip on, no unrestricted range: RADV_DEPTH_CLAMP_MODE_ZERO_TO_ONE.
            RuntimeRegister.ViewportZMin => Float(0),
            RuntimeRegister.ViewportZMax => Float(1),
            RuntimeRegister.ViewportScissorTl => ViewportScissor(s, topLeft: true),
            RuntimeRegister.ViewportScissorBr => ViewportScissor(s, topLeft: false),
            RuntimeRegister.GuardbandVertClip => Float(Guardband(s).ClipY),
            RuntimeRegister.GuardbandVertDiscard => Float(Guardband(s).DiscardY),
            RuntimeRegister.GuardbandHorzClip => Float(Guardband(s).ClipX),
            RuntimeRegister.GuardbandHorzDiscard => Float(Guardband(s).DiscardX),
            RuntimeRegister.HardwareScreenOffset => HardwareScreenOffset(s),
            _ => throw new InvalidOperationException($"amd: {kind} is the queue state's, not a draw's"),
        };

        /// <summary><c>V_028C70_COLOR_INVALID</c> in <c>FORMAT_GFX11</c>: a colour target that is not bound.</summary>
        private const uint ColorInvalid = 0;

        /// <summary>
        /// <c>ac_init_gfx10_cb_surface()</c>'s <c>cb_dcc_control</c>: 256-byte uncompressed blocks, 64-byte minimum compressed
        /// blocks on an APU (<c>ac_get_dcc_min_compressed_block_size()</c>), and the surface's DCC settings, which
        /// <c>gfx9_compute_surface()</c> gives every GFX10-GFX11 colour surface whether it has DCC or not ("optimal values for
        /// the L2 cache": independent 128-byte blocks, 128-byte maximum compressed blocks); FDCC_ENABLE stays clear
        /// (<c>radv_gfx11_emit_fb_color_state()</c>: not DCC-compressed).
        /// </summary>
        private static uint FdccControl
        {
            get
            {
                const uint maxBlockSize128B = 1, maxBlockSize256B = 2, minBlockSize64B = 1;
                uint v = Field.Set(0, GcRegisters.CB_COLOR0_FDCC_CONTROL__MAX_UNCOMPRESSED_BLOCK_SIZE_MASK, GcRegisters.CB_COLOR0_FDCC_CONTROL__MAX_UNCOMPRESSED_BLOCK_SIZE__SHIFT, maxBlockSize256B);
                v = Field.Set(v, GcRegisters.CB_COLOR0_FDCC_CONTROL__MIN_COMPRESSED_BLOCK_SIZE_MASK, GcRegisters.CB_COLOR0_FDCC_CONTROL__MIN_COMPRESSED_BLOCK_SIZE__SHIFT, minBlockSize64B);
                v = Field.Set(v, GcRegisters.CB_COLOR0_FDCC_CONTROL__MAX_COMPRESSED_BLOCK_SIZE_MASK, GcRegisters.CB_COLOR0_FDCC_CONTROL__MAX_COMPRESSED_BLOCK_SIZE__SHIFT, maxBlockSize128B);
                return v | GcRegisters.CB_COLOR0_FDCC_CONTROL__INDEPENDENT_128B_BLOCKS_MASK;
            }
        }

        /// <summary><c>ac_init_cb_surface()</c>'s <c>cb_color_info</c> on GFX11: format, number type, swap, clamped blending for normalised types.</summary>
        public static uint ColorInfo(ImageFormat f)
        {
            bool normalised = f.ColorNumberType is ImageFormats.NumberUnorm or ImageFormats.NumberSrgb;
            uint v = Field.Set(0, GcRegisters.CB_COLOR0_INFO__FORMAT_MASK, GcRegisters.CB_COLOR0_INFO__FORMAT__SHIFT, f.ColorFormat);
            v = Field.Set(v, GcRegisters.CB_COLOR0_INFO__NUMBER_TYPE_MASK, GcRegisters.CB_COLOR0_INFO__NUMBER_TYPE__SHIFT, f.ColorNumberType);
            v = Field.Set(v, GcRegisters.CB_COLOR0_INFO__COMP_SWAP_MASK, GcRegisters.CB_COLOR0_INFO__COMP_SWAP__SHIFT, f.ColorSwap);
            v = Field.Set(v, GcRegisters.CB_COLOR0_INFO__BLEND_CLAMP_MASK, GcRegisters.CB_COLOR0_INFO__BLEND_CLAMP__SHIFT, normalised ? 1u : 0);
            v = Field.Set(v, GcRegisters.CB_COLOR0_INFO__SIMPLE_FLOAT_MASK, GcRegisters.CB_COLOR0_INFO__SIMPLE_FLOAT__SHIFT, 1);
            return Field.Set(v, GcRegisters.CB_COLOR0_INFO__ROUND_MODE_MASK, GcRegisters.CB_COLOR0_INFO__ROUND_MODE__SHIFT, normalised ? 0u : 1);
        }

        private static uint ColorView(AmdImageView v)
        {
            uint value = Field.Set(0, GcRegisters.CB_COLOR0_VIEW__SLICE_START_MASK, GcRegisters.CB_COLOR0_VIEW__SLICE_START__SHIFT, v.BaseLayer);
            return Field.Set(value, GcRegisters.CB_COLOR0_VIEW__SLICE_MAX_MASK, GcRegisters.CB_COLOR0_VIEW__SLICE_MAX__SHIFT, v.BaseLayer + v.LayerCount - 1);
        }

        private static uint ColorAttrib2(AmdImage i)
        {
            uint v = Field.Set(0, GcRegisters.CB_COLOR0_ATTRIB2__MIP0_WIDTH_MASK, GcRegisters.CB_COLOR0_ATTRIB2__MIP0_WIDTH__SHIFT, i.Width - 1);
            return Field.Set(v, GcRegisters.CB_COLOR0_ATTRIB2__MIP0_HEIGHT_MASK, GcRegisters.CB_COLOR0_ATTRIB2__MIP0_HEIGHT__SHIFT, i.Height - 1);
        }

        /// <summary>
        /// <c>cb_color_attrib3</c>: the last layer (<c>radv_initialise_color_surface()</c>'s <c>num_layers</c>, the view's end
        /// less one), RADEON_RESOURCE_2D, the swizzle mode (<c>ac_set_mutable_cb_surface_fields()</c>); DCC not pipe-aligned.
        /// </summary>
        private static uint ColorAttrib3(AmdImageView v)
        {
            const uint resource2D = 1;
            uint value = Field.Set(0, GcRegisters.CB_COLOR0_ATTRIB3__MIP0_DEPTH_MASK, GcRegisters.CB_COLOR0_ATTRIB3__MIP0_DEPTH__SHIFT, v.Image.Layers - 1);
            value = Field.Set(value, GcRegisters.CB_COLOR0_ATTRIB3__RESOURCE_TYPE_MASK, GcRegisters.CB_COLOR0_ATTRIB3__RESOURCE_TYPE__SHIFT, resource2D);
            return Field.Set(value, GcRegisters.CB_COLOR0_ATTRIB3__COLOR_SW_MODE_MASK, GcRegisters.CB_COLOR0_ATTRIB3__COLOR_SW_MODE__SHIFT, (uint)v.Image.Layout.Mode);
        }

        /// <summary><c>radv_gfx11_emit_fb_ds_state()</c> for an uncompressed depth target: depth and stencil compression disabled, one sample's tiles in a wave (<c>radv_gfx11_set_db_render_control()</c>: 0).</summary>
        private static uint DepthRenderControl => GcRegisters.DB_RENDER_CONTROL__DEPTH_COMPRESS_DISABLE_MASK | GcRegisters.DB_RENDER_CONTROL__STENCIL_COMPRESS_DISABLE_MASK;

        /// <summary><c>ac_init_gfx9_ds_surface()</c>'s <c>db_depth_view</c>: the slices, and stencil read-only for a depth-only target.</summary>
        private static uint DepthView(AmdImageView v)
        {
            uint value = Field.Set(0, GcRegisters.DB_DEPTH_VIEW__SLICE_START_MASK, GcRegisters.DB_DEPTH_VIEW__SLICE_START__SHIFT, v.BaseLayer);
            value = Field.Set(value, GcRegisters.DB_DEPTH_VIEW__SLICE_MAX_MASK, GcRegisters.DB_DEPTH_VIEW__SLICE_MAX__SHIFT, v.Image.Layers - 1);
            return value | GcRegisters.DB_DEPTH_VIEW__STENCIL_READ_ONLY_MASK;
        }

        private static uint DepthSize(AmdImage i)
        {
            uint v = Field.Set(0, GcRegisters.DB_DEPTH_SIZE_XY__X_MAX_MASK, GcRegisters.DB_DEPTH_SIZE_XY__X_MAX__SHIFT, i.Width - 1);
            return Field.Set(v, GcRegisters.DB_DEPTH_SIZE_XY__Y_MAX_MASK, GcRegisters.DB_DEPTH_SIZE_XY__Y_MAX__SHIFT, i.Height - 1);
        }

        /// <summary>
        /// <c>db_z_info</c>: the Z format, one sample, the swizzle mode, one level, GFX11's ITERATE_256, and
        /// <c>ZRANGE_PRECISION</c> (<c>radv_initialise_ds_surface()</c>'s mutable fields); no HTILE.
        /// </summary>
        private static uint DepthInfo(AmdImage i)
        {
            uint v = Field.Set(0, GcRegisters.DB_Z_INFO__FORMAT_MASK, GcRegisters.DB_Z_INFO__FORMAT__SHIFT, i.Format.DepthFormat);
            v = Field.Set(v, GcRegisters.DB_Z_INFO__SW_MODE_MASK, GcRegisters.DB_Z_INFO__SW_MODE__SHIFT, (uint)i.Layout.Mode);
            return v | GcRegisters.DB_Z_INFO__ITERATE_256_MASK | GcRegisters.DB_Z_INFO__ZRANGE_PRECISION_MASK;
        }

        /// <summary><c>db_stencil_info</c> for a depth-only format: <c>STENCIL_INVALID</c>, GFX11's ITERATE_256.</summary>
        private static uint StencilInfo => GcRegisters.DB_STENCIL_INFO__ITERATE_256_MASK;

        /// <summary>The screen scissor: the smallest attachment's extent (RADV starts from the largest image, 16384).</summary>
        private static uint ScreenScissor(in FrameState s)
        {
            uint width = 16384, height = 16384;
            foreach (AmdImageView v in (ReadOnlySpan<AmdImageView>)[s.Color, s.Depth])
            {
                if (v == null)
                    continue;
                width = Math.Min(width, v.Image.Width);
                height = Math.Min(height, v.Image.Height);
            }
            return Xy(GcRegisters.PA_SC_SCREEN_SCISSOR_BR__BR_X_MASK, GcRegisters.PA_SC_SCREEN_SCISSOR_BR__BR_X__SHIFT,
                GcRegisters.PA_SC_SCREEN_SCISSOR_BR__BR_Y_MASK, GcRegisters.PA_SC_SCREEN_SCISSOR_BR__BR_Y__SHIFT, width, height);
        }

        /// <summary><c>radv_scissor_from_viewport()</c>: the viewport's rectangle in whole pixels.</summary>
        private static (int MinX, int MinY, int MaxX, int MaxY) ViewportRect(in VkViewport v)
        {
            float scaleX = 0.5f * v.width, scaleY = 0.5f * v.height, translateX = scaleX + v.x, translateY = scaleY + v.y;
            int x = (int)(translateX - MathF.Abs(scaleX)), y = (int)(translateY - MathF.Abs(scaleY));
            int width = (int)MathF.Ceiling(translateX + MathF.Abs(scaleX)) - x, height = (int)MathF.Ceiling(translateY + MathF.Abs(scaleY)) - y;
            return (x, y, x + width, y + height);
        }

        /// <summary><c>radv_emit_scissor_state()</c>: the scissor cut by the viewport's rectangle; the window offset never applies.</summary>
        private static uint ViewportScissor(in FrameState s, bool topLeft)
        {
            (int minX, int minY, int maxX, int maxY) = ViewportRect(s.Viewport);
            int x = Math.Max(s.Scissor.offset.x, minX), y = Math.Max(s.Scissor.offset.y, minY);
            int right = Math.Min(s.Scissor.offset.x + (int)s.Scissor.extent.width, maxX), bottom = Math.Min(s.Scissor.offset.y + (int)s.Scissor.extent.height, maxY);
            if (topLeft)
                return Xy(GcRegisters.PA_SC_VPORT_SCISSOR_0_TL__TL_X_MASK, GcRegisters.PA_SC_VPORT_SCISSOR_0_TL__TL_X__SHIFT,
                           GcRegisters.PA_SC_VPORT_SCISSOR_0_TL__TL_Y_MASK, GcRegisters.PA_SC_VPORT_SCISSOR_0_TL__TL_Y__SHIFT, (uint)x, (uint)y)
                       | GcRegisters.PA_SC_VPORT_SCISSOR_0_TL__WINDOW_OFFSET_DISABLE_MASK;
            // The bottom right is the top left plus the intersection's extent, as RADV adds it (unsigned).
            return Xy(GcRegisters.PA_SC_VPORT_SCISSOR_0_BR__BR_X_MASK, GcRegisters.PA_SC_VPORT_SCISSOR_0_BR__BR_X__SHIFT,
                GcRegisters.PA_SC_VPORT_SCISSOR_0_BR__BR_Y_MASK, GcRegisters.PA_SC_VPORT_SCISSOR_0_BR__BR_Y__SHIFT,
                (uint)(x + (right - x)), (uint)(y + (bottom - y)));
        }

        /// <summary>ac_compute_guardband()'s result.</summary>
        private readonly record struct GuardbandValues(float ClipX, float ClipY, float DiscardX, float DiscardY, int OffsetX, int OffsetY);

        /// <summary>
        /// <c>radv_emit_guardband_state()</c> → <c>ac_compute_guardband()</c> for triangles (no clip-discard distance), in the
        /// 16.8 fixed-point quantisation mode (a 65,536-pixel viewport range), GFX11's 32-pixel screen-offset alignment.
        /// </summary>
        private static GuardbandValues Guardband(in FrameState s)
        {
            (int minX, int minY, int maxX, int maxY) = ViewportRect(s.Viewport);
            const int alignment = 32, maxOffset = 8176, maxViewportSize = 65536;
            int offsetX = Math.Clamp((maxX + minX) / 2, 0, maxOffset) & ~(alignment - 1);
            int offsetY = Math.Clamp((maxY + minY) / 2, 0, maxOffset) & ~(alignment - 1);
            minX -= offsetX;
            maxX -= offsetX;
            minY -= offsetY;
            maxY -= offsetY;
            float translateX = (float)((minX + maxX) / 2.0), translateY = (float)((minY + maxY) / 2.0);
            float scaleX = maxX - translateX, scaleY = maxY - translateY;
            if (minX == maxX)
                scaleX = 0.5f;
            if (minY == maxY)
                scaleY = 0.5f;
            float maxRange = maxViewportSize / 2;
            float left = (-maxRange - 1 - translateX) / scaleX, right = (maxRange - translateX) / scaleX;
            float top = (-maxRange - 1 - translateY) / scaleY, bottom = (maxRange - translateY) / scaleY;
            float clipX = Math.Max(Math.Min(-left, right), 1.0f), clipY = Math.Max(Math.Min(-top, bottom), 1.0f);
            float discardX = Math.Min(1.0f, clipX), discardY = Math.Min(1.0f, clipY);
            return new GuardbandValues(clipX, clipY, discardX, discardY, offsetX, offsetY);
        }

        /// <summary><c>PA_SU_HARDWARE_SCREEN_OFFSET</c>: the guard band's offset in 16-pixel units.</summary>
        private static uint HardwareScreenOffset(in FrameState s)
        {
            GuardbandValues g = Guardband(s);
            return Xy(GcRegisters.PA_SU_HARDWARE_SCREEN_OFFSET__HW_SCREEN_OFFSET_X_MASK, GcRegisters.PA_SU_HARDWARE_SCREEN_OFFSET__HW_SCREEN_OFFSET_X__SHIFT,
                GcRegisters.PA_SU_HARDWARE_SCREEN_OFFSET__HW_SCREEN_OFFSET_Y_MASK, GcRegisters.PA_SU_HARDWARE_SCREEN_OFFSET__HW_SCREEN_OFFSET_Y__SHIFT,
                (uint)g.OffsetX >> 4, (uint)g.OffsetY >> 4);
        }

        private static uint Xy(uint maskX, int shiftX, uint maskY, int shiftY, uint x, uint y)
            => Field.Set(Field.Set(0, maskX, shiftX, x), maskY, shiftY, y);

        private static uint Float(float value) => BitConverter.SingleToUInt32Bits(value);
    }
}
