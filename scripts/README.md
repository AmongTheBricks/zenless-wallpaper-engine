# Wallpaper upscaler (`scripts/`)

Batch-upscale the library PNGs with Real-ESRGAN x4 and Lanczos-resize to an
exact height (default 2160), preserving aspect, straight alpha and ICC.
`upscale_wallpapers.py` is a thin shim; `zzz_upscale` is importable on its own.

## Layout

| File | Responsibility |
|---|---|
| `upscale_wallpapers.py` | CLI shim (`sys.path` + `main`) |
| `zzz_upscale/config.py` | defaults, `Settings`, `UpscaleResult`, GPU parsing |
| `zzz_upscale/paths.py` | deterministic PNG discovery, exact geometry |
| `zzz_upscale/imaging.py` | normalisation, alpha, model passes, atomic output |
| `zzz_upscale/blend.py` | blur mask and integer-exact soft/sharp blend |
| `zzz_upscale/upscalers.py` | native, ncnn and fake upscalers, tile sizing |
| `zzz_upscale/backends.py` | backend discovery and `check_env` |
| `zzz_upscale/pipeline.py` | `process_image`, OOM retry, move/compare |
| `zzz_upscale/workers.py` | spawn worker pool and serial fallback |
| `zzz_upscale/reporting.py` | dry run, progress, summary |
| `zzz_upscale/cli.py` | argument parser and `main` |

## Install

Python 3.10+ with Pillow and numpy: `python -m pip install -r scripts/requirements.txt`.

RTX 5080 (Blackwell, sm_120) needs the cu128 PyTorch wheel:

```powershell
python -m pip install --upgrade torch torchvision --index-url https://download.pytorch.org/whl/cu128
python -m pip install realesrgan basicsr
```

Download `RealESRGAN_x4plus.pth` manually into `scripts/models/` (or pass
`--weights-dir`).  RTX 3060 (Ampere, sm_86) uses the same cu128 wheel (or an
existing cu121).  Check both cards with:

```powershell
python scripts/upscale_wallpapers.py --check-env
```

It prints torch/CUDA versions, devices, VRAM, compute capability and whether
`sm_<cap>` is in the arch list; exits 2 when torch/CUDA is missing.

## Backends

- `native` — PyTorch `realesrgan` + CUDA; needs torch, realesrgan, basicsr
  and the weights file (best quality).
- `ncnn` — `realesrgan-ncnn-vulkan.exe` on `PATH` or via `--realesrgan-exe`;
  no Python ML stack.
- `auto` (default) — native if available, else ncnn.
- `--fake-upscaler` — deterministic bicubic x4, no torch (tests only).

`--tile 0` auto-sizes per device: ≤12 GiB → 512, ≤20 GiB → 640, else 768.
Nothing is downloaded automatically.
## Commands

```powershell
# one GPU, serial
python scripts/upscale_wallpapers.py --gpu-id 0 --tile 0 --limit 5

# both GPUs, one spawn worker per device
python scripts/upscale_wallpapers.py --gpus 0,1 --workers 2
```

`--gpus auto` uses every CUDA device for native and `[0]` for ncnn/fake;
`--single-process` forces the serial loop.

## Alpha upscaling

`--alpha-upscale {smooth,model}` (default `smooth`) controls how the alpha band
is enlarged:

- `smooth` — the source alpha is resized directly to the target with Lanczos,
  so wide soft halo/glow gradients survive instead of being sharpened.
- `model` — legacy behaviour: the alpha band runs through Real-ESRGAN (three
  replicated gray channels) like the RGB passes.

Alpha stays straight (never premultiplied) in both modes.

`--halo-protect {on,off}` (default `on`) keeps Real-ESRGAN RGB for opaque
content and, inside semi-transparent halos (feathered at the opaque boundary),
transfers the guided model's luminance detail onto the source halo RGB via a
clamped luminance ratio.  This preserves the source hue/saturation while
removing flat-area grain and source-upscale staircasing.  It is independent of
`--alpha-upscale` (mainly useful with `smooth`); `off` restores the previous
behaviour.

`--halo-dither {on,off}` (default `on`) adds a deterministic ±1 LSB triangular
dither inside semi-transparent halos (alpha 8..247), breaking 8-bit contour
banding on large diffuse glows; set `off` for bit-identical pre-dither alpha.

`--halo-blur SIGMA` (default `1.2`, `0` disables) applies a masked Gaussian blur
only inside the semi-transparent halo, after the guided halo pass and before
dithering. It smooths residual alpha/RGB blocking while keeping opaque
(alpha 255) and fully transparent (alpha 0) pixels unchanged.

## Blur A/B comparison

```powershell
python scripts/upscale_wallpapers.py --blur-protect on --compare-dir .ab
```

In-place gets the selected mode; `.ab/<Faction>/<Character>/image-cN.png` gets
the opposite one, from the same model pass.  `--blur-debug DIR` dumps the mask;
a dry run reports alternates without writing.  Originals move to
`originalArt/<Faction>/<Character>/<file>` (override with `--originals-root`,
or keep them with `--no-move-originals`).

## Model A/B and denoise pre-pass

`model_ab_test.py` upscales the RGB of the six 1080p Cunning Hares sources with
the four 4x models in `MODEL_ORDER` (`realesrgan-x4plus`,
`realesrgan-x4plus-anime`, `4x-AnimeSharp`, `4x-UltraSharp`; SeedVR2 is listed
but skipped), Lanczos-resizes to `--target-height` and re-attaches the
Lanczos-resized source alpha. Contact sheets get one row per model plus a
`source` row:

```powershell
python scripts/model_ab_test.py --target-height 3456 --output model-testing-6k
```

`--source-root` (default `originalArt`) selects the input tree; it may be the
directory holding `<Character>/image-cN.png` or one nesting it under
`Cunning Hares`.  The same tree is copied to `<output>/source/`.

`denoise_sources.py` runs a `spandrel` 1x denoiser over the RGB channels only
(alpha copied bit-identically) and writes RGBA PNGs plus a `_denoise.json`
report with the weight hash, per-image seconds and mean absolute RGB change:

```powershell
python scripts/denoise_sources.py --strength 1.0
python scripts/model_ab_test.py --source-root model-testing-6k-denoised/source `
    --target-height 3456 --output model-testing-6k-denoised
```

`denoise_final_pass.py --tree <tree>` is the second, final denoiser pass. It
loads that tree's model from `model-testing-6k-denoised/_models`, runs a
`[RGB, AAA]` batch through it (alpha replicated to three channels, tiled
inference, fp16 on `cuda:0`) and writes RGBA to `<tree>/_denoise-final/` plus
32 px checkerboard previews to `<tree>/_denoise-final/_preview/`. The alpha is
the mean of the three denoised alpha channels; there is no feather or blur.

```powershell
python scripts/denoise_final_pass.py --tree model-testing-6k-denoised/Archiver-Soft
```

The older `model_testing_alpha_pass.py --root <tree>` blurs, clamps and feathers
the alpha into `<tree>/_alpha-pass/`; `_denoise-final/` supersedes that
feather+blur path.

## Library use

```python
from argparse import Namespace
from pathlib import Path
from zzz_upscale import Settings, resolve_backend, process_image
settings = Settings(root=Path("art"), originals_root=Path("orig"), target_height=2160)
backend = resolve_backend(Namespace(backend="auto", fake_upscaler=False, model="realesrgan-x4plus", tile=0, gpu_id=0, weights_dir=Path("scripts/models"), realesrgan_exe="realesrgan-ncnn-vulkan"))
print(process_image(Path("art/Faction/Character/image-c1.png"), backend, settings).status)
```
