# sr6k test 1 — 6K upscaling pipeline

Self-contained replacement pipeline for the first Anby / Nicole test run.
Nothing in `scripts/zzz_upscale/` or `originalArt/` is imported or modified.

Output root: `model-testing-6k-test1/` (never `model-testing-6k/`).

```powershell
# full run
python scripts/sr6k_test.py --characters Anby,Nicole --layers c0,c3,c6 `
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
| 5 | Reconstruct alpha (coarse + guided band) | `alpha.py`, `guided.py` | `reconstruct_alpha`, `reassert_extremes`, `guided_filter` |
| 6 | Single 8-bit quantisation + dither + atomic PNG | `stages.py`, `io_png.py` | `quantize_dither`, `write_png_atomic` |
| 7 | Verify / manifest / sheets | `verify.py`, `manifest.py`, `sheets.py` | `silhouette_metrics`, `write_manifest_atomic`, `make_contact_sheet` |

Supporting modules: `errors.py`, `types.py`, `envprobe.py`, `cli.py`, `selftest.py`.

Hard invariants:

* Alpha never enters a model and is never linearised.
* RGB is linearised only for the area resolve (stage 4).
* Exactly one 8-bit quantisation, at the end of stage 6, inside `quantize_dither`.
* `--no-tta` performs exactly 1 forward; TTA performs exactly 8 (asserted per job).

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

## Model selection

With no `--models` value the run uses `realesrgan-x4plus` and automatically
adds any discovered x4 weight whose name contains `anime` (for example
`realesrgan-x4plus-anime` / `RealESRGAN_x4plus_anime_6B.pth`) so test 1 compares
both models. If only one weight exists, the single model runs and the CLI prints
a note; the per-layer metrics are the comparison surface for later runs.

## CLI surface

`python scripts/sr6k_test.py [flags]`

| Flag | Default | Meaning |
|------|---------|---------|
| `--characters` | `Anby,Nicole` | comma separated |
| `--layers` | `c0,c3,c6` | comma separated |
| `--models` | empty -> `realesrgan-x4plus` | names or `.pth`/`.param` paths |
| `--target-height` | `3456` | output height |
| `--output` | `model-testing-6k-test1` | output root |
| `--source-root` | `originalArt` | read-only sources |
| `--family` | `Cunning Hares` | source sub-folder (contains a space) |
| `--tile` | `512` | RealESRGANer tile (>=64) |
| `--tile-pad` | `32` | tile pad (>=32) |
| `--tta/--no-tta` | TTA on | 8 vs 1 forward passes |
| `--detail-protect` | `on` | blend toward LANCZOS in intentionally soft areas (`on`/`off`) |
| `--limit` | none | cap the job count |
| `--force` | off | ignore valid existing outputs |
| `--dry-run` | off | print plan only; no dirs, no lock, no torch |
| `--no-sheets` | off | skip `_compare/` sheets |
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
  <Char>/<cN>/<model>.png
  source/<Char>/image-cN.png
  _compare/<Char>_image-<cN>.png
  _preview/...                  (reserved)
  manifest.json
  run.log
  .sr6k.lock                    (removed on exit)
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
