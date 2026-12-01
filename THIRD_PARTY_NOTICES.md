# Third-Party Notices

This project is an unofficial fan project. It is not affiliated with or
endorsed by HoYoverse, miHoYo, or the Zenless Zone Zero project, nor by
Wallpaper Engine by Kristjan Skutta. See the README for the full disclaimer.

This file lists third-party software and model weights referenced by the
project and the licenses under which they are made available. It does not
change the terms of those licenses.

## Fonts

The UI's `FontFamily` settings name a preferred font stack that may include the
locally installed 印品鸿蒙体 / Inpin Hongmengti font, followed by Noto Sans SC and
Segoe UI fallbacks. No font files are bundled, embedded, or redistributed with
this project, and this project grants no license to those fonts; they are used
only if the user has installed them under their own terms. When the preferred
font is unavailable, Windows falls back to the next font in the list.

## Real-ESRGAN model weights

The scripts in this repository depend on Real-ESRGAN model weights, which are
**not distributed with this repository** and are not included in the source
tree, releases, or Git history. Users download the weights themselves from the
upstream Real-ESRGAN project.

- License: BSD-3-Clause
- Copyright (c) 2021 Xintao Wang

| Weight file | Upstream download URL | SHA-256 |
|---|---|---|
| `RealESRGAN_x4plus.pth` | https://github.com/xinntao/Real-ESRGAN/releases/download/v0.1.0/RealESRGAN_x4plus.pth | `4fa0d38905f75ac06eb49a7951b426670021be3018265fd191d2125df9d682f1` |
| `RealESRGAN_x4plus_anime_6B.pth` | https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.2.4/RealESRGAN_x4plus_anime_6B.pth | `f872d837d3c90ed2e05227bed711af5671a6fd1c9f7d7e91c911a61f155e99da` |

The download/checksum instructions are repeated in
[`scripts/models/README.md`](scripts/models/README.md).

### Real-ESRGAN BSD-3-Clause license

```
BSD 3-Clause License

Copyright (c) 2021, Xintao Wang
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

## Dependencies

The table below summarizes the licenses of the project's direct dependencies.
Each project's own license text is authoritative; follow the upstream link for
the exact terms.

| Dependency | License | Upstream |
|---|---|---|
| Tomlyn | BSD-2-Clause | https://github.com/xoofx/Tomlyn |
| Vortice.* (Direct3D11, DXGI, D3DCompiler, DirectComposition) | MIT | https://github.com/amerkoleci/Vortice.Windows |
| SharpGen.Runtime | MIT | https://github.com/SharpGenTools/SharpGenTools |
| xunit | Apache-2.0 | https://github.com/xunit/xunit |
| xunit.runner.visualstudio | Apache-2.0 | https://github.com/xunit/visualstudio.xunit |
| Microsoft.NET.Test.Sdk | MIT | https://github.com/microsoft/vstest |
| coverlet.collector | MIT | https://github.com/coverlet-coverage/coverlet |
| Pillow | HPND | https://github.com/python-pillow/Pillow |
| NumPy | BSD-3-Clause | https://github.com/numpy/numpy |
| moderngl (optional) | MIT | https://github.com/moderngl/moderngl |
| glfw (Python wrapper) | MIT; wraps GLFW (zlib/libpng) | https://github.com/FlorianRhiem/pyGLFW |
| torch | BSD-3-Clause | https://github.com/pytorch/pytorch |
| torchvision | BSD-3-Clause | https://github.com/pytorch/vision |
| realesrgan | BSD-3-Clause | https://github.com/xinntao/Real-ESRGAN |
| basicsr | Apache-2.0 | https://github.com/XPixelGroup/BasicSR |
