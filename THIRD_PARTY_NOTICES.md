# Third-party notices

os.net builds on the components below. Each is used under its own license, reproduced here.

| Component | Version | License | How it is used |
|---|---|---|---|
| [dotnet/runtime](https://github.com/dotnet/runtime) | v11.0.0 | MIT | RyuJIT and its support code, and the standalone GC (`src/coreclr/gc`), are compiled into the kernel, and the write barriers and parts of the GC glue are ported from NativeAOT; ILCompiler's type system and parts of the NativeAOT runtime and class libraries are compiled into the kernel; the framework assemblies are in the boot image and on the data disk. |
| [Limine](https://github.com/limine-bootloader/limine) | 12.11.1 | BSD-2-Clause | The bootloader, installed into the ISO. |
| [musl](https://musl.libc.org/) | 1.2.5 | MIT | Its libm is compiled into the kernel for RyuJIT and the app CoreLib's math imports. |
| [Terminus Font](https://terminus-font.sourceforge.net/) | 4.49.1 | SIL OFL 1.1 | `third_party/fonts/terminus/ter-v16n.psf`, the console font; its license is [third_party/fonts/terminus/OFL.TXT](third_party/fonts/terminus/OFL.TXT). |
| [Liberation fonts](https://github.com/liberationfonts/liberation-fonts) | 2.1.5 | SIL OFL 1.1 | `third_party/fonts/liberation`: Liberation Sans Regular, Bold and Italic and Liberation Mono Regular, unmodified, the UI engine's default fonts; its license is [third_party/fonts/liberation/LICENSE](third_party/fonts/liberation/LICENSE). |
| [venus-protocol](https://gitlab.freedesktop.org/virgl/venus-protocol) | commit `4dadbf46` (2026-11-18) | MIT; its XML files Apache-2.0 OR MIT | `third_party/venus-protocol`: its XML parser and protocol analysis (`vkxml.py`, `vn_protocol.py`, unmodified) and its protocol XMLs drive `tools/gen-venus.py`, which writes the Venus encoder in `host/OsNet.Vulkan/Generated`. Its C generator, run at development time only, makes the reference streams the tests compare against. |
| [Vulkan registry](https://github.com/KhronosGroup/Vulkan-Docs) (`vk.xml`) | 1.4.357, as venus-protocol carries it | Apache-2.0 OR MIT (MIT chosen) | `third_party/venus-protocol/xmls/vk.xml`: the Vulkan types and enumerations in `host/OsNet.Vulkan/Generated` are generated from it. |
| [Vortice.Vulkan](https://github.com/amerkoleci/Vortice.Vulkan) | 3.4.0 (NuGet) | MIT | The .NET Vulkan binding the Vulkan samples use unmodified (`apps/VulkanCompute`, `apps/Mandelbrot`, `apps/Text3D`, `apps/Triangle`); the data disk carries it in `/disk/shared`. |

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
