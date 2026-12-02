# Third-party notices

os.net builds on the components below. Each is used under its own license, reproduced here.

| Component | Version | License | How it is used |
|---|---|---|---|
| [dotnet/runtime](https://github.com/dotnet/runtime) | v11.0.0 | MIT | RyuJIT and its support code, and the standalone GC (`src/coreclr/gc`), are compiled into the kernel, and the write barriers and parts of the GC glue are ported from NativeAOT; ILCompiler's type system and parts of the NativeAOT runtime and class libraries are compiled into the kernel; the framework assemblies are in the boot image and on the data disk. |
| [Limine](https://github.com/limine-bootloader/limine) | 12.11.1 | BSD-2-Clause | The bootloader, installed into the ISO. |
| [musl](https://musl.libc.org/) | 1.2.5 | MIT | Its libm is compiled into the kernel for RyuJIT and the app CoreLib's math imports. |
| [Terminus Font](https://terminus-font.sourceforge.net/) | 4.49.1 | SIL OFL 1.1 | `common/third_party/fonts/terminus/ter-v16n.psf`, the console font; its license is [common/third_party/fonts/terminus/OFL.TXT](common/third_party/fonts/terminus/OFL.TXT). |
| Blazor Native (`../blazor-native`) | 0.1.0-dev (packages) | MIT | The UI engine, its Razor renderer and sample apps on the data disk (`/disk/apps`), from its packages; its own notices (its `THIRD_PARTY_NOTICES.md`) cover what it carries: the Liberation fonts (SIL OFL 1.1, `/disk/apps/fonts` with their `LICENSE`), the WHATWG named character references (CC BY 4.0), Unicode data (Unicode License v3) and Vortice.Vulkan (MIT). |
| [venus-protocol](https://gitlab.freedesktop.org/virgl/venus-protocol) | commit `4dadbf46` (2026-11-18) | MIT; its XML files Apache-2.0 OR MIT | `3-system/graphics/tools/venus-protocol`: its XML parser and protocol analysis (`vkxml.py`, `vn_protocol.py`, unmodified) and its protocol XMLs drive `3-system/graphics/tools/gen-venus/gen-venus.py`, which writes the Venus encoder in `3-system/graphics/OsNet.Vulkan/Generated`. Its C generator, run at development time only, makes the reference streams the tests compare against. |
| [Vulkan registry](https://github.com/KhronosGroup/Vulkan-Docs) (`vk.xml`) | 1.4.357, as venus-protocol carries it | Apache-2.0 OR MIT (MIT chosen) | `3-system/graphics/tools/venus-protocol/xmls/vk.xml`: the Vulkan types and enumerations in `3-system/graphics/OsNet.Vulkan/Generated` are generated from it. |
| [Linux](https://git.kernel.org/pub/scm/linux/kernel/git/torvalds/linux.git): AMD's amdgpu files | v7.3 (`c03c1a14507d`) | MIT (AMD's permission notice in each file used; none GPL) | The AMD driver's register offsets and fields, PM4 opcodes, SDMA packets and queue descriptors in `3-system/common/OsNet.Drivers.Amd/Generated` are generated from `drivers/gpu/drm/amd` headers and sources pinned in `3-system/graphics/tools/AmdGen/upstream.txt`, which are fetched at generation time and not in the tree; each generated file names its sources and their copyright lines. The discovery table's layout and hardware IDs (`OsNet.Drivers.Amd/Ip/Discovery`) follow `include/discovery.h` and `include/soc15_hw_ip.h`; the firmware files' container headers and the PSP's firmware types (`OsNet.Drivers.Amd/Firmware`) follow `amdgpu/amdgpu_ucode.h` and `amdgpu/psp_gfx_if.h`, and how each file's images are found follows `amdgpu_ucode.c`, `amdgpu_rlc.c`, `amdgpu_gfx.c`, `amdgpu_sdma.c`, `imu_v11_0.c` and `amdgpu_psp.c`. The driver's bring-up (`OsNet.Drivers.Amd/Ip`, `Registers/AmdMmio.cs`) follows `soc21.c`, `nbio_v7_7.c`, `gmc_v11_0.c`, `mmhub_v3_0_1.c`, `ih_v6_0.c`, `amdgpu_ih.c`, `amdgpu_gmc.c`, `amdgpu_gart.c`, `amdgpu_ttm.c` and `amdgpu_reg_access.c`, with the page-table entry bits of `amdgpu_vm.h`, the memory types of `include/soc21_enum.h`, the IH's client IDs of `include/soc15_ih_clientid.h` and the HDP remap's offsets of `include/uapi/linux/kfd_ioctl.h`; the display's line interrupt and its VSTARTUP interrupt (R11) follow the display code's `irq_service_dcn314.c`, `irq_service.c` and `dcn10_optc.c`, and where scanout buffers may live follows `amdgpu_display.c`, `amdgpu_dm.c` and `dcn31_hubbub.c`. The engines (GPU-Device-Plan R6: `OsNet.Drivers.Amd/Firmware/Psp*.cs`, `SmuV13_0_4.cs`, `Ip/Gfx`, `Ip/Memory/GfxhubV3_0.cs`, `Ip/Device/AmdEngines.cs`) follow `amdgpu_psp.c`, `psp_v13_0_4.c`, `pm/swsmu/smu_cmn.c`, `amdgpu_smu.c`, `smu_v13_0.c`, `smu_v13_0_4_ppt.c`, `gfx_v11_0.c`, `gfxhub_v3_0.c`, `sdma_v6_0.c`, `soc15.c`, `soc21.c`, `amdgpu_device.c` and `amdgpu_drv.c`, with the PSP's command buffer and ring frame of `psp_gfx_if.h`, `SmuMetrics_t`'s temperatures of `pm/swsmu/inc/pmfw_if/smu13_driver_if_v13_0_4.h` and the shader memory enums of `include/soc21_enum.h`; their constants and golden register tables are generated from `amdgpu_psp.h`, `psp_gfx_if.h`, `smu_v13_0_4_ppsmc.h`, `smu13_driver_if_v13_0_4.h`, `smu_v13_0.c`, `gc_11_0_0_default.h` and `gfx_v11_0.c`. The kernel queues (GPU-Device-Plan R7: `OsNet.Drivers.Amd/Ip/Gfx`'s rings, compute queue, fences and resets) follow `sdma_v6_0.c`, `gfx_v11_0.c`, `mes_v11_0.c` (its MMIO queue and pipe resets), `amdgpu_amdkfd_gfx_v11.c` (the HQD dequeue), `amdgpu_ring.c`, `amdgpu_fence.c`, `amdgpu_reg_access.c` (the PCIe port window) and `nbio_v7_7.c`, with the doorbell assignment of `amdgpu_doorbell.h` and `soc21.c`, the SDMA cache policies of `sdma_common.h` and the event type of `include/soc21_enum.h`; their interrupt sources and cache controls are generated from `include/ivsrcid/gfx/irqsrcs_gfx_11_0_0.h` and `nvd.h`. |
| [AMD machine-readable GPU ISA](https://gpuopen.com/machine-readable-isa/) | release of 2026-08-06 (`AMD_GPU_MR_ISA_XML_2026_08_06.zip`) | MIT (named in each XML's `Document` element) | `amdgpu_isa_rdna3.xml` (Copyright (c) 2026 Advanced Micro Devices, Inc., or its affiliates) gives the RDNA 3 instruction encodings, opcodes and operand values in `3-system/common/OsNet.Drivers.Amd/Generated/Rdna3.g.cs`, the hand assembler's encoders; fetched at generation time, pinned by SHA-256 in `3-system/graphics/tools/AmdGen/upstream.txt`, not in the tree. |
| [linux-firmware](https://gitlab.com/kernel-firmware/linux-firmware): AMD's GPU firmware | 20261124 (`c46910a4cbd8`) | LICENSE.amdgpu (below): redistribution in binary form only, unmodified; no reverse engineering, decompilation or disassembly | Not in this repository or anything published from it (OS-Plan.md D70). `dotnet build -t:DeviceIso` fetches the files `3-system/layer.targets` pins by SHA-256 and puts them in the device images' `/system/amdgpu-firmware.tar`, with `LICENSE.amdgpu` and WHENCE's entry for them beside them; the AMD driver reads only their container headers, as amdgpu does. |
| [Mesa](https://gitlab.freedesktop.org/mesa/mesa) | 26.2.6 (`8e87a503ebd9`) | MIT | `src/amd/packets/cp_pm4_table_data_gfx11.json` (Copyright 2026 Advanced Micro Devices, Inc.) gives the GFX11 PM4 packets' layouts in `3-system/common/OsNet.Drivers.Amd/Generated/Pm4.g.cs`; fetched at generation time, not in the tree. Its addrlib (`src/amd/addrlib`, Copyright (C) 2007-2026 Advanced Micro Devices, Inc.) is ported in part to `3-system/common/OsNet.Drivers.Amd/Ip/Gfx/Gfx11Surfaces.cs` (GFX11's 2D image layouts and addresses, from `gfx11addrlib.cpp`, `addrlib2.cpp` and `addrlib.cpp`), with its swizzle modes and GFX11 swizzle pattern tables generated from `inc/addrtypes.h` and `src/gfx11/gfx11SwizzlePattern.h` into `Generated/Gfx11Swizzle.g.cs` (fetched at generation time, not in the tree); the pinned build's `libaddrlib.a`, linked into a probe on the development machine, makes the port's reference table `3-system/graphics/tests/unit/AmdAddrlib.txt`. Its RADV Vulkan driver and amdgpu drm-shim, built on the development machine by `dotnet build -t:AmdPipelines` (with libdrm 2.4.133, MIT, through Mesa's wrap file) and never part of the image, compile the AMD backend's pipelines: their output, `3-system/common/OsNet.Drivers.Amd/Shaders/amd-gfx1103.pipelines` (shader code, register values and descriptor words RADV chose), is in every image's `/system`. What that build compiles is MIT but for a few files under other permissive licences (BSL-1.0, BSD, CC0-1.0 OR Apache-2.0); none is GPL. |
| [Vortice.Vulkan](https://github.com/amerkoleci/Vortice.Vulkan) | 3.4.0 (NuGet) | MIT | The .NET Vulkan binding the Vulkan samples use unmodified (`4-apps/graphics/compute/VulkanCompute`, `4-apps/graphics/compute/Mandelbrot`, `4-apps/graphics/compute/Text3D`, `4-apps/graphics/raster/Triangle`); the data disk carries it in `/disk/shared`. The AMD pipeline compiler (`3-system/graphics/tools/AmdShaders`, development machine only) drives RADV through it. |

dotnet/runtime's own third-party notices ([THIRD-PARTY-NOTICES.TXT](https://github.com/dotnet/runtime/blob/v11.0.0/THIRD-PARTY-NOTICES.TXT)) also apply to the parts of it that are compiled in.

## dotnet/runtime

```
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Limine

```
Copyright (C) 2019-2026 Mintsuki and contributors.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## musl

```
Copyright © 2005-2020 Rich Felker, et al.

Permission is hereby granted, free of charge, to any person obtaining
a copy of this software and associated documentation files (the
"Software"), to deal in the Software without restriction, including
without limitation the rights to use, copy, modify, merge, publish,
distribute, sublicense, and/or sell copies of the Software, and to
permit persons to whom the Software is furnished to do so, subject to
the following conditions:

The above copyright notice and this permission notice shall be
included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.
IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY
CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE
SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## venus-protocol

```
MIT License

Copyright 2020 Google LLC
Copyright 2022 Collabora Ltd.

Permission is hereby granted, free of charge, to any person obtaining a
copy of this software and associated documentation files (the "Software"),
to deal in the Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, sublicense,
and/or sell copies of the Software, and to permit persons to whom the
Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
DEALINGS IN THE SOFTWARE.
```

Its XML files (`VK_EXT_command_serialization.xml`, `VK_MESA_venus_protocol.xml`) are Copyright 2020 Google LLC, under Apache-2.0 OR MIT; os.net uses them under the MIT license above.

## Vulkan registry (vk.xml)

```
Copyright 2015-2026 The Khronos Group Inc.

SPDX-License-Identifier: Apache-2.0 OR MIT
```

os.net uses it under the MIT license:

```
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Vortice.Vulkan

```
MIT License

Copyright (c) Amer Koleci and Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Linux: AMD's amdgpu files

Each file os.net generates from carries this notice with its own copyright line (Advanced Micro Devices, Inc., years 2017 to 2024; the generated files list each); the text is that of `drivers/gpu/drm/amd/include/asic_reg/gc/gc_11_0_0_offset.h`:

```
Copyright 2021 Advanced Micro Devices, Inc.

Permission is hereby granted, free of charge, to any person obtaining a
copy of this software and associated documentation files (the "Software"),
to deal in the Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, sublicense,
and/or sell copies of the Software, and to permit persons to whom the
Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.  IN NO EVENT SHALL
THE COPYRIGHT HOLDER(S) OR AUTHOR(S) BE LIABLE FOR ANY CLAIM, DAMAGES OR
OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE,
ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR
OTHER DEALINGS IN THE SOFTWARE.
```

## AMD's machine-readable GPU ISA

`amdgpu_isa_rdna3.xml` states `Copyright (c) 2026 Advanced Micro Devices, Inc., or its affiliates.` and `<License>MIT</License>`; the MIT licence's text:

```
Copyright (c) 2026 Advanced Micro Devices, Inc., or its affiliates.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Mesa: the GFX11 PM4 packet table

`src/amd/packets/cp_pm4_table_data_gfx11.json` states `Copyright 2026 Advanced Micro Devices, Inc. SPDX-License-Identifier: MIT`:

```
MIT License

Copyright 2026 Advanced Micro Devices, Inc.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Mesa: addrlib

`src/amd/addrlib`'s files state `Copyright (C) 2007-2026 Advanced Micro Devices, Inc. All rights reserved.` (`gfx11SwizzlePattern.h`: 2007-2022) and `SPDX-License-Identifier: MIT`:

```
MIT License

Copyright (C) 2007-2026 Advanced Micro Devices, Inc. All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## linux-firmware: AMD's GPU firmware (`LICENSE.amdgpu`)

The device images reproduce this text as `LICENSE.amdgpu` in `/system/amdgpu-firmware.tar`, beside the files it covers:

```
Copyright (C) 2024  Advanced Micro Devices, Inc. All rights reserved.

REDISTRIBUTION: Permission is hereby granted, free of any license fees,
to any person obtaining a copy of this microcode (the "Software"), to
install, reproduce, copy and distribute copies, in binary form only, of
the Software and to permit persons to whom the Software is provided to
do the same, provided that the following conditions are met:

No reverse engineering, decompilation, or disassembly of this Software
is permitted.

Redistributions must reproduce the above copyright notice, this
permission notice, and the following disclaimers and notices in the
Software documentation and/or other materials provided with the
Software.

DISCLAIMER: THE USE OF THE SOFTWARE IS AT YOUR SOLE RISK.  THE SOFTWARE
IS PROVIDED "AS IS" AND WITHOUT WARRANTY OF ANY KIND AND COPYRIGHT
HOLDER AND ITS LICENSORS EXPRESSLY DISCLAIM ALL WARRANTIES, EXPRESS AND
IMPLIED, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NON-INFRINGEMENT.
COPYRIGHT HOLDER AND ITS LICENSORS DO NOT WARRANT THAT THE SOFTWARE WILL
MEET YOUR REQUIREMENTS, OR THAT THE OPERATION OF THE SOFTWARE WILL BE
UNINTERRUPTED OR ERROR-FREE.  THE ENTIRE RISK ASSOCIATED WITH THE USE OF
THE SOFTWARE IS ASSUMED BY YOU.  FURTHERMORE, COPYRIGHT HOLDER AND ITS
LICENSORS DO NOT WARRANT OR MAKE ANY REPRESENTATIONS REGARDING THE USE
OR THE RESULTS OF THE USE OF THE SOFTWARE IN TERMS OF ITS CORRECTNESS,
ACCURACY, RELIABILITY, CURRENTNESS, OR OTHERWISE.

DISCLAIMER: UNDER NO CIRCUMSTANCES INCLUDING NEGLIGENCE, SHALL COPYRIGHT
HOLDER AND ITS LICENSORS OR ITS DIRECTORS, OFFICERS, EMPLOYEES OR AGENTS
("AUTHORIZED REPRESENTATIVES") BE LIABLE FOR ANY INCIDENTAL, INDIRECT,
SPECIAL OR CONSEQUENTIAL DAMAGES (INCLUDING DAMAGES FOR LOSS OF BUSINESS
PROFITS, BUSINESS INTERRUPTION, LOSS OF BUSINESS INFORMATION, AND THE
LIKE) ARISING OUT OF THE USE, MISUSE OR INABILITY TO USE THE SOFTWARE,
BREACH OR DEFAULT, INCLUDING THOSE ARISING FROM INFRINGEMENT OR ALLEGED
INFRINGEMENT OF ANY PATENT, TRADEMARK, COPYRIGHT OR OTHER INTELLECTUAL
PROPERTY RIGHT EVEN IF COPYRIGHT HOLDER AND ITS AUTHORIZED
REPRESENTATIVES HAS BEEN ADVISED OF THE POSSIBILITY OF SUCH DAMAGES.  IN
NO EVENT SHALL COPYRIGHT HOLDER OR ITS AUTHORIZED REPRESENTATIVES TOTAL
LIABILITY FOR ALL DAMAGES, LOSSES, AND CAUSES OF ACTION (WHETHER IN
CONTRACT, TORT (INCLUDING NEGLIGENCE) OR OTHERWISE) EXCEED THE AMOUNT OF
US$10.

Notice:  The Software is subject to United States export laws and
regulations.  You agree to comply with all domestic and international
export laws and regulations that apply to the Software, including but
not limited to the Export Administration Regulations administered by the
U.S. Department of Commerce and International Traffic in Arm Regulations
administered by the U.S. Department of State.  These laws include
restrictions on destinations, end users and end use.
```
