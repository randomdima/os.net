/* The layout of RADV's serialized shader (radv_shader_serialize(): struct radv_shader_binary_legacy, then the
 * statistics, the code and the debug strings), as the compiler that built the pinned Mesa lays it out. amd-shaders
 * reads VK_KHR_pipeline_binary's blobs with it (GPU-Device-Plan.md R8). Compiled with the flags Mesa's build used for
 * radv_pipeline_cache.c (its compile_commands.json) and run once per conversion; it prints "NAME VALUE" lines, and
 * "NAME BYTE MASK" for a bit-field, which offsetof cannot name: the field is set in a zeroed struct and found.
 * A member renamed by a Mesa update fails the compile, which is the point. */
#include <stddef.h>
#include <stdio.h>
#include <string.h>

#include "radv_shader.h"
#include "radv_shader_args.h"

#define BINARY struct radv_shader_binary_legacy
#define VALUE(name, value) printf("%s %lld\n", name, (long long)(value))
#define OFFSET(name, member) VALUE(name, offsetof(BINARY, member))

static void
bitfield(const char *name, const unsigned char *bytes, size_t size)
{
   for (size_t i = 0; i < size; i++) {
      if (bytes[i]) {
         printf("%s %zu %u\n", name, i, (unsigned)bytes[i]);
         return;
      }
   }
   printf("%s none\n", name);
}

#define BITFIELD(name, member, value)                                                                                  \
   do {                                                                                                                \
      static BINARY probe;                                                                                             \
      memset(&probe, 0, sizeof(probe));                                                                                \
      probe.member = value;                                                                                            \
      bitfield(name, (const unsigned char *)&probe, sizeof(probe));                                                    \
   } while (0)

int
main(void)
{
   printf("mesa_version %s\n", PACKAGE_VERSION);
   VALUE("binary_size", sizeof(BINARY));
   VALUE("binary_type_legacy", RADV_BINARY_TYPE_LEGACY);

   OFFSET("type", base.type);
   OFFSET("total_size", base.total_size);
   OFFSET("code_size", code_size);
   OFFSET("exec_size", exec_size);
   OFFSET("ir_size", ir_size);
   OFFSET("disasm_size", disasm_size);
   OFFSET("stats_size", stats_size);
   OFFSET("debug_info_size", debug_info_size);

   OFFSET("config.num_sgprs", base.config.num_sgprs);
   OFFSET("config.num_vgprs", base.config.num_vgprs);
   OFFSET("config.num_shared_vgprs", base.config.num_shared_vgprs);
   OFFSET("config.spilled_sgprs", base.config.spilled_sgprs);
   OFFSET("config.spilled_vgprs", base.config.spilled_vgprs);
   OFFSET("config.lds_size", base.config.lds_size);
   OFFSET("config.scratch_bytes_per_wave", base.config.scratch_bytes_per_wave);

   OFFSET("info.wave_size", base.info.wave_size);
   OFFSET("info.inline_push_constant_mask", base.info.inline_push_constant_mask);
   BITFIELD("info.stage", base.info.stage, 0xff);
   BITFIELD("info.is_ngg", base.info.is_ngg, 1);
   BITFIELD("info.vs.has_prolog", base.info.vs.has_prolog, 1);
   BITFIELD("info.vs.needs_draw_id", base.info.vs.needs_draw_id, 1);
   BITFIELD("info.vs.needs_base_instance", base.info.vs.needs_base_instance, 1);
   BITFIELD("info.ps.has_epilog", base.info.ps.has_epilog, 1);

   OFFSET("user_sgprs.descriptor_sets", base.info.user_sgprs_locs.descriptor_sets);
   OFFSET("user_sgprs.shader_data", base.info.user_sgprs_locs.shader_data);
   VALUE("user_sgprs.max_sets", MAX_SETS);
   VALUE("user_sgprs.max_ud", AC_UD_MAX_UD);
   VALUE("user_sgprs.info_size", sizeof(struct radv_userdata_info));
   VALUE("user_sgprs.info.sgpr_idx", offsetof(struct radv_userdata_info, sgpr_idx));
   VALUE("user_sgprs.info.num_sgprs", offsetof(struct radv_userdata_info, num_sgprs));

   VALUE("stage.vertex", MESA_SHADER_VERTEX);
   VALUE("stage.fragment", MESA_SHADER_FRAGMENT);
   VALUE("stage.compute", MESA_SHADER_COMPUTE);

   /* The user-data slots amd-shaders gives a meaning (UserDataKind); any other slot RADV uses fails the conversion. */
   VALUE("ud.scratch_ring_offsets", AC_UD_SCRATCH_RING_OFFSETS);
   VALUE("ud.push_constants", AC_UD_PUSH_CONSTANTS);
   VALUE("ud.inline_push_constants", AC_UD_INLINE_PUSH_CONSTANTS);
   VALUE("ud.indirect_descriptors", AC_UD_INDIRECT_DESCRIPTORS);
   VALUE("ud.ngg_state", AC_UD_NGG_STATE);
   VALUE("ud.ngg_lds_layout", AC_UD_NGG_LDS_LAYOUT);
   VALUE("ud.next_stage_pc", AC_UD_NEXT_STAGE_PC);
   VALUE("ud.epilog_pc", AC_UD_EPILOG_PC);
   VALUE("ud.vs_vertex_buffers", AC_UD_VS_VERTEX_BUFFERS);
   VALUE("ud.vs_base_vertex_start_instance", AC_UD_VS_BASE_VERTEX_START_INSTANCE);
   VALUE("ud.ps_state", AC_UD_PS_STATE);
   VALUE("ud.cs_grid_size", AC_UD_CS_GRID_SIZE);
   return 0;
}
