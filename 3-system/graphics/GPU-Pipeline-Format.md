# AMD pipeline format: compiled pipelines for the AMD backend

os.net's own format for the AMD backend's compiled pipelines, the contract between their producer and the backend ([GPU-Device-Plan.md](GPU-Device-Plan.md) stage R8, OS-Plan D71). Today's producer is `amd-shaders` (`3-system/graphics/tools/AmdShaders`), which has RADV compile on the development machine at build time (route B); a managed compiler (route A) replaces it later and writes the same format. The image reads only this format, never Mesa's structures. The reader and writer are `OsNet.Drivers.Amd.Shaders` (`3-system/common/OsNet.Drivers.Amd/Shaders`), portable C# that runs in the image and on stock .NET.

**Version 1.0** (2026-12-02). What follows is enough to bind and run a pipeline with no knowledge of RADV: everything RADV knows that the backend needs is either in a pipeline's record or named here as the ABI the code assumes (§6).

## 1. Where it lives

- **One bundle per GPU target,** `/system/amd-<target>.pipelines` in every image (`PipelineBundle.SystemPath`): today `/system/amd-gfx1103.pipelines`, about 160 KB.
  - The pipelines are the image's, not an app's: apps hand SPIR-V to the portable Vulkan front end and never know which backend runs it (OS-Plan §3.14, D64), and the UI engine's shaders come from Blazor Native's package. So the bundle goes with the system, beside the AMD driver, as the keyboard layouts do.
  - In every image, not only the device's: it is data of ours (unlike the firmware, D70), small, and the in-image check `host.amd_pipelines` reads it under the kernel's JIT on QEMU.
- **Checked in** at `3-system/common/OsNet.Drivers.Amd/Shaders/amd-gfx1103.pipelines` with its stamp, since producing it takes Mesa, the network once and a minute (§7).

## 2. Primitives

Little-endian throughout. `u8`, `u16`, `u32`; `f32` as its IEEE bits; `bool` one byte, 0 or 1. An array, a byte run (`bytes`) or a UTF-8 `string` is a `u32` count, then its elements. A reader refuses any count that would run past the end, any read past the end, and a `bool` other than 0 or 1.

## 3. Pipeline keys

A pipeline is found by its **key**: the SHA-256 of the ASCII text `os.net AMD pipeline key 1` followed by the **canonical bytes** of its `PipelineDescription`. The backend builds the description from an app's create-info; the producer builds it from its pipeline list. Both must reach the same bytes, so the description holds only what the create-info says, in Vulkan's own numbering: every enum and flag is its value in the Vulkan specification (`VkFormat`, `VkDescriptorType`, `VkShaderStageFlagBits`, `VkBlendFactor`…).

The canonical bytes, in order:

| Field | Encoding |
|---|---|
| kind | `u8`: 1 compute, 2 graphics |
| stages | array, sorted by stage bit, each: stage `u32` (one `VkShaderStageFlagBits` bit), the SPIR-V's SHA-256 (32 raw bytes, over the words' little-endian bytes), its word count `u32`, the entry point `string`, the specialization constants (array sorted by ID: ID `u32`, value `bytes`) |
| set layouts | array in set order, each: create flags `u32`, bindings (array sorted by binding: binding, type, count, stage flags, all `u32`, then immutable samplers, an array of 16 `u32`-sized fields in `VkSamplerCreateInfo`'s order, with `f32` for the floats and 0/1 for the `VkBool32`s) |
| push-constant ranges | array sorted by offset, size, stages: stages, offset, size `u32` |
| graphics state | graphics pipelines only (`GraphicsStateDescription.Write`): vertex bindings (sorted by binding), vertex attributes (sorted by location), topology, primitive restart, rasterization, multisample (the sample mask's first word, all ones when none is given), the depth-stencil state (a `bool` for presence, then its fields), logic op, blend attachments in attachment order, four blend constants, dynamic states (sorted, without duplicates), viewport and scissor counts, colour formats, depth format, stencil format, view mask |

- **Only order is normalised,** and one thing Vulkan ignores: the depth-stencil state is absent when neither a depth nor a stencil format is given. Every other difference in the create-info is a different key, including a stage with no specialization against one whose constant is 0.
- **What a description cannot hold, the backend refuses** instead of looking up: `pNext` chains on samplers, descriptor-binding flags, tessellation, geometry, more stages. The format grows these with a new key version.
- **A missing key fails the app's `vkCreate*Pipelines` with a clear error** naming the key, never with another pipeline's code (GPU-Device-Plan §10, R3).

## 4. The bundle

| Part | Contents |
|---|---|
| header | magic `OSNAMDPL` (8 bytes), major `u16`, minor `u16`, the directory's offset `u32`, target `string` (LLVM's name: `gfx1103`), producer `string` (what compiled it), `Address32High` `u32` (§6) |
| queue states | array: queue `u8` (1 compute, 2 graphics), registers (§5.2) |
| register names | array: space `u8`, offset `u16`, name `string`: Mesa's names, for listings and messages only |
| pipeline records | one per pipeline (§5) |
| directory | array sorted by key: key (32 bytes), the record's offset `u32` |

**Versions.** A reader refuses another major version. A minor version only appends fields at the end of a record: each record starts with its length, and a reader of an older minor skips what it does not know, while a reader of the same minor requires the record to end where its length says. A reader also checks that every record's description hashes to its key.

**Queue states** are the registers RADV writes in its queue preamble before any command buffer: on the compute queue, and on the graphics queue (which holds the compute state too). A backend's queue initialisation writes them; those marked Runtime hold addresses of memory RADV allocated (the ring table, the attribute ring, the border-colour table) and are the backend's to fill (§6).

## 5. A pipeline record

In order: length `u32` (from the record's start), name `string` (APP/PIPELINE, for messages), kind `u8`, the description's canonical bytes (`bytes`), the work packet's opcode `u8` and initiator `u32`, shaders, registers, set layouts.

### 5.1 Shaders

Per shader: API stage `u32` (a `VkShaderStageFlagBits` bit), hardware stage `u8` (1 compute, 2 the primitive shader, which runs a vertex shader under NGG, 3 pixel), wave size `u8`, SGPRs `u16`, VGPRs `u16`, shared VGPRs `u16`, LDS bytes `u32`, scratch bytes per wave `u32`, executable bytes `u32`, entry offset `u32`, the SH offset of user SGPR 0 `u16`, user-data slots, code `bytes`.

- **Code** is uploaded as it is, to a 256-byte-aligned address; execution starts at the entry offset (0 today). The bytes past the executable part are constant data the code reads relative to its own address, and RADV's padding: upload them all. The address is free (the code is position-independent), and only its registers carry it (§5.2).
- **User-data slots**, each: first SGPR `u8`, count `u8`, kind `u8`, argument `u32`. User SGPR `n` is the SH register at the shader's user-data offset plus `n` (COMPUTE_USER_DATA_0, SPI_SHADER_USER_DATA_GS_0 or _PS_0), written before the work packet:

  | Kind | SGPRs | Value |
  |---|---|---|
  | 1 DescriptorSet | 1 | the low 32 bits of set *argument*'s address; the high half is `Address32High` |
  | 2 PushConstants | count | push-constant dwords *argument* to *argument* + count − 1 |
  | 3 PushConstantsAddress | 1 | the low 32 bits of a buffer with all the push constants (not used by the census) |
  | 4 RingTableAddress | 2 | the ring table's 64-bit address (§6) |
  | 5 VertexBufferTable | 1 | the low 32 bits of the vertex-buffer table (§6) |
  | 6, 7, 8 BaseVertex, DrawId, StartInstance | 1 | the draw's |
  | 9 GridSize | 3 | the dispatch's workgroup counts |
  | 10 Constant | 1 | *argument* itself: a state word RADV derives from what the pipeline fixes (NGG and pixel-shader state) |

  The slots cover every user SGPR the shader takes: RSRC2's USER_SGPR field equals the highest slot's end (checked by the unit tests for all 37 shaders).

### 5.2 Registers

Each: space `u8` (1 SH, 2 context, 3 UCONFIG), offset `u16` from that space's PM4 window (`Pm4.RegisterWindow`: what SET_SH_REG, SET_CONTEXT_REG and SET_UCONFIG_REG take), use `u8`, shader `u8`, value `u32`. They are every register RADV had written when it dispatched or drew with the pipeline, except the user SGPRs (§5.1), sorted by space and offset:

| Use | Write |
|---|---|
| 1 Static | the value |
| 2 CodeAddressLo | bits 8–39 of shader *shader*'s code address (SPI_SHADER_PGM_LO_*, COMPUTE_PGM_LO) |
| 3 CodeAddressHi | bits 40–47 of that address (the PGM_HI registers, which RADV sets once in its preamble because its shaders share one 4 GiB window) |
| 4 Runtime | the backend's own value from the run's state: attachments and render area, viewport and scissor (dynamic in every census pipeline), memory it allocated. The value is RADV's for the capture's state, for reference |

**The work packet** is the PM4 opcode RADV issued the work with (DISPATCH_DIRECT 0x15, DRAW_INDEX_AUTO 0x2D) and that packet's initiator (COMPUTE_DISPATCH_INITIATOR, VGT_DRAW_INITIATOR): wave32 or wave64, ordered mode and the like come from the pipeline, not the call.

### 5.3 Descriptor set layouts

Per set in set order: size `u32` in bytes, then per binding (sorted by binding): binding, type, count, offset, stride, image offset, sampler offset, all `u32` (`0xFFFFFFFF` for none), and the immutable samplers' descriptors, four `u32` per element.

- **The layout is RADV's, as its shaders read it:** bindings in two passes by alignment, not in binding order (`radv_CreateDescriptorSetLayout()`), buffers 16 bytes, images 32, samplers 16, a combined image sampler 64 with its image at 0 and its sampler at 48. The producer takes them from RADV itself (§7).
- **Immutable samplers** are given as the hardware descriptor RADV made for them. The backend writes them into a set at the sampler offset when it allocates the set, and leaves them when an app writes the binding's images, as RADV does (`radv_descriptor_set_create()`, `radv_update_descriptor_sets_impl()`), whether or not a shader also has them as constants.

## 6. The ABI the code assumes

RADV's, kept so that route A's compiler and route B's binaries are interchangeable (D71). The backend provides:

- **The 32-bit window.** A shader makes a 64-bit address from a 32-bit user SGPR with `Address32High` (0xFFFF8000, RADV's `address32_hi`) as the high half: descriptor sets, push-constant buffers and the vertex-buffer table live at `0xFFFF8000_00000000` plus a 32-bit offset. The AMD driver maps its pinned system-memory block there a second time, so an allocation's offset in the block is its 32-bit address (GPU-Device-Plan.md R9, `GpuMemory.Address32`).
- **Descriptors** in the layout of §5.3, in GFX11's hardware formats (a buffer's V#, an image's T#, a sampler's S#).
- **The vertex-buffer table:** one 16-byte buffer descriptor per vertex binding the shader reads, in binding order and compacted (RADV's `vb_desc_usage_mask`: a binding's descriptor is at the count of read bindings below it), with the binding's stride, `32_UINT` and structured bounds (`radv_write_vertex_descriptor()`). Static vertex input is compiled into the vertex shader.
- **The ring table.** A 64-bit pointer RADV's preamble writes to SPI_SHADER_PGM_LO/HI_GS and _HS (GFX11 hands merged shaders their s[0:1] from there) and to the pixel shader's user SGPRs 0–1 (RingTableAddress). The census's vertex shaders read GFX11's attribute ring descriptor from it at byte 0xa0 and store their outputs there; the attribute ring itself is SPI_ATTRIBUTE_RING_BASE/SIZE in the graphics queue state.
- **No scratch, prologs or epilogs:** the producer refuses a shader that spills, uses scratch, or needs a prolog or epilog, so none is in the format yet.

## 7. How it is produced

`dotnet build -t:AmdPipelines` (common/build/tests.targets; Engineering-Notes has the details):

1. **Mesa, pinned** (26.2.6, by SHA-256) is fetched and built into `build/deps` with only RADV and the amdgpu drm-shim, by GCC. RADV built by Clang allocates registers differently in four of the 37 shaders, while the GCC build gives the very bytes of the host's own Fedora RADV 26.2.6.
2. **The pipelines** come from `pipelines.txt` and the SPIR-V the image's assemblies carry (their `Shaders` classes), so a pipeline is compiled from the words its app passes.
3. **A worker under the drm-shim** (`LD_PRELOAD`, `AMDGPU_GPU_ID=phoenix`) creates each pipeline on RADV through Vulkan and takes:
   - **the shaders** through `VK_KHR_pipeline_binary`: RADV's serialized shader, read with member offsets the C compiler gives for the pinned Mesa (`radv-layout.c`, compiled with Mesa's own flags), and cross-checked against `VK_KHR_pipeline_executable_properties`' statistics (VGPRs, code size, LDS, scratch, subgroup size), which do not depend on that layout;
   - **the descriptor layouts** through `VK_EXT_descriptor_buffer` on a second device: binding offsets, sizes, and the descriptors of immutable samplers;
   - **the register state**: a command buffer that binds the pipeline and dispatches or draws once, submitted twice with different attachments, viewport, scissor and memory. `RADV_DEBUG=dumpibs,allbos` prints each submission's PM4 stream, and only its raw dwords are read; amd-shaders replays the SET_*_REG packets to the state at the work packet. A register that differs between the two captures must be one the backend computes (Runtime), or the conversion fails. Push constants are marked values, so their user SGPRs are recognised in the stream and checked against RADV's locations.
4. **The same inputs give the same bytes:** two runs, and the host's own RADV, gave identical bundles.
5. **The stamp** (`amd-pipelines.sha256`) covers the producer, the list and the bundle; `HostTest` fails on any change to them without regenerating, and also builds the apps and fails when their SPIR-V no longer gives the bundle's keys (`amd-shaders check`).
