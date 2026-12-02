# GPU shader census (GPU-Device-Plan R3)

The tables behind [GPU-Device-Plan.md](GPU-Device-Plan.md) §10's R3 result: every SPIR-V module and pipeline the image's Vulkan apps make, and what the host's RADV compiles them to for gfx1103 (the Radeon 780M). Taken on 2026-12-02 from master 4428408 and Blazor Native 0.1.0-dev, with glslc and spirv-dis from the host and Mesa 26.2.6's RADV on the amdgpu drm-shim (GPU-Device-Plan §10 has the commands). The census programs were throwaway C# in `.tmp/` and are not kept; the commands rebuild them in an hour.

## 1. SPIR-V modules

Compiled as the build compiles them: `glslc --target-env=vulkan1.2 -O` for the samples (SPIR-V 1.5), `vulkan1.1` for the engine (SPIR-V 1.3). "Body" counts the instructions inside functions. Every module declares only the `Shader` capability, imports only `GLSL.std.450`, and has one function: glslc's `-O` inlines everything, so there are no calls.

| Module | Stage | Words | Body | Resources (set.binding) | Push bytes | Spec | Control flow (loops, ifs, phis, switches) | Notable |
|---|---|---|---|---|---|---|---|---|
| vkcompute `vector_add.comp` | compute 256×1 | 325 | 19 | 0.0–0.2 SSBO | 4 | – | 0, 1, 0, 0 | |
| vkcompute `reduce.comp` | compute 256×1 | 507 | 64 | 0.0–0.1 SSBO | 4 | – | 2, 2, 3, 0 | 1 KiB shared, 2 barriers |
| vkcompute and mandelbrot `mandelbrot.comp` | compute 16×16 | 978 | 180 | 0.0 SSBO | 24 | – | 1, 11, 9, 2 | `SMulExtended` (64-bit products), integer only |
| text3d `text3d.comp` | compute 16×16 | 17214 | 3339 | 0.0 SSBO | 44 | – | 7, 170, 184, 33 | 712 `GLSL.std.450` calls (`Length`, `FMax`, `Atan2`, `Pow`…) |
| textures `pattern.comp` | compute 8×8 | 257 | 22 | 0.0 storage image rgba8 | – | – | 0, 0, 0, 0 | `ImageWrite` |
| triangle `triangle.vert` | vertex | 349 | 31 | – | 12 | – | – | 2 vertex inputs |
| triangle `triangle.frag` | fragment | 108 | 8 | – | – | – | – | |
| cubes `cube.vert` | vertex | 502 | 45 | – | 72 | – | – | 4 vertex inputs (per vertex and per instance), matrices |
| cubes `cube.frag` | fragment | 108 | 8 | – | – | – | – | |
| cubes `band.vert` | vertex | 236 | 11 | – | – | – | – | `VertexIndex` only |
| cubes `band.frag` | fragment | 84 | 3 | – | – | – | – | |
| textures `quad.vert` | vertex | 349 | 23 | – | 36 | – | – | `VertexIndex` only |
| textures `quad.frag` | fragment | 323 | 34 | 0.0 combined, 0.1 sampled image, 0.2 sampler, 0.3 combined (immutable sampler) | 36 | – | 0, 2, 0, 0 | 3 `ImageSampleImplicitLod` (derivatives) |
| UI `quad.vert` | vertex | 1011 | 106 | 0.0, 0.5 SSBO | 16 | – | 0, 1, 1, 0 | instance data pulled from storage buffers |
| UI `quad.frag` | fragment | 16927 | 3799 | 0.1, 0.5, 0.6 SSBO | 16 | 1 | 5, 256, 201, 17 | 5 `Kill`, `UnpackHalf2x16`, 92 `FMax`, 56 `Floor` |
| UI `glyph.vert` | vertex | 922 | 106 | 0.2, 0.5 SSBO | 16 | – | 0, 2, 2, 0 | |
| UI `glyph.frag` | fragment | 3371 | 648 | 0.5, 0.6 SSBO; 0.3 combined 2D array (R8 atlas) | 16 | 1 | 2, 33, 33, 1 | 3 `ImageFetch`, 2 `Kill` |
| UI `image.vert` | vertex | 847 | 93 | 0.4, 0.5 SSBO | 16 | – | 0, 1, 1, 0 | |
| UI `image.frag` | fragment | 2659 | 504 | 0.5, 0.6 SSBO; 1.0 combined 2D | 16 | 1 | 1, 29, 27, 1 | 1 `ImageSampleImplicitLod`, 3 `Kill` |

`desktop`, `uidemo` and every other Blazor Native app draw through the same renderer (`UiRenderer`), so the UI's six modules are all of them. The engine creates no compute pipelines.

**Opcode ladder** (distinct SPIR-V opcodes in function bodies, the step a front end must cover):

| Set | Opcodes |
|---|---|
| vkcompute (3 modules) | 31 |
| all compute (+ text3d, pattern) | 54 |
| all samples (+ the raster samples) | 58 |
| UI engine alone | 56 |
| everything | 68 |

Everything: AccessChain, Bitcast, BitwiseAnd, BitwiseOr, Branch, BranchConditional, CompositeConstruct, CompositeExtract, CompositeInsert, ControlBarrier, ConvertFToS, ConvertFToU, ConvertSToF, ConvertUToF, Dot, ExtInst, FAdd, FDiv, FMod, FMul, FNegate, FOrdEqual, FOrdGreaterThan, FOrdGreaterThanEqual, FOrdLessThan, FOrdLessThanEqual, FSub, IAdd, IEqual, Image, ImageFetch, ImageSampleImplicitLod, ImageWrite, IMul, INotEqual, ISub, Kill, Label, Load, LogicalAnd, LogicalNot, LogicalOr, LoopMerge, MatrixTimesMatrix, MatrixTimesVector, Phi, Return, SampledImage, SDiv, Select, SelectionMerge, SGreaterThan, SGreaterThanEqual, ShiftLeftLogical, ShiftRightArithmetic, ShiftRightLogical, SLessThan, SLessThanEqual, SMulExtended, Store, Switch, UDiv, UGreaterThan, UGreaterThanEqual, ULessThan, Variable, VectorShuffle, VectorTimesScalar.

`GLSL.std.450` (23): FMax, Length, FMin, FClamp, FAbs, Floor, Atan2, Round, FMix, Pow, Normalize, Sqrt, Cos, Exp, Sin, UnpackHalf2x16, Cross, Reflect, SAbs, Fract, FSign, SmoothStep, UMax.

Absent everywhere: 16-bit and 64-bit types, atomics, subgroup operations, derivatives other than the implicit ones of `ImageSampleImplicitLod`, uniform buffers, function calls, `OpDemoteToHelperInvocation`, geometry and tessellation stages, MSAA.

## 2. Pipelines

Every graphics pipeline goes through `GraphicsPipelines.Create` (the samples' copy in `4-apps/common/Vulkan`, the engine's in `BlazorNative.Vulkan/Glue`): triangle lists, fill, no culling, counterclockwise front, one sample, viewport and scissor the only dynamic state, dynamic rendering into one colour attachment of `B8G8R8A8_UNORM` (`SampleRun.Format`, `UiTargets.Format` off Android), and on Vulkan 1.1 a render pass instead (never on os.net, whose front end is 1.3). Compute pipelines go through `Kernel` (one set of storage buffers, a push-constant range) except `pattern.comp`, made by `TexturesScene`.

| App | Pipeline | Vertex input | Blend | Depth | Layout | Spec |
|---|---|---|---|---|---|---|
| vkcompute | vector_add, reduce, mandelbrot | – | – | – | 1 set of 3 / 2 / 1 SSBOs; push 4 / 4 / 24 B | – |
| mandelbrot | mandelbrot (same pipeline as vkcompute's: same RADV hash) | – | – | – | 1 SSBO, push 24 B | – |
| text3d | text3d | – | – | – | 1 SSBO, push 44 B | – |
| textures | pattern (compute) | – | – | – | 1 storage image | – |
| triangle | triangle | 1 binding, stride 20: R32G32, R32G32B32 float | off | none | push 12 B (vertex) | – |
| cubes | cube | 2 bindings (per vertex stride 24, per instance stride 28): R32G32B32 ×3, R32G32B32A32; uint16 indices | off | D32_SFLOAT, less, write | push 72 B (vertex) | – |
| cubes | band | none | src-over | D32_SFLOAT present, test off | same | – |
| textures | quad | none | off | none | 1 set: combined, sampled image, sampler, combined with an immutable sampler; push 36 B (vertex and fragment) | – |
| UI | quad, glyph, image × tests 0–3 (12) | none (instances pulled from storage buffers, `vkCmdDraw(6, n)`) | src-over (colour SrcAlpha/OneMinusSrcAlpha, alpha One/OneMinusSrcAlpha); premultiplied for image | none | set 0: 6 SSBOs and a combined image sampler; set 1: one combined image sampler; push 16 B (vertex and fragment) | constant 0 = tests (bit 0 rounded clips, bit 1 transforms); made when first drawn |

**21 distinct pipelines:** 5 compute and 16 graphics, 37 shaders. The 34 reference pages of Blazor Native's samples make 10 of the UI's 12 (none makes glyph or image with both tests); the base three are made at start.

**Vulkan features the UI engine uses beyond the samples:** storage buffers read in vertex and fragment shaders (vertex pulling), instanced draws without vertex buffers, two descriptor sets per pipeline, push constants shared by both stages, a specialisation constant, `discard`, premultiplied blending, an R8_UNORM 2D-array atlas read with `texelFetch`, R8G8B8A8_UNORM images sampled with nearest or linear clamp-to-edge samplers, buffer-to-image copies of several regions per call, `loadOp` CLEAR, host-visible cached memory, timestamps (3 per frame, optional), `synchronization2` barriers, and present-id/present-wait where offered. **The samples use, and the UI does not:** vertex and index buffers, a depth attachment, separate samplers and sampled images, an immutable sampler, repeat addressing with a border colour, a storage image, shared memory and barriers, 64-bit products. **Neither uses:** MSAA, uniform buffers, dynamic vertex input or colour state, more than one colour attachment, tessellation, geometry, mipmaps, anisotropy, compressed formats, sRGB formats.

## 3. What RADV makes of them for gfx1103

RADV 26.2.6 on the drm-shim's `phoenix` (CHIP_PHOENIX; the 780M of the device, PCI `1002:1900`, is Hawk Point, which Mesa's `ac_gpu_info.c` also maps to CHIP_PHOENIX, gfx1103). Every shader is wave64. No shader spills or uses scratch; RADV reports 108 SGPRs allocated for all, so "SGPRs" below is the pre-scheduling demand. `RADV_DEBUG=prologs,epilogs` printed nothing: no vertex-shader prolog and no fragment epilog, because no pipeline makes vertex input or colour state dynamic.

| Shader | Code bytes | Instructions | Branches | SGPRs | VGPRs | LDS |
|---|---|---|---|---|---|---|
| vector_add | 88 | 16 | 1 | 10 | 8 | – |
| reduce | 540 | 107 | 11 | 8 | 8 | 1024 |
| mandelbrot | 572 | 102 | 6 | 14 | 16 | – |
| text3d | 26540 | 4626 | 70 | 33 | 80 | – |
| pattern | 188 | 34 | 0 | 10 | 16 | – |
| triangle VS / FS | 308 / 100 | 65 / 15 | 4 / 0 | 14 / 3 | 16 / 8 | – |
| cube VS / FS | 548 / 100 | 111 / 15 | 4 / 0 | 34 / 3 | 32 / 8 | – |
| band VS / FS | 132 / 28 | 25 / 4 | 2 / 0 | 10 / 3 | 16 / 8 | – |
| textures quad VS / FS | 284 / 256 | 55 / 49 | 4 / 4 | 18 / 16 | 16 / 8 | – |
| UI quad VS (t0–t3) | 800–836 | 155–161 | 6 | 21 | 40 | – |
| UI quad FS t0 / t1 / t2 / t3 | 15840 / 17112 / 16452 / 17696 (R3; 15940 / 17216 / 16548 / 17788 since Blazor Native's `quad.frag` of 2026-12-03) | 3210 / 3495 / 3360 / 3644 | 118 / 129 / 119 / 130 | 32 | 40 / 40 / 48 / 48 | – |
| UI glyph VS (t0–t3) | 732–752 | 148–151 | 6 | 21 | 32 | – |
| UI glyph FS t0 / t1 / t2 / t3 | 404 / 1656 / 1148 / 2404 | 77 / 355 / 241 / 527 | 1 / 11 / 7 / 18 | 13–30 | 24 / 32 / 32 / 32 | – |
| UI image VS (t0–t3) | 704–764 | 141–152 | 6 | 21 | 24 | – |
| UI image FS t0 / t1 / t2 / t3 | 364 / 1620 / 568 / 1828 | 71 / 351 / 116 / 399 | 2 / 12 / 2 / 13 | 16–26 | 16 / 32 / 24 / 32 | – |

**Totals:** about 30 KB of code for the samples (text3d 26.5 KB of it) and 86 KB for the UI's 12 pipelines (quad's fragment shaders 67 KB). As `VK_KHR_pipeline_binary` blobs, each shader carries about 790 B of RADV's header (`radv_shader_binary`: `ac_shader_config`, `radv_shader_info`, sizes) besides its code: the UI's 12 pipelines are 106 KB, the whole image about 150 KB.

**RADV's own (meta) shaders** that the same runs compiled: `meta_clear_color_vs`/`_fs` (an attachment cleared by drawing: triangle, cubes, textures, the UI), `meta_blit2d_vs`/`meta_blit2d_buffer_fs` (buffer-to-image copies on the graphics queue: the compute samples' frames, textures' palette, the UI's atlas and images), `meta_itob_cs` (image-to-buffer, the `--dump` read-back), `meta_fill_memory_16B` (cubes, which fills no buffer itself: by all appearances the depth image's HTILE initialised on its first transition). Together 2.2 KB. vkcompute needs none.

## 4. ISA census

Distinct opcodes in RADV's disassembly, encoding suffixes (`_e32`, `_e64`, `_dpp`) folded into the operation:

| Group | Shaders | Instructions | Code bytes | Distinct opcodes |
|---|---|---|---|---|
| vkcompute | 3 | 229 | 1184 | 59 |
| other compute (text3d, pattern, mandelbrot again) | 3 | 4768 | 27244 | 99 |
| samples' graphics | 8 | 339 | 1756 | 55 |
| UI | 24 | 17667 | 86172 | 107 |
| RADV meta | 18 | 431 | 2208 | 47 |

**Cumulative ladder:** vkcompute 59 → all compute 109 (+50) → samples' graphics 131 (+22) → UI 153 (+22).

- **vkcompute:** SALU and branches, exec-mask control flow (`s_and_saveexec`, `s_cbranch_execz`, `v_cmpx_*`), SMEM descriptor loads (`s_load_b128`/`b256`), MUBUF `buffer_load_b32`/`buffer_store_b32` with `offen`, LDS (`ds_store_b32`, `ds_load_2addr_b32`, `ds_load_2addr_stride64_b32`) and `s_barrier`, integer VALU (`v_mul_hi_i32`, `v_lshl_add_u32`, `v_add3_u32`, `v_bfe_u32`), and the GFX11 scheduling words `s_waitcnt`, `s_waitcnt_depctr`, `s_delay_alu`, `s_clause`, `s_set_inst_prefetch_distance`.
- **Other compute adds** the float VALU: `v_fma`/`v_fmac`/`v_fmaak`/`v_fmamk`, `v_max3`/`v_min3`/`v_maxmin`/`v_minmax`, the transcendentals (`v_sqrt`, `v_rcp`, `v_rsq`, `v_exp`, `v_log`, `v_sin`, `v_cos`), `v_floor`, `v_fract`, float compares and `v_cndmask`, `v_bfi`, one `image_store` (pattern) and `s_sendmsg`.
- **Samples' graphics add:** the NGG vertex shader's `exp pos0`, `exp prim`, `buffer_store_b128` of the outputs into GFX11's attribute ring, `v_mbcnt_lo/hi`, `s_bfe_u64` exec setup from the wave's vertex count, idxen `buffer_load_b64`/`b96`/`b128` for vertex fetch; the fragment shader's `s_wqm_b64`, `lds_param_load`, `v_interp_p10_f32`/`v_interp_p2_f32`, `v_fma_mixlo`/`mixhi_f16` (DPP quad permutes), `v_cvt_pk_rtz_f16_f32` and `exp mrt0`; `image_sample`, `image_load`.
- **The UI adds** no new class: more conversions (`v_cvt_f32_ubyte0–3`, `v_cvt_u32_u16`, `v_cvt_f32_f16` through `v_fma_mix_f32`), `v_med3_f32`, `v_rndne_f32`, `v_mul_dx9_zero_f32`, `s_or_saveexec_b64` and `v_cmpx_*` for discard. What the UI adds is volume: fragment shaders of 3200–3650 instructions with about 120–130 branches and 40–48 VGPRs.

## 5. RADV's shader ABI, as these binaries use it

What a backend that loads RADV's binaries must reproduce (from the disassembly and `src/amd/vulkan/radv_shader_args.c`, `radv_descriptor_set.c`, `radv_physical_device.h`, `radv_constants.h` of Mesa 26.2.6):

- **User SGPRs.** One SGPR per descriptor set used, holding the low 32 bits of the set's address; the high half is the constant `0xFFFF8000` (`s_movk_i32 sN, 0x8000`): descriptor sets, push-constant buffers and vertex-buffer descriptor tables must live in RADV's 4 GiB window there. Too many sets turn into one pointer to a table. Push constants are inlined as user SGPRs when they fit (up to 32 dwords; else a pointer plus up to 8 inlined): every pipeline in the census has them inlined (vector_add's count in `s1`, triangle's 12 bytes in `s10`–`s12`). Vertex shaders add the vertex-buffer table pointer and the base vertex (and draw id, start instance when used); compute shaders get the workgroup ids in SGPRs after the user SGPRs and the local ids packed into `v0`.
- **Descriptor memory.** Storage and uniform buffers 16 B (a buffer resource, V#), storage images 32 B, sampled images 32 B (no FMASK on GFX11), samplers 16 B, combined image samplers 64 B: the image at 0 and the sampler at 48, not after the image. Bindings are not simply packed in binding order: RADV places them in two passes by alignment (`radv_CreateDescriptorSetLayout()`), so textures' sampler at binding 2 sits at 0 and its combined image sampler at binding 0 at 32, and the UI's combined image sampler at binding 3 comes before its storage buffers. Corrected by R8, which takes every layout from RADV ([GPU-Pipeline-Format.md](GPU-Pipeline-Format.md) §5.3); vector_add's three buffers are at 0, 16 and 32 (one `s_load_b256` for bindings 0–1, binding 2 at 0x20).
- **Vertex fetch.** Static vertex input is compiled into the vertex shader: one V# per binding (with its stride) in the table the driver writes at bind time, attribute offsets as immediates, `idxen` with the vertex index plus base vertex, or the instance index plus start instance.
- **GFX11 rings.** `s[0:1]` of an NGG vertex shader points at RADV's ring table; the attribute ring's descriptor is read at offset 0xa0 and the vertex shader writes its outputs there (swizzled stores), which the fragment shader reads with `lds_param_load`. The driver allocates that ring and fills the table.
- **Register state.** Each binary's `ac_shader_config` gives `RSRC1/2/3` (VGPR and SGPR blocks, user-SGPR count, LDS, scratch, float mode), and for fragment shaders `SPI_PS_INPUT_ENA`/`ADDR`; `radv_shader_info` gives the rest RADV derives in `radv_pipeline_graphics.c` and `radv_cmd_buffer.c` (NGG subgroup sizes, `SPI_SHADER_POS_FORMAT`, `SPI_PS_INPUT_CNTL_n`, `SPI_SHADER_COL_FORMAT`, `CB_SHADER_MASK`, the user-SGPR locations). Both are C structs serialised as they lie in memory: tied to the Mesa version.
- **Fragment outputs.** The colour export format is chosen from the attachment's format at compile time (`B8G8R8A8_UNORM` exports packed 16-bit floats), so the attachment format belongs to a binary's key, as do the vertex input and the specialisation data.
