# Upscaling pipeline (`sr6k`)

The current 6K upscaling pipeline, implemented as the self-contained `sr6k`
package. Enter it through `scripts/upscale_wallpapers.py` (a thin shim into
`sr6k.cli`); `python -m sr6k` is equivalent. Sources under `originalArt/` are
read-only.

Output root: `model-testing-6k-test1/` (never `model-testing-6k/`).

```powershell
# full run
python scripts/upscale_wallpapers.py --characters Anby,Nicole --layers c0,c3,c6 `
    --models realesrgan-x4plus --tta

# no-GPU selftest
$env:PYTHONPATH="$PWD\scripts"; python -m sr6k.selftest
```

## 7 stages -> modules

| # | Stage | Module | Key entry points |
|---|-------|--------|------------------|
| 1 | Decode sources (RGB + alpha, ICC, tRNS) | `io_png.py` | `read_source`, `read_png_size`, `copy_source` |
| 2 | Plan jobs (character -> layer -> model) | `stages.py` | `plan_jobs`, `estimate_resources` |
| 3 | One generative x4 pass per TTA orientation | `upscaler.py`, `tta.py` | `make_backend`, `tta_upscale` |
| 3b | Detail-protect blend (model -> soft fallback) | `detail.py` | `detail_map`, `protect_detail`, `lanczos_upsample_rgb` |
| 4 | Resolve native x4 -> target in linear light | `resample.py` | `resolve_rgb`, `resolve_to_target`, `area_resample_1d` |
| 5 | Reconstruct alpha (hybrid: coarse + guided band, model on hard edges) | `alpha.py`, `guided.py` | `reconstruct_alpha`, `alpha_via_model`, `alpha_hybrid`, `reassert_extremes`, `guided_filter` |
| 6 | Single 8-bit quantisation + dither + atomic PNG | `stages.py`, `io_png.py` | `quantize_dither`, `write_png_atomic` |
| 7 | Verify / manifest / sheets | `verify.py`, `manifest.py`, `sheets.py` | `silhouette_metrics`, `write_manifest_atomic`, `make_contact_sheet` |

Supporting modules: `errors.py`, `types.py`, `envprobe.py`, `cli.py`, `selftest.py`.

Hard invariants:

* Alpha is never linearised and never enters the colour (RGB) forward pass.
  A single dedicated alpha forward feeds the hybrid hard-silhouette blend only.
* RGB is linearised only for the area resolve (stage 4).
* Exactly one 8-bit quantisation, at the end of stage 6, inside `quantize_dither`.
* `--no-tta` performs exactly 1 RGB forward plus 1 alpha forward; TTA performs
  exactly 8 RGB forwards plus 1 alpha forward (the RGB count is asserted per job).

## Detail protection (anime artwork)

Anime backgrounds contain intentional blur (depth of field, glow, soft
shading). GAN SR hallucinates texture and grain in those flat regions, so stage
3b blends the model output toward a non-generative fallback:

* detail map = local variance of source luma over a 7x7 window
  (`guided.box_mean`), normalised by its 95th percentile;
* smoothstep ramp 0.15 -> 0.35 produces the "keep model" weight;
  below the ramp the blend favours a Pillow mode-F LANCZOS 4x upsample of the
  source RGB;
* the weight is computed at source resolution and bilinearly upsampled to the
  4x grid, all in float32;
* blend weight = 1 - smoothstep(detail); `detail_mask_fraction` is the fraction
  of pixels where the soft fallback weight exceeds 0.5, and `blur_ratio` is the
  fraction of source pixels below the low threshold.

This stage adds no sharpening and does not change the stage order. Disable it
with `--detail-protect off` for A/B comparison. The manifest records
`pipeline.detail_protect`, plus per-layer `detail_protect`,
`detail_mask_fraction`, `blur_ratio`, and `detail_extra`.

Alpha is not crisped in intentionally soft areas: `alpha_eps` defaults to
`4e-3` (with `alpha_radius=6`) so the guided filter self-limits in flat regions
(`var / (var + eps)`), and the band mask plus interior=1 / exterior=0 re-assert
are unchanged.

## Alpha upscaling is always hybrid

There is exactly one alpha path — there is no alpha-mode switch, flag or
variant. Every job runs three stages in a fixed order:

1. **Smooth base** — `reconstruct_alpha`: a coarse HAMMING resize of the source
   alpha, a dilated band around the interpolated `0 < alpha < 1` ramp, a
   guided-filter refine inside that band using the Rec.709 luma of the final
   resolved RGB as the guide, and a saturation of the deep interior/exterior
   outside the band. This preserves wide, intentional softness (glows, depth of
   field) and never linearises alpha.
2. **Model alpha on hard silhouettes** — `alpha_via_model` replicates the
   source alpha to three channels (AAA), runs it through the same x4 backend
   for exactly one forward pass, and resolves the coverage plane with the
   exact-area resampler (no sRGB transfer, no linearisation).
3. **Feathered blend** — `alpha_hybrid` builds a source-native hard-edge mask
   (alpha gradient >= 0.5 and a local min/max span >= 0.9 over 5x5 source
   pixels), nearest-upsamples and dilates it by `ceil(ratio)+1` px, feathers
   the boundary over `ceil(ratio)+2` px with a smoothstep, and blends model
   alpha over smooth alpha with that weight. Soft source gradients fail the
   hard test and stay on the smooth base, so the two paths meet without a seam.

Measured rationale on the Anby test layers (10–90 % rise of the alpha
silhouette):

| region | smooth | model only | hybrid |
|--------|--------|------------|--------|
| hard edge | 7 px | 3 px | **3 px** |
| soft ramp | 20 px | 4 px | **20 px** |
| glow | 21 px | 5 px | **21 px** |

Hybrid keeps the crisp 3 px hard edge the model produces while matching the
smooth path on soft ramps (20 px) and glows (21 px). The model alone collapses
those soft structures to 4–5 px, i.e. it turns a deliberate glow into a cutout.

Each layer's `alpha_meta` records the three stages under `smooth`, `model` and
`hybrid` (plus the flat hybrid statistics such as `exterior_max`,
`interior_min` and `band_pixels`); `pipeline.alpha` records
`upscale: "hybrid"` and the actual hybrid constants
(`hard_gradient_threshold`, `feather_px`, `dilate_px`).

## Model selection

With no `--models` value the run uses a single discovered model,
`realesrgan-x4plus`. Any discovered x4 weight whose name contains `anime` (for
example `realesrgan-x4plus-anime` / `RealESRGAN_x4plus_anime_6B.pth`) is
appended to the requested list. When only one x4 weight is present the CLI warns
that it is running a single model and names it. Per-layer metrics are the
comparison surface across runs; pass `--label` to keep variants in the same
`<Character>/<cX>/` folder.

## CLI surface

`python scripts/upscale_wallpapers.py [flags]`

| Flag | Default | Meaning |
|------|---------|---------|
| `--characters` | `Anby,Nicole` | comma separated |
| `--layers` | `c0,c3,c6` | comma separated |
| `--models` | empty -> `realesrgan-x4plus` | names or `.pth`/`.param` paths |
| `--target-height` | `3456` | output height |
| `--output` | `model-testing-6k-test1` | output root |
| `--label` | none -> model name | output filename stem; separates runs in `<Character>/<cX>/` |
| `--source-root` | `originalArt` | read-only sources |
| `--family` | `Cunning Hares` | source sub-folder (contains a space) |
| `--tile` | `512` | RealESRGANer tile (>=64) |
| `--tile-pad` | `32` | tile pad (>=32) |
| `--tta/--no-tta` | TTA on | 8 vs 1 forward passes |
| `--detail-protect` | `on` | blend toward LANCZOS in intentionally soft areas (`on`/`off`) |
| `--limit` | none | cap the job count |
| `--force` | off | ignore valid existing outputs |
| `--dry-run` | off | print plan only; no dirs, no lock, no torch |
| `--sheets` | off | also write a 480px downscaled index contact sheet (evidence: use 1:1 crops or `_pack`) |
| `--sheet-height` | `480` | index contact sheet height in px |
| `--crops/--no-crops` | crops on | write 1:1 native-pixel evidence crops to `_compare/crops/` |
| `--crop-size` | `1024` | crop window size in px |
| `--sheets-only` | off | regenerate crops (and index sheets with `--sheets`) from existing outputs; no rendering |
| `--probe` | off | environment report |
| `--verify-only` | off | recompute size + sha256 from the manifest |
| `--metrics` | `none` | `reference` adds Pillow-LANCZOS proxy metrics |
| `--coarse-filter` | `HAMMING` | `HAMMING` or `LANCZOS` (mode F) |
| `--alpha-radius` | `6` | guided filter radius |
| `--alpha-eps` | `4e-3` | guided filter eps (conservative for soft art) |
| `--band-px` | `3` | dilation around the 0<alpha<1 ramp |
| `--seed` | `0` | deterministic triangular dither seed |
| `--ncnn-exe` | auto | `realesrgan-ncnn-vulkan` path |
| `--device` | auto | e.g. `cuda:0`, `cpu` |
| `--keep-tmp` | off | keep `<output>/_tmp` |
| `--keep-going` | off | continue after job errors |
| `--debug` | off | traceback for unexpected errors |

## Output layout

```
model-testing-6k-test1/
  <Character>/<cX>/<label>.png      # label = --label, else the model name
  source/<Char>/image-cN.png
  _compare/<Char>_image-<cN>.png    # opt-in index sheet (--sheets)
  _compare/crops/                   # 1:1 native-pixel evidence crops (default on)
  manifest.json
  run.log
  .sr6k.lock                        (removed on exit)
```

## Exit codes

| Code | Meaning |
|------|---------|
| 0 | success; verification problems (if any) are printed |
| 2 | config / usage error (bad flag, impossible geometry, fresh lock) |
| 3 | environment unavailable (no torch/realesrgan and no ncnn exe, missing weights) |
| 1 | job error (I/O, degenerate image, backend size mismatch) |

`Sr6kError` subtypes print `message` + `hints` only; tracebacks require `--debug`.

## Backend selection and ncnn fallback cost

1. If `torch`, `realesrgan` and `basicsr` import: `RealESRGANer`, `half=False`,
   `torch.float32`, tile + `tile_pad>=32`, crop-before-stitch inside
   `RealESRGANer.tile_process`.
2. Otherwise, if `realesrgan-ncnn-vulkan` is found (`--ncnn-exe`, `PATH`, or
   `scripts/`): external process with a temp PNG round trip.
   The model I/O is 8-bit (`quantized_io=True`), so the ncnn path is *not*
   bit-identical to the torch path and adds PNG encode/decode time plus process
   startup per orientation (8 processes per job with TTA). Expect materially
   slower wall time and slightly different textures.
3. Otherwise: exit 3 with both remediation paths.

## Resume rule

For each planned job, the manifest entry keyed on
`(character, layer, model)` is compared with the file on disk: size from the PNG
header and the full SHA-256 must match. A valid pair is skipped (unless
`--force`). The manifest is rewritten atomically after every job, so an
interrupted run resumes at the next incomplete job. A `.sr6k.lock` file with
`O_CREAT|O_EXCL` prevents two concurrent runs; locks older than 24 h are
reported and taken over. `--dry-run` never creates the lock or any directory.

## Metric definitions

* `bbox_growth_px_per_side` — max positive difference between the output
  non-transparent bounding box and the nearest-upsampled source bounding box,
  in output pixels.
* `exterior_max_u8` — maximum alpha (0..255) where the nearest source alpha is
  exactly 0. Must be 0.
* `ramp_width_median_px`, `ramp_width_p90_px`, `ramp_samples` — width in pixels
  of every 64 -> 192 crossing, scanning rows and columns; median/p90 over all
  crossings. Empty crossing sets yield 0 and sample count 0 (never an error).
* `reference` (optional) — `mae`, `max_abs`, `psnr_db` against a Pillow
  LANCZOS resize of the source. Proxy only; not a quality target.
* `alpha_meta.band_pixels` — count of output pixels selected for guided
  refinement/dither; the verification flags band coverage above 20 %.
* `detail_mask_fraction` — fraction of 4x-grid pixels where the detail-protect
  weight favours the soft LANCZOS fallback (>0.5).
* `blur_ratio` — fraction of source pixels whose normalised luma variance is
  below the low threshold (`0.15`), i.e. intentionally flat/blurred area.
* `detail_extra.mask_mean` — mean soft-fallback weight over the 4x grid.

Note: `blur_ratio` and `detail_mask_fraction` are comparable across models for
the same source layer because the detail map comes from the source, not the
model output.

## Wall-time formula

Single job estimate (also `stages.estimate_resources`):

```
seconds ≈ (16.0 * source_megapixels + 0.5) * evals
        + 0.20 * output_megapixels
        + 0.4
evals = 8 with TTA, 1 with --no-tta
```

Detail protection adds one Pillow mode-F LANCZOS upsample of the source RGB to
the 4x grid plus a bilinear mask upsample (a few seconds per 6K job).

The coefficient is a GPU fp32 heuristic. For the RTX 5080 test box the measured
torch path is roughly 45 s per orientation at tile 512 on a 2.7 MP source, so a
TTA job is ~6 minutes and the 6-job test set is ~35–40 minutes. Alpha
reconstruction (coarse resize + band dilation + guided refine + verification
scan) adds a few seconds per job at 6K.
