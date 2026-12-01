# Real-ESRGAN model weights

The upscaling pipeline expects Real-ESRGAN `.pth` weights in this folder:

- `RealESRGAN_x4plus.pth`
- `RealESRGAN_x4plus_anime_6B.pth`

These weights are **third-party** and are **not distributed with this
repository** (they are `.gitignore`d). Download them from the upstream
Real-ESRGAN release pages and verify the SHA-256 before use.

| File | Download URL | SHA-256 |
|---|---|---|
| `RealESRGAN_x4plus.pth` | https://github.com/xinntao/Real-ESRGAN/releases/download/v0.1.0/RealESRGAN_x4plus.pth | `4fa0d38905f75ac06eb49a7951b426670021be3018265fd191d2125df9d682f1` |
| `RealESRGAN_x4plus_anime_6B.pth` | https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.2.4/RealESRGAN_x4plus_anime_6B.pth | `f872d837d3c90ed2e05227bed711af5671a6fd1c9f7d7e91c911a61f155e99da` |

Verify a download (PowerShell):

```powershell
Get-FileHash .\RealESRGAN_x4plus.pth -Algorithm SHA256
Get-FileHash .\RealESRGAN_x4plus_anime_6B.pth -Algorithm SHA256
```

## Attribution

The Real-ESRGAN model weights are licensed under the BSD-3-Clause license,
Copyright (c) 2021 Xintao Wang. The full license text and the other
third-party notices are in [`../../THIRD_PARTY_NOTICES.md`](../../THIRD_PARTY_NOTICES.md).
