"""Pipeline stages: planning, per-job execution, final quantisation.

The generative model runs exactly once per TTA orientation for the colour
planes, plus exactly one extra forward for the alpha plane.  Alpha is the same
AAA model path (replicate to 3 channels, one forward, arithmetic-mean collapse,
exact-area resolve, clamp) with no hybrid blend, guided refinement or binary
re-assert.  There is exactly ONE 8-bit quantisation, at the very end, in
:func:`quantize_dither`.
"""

from __future__ import annotations

import os
import time
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from .alpha import ALPHA_COLLAPSE, alpha_via_model, opaque_alpha
from .detail import DETAIL_SETTINGS, protect_detail
from .errors import Sr6kConfigError, Sr6kJobError
from .io_png import read_png_size, read_source, sha256_file, write_png_atomic
from .resample import (
    is_auto_target,
    native_target_size,
    resolve_rgb,
    target_size,
)
from .tta import TTA_ORIENTATIONS, tta_upscale
from .types import JobPlan, ModelSpec
from .verify import silhouette_metrics

PROTECTED_DIRS = ("originalArt", "model-testing-6k")

# ``--tree`` discovery prunes these directory names (case-insensitive).
TREE_EXCLUDED_DIRS = frozenset(
    {"__pycache__", "_compare", "_pack", "_tmp", ".git"}
)


@dataclass(frozen=True)
class PipelineConfig:
    # ``int`` (6K height) or the literal ``"auto"`` (native model x scale).
    target_height: int | str = 3456
    tile: int = 512
    tile_pad: int = 32
    tta: bool = True
    dither: bool = True
    seed: int = 0
    compress_level: int = 1
    polish: bool = False
    detail_protect: bool = True

    def to_manifest_pipeline(self) -> dict:
        """Manifest pipeline block."""
        auto_target = is_auto_target(self.target_height)
        target_value: int | str = (
            "auto" if auto_target else int(self.target_height)
        )
        width_rule = (
            "src_w * model_native_scale (auto)"
            if auto_target
            else "(src_w * target_h * 2 + src_h) // (2 * src_h)"
        )
        return {
            "id": "sr6k-test1",
            "target_height": target_value,
            "width_rule": width_rule,
            "rgb_upscale": "one generative x4 pass per TTA orientation",
            "detail_protect": {
                **DETAIL_SETTINGS,
                "enabled": bool(self.detail_protect),
            },
            "final_resize": "exact area (box) overlap in linear light",
            "alpha": {
                "upscale": "model-aaa",
                "method": (
                    "alpha replicated to 3 channels, one x4 model pass, "
                    "collapsed to grey by the arithmetic mean of the 3 "
                    "channels, exact-area resolve, clamped to [0,1]; no hybrid "
                    "blend, no guided refinement, no binarisation; never "
                    "linearised"
                ),
                "passes": 1,
                "collapse": ALPHA_COLLAPSE,
                "binary": False,
                "notes": (
                    "soft mask: extremes are not forced; exterior/interior "
                    "values are reported, not asserted"
                ),
            },
            "tta": bool(self.tta),
            "tta_orientations": list(TTA_ORIENTATIONS) if self.tta else ["id"],
            "tile": int(self.tile),
            "tile_pad": int(self.tile_pad),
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


def discover_tree_pngs(
    source_root: str | os.PathLike[str],
) -> list[tuple[str, Path]]:
    """Recursively discover PNGs under ``source_root`` in ``--tree`` mode.

    Returns ``(rel_path, path)`` pairs using POSIX separators, sorted
    case-sensitively by relative path.  Directory names in
    :data:`TREE_EXCLUDED_DIRS` (``__pycache__``, ``_compare``, ``_pack``,
    ``_tmp``, ``.git``) are pruned; the extension check is case-insensitive.
    """
    base = Path(source_root)
    if not base.is_dir():
        raise Sr6kConfigError(
            f"source tree root is not a directory: {base}",
            hints=[
                "--tree expects --source-root to be a directory tree root",
                "drop --tree to use the originalArt/<family>/<Character> layout",
            ],
        )
    found: list[tuple[str, Path]] = []
    lowered_excluded = {name.lower() for name in TREE_EXCLUDED_DIRS}
    for dirpath, dirnames, filenames in os.walk(base):
        dirnames[:] = sorted(
            name for name in dirnames if name.lower() not in lowered_excluded
        )
        for filename in filenames:
            if Path(filename).suffix.lower() != ".png":
                continue
            full = Path(dirpath) / filename
            rel = full.relative_to(base).as_posix()
            found.append((rel, full))
    found.sort(key=lambda item: item[0])
    return found


def _resolve_target(
    src_w: int,
    src_h: int,
    target_height: int | str,
    model: ModelSpec,
    source: str | os.PathLike[str],
) -> tuple[int, int, tuple[float, float]]:
    """Concrete target size for one source/model pair.

    ``target_height="auto"`` means the model's native output size
    (``src * model.scale``) with no resolve/downscale.  An explicit height
    keeps the original 6K behaviour and the overshoot guard.
    """
    if is_auto_target(target_height):
        scale = int(getattr(model, "scale", 4) or 4)
        tgt_w, tgt_h = native_target_size(src_w, src_h, scale)
        return tgt_w, tgt_h, (float(scale), float(scale))

    height = int(target_height)
    tgt_w, tgt_h = target_size(src_w, src_h, height)
    scale = int(getattr(model, "scale", 4) or 4)
    if scale * src_h < height or scale * src_w < tgt_w:
        raise Sr6kConfigError(
            f"target {tgt_w}x{tgt_h} exceeds native x{scale} upscale of "
            f"{src_w}x{src_h} ({scale * src_w}x{scale * src_h}) for {source}",
            hints=[
                f"lower --target-height below {scale * src_h}",
                "or pass --target-height auto for the native model output",
            ],
        )
    return tgt_w, tgt_h, (tgt_w / src_w, tgt_h / src_h)


def plan_jobs(
    characters: list[str],
    layers: list[str],
    models: list[ModelSpec],
    source_root: str | os.PathLike[str],
    family: str,
    target_height: int | str,
    output_root: str | os.PathLike[str],
    cfg: PipelineConfig,
    limit: int | None = None,
    label: str | None = None,
) -> list[JobPlan]:
    """Plan jobs in character -> layer -> model order.

    Output layout is ``<output_root>/<character>/<layer>/<stem>.png`` where
    ``stem`` is ``label`` when given, else the model name.  ``label`` lets
    several runs (different models or settings) share one root.
    """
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
            est_evals = 9 if cfg.tta else 2
            for model in models:
                tgt_w, tgt_h, ratio = _resolve_target(
                    src_w, src_h, target_height, model, src
                )
                stem = label or model.name
                out = out_root / character / layer / f"{stem}.png"
                preview = (
                    out_root
                    / "_preview"
                    / character
                    / layer
                    / f"{stem}.png"
                )
                jobs.append(
                    JobPlan(
                        key=f"{character}|{layer}|{stem}",
                        source_path=_rel_posix(src),
                        source_size=(src_w, src_h),
                        target_size=(tgt_w, tgt_h),
                        ratio=ratio,
                        est_evals=int(est_evals),
                        out_path=_rel_posix(out),
                        preview_path=_rel_posix(preview),
                        label=stem,
                        model_name=model.name,
                    )
                )
    if limit is not None:
        jobs = jobs[: int(limit)]
    return jobs


def plan_tree_jobs(
    models: list[ModelSpec],
    source_root: str | os.PathLike[str],
    target_height: int | str,
    output_root: str | os.PathLike[str],
    cfg: PipelineConfig,
    limit: int | None = None,
) -> list[JobPlan]:
    """Plan ``--tree`` jobs, one per discovered PNG and model.

    The job key and manifest identity is the source-relative path (POSIX
    separators); the output keeps the exact relative path and filename under
    ``output_root``.  ``character`` is the immediate parent folder and
    ``layer`` the filename stem, for manifest schema compatibility.
    """
    if not models:
        raise Sr6kConfigError("no models requested")
    discovered = discover_tree_pngs(source_root)
    if not discovered:
        raise Sr6kConfigError(
            f"no PNG files found under {Path(source_root)}",
            hints=[
                "check --source-root points at the tree that holds the PNGs",
                "_pack/, _compare/, _tmp/, __pycache__/ and .git/ are ignored",
            ],
        )
    out_root = Path(output_root)
    jobs: list[JobPlan] = []
    for rel_path, src in discovered:
        parts = rel_path.split("/")
        src_w, src_h = read_png_size(src)
        character = parts[-2] if len(parts) >= 2 else ""
        layer = Path(parts[-1]).stem
        est_evals = 9 if cfg.tta else 2
        for model in models:
            tgt_w, tgt_h, ratio = _resolve_target(
                src_w, src_h, target_height, model, src
            )
            out = out_root.joinpath(*parts)
            preview = out_root / "_preview"
            for part in parts:
                preview = preview / part
            jobs.append(
                JobPlan(
                    key=rel_path,
                    source_path=_rel_posix(src),
                    source_size=(src_w, src_h),
                    target_size=(tgt_w, tgt_h),
                    ratio=ratio,
                    est_evals=int(est_evals),
                    out_path=_rel_posix(out),
                    preview_path=_rel_posix(preview),
                    label=layer,
                    model_name=model.name,
                    rel_path=rel_path,
                    character_name=character,
                    layer_name=layer,
                )
            )
    jobs.sort(key=lambda job: (job.rel_path, job.model_name))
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
    rgb = np.asarray(rgb_srgb, dtype=np.float32)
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

    # Same triangular +/-1 LSB dither, same seeding scheme (two uniform draws
    # per triplet), but drawn and applied in float32 instead of float64.
    # Rounding the continuous triangular difference to the nearest integer
    # keeps the discrete {-1,0,1} triangular distribution and guarantees the
    # applied noise is within 0.5 LSB of the previous realisation.
    rng = np.random.default_rng(int(seed))
    noise = rng.random((h, w, 3), dtype=np.float32)
    noise -= rng.random((h, w, 3), dtype=np.float32)
    np.rint(noise, out=noise)

    scaled = rgb * np.float32(255.0)
    if dither_mask.any():
        scaled += np.where(
            dither_mask[:, :, None], noise, np.float32(0.0)
        )
    rgb_u8 = np.clip(np.rint(scaled), 0, 255).astype(np.uint8)

    if alpha_present:
        return np.dstack([rgb_u8, alpha_u8])
    return rgb_u8


def skipped_existing_entry(job: JobPlan, scale: int) -> dict | None:
    """Manifest entry for an already-rendered ``--skip-existing`` output.

    Returns ``None`` unless ``job.out_path`` exists as a PNG whose pixel size
    is exactly ``job.target_size``.  The entry is built from the file on disk
    (sha256 + byte size), so the merge/verify steps see a complete layer
    without rendering anything.  No GPU/backend is touched.
    """
    out_path = Path(job.out_path)
    if not out_path.is_file():
        return None
    try:
        size = read_png_size(out_path)
    except Sr6kJobError:
        return None
    out_w, out_h = int(job.target_size[0]), int(job.target_size[1])
    if tuple(int(v) for v in size) != (out_w, out_h):
        return None

    entry = {
        "character": job.character,
        "layer": job.layer,
        "label": job.stem,
        "model": job.model,
        "source": job.source_path,
        "source_size": [int(job.source_size[0]), int(job.source_size[1])],
        "path": (
            job.rel_path
            if job.rel_path
            else "/".join(Path(job.out_path).parts[-3:])
        ),
        "output_size": [out_w, out_h],
        "target_size": [out_w, out_h],
        "scale": int(scale),
        "ratio": [round(float(job.ratio[0]), 6), round(float(job.ratio[1]), 6)],
        "evals": 0,
        "seconds": 0.0,
        "sha256": sha256_file(out_path),
        "bytes": int(out_path.stat().st_size),
        "skipped": "existing",
        "error": None,
    }
    if job.rel_path:
        entry["rel_path"] = job.rel_path
    return entry


def estimate_resources(job: JobPlan) -> dict:
    src_w, src_h = job.source_size
    tgt_w, tgt_h = job.target_size
    mp_src = (src_w * src_h) / 1e6
    mp_out = (tgt_w * tgt_h) / 1e6
    seconds = (16.0 * mp_src + 0.5) * job.est_evals + 0.20 * mp_out + 0.4
    peak_mb = (
        mp_out * 3 * 4 * 3  # rgb + x4 TTA accumulator (rough)
        + mp_out * 4 * 8  # float64 alpha model temporaries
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

    class _AlphaBackend:
        """Counting adapter so the alpha pass uses the same forward path.

        ``alpha_via_model`` calls ``backend.forward`` when present, else
        ``backend.upscale``.  Only the latter exists here, so exposing
        ``upscale`` keeps the backend contract unchanged while still counting
        the alpha forward.
        """

        def upscale(self, patch: np.ndarray) -> np.ndarray:
            return forward(patch)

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
        # Fully opaque sources need no alpha model pass: the answer is exactly
        # 1.0 and the extra forward is skipped (8 RGB forwards with TTA, or 1
        # with --no-tta, instead of 9 / 2).
        alpha_meta = {
            "guide": "skipped",
            "passes": 0,
            "collapse": ALPHA_COLLAPSE,
            "upscale": "model-aaa",
            "binary": False,
            "band_pixels": 0,
            "exterior_max": 0.0,
            "interior_min": 1.0,
            "skipped": "fully_opaque",
            "model": {"skipped": "fully_opaque", "passes": 0},
        }
    else:
        alpha, model_meta = alpha_via_model(
            src.alpha,
            _AlphaBackend(),
            passes=1,
            out_w=out_w,
            out_h=out_h,
            back=getattr(getattr(backend, "info", None), "kind", None),
            ratio=job.ratio,
        )
        band = (alpha > 0.0) & (alpha < 1.0)
        alpha_meta = {
            **model_meta,
            "band_pixels": int(np.count_nonzero(band)),
            "binary": False,
        }

    # Expected forwards: 9 with TTA (8 RGB + 1 alpha) or 2 with --no-tta
    # (1 RGB + 1 alpha).  Fully opaque sources skip the alpha forward.
    expected_total = expected_evals + (0 if src.fully_opaque else 1)
    if calls["n"] != expected_total:
        raise Sr6kJobError(
            f"total forward pass count {calls['n']} != expected "
            f"{expected_total} ({expected_evals} rgb + "
            f"{0 if src.fully_opaque else 1} alpha)"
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

    digest = write_png_atomic(
        job.out_path,
        pixels,
        src.icc,
        compress_level=cfg.compress_level,
        tmp_dir=tmp_dir,
    )

    seconds = time.perf_counter() - started
    entry = {
        "character": job.character,
        "layer": job.layer,
        "label": job.stem,
        "model": job.model,
        "source": job.source_path,
        "source_size": [int(job.source_size[0]), int(job.source_size[1])],
        "path": (
            job.rel_path
            if job.rel_path
            else "/".join(Path(job.out_path).parts[-3:])
        ),
        "output_size": [int(out_w), int(out_h)],
        "target_size": [int(out_w), int(out_h)],
        "scale": int(scale),
        "ratio": [round(float(job.ratio[0]), 6), round(float(job.ratio[1]), 6)],
        "evals": int(calls["n"]),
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
    if job.rel_path:
        entry["rel_path"] = job.rel_path
    return entry
