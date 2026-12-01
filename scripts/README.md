# Wallpaper upscaling (`scripts/`)

`upscale_wallpapers.py` is the single entry point (`python -m sr6k` is
equivalent). It upscales the library PNGs to a target height (default 3456)
while preserving aspect ratio, straight alpha and ICC.

## Pipeline

1. **One generative x4 pass** per layer with Real-ESRGAN x4 (TTA optional:
   8 forwards, else 1). A detail-protect blend pushes intentionally soft source
   regions (depth of field, glow, flat shading) toward an interpolation fallback
   so the GAN does not hallucinate grain; disable with `--detail-protect off`.
2. **Linear-light exact-area resolve** from the native x4 grid to
   `--target-height` (linearise -> area resample -> delinearise).
3. **Guided alpha reconstruction**, always hybrid (see below).
4. **Single final 8-bit quantisation + dither + atomic PNG write.** There is no
   earlier 8-bit step anywhere in the pipeline.

## Alpha is always hybrid

There is no alpha-mode flag of any kind. Every job builds
alpha from a smooth guided-filter base and overwrites only the hard silhouette
band, which gets the dedicated alpha model forward:

* smooth base — coarse resize + guided filter inside a dilated band around the
  `0 < alpha < 1` ramp, using the resolved RGB luma as guide. Alpha is never
  linearised and never enters the RGB pass.
* hard edge — source alpha replicated to AAA, one x4 model forward, resolved
  with the same exact-area resampler, blended in over a feathered mask.

Measured on the six 6K renders in `model-testing-6k-test2` (10–90 % alpha rise):

| region | interpolation only | model only | hybrid |
|---|---|---|---|
| hard silhouette | 7 px | 3 px | **3 px** |
| soft ramp | 20 px | 4 px | **20 px** |
| glow | 21 px | 5 px | **21 px** |

So the hybrid keeps the model's crisp hard edges while preserving soft ramps
and glows; the model alone collapses them to 4–5 px and turns a deliberate glow
into a cutout.

## Install

```powershell
python -m pip install -r scripts/requirements.txt
```

`torch`, `realesrgan` and `basicsr` are required for the native (recommended)
backend; install a CUDA build of torch for your card. Model weights are not
downloaded automatically: put `RealESRGAN_x4plus.pth` in `scripts/models/`.
If no torch stack is available, the `realesrgan-ncnn-vulkan` release binary can
be used instead, placed on `PATH` or passed via `--ncnn-exe`.

## Usage

```powershell
# environment report (torch, CUDA, weights, ncnn); exit 3 if no backend
python scripts/upscale_wallpapers.py --probe

# plan only: no dirs, no lock, no model
python scripts/upscale_wallpapers.py --dry-run --characters Anby,Nicole --layers c0,c3,c6

# render
python scripts/upscale_wallpapers.py --characters Anby,Nicole --layers c0,c3,c6 --target-height 3456

# labelled run: the label becomes the output filename stem
python scripts/upscale_wallpapers.py --characters Anby --layers c0 `
    --models realesrgan-x4plus-anime --label anime
```

Defaults: `--characters Anby,Nicole`, `--layers c0,c3,c6`,
`--target-height 3456`, `--output model-testing-6k-test1`, `--source-root
originalArt`, `--family "Cunning Hares"`, `--tile 512`, TTA on.

## Output layout

```
<output>/
  <Character>/<cX>/<label>.png     # label = --label, else the model name
  _compare/<Char>_image-<cX>.png   # opt-in index sheet (--sheets)
  _compare/crops/                  # 1:1 native-pixel crops (default on)
  manifest.json
  run.log
  .sr6k.lock                       # removed on exit
```

`manifest.json` is rewritten atomically after every job and keys each entry on
`(character, layer, label)` with size + SHA-256. A rerun skips entries whose
file already matches, so an interrupted run resumes; `--force` re-renders.

## Modes and evidence

* `--verify-only` recomputes size and SHA-256 of every manifest entry and
  reports mismatches; it never renders.
* `--sheets-only` regenerates crops (and index sheets with `--sheets`) from
  existing outputs.
* 1:1 crops are written by default (`--no-crops` disables) to
  `_compare/crops/`; they are pure array slices at native resolution and are the
  evidence for judging detail.
* `--sheets` is opt-in and produces a 480 px BOX-downscaled index sheet only;
  never judge sharpness from it.

Exit codes: `0` success, `2` config/usage error, `3` no usable backend or
weights, `1` job error.

## Other tools in this folder

| Path | Purpose |
|---|---|
| `parse_asset_dump.py`, `asset_parse/` | import and organise an asset dump |
| `trim_transparent_rows.py` | trim fully transparent rows/regions |
| `align_layers.py` | compute layer alignment data |
| `models/` | Real-ESRGAN weights are not committed; see [`models/README.md`](models/README.md) for download URLs and SHA-256 checksums |
| `asset_dump_mapping.toml` | asset-dump path/name mapping |
| `layer_viewer.py` | interactive three-layer viewer, top-left aligned and downscaled to a common height; 1/2/3 toggle c0/c3/c6, left/right click steps through characters |

## Removed

The old legacy upscale package, the alpha feather/blur/edge-clean scripts, the
denoise scripts, the model A/B harness and the upscale-preview tools were
deleted once this hybrid pipeline replaced them.
