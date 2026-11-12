"""Pipeline stages: planning, per-job execution, final quantisation.

The generative model runs exactly once per TTA orientation.  Alpha never goes
through the model.  There is exactly ONE 8-bit quantisation, at the very end, in
:func:`quantize_dither`.
"""

from __future__ import annotations

import os
import time
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from .alpha import opaque_alpha, reconstruct_alpha
from .detail import DETAIL_SETTINGS, protect_detail
from .errors import Sr6kConfigError, Sr6kJobError
from .io_png import read_png_size, read_source, sha256_file, write_png_atomic
from .resample import luma_srgb, resolve_rgb, target_size
from .tta import TTA_ORIENTATIONS, tta_upscale
from .types import JobPlan, ModelSpec
from .verify import silhouette_metrics

PROTECTED_DIRS = ("originalArt", "scripts/zzz_upscale", "model-testing-6k")


@dataclass(frozen=True)
class PipelineConfig:
    target_height: int = 3456
    tile: int = 512
    tile_pad: int = 32
    tta: bool = True
    coarse_filter: str = "HAMMING"
    alpha_radius: int = 6
    alpha_eps: float = 4e-3
    band_px: int = 3
    dither: bool = True
    seed: int = 0
    compress_level: int = 1
    polish: bool = False
    detail_protect: bool = True

    def to_manifest_pipeline(self) -> dict:
        return {
            "id": "sr6k-test1",
            "target_height": int(self.target_height),
            "width_rule": "(src_w * target_h * 2 + src_h) // (2 * src_h)",
            "rgb_upscale": "one generative x4 pass per TTA orientation",
            "detail_protect": {
                **DETAIL_SETTINGS,
                "enabled": bool(self.detail_protect),
            },
            "final_resize": "exact area (box) overlap in linear light",
            "alpha": {
                "method": (
                    "coarse Pillow F resize + guided-filter band refine; "
                    "never through the model, never linearised"
                ),
                "guide": "rec709-luma-srgb-final",
                "guide_fallback": "self-guided only when luma is unavailable",
                "coarse_filter": str(self.coarse_filter),
                "radius": int(self.alpha_radius),
                "eps": float(self.alpha_eps),
                "band_px": int(self.band_px),
            },
            "tta": bool(self.tta),
            "tta_orientations": list(TTA_ORIENTATIONS) if self.tta else ["id"],
            "tile": int(self.tile),
            "tile_pad": int(self.tile_pad),
            "coarse_filter": str(self.coarse_filter),
            "alpha_radius": int(self.alpha_radius),
            "alpha_eps": float(self.alpha_eps),
            "band_px": int(self.band_px),
            "dither": bool(self.dither),
            "seed": int(self.seed),
            "quantisation": "single 8-bit triangular dither (band pixels only)",
            "png": {
                "compress_level": int(self.compress_level),
                "icc": "preserved when present",
            },
            "no_crop": True,
            "no_alignment": True,
            "no_feather": True,
        }


def _rel_posix(path: str | os.PathLike[str]) -> str:
    p = Path(path)
    try:
        return os.path.relpath(str(p)).replace(os.sep, "/")
    except Exception:  # pragma: no cover - different drives
        return str(p).replace(os.sep, "/")


def _assert_safe_output(out_path: str | os.PathLike[str]) -> None:
    resolved = Path(out_path).resolve()
    root = Path.cwd().resolve()
    for rel in PROTECTED_DIRS:
        forbidden = (root / rel).resolve()
        try:
            inside = resolved == forbidden or resolved.is_relative_to(forbidden)
        except AttributeError:  # pragma: no cover - Python < 3.9
            inside = str(resolved).lower().startswith(str(forbidden).lower())
        if inside:
            raise Sr6kJobError(
                f"refusing to write inside protected directory: {resolved}",
                hints=[f"{rel}/ is read-only for sr6k"],
            )


def plan_jobs(
    characters: list[str],
    layers: list[str],
    models: list[ModelSpec],
    source_root: str | os.PathLike[str],
    family: str,
    target_height: int,
    output_root: str | os.PathLike[str],
    cfg: PipelineConfig,
    limit: int | None = None,
) -> list[JobPlan]:
    """Plan jobs in character -> layer -> model order."""
    if not characters:
        raise Sr6kConfigError("no characters requested")
    if not layers:
        raise Sr6kConfigError("no layers requested")
    if not models:
        raise Sr6kConfigError("no models requested")
    src_root = Path(source_root)
    out_root = Path(output_root)
    jobs: list[JobPlan] = []
    for character in characters:
        for layer in layers:
            src = src_root / family / character / f"image-{layer}.png"
            if not src.is_file():
                raise Sr6kJobError(
                    f"source layer missing: {src}",
                    hints=[f"check --source-root {source_root} and --family {family}"],
                )
            src_w, src_h = read_png_size(src)
            tgt_w, tgt_h = target_size(src_w, src_h, target_height)
            if 4 * src_h < target_height or 4 * src_w < tgt_w:
                raise Sr6kConfigError(
                    f"target {tgt_w}x{tgt_h} exceeds native x4 upscale of "
                    f"{src_w}x{src_h} ({4 * src_w}x{4 * src_h}) for {src}",
                    hints=[
                        f"lower --target-height below {4 * src_h}",
                        "the generative pass always runs at native x4",
                    ],
                )
            est_evals = 8 if cfg.tta else 1
            for model in models:
                out = out_root / character / layer / f"{model.name}.png"
                preview = (
                    out_root
                    / "_preview"
                    / character
                    / layer
                    / f"{model.name}.png"
                )
                jobs.append(
                    JobPlan(
                        key=f"{character}|{layer}|{model.name}",
                        source_path=_rel_posix(src),
                        source_size=(src_w, src_h),
                        target_size=(tgt_w, tgt_h),
                        ratio=(tgt_w / src_w, tgt_h / src_h),
                        est_evals=int(est_evals),
                        out_path=_rel_posix(out),
                        preview_path=_rel_posix(preview),
                    )
                )
    if limit is not None:
        jobs = jobs[: int(limit)]
    return jobs


def quantize_dither(
    rgb_srgb: np.ndarray,
    alpha: np.ndarray,
    band: np.ndarray,
    seed: int,
    alpha_present: bool,
) -> np.ndarray:
    """The ONLY 8-bit quantisation in the pipeline."""
    rgb = np.asarray(rgb_srgb, dtype=np.float64)
    alpha_arr = np.asarray(alpha, dtype=np.float64)
    band_arr = np.asarray(band, dtype=bool)
    if rgb.ndim != 3 or rgb.shape[2] != 3:
        raise Sr6kJobError(f"quantize_dither expects HxWx3, got {rgb.shape}")
    if alpha_arr.shape != rgb.shape[:2] or band_arr.shape != rgb.shape[:2]:
        raise Sr6kJobError(
            "quantize_dither shape mismatch: "
            f"rgb={rgb.shape} alpha={alpha_arr.shape} band={band_arr.shape}"
        )
    if not np.all(np.isfinite(rgb)) or not np.all(np.isfinite(alpha_arr)):
        raise Sr6kJobError("quantize_dither received non-finite data")

    h, w = rgb.shape[:2]
    alpha_u8 = np.clip(np.rint(alpha_arr * 255.0), 0, 255).astype(np.uint8)

    if alpha_present:
        dither_mask = band_arr & (alpha_u8 >= 8) & (alpha_u8 <= 247)
    else:
        dither_mask = np.zeros((h, w), dtype=bool)

    rng = np.random.default_rng(int(seed))
    noise = rng.random((h, w, 3), dtype=np.float64) - rng.random(
        (h, w, 3), dtype=np.float64
    )
    scaled = rgb * 255.0
    if dither_mask.any():
        scaled = scaled + np.where(dither_mask[:, :, None], noise, 0.0)
    rgb_u8 = np.clip(np.rint(scaled), 0, 255).astype(np.uint8)

    if alpha_present:
        return np.dstack([rgb_u8, alpha_u8])
    return rgb_u8


def estimate_resources(job: JobPlan) -> dict:
    src_w, src_h = job.source_size
    tgt_w, tgt_h = job.target_size
    mp_src = (src_w * src_h) / 1e6
    mp_out = (tgt_w * tgt_h) / 1e6
    seconds = (16.0 * mp_src + 0.5) * job.est_evals + 0.20 * mp_out + 0.4
    peak_mb = (
        mp_out * 3 * 4 * 3  # rgb + x4 TTA accumulator (rough)
        + mp_out * 4 * 8  # float64 alpha/guided temporaries
        + 256.0
    )
    return {
        "megapixels_source": round(mp_src, 3),
        "megapixels_output": round(mp_out, 3),
        "est_seconds": round(float(seconds), 1),
        "est_peak_mb": int(peak_mb),
    }


def _backend_scale(backend) -> int:
    info = getattr(backend, "info", None)
    if info is not None and getattr(info, "scale", None):
        return int(info.scale)
    return int(getattr(backend, "scale", 4) or 4)


def run_job(
    job: JobPlan,
    backend,
    cfg: PipelineConfig,
    tmp_dir: str | os.PathLike[str] | None = None,
    guide_flag: bool = True,
) -> dict:
    """Execute one job and return its manifest layer entry."""
    started = time.perf_counter()
    _assert_safe_output(job.out_path)
    src = read_source(job.source_path)
    if tuple(src.size) != tuple(job.source_size):
        raise Sr6kJobError(
            f"source size changed since planning: {src.size} vs {job.source_size} "
            f"for {job.source_path}"
        )
    out_w, out_h = job.target_size
    scale = _backend_scale(backend)

    calls = {"n": 0}

    def forward(patch: np.ndarray) -> np.ndarray:
        calls["n"] += 1
        return backend.upscale(patch)

    orientations = TTA_ORIENTATIONS if cfg.tta else ("id",)
    model_rgb, evals = tta_upscale(forward, src.rgb, orientations)
    expected_evals = 8 if cfg.tta else 1
    if calls["n"] != expected_evals or evals != expected_evals:
        raise Sr6kJobError(
            f"forward pass count {calls['n']} (evals={evals}) != "
            f"expected {expected_evals}"
        )

    expected_native = (src.size[1] * scale, src.size[0] * scale)
    if model_rgb.shape[0] != expected_native[0] or model_rgb.shape[1] != expected_native[1]:
        raise Sr6kJobError(
            f"model output {model_rgb.shape[1]}x{model_rgb.shape[0]} is not "
            f"x{scale} of source {src.size[0]}x{src.size[1]}"
        )

    detail_settings = {**DETAIL_SETTINGS, "enabled": bool(cfg.detail_protect)}
    detail_mask_fraction = 0.0
    blur_ratio: float | None = None
    detail_extra: dict = {}
    if cfg.detail_protect:
        model_rgb, detail_stats = protect_detail(model_rgb, src.rgb)
        detail_settings = detail_stats["settings"]
        detail_mask_fraction = float(detail_stats["detail_mask_fraction"])
        blur_ratio = float(detail_stats["blur_ratio"])
        detail_extra = {
            "mask_mean": float(detail_stats["mask_mean"]),
            "p95_variance": float(detail_stats["p95_variance"]),
        }

    rgb = resolve_rgb(model_rgb, out_w, out_h)
    if rgb.shape != (out_h, out_w, 3):
        raise Sr6kJobError(
            f"resolved RGB shape {rgb.shape} != {(out_h, out_w, 3)}"
        )

    if src.fully_opaque:
        alpha = opaque_alpha(out_w, out_h)
        band = np.zeros((out_h, out_w), dtype=bool)
        alpha_meta = {
            "coarse_filter": cfg.coarse_filter,
            "radius": int(cfg.alpha_radius),
            "eps": float(cfg.alpha_eps),
            "band_px": int(cfg.band_px),
            "band_pixels": 0,
            "refined_pixels": 0,
            "exterior_max": 0.0,
            "interior_min": 1.0,
            "guide": "skipped",
            "skipped": "fully_opaque",
        }
    else:
        guide_luma = luma_srgb(rgb).astype(np.float32)
        alpha, band, alpha_meta = reconstruct_alpha(
            src.alpha,
            out_w,
            out_h,
            coarse_filter=cfg.coarse_filter,
            radius=cfg.alpha_radius,
            eps=cfg.alpha_eps,
            band_px=cfg.band_px,
            guide=guide_flag,
            guide_luma=guide_luma,
        )

    alpha_u8 = np.clip(np.rint(alpha * 255.0), 0, 255).astype(np.uint8)
    metrics = silhouette_metrics(alpha_u8, src.alpha, out_w, out_h)

    alpha_present = bool(src.had_alpha)
    pixels = quantize_dither(
        rgb, alpha, band, cfg.seed, alpha_present=alpha_present
    )
    expected_channels = 4 if alpha_present else 3
    if pixels.shape != (out_h, out_w, expected_channels):
        raise Sr6kJobError(
            f"quantised shape {pixels.shape} != "
            f"{(out_h, out_w, expected_channels)}"
        )

    write_png_atomic(
        job.out_path,
        pixels,
        src.icc,
        compress_level=cfg.compress_level,
        tmp_dir=tmp_dir,
    )

    seconds = time.perf_counter() - started
    digest = sha256_file(job.out_path)
    entry = {
        "character": job.character,
        "layer": job.layer,
        "model": job.model,
        "source": job.source_path,
        "source_size": [int(job.source_size[0]), int(job.source_size[1])],
        "path": "/".join(Path(job.out_path).parts[-3:]),
        "output_size": [int(out_w), int(out_h)],
        "target_size": [int(out_w), int(out_h)],
        "ratio": [round(float(job.ratio[0]), 6), round(float(job.ratio[1]), 6)],
        "evals": int(evals),
        "seconds": round(float(seconds), 3),
        "sha256": digest,
        "bytes": int(os.path.getsize(job.out_path)),
        "metrics": metrics,
        "alpha_meta": alpha_meta,
        "detail_protect": detail_settings,
        "detail_mask_fraction": detail_mask_fraction,
        "blur_ratio": blur_ratio,
        "detail_extra": detail_extra,
        "error": None,
    }
    return entry
