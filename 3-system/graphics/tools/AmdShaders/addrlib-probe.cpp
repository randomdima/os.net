/* The pinned Mesa's addrlib, asked for GFX11 2D surface layouts and element addresses: the oracle of the AMD backend's
 * port (OsNet.Drivers.Amd/Ip/Gfx/Gfx11Surfaces.cs, GPU-Device-Plan.md R10). Compiled with the flags Mesa's build used
 * for addrinterface.cpp (its compile_commands.json), linked with its libaddrlib.a, and run by `amd-shaders addrlib`.
 *
 * Each line: "surface CONFIG MODE BPE WxHxLAYERS XOR = PITCH HEIGHT BLOCKW BLOCKH SLICE SIZE ALIGN : X,Y,L=ADDR ..."
 * (decimal but for CONFIG and the hex addresses), "= invalid" when Addr2ComputeSurfaceInfo refuses the surface and
 * ": invalid" when Addr2ComputeSurfaceAddrFromCoord refuses its coordinates. Then "prefer NAME BPE WxHxLAYERS FLAGS =
 * MODE": Addr2GetPreferredSurfaceSetting with the inputs ac_surface.c's gfx9_get_preferred_swizzle_mode() gives it
 * for an APU on GFX11 (Mesa's phoenix: no dedicated VRAM). */
#include <initializer_list>
#include <stdio.h>
#include <stdlib.h>

#include "addrinterface.h"
#include "addrlib.h"
#include "amdgpu_asic_addr.h"

static void *ADDR_API alloc_sys_mem(const ADDR_ALLOCSYSMEM_INPUT *in) { return malloc(in->sizeInBytes); }

static ADDR_E_RETURNCODE ADDR_API free_sys_mem(const ADDR_FREESYSMEM_INPUT *in)
{
   free(in->pVirtAddr);
   return ADDR_OK;
}

/* ac_addrlib_create() for Mesa's phoenix (amdgpu_devices.c: FAMILY_PHX, external revision 0x0a), with CONFIG in
 * GB_ADDR_CONFIG's place. */
static ADDR_HANDLE create(unsigned config)
{
   ADDR_CREATE_INPUT in = {};
   ADDR_CREATE_OUTPUT out = {};
   in.size = sizeof(in);
   out.size = sizeof(out);
   in.chipEngine = CIASICIDGFXENGINE_ARCTICISLAND;
   in.chipFamily = FAMILY_PHX;
   in.chipRevision = 0x0a;
   in.callbacks.allocSysMem = alloc_sys_mem;
   in.callbacks.freeSysMem = free_sys_mem;
   in.regValue.gbAddrConfig = config;
   if (AddrCreate(&in, &out) != ADDR_OK) {
      fprintf(stderr, "AddrCreate failed for GB_ADDR_CONFIG 0x%08x\n", config);
      exit(1);
   }
   return out.hLib;
}

/* A fixed linear congruential sequence (Numerical Recipes'), so the file is the same on every run. */
static unsigned seed = 1;
static unsigned next_random(unsigned bound)
{
   seed = seed * 1664525u + 1013904223u;
   return (seed >> 8) % bound;
}

static bool address(ADDR_HANDLE lib, const ADDR2_COMPUTE_SURFACE_INFO_INPUT *surface, unsigned xor_bits,
                    unsigned x, unsigned y, unsigned layer, unsigned long long *addr)
{
   ADDR2_COMPUTE_SURFACE_ADDRFROMCOORD_INPUT in = {};
   ADDR2_COMPUTE_SURFACE_ADDRFROMCOORD_OUTPUT out = {};
   in.size = sizeof(in);
   out.size = sizeof(out);
   in.x = x;
   in.y = y;
   in.slice = layer;
   in.swizzleMode = surface->swizzleMode;
   in.flags = surface->flags;
   in.resourceType = surface->resourceType;
   in.bpp = surface->bpp;
   in.unalignedWidth = surface->width;
   in.unalignedHeight = surface->height;
   in.numSlices = surface->numSlices;
   in.numMipLevels = 1;
   in.numSamples = 1;
   in.numFrags = 1;
   in.pipeBankXor = xor_bits;
   if (Addr2ComputeSurfaceAddrFromCoord(lib, &in, &out) != ADDR_OK)
      return false;
   *addr = out.addr;
   return true;
}

static void surface(ADDR_HANDLE lib, unsigned config, unsigned mode, unsigned bpe, unsigned width, unsigned height,
                    unsigned layers, unsigned xor_bits)
{
   ADDR2_COMPUTE_SURFACE_INFO_INPUT in = {};
   ADDR2_COMPUTE_SURFACE_INFO_OUTPUT out = {};
   in.size = sizeof(in);
   out.size = sizeof(out);
   in.swizzleMode = (AddrSwizzleMode)mode;
   in.resourceType = ADDR_RSRC_TEX_2D;
   in.format = ADDR_FMT_INVALID;
   in.bpp = bpe * 8;
   in.width = width;
   in.height = height;
   in.numSlices = layers;
   in.numMipLevels = 1;
   in.numSamples = 1;
   in.numFrags = 1;
   in.flags.texture = 1;
   printf("surface 0x%08x %u %u %ux%ux%u %u =", config, mode, bpe, width, height, layers, xor_bits);
   if (Addr2ComputeSurfaceInfo(lib, &in, &out) != ADDR_OK) {
      printf(" invalid\n");
      return;
   }
   printf(" %u %u %u %u %llu %llu %u :", out.pitch, out.height, out.blockWidth, out.blockHeight,
          (unsigned long long)out.sliceSize, (unsigned long long)out.surfSize, out.baseAlign);

   /* Corners of the first and last layer, the first block's far corner and its neighbours, the far corner of the
    * padding, then a fixed pseudo-random set. */
   unsigned points[64][3];
   int count = 0;
   for (unsigned layer : {0u, layers - 1}) {
      for (unsigned y : {0u, height - 1})
         for (unsigned x : {0u, width - 1})
            points[count][0] = x, points[count][1] = y, points[count++][2] = layer;
      if (layers == 1)
         break;
   }
   unsigned bw = out.blockWidth, bh = out.blockHeight;
   const unsigned near[][2] = {{bw - 1, bh - 1}, {bw, 0}, {0, bh}, {bw, bh}, {out.pitch - 1, out.height - 1}};
   for (const auto &p : near) {
      if (p[0] < out.pitch && p[1] < out.height)
         points[count][0] = p[0], points[count][1] = p[1], points[count++][2] = layers - 1;
   }
   for (int i = 0; i < 10; i++) {
      unsigned x = next_random(width), y = next_random(height), layer = next_random(layers);
      points[count][0] = x, points[count][1] = y, points[count++][2] = layer;
   }
   for (int i = 0; i < count; i++) {
      unsigned long long addr;
      if (!address(lib, &in, xor_bits, points[i][0], points[i][1], points[i][2], &addr)) {
         printf(" invalid");
         break;
      }
      printf(" %u,%u,%u=%llx", points[i][0], points[i][1], points[i][2], addr);
   }
   printf("\n");
}

enum flag { COLOR = 1, DEPTH = 2, TEXTURE = 4, DISPLAY = 8 };

static void prefer(ADDR_HANDLE lib, const char *name, unsigned bpe, AddrFormat format, unsigned width, unsigned height,
                   unsigned flags)
{
   ADDR2_GET_PREFERRED_SURF_SETTING_INPUT in = {};
   ADDR2_GET_PREFERRED_SURF_SETTING_OUTPUT out = {};
   in.size = sizeof(in);
   out.size = sizeof(out);
   in.flags.color = (flags & COLOR) != 0;
   in.flags.depth = (flags & DEPTH) != 0;
   in.flags.texture = (flags & TEXTURE) != 0;
   in.flags.display = (flags & DISPLAY) != 0;
   in.flags.opt4space = 1;
   in.resourceType = ADDR_RSRC_TEX_2D;
   in.format = format;
   in.resourceLoction = ADDR_RSRC_LOC_INVIS;
   in.forbiddenBlock.micro = 1;
   in.forbiddenBlock.gfx11.thin256KB = 1;
   in.forbiddenBlock.gfx11.thick256KB = 1;
   in.bpp = bpe * 8;
   in.width = width;
   in.height = height;
   in.numSlices = 1;
   in.numMipLevels = 1;
   in.numSamples = 1;
   in.numFrags = 1;
   printf("prefer %s %u %ux%ux1 %s", name, bpe, width, height, flags & COLOR ? "color" : "depth");
   if (flags & TEXTURE)
      printf(",texture");
   if (flags & DISPLAY)
      printf(",display");
   printf(" =");
   if (Addr2GetPreferredSurfaceSetting(lib, &in, &out) != ADDR_OK)
      printf(" invalid\n");
   else
      printf(" %u\n", (unsigned)out.swizzleMode);
}

int main(void)
{
   /* The modes GFX11 has for 2D images, then those it refuses there (no 4 KiB Z or R; S only for 3D), asked once. */
   const unsigned modes[] = {ADDR_SW_LINEAR, ADDR_SW_4KB_D_X, ADDR_SW_64KB_Z_X, ADDR_SW_64KB_D_X, ADDR_SW_64KB_R_X};
   const unsigned refused[] = {ADDR_SW_4KB_Z_X, ADDR_SW_4KB_S_X, ADDR_SW_4KB_R_X, ADDR_SW_64KB_S_X};
   const unsigned sizes[][3] = {
      {640, 400, 1}, {333, 77, 3}, {64, 64, 1}, {112, 112, 1}, {256, 256, 1}, {1, 1, 1}, {2048, 2048, 2},
   };
   /* Mesa's phoenix (amdgpu_devices.c's register dump: 4 pipes, 256 B interleave, 4 packers), then a 2-pipe and a
    * 1-pipe configuration with fewer sizes. */
   const struct { unsigned config; unsigned sizes; } configs[] = {{0x242, 7}, {0x001, 3}, {0x000, 2}};
   for (const auto &c : configs) {
      ADDR_HANDLE lib = create(c.config);
      for (unsigned s = 0; s < c.sizes; s++)
         for (unsigned mode : modes)
            for (unsigned bpe : {1u, 2u, 4u, 8u, 16u})
               surface(lib, c.config, mode, bpe, sizes[s][0], sizes[s][1], sizes[s][2], 0);
      for (unsigned mode : refused)
         surface(lib, c.config, mode, 4, 640, 400, 1, 0);
      /* The pipe-bank XOR: within and beyond the bits a block takes; a linear surface refuses any. */
      for (unsigned xor_bits : {0x5au, 0x1ffu})
         for (unsigned mode : modes)
            for (unsigned bpe : {1u, 4u, 8u})
               surface(lib, c.config, mode, bpe, 333, 77, 3, xor_bits);
      if (c.config == 0x242) {
         prefer(lib, "B8G8R8A8_UNORM", 4, ADDR_FMT_32, 640, 400, COLOR);
         prefer(lib, "B8G8R8A8_UNORM", 4, ADDR_FMT_32, 640, 400, COLOR | TEXTURE);
         prefer(lib, "B8G8R8A8_UNORM", 4, ADDR_FMT_32, 640, 400, COLOR | DISPLAY);
         prefer(lib, "B8G8R8A8_UNORM", 4, ADDR_FMT_32, 64, 64, COLOR);
         prefer(lib, "B8G8R8A8_UNORM", 4, ADDR_FMT_32, 64, 64, COLOR | TEXTURE);
         prefer(lib, "D32_SFLOAT", 4, ADDR_FMT_32, 640, 400, DEPTH);
         prefer(lib, "D32_SFLOAT", 4, ADDR_FMT_32, 640, 400, DEPTH | TEXTURE);
         prefer(lib, "R8G8B8A8_UNORM", 4, ADDR_FMT_32, 256, 256, COLOR | TEXTURE);
         prefer(lib, "R8G8B8A8_UNORM", 4, ADDR_FMT_32, 256, 256, TEXTURE);
         prefer(lib, "R8_UNORM", 1, ADDR_FMT_8, 2048, 2048, COLOR | TEXTURE);
      }
      AddrDestroy(lib);
   }
   return 0;
}
