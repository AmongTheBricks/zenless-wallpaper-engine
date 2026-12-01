#!/usr/bin/env python3
"""Render the saved layer alignments to an exact target height (default 2280).

The alignments in ``_layer_alignment.toml`` (written by
``scripts/layer_viewer.py``) are *viewer space* sub-pixel transforms: the three
layers of a character are first downscaled to their common minimum height, then
each layer is offset by ``(dx, dy)`` output pixels and multiplied by ``scale``.

This script immortalises those transforms directly in the resampler instead of
re-sampling already-quantised layers:

* The shared canvas is computed in viewer space.  Horizontally the canvas is
  the union of all layer boxes (padding); vertically it is the intersection
  (crop top and bottom).  Every layer of a character therefore gets the exact
  same output size ``(W_out, H_out)``.
* Each output pixel integrates the *continuous* affine mapping
  ``src = (viewer - d) / v_scale`` with an exact one-dimensional
  piecewise-linear cumulative-sum area filter (float64 accumulation).  There is
  no integer rounding of ``dx``/``dy``.
* Alpha is a coverage plane divided by the full output span, so out-of-bounds
  parts contribute zero coverage.  Linear-light RGB is divided by the *in
  bounds* span instead, so padded transparent edges keep their colour and show
  no black fringe.
* Standalone PNGs (everything outside ``source/`` that is not one of the three
  aligned layer files) are downscaled with the pipeline's tested
  ``downscale_assets.downscale_one``.

The source tree is strictly read-only.  ``upscaled-trimmed-asset/`` is hashed
(SHA-256, byte size, mtime) before and after the run and the two trees are
proven identical.  Outputs are written atomically, an atomic
``_render_manifest.json`` records the geometry, and existing outputs with the
expected size are resumed.

Usage::

    python scripts/render_aligned_assets.py \
        --source-root upscaled-trimmed-asset \
        --output-root upscaled-trimmed-asset-2280 \
        --alignment _layer_alignment.toml \
        --target-height 2280 --dither --jobs 8

    python scripts/render_aligned_assets.py --selftest
    python scripts/render_aligned_assets.py --dry-run
"""

from __future__ import annotations

import argparse
import datetime as _dt
import json
import os
import sys
import tempfile
import time
import tomllib
from concurrent.futures import ProcessPoolExecutor
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))

from check_aspect_ratio import LAYERS, discover
from downscale_assets import (
    GiB,
    choose_jobs,
    compare_source_trees,
    downscale_one,
    hash_tree,
    quantize,
    source_output_conflict,
)
from sr6k.io_png import read_png_size, read_source, sha256_file, write_png_atomic
from sr6k.manifest import write_manifest_atomic
from sr6k.resample import linear_to_srgb, srgb_to_linear, target_size

MANIFEST_NAME = "_render_manifest.json"
BEFORE_HASHES_NAME = "_source_hashes_before.json"
AFTER_HASHES_NAME = "_source_hashes_after.json"

METHOD = (
    "continuous sub-pixel affine mapping of viewer-space alignments; exact 1-D "
    "piecewise-linear cumulative-sum area integral in float64; alpha is a "
    "coverage plane normalised by the full pixel span; linear-light RGB is "
    "normalised by the in-bounds span so padded edges never fringe; one 8-bit "
    "quantisation at the end with optional triangular +/-1 LSB RGB dither. "
    "Standalone PNGs use downscale_assets.downscale_one (exact area, linear "
    "light)."
)

MAX_TOTAL_SCALE = 1.0 + 1e-12


# ---------------------------------------------------------------------------
# Alignment parsing
# ---------------------------------------------------------------------------


@dataclass(frozen=True)
class Transform:
    dx: float = 0.0
    dy: float = 0.0
    scale: float = 1.0

    def as_dict(self) -> dict[str, float]:
        return {"dx": self.dx, "dy": self.dy, "scale": self.scale}


def _posix(path: Path | str) -> str:
    return str(path).replace(os.sep, "/").replace("\\", "/")


def _alignment_key(path: Path | str) -> str:
    """Canonical alignment lookup key: POSIX separators, case-insensitive."""
    return _posix(path).casefold()


def load_alignment(path: Path) -> dict[str, Transform]:
    """Read ``[[layer]]`` entries into a ``path -> Transform`` mapping."""
    with open(path, "rb") as fh:
        data = tomllib.load(fh)
    entries = data.get("layer", [])
    if not isinstance(entries, list):
        raise SystemExit(f"{path}: malformed 'layer' table (expected an array)")
    out: dict[str, Transform] = {}
    duplicates: list[str] = []
    for entry in entries:
        if not isinstance(entry, dict):
            continue
        raw = entry.get("path")
        if not isinstance(raw, str):
            continue
        try:
            transform = Transform(
                dx=float(entry.get("dx", 0.0)),
                dy=float(entry.get("dy", 0.0)),
                scale=float(entry.get("scale", 1.0)),
            )
        except (TypeError, ValueError) as exc:
            raise SystemExit(f"{path}: bad numbers for {raw!r}: {exc}") from exc
        if not (
            np.isfinite(transform.dx)
            and np.isfinite(transform.dy)
            and np.isfinite(transform.scale)
            and transform.scale > 0.0
        ):
            raise SystemExit(f"{path}: invalid transform for {raw!r}")
        key = _alignment_key(raw)
        if key in out:
            duplicates.append(raw)
        out[key] = transform
    if duplicates:
        shown = ", ".join(repr(item) for item in duplicates)
        print(
            f"warning: {path}: duplicate alignment path(s) {shown}; "
            "later entries override earlier ones",
            file=sys.stderr,
        )
    return out


# ---------------------------------------------------------------------------
# Geometry
# ---------------------------------------------------------------------------


@dataclass(frozen=True)
class LayerPlan:
    name: str
    rel_path: str
    src_size: tuple[int, int]
    transform: Transform
    v_scale: float
    total_scale: float
    src_x_start: float
    src_y_start: float

    def as_dict(self, out_rel: str, out_size: tuple[int, int]) -> dict[str, Any]:
        return {
            "name": self.name,
            "rel_path": self.rel_path,
            "out_rel": out_rel,
            "src_size": list(self.src_size),
            "out_size": list(out_size),
            "transform": self.transform.as_dict(),
            "viewer_scale": round(self.v_scale, 12),
            "total_scale": round(self.total_scale, 12),
            "src_x_start": round(self.src_x_start, 12),
            "src_y_start": round(self.src_y_start, 12),
        }


@dataclass(frozen=True)
class CharacterPlan:
    rel_folder: str
    layers: tuple[LayerPlan, ...]
    view_x_min: float
    view_x_max: float
    view_y_min: float
    view_y_max: float
    out_size: tuple[int, int]

    @property
    def out_scale(self) -> float:
        return self.out_size[1] / max(self.view_y_max - self.view_y_min, 1e-12)

    def as_dict(self) -> dict[str, Any]:
        view_w = self.view_x_max - self.view_x_min
        view_h = self.view_y_max - self.view_y_min
        return {
            "folder": self.rel_folder,
            "out_size": list(self.out_size),
            "view": {
                "x_min": round(self.view_x_min, 12),
                "x_max": round(self.view_x_max, 12),
                "y_min": round(self.view_y_min, 12),
                "y_max": round(self.view_y_max, 12),
                "width": round(view_w, 12),
                "height": round(view_h, 12),
                "out_scale": round(self.out_size[1] / view_h, 12),
            },
            "layers": [
                layer.as_dict(f"{self.rel_folder}/{layer.name}", self.out_size)
                for layer in self.layers
            ],
        }


def plan_character(
    folder: Path,
    source_root: Path,
    transforms: dict[str, Transform],
    target_height: int,
) -> CharacterPlan:
    """Compute the shared output size and per-layer continuous mapping."""
    rel_folder = folder.relative_to(source_root).as_posix()
    sizes: list[tuple[int, int]] = []
    resolved: list[tuple[str, str, Transform]] = []
    for name in LAYERS:
        width, height = read_png_size(folder / name)
        rel = f"{rel_folder}/{name}"
        sizes.append((width, height))
        resolved.append((name, rel, transforms.get(_alignment_key(rel), Transform())))

    min_h = min(height for _, height in sizes)
    v_scales = [(min_h / height) * transform.scale for (_, height), (_, _, transform) in zip(sizes, resolved)]

    x0 = [transform.dx for _, _, transform in resolved]
    x1 = [
        transform.dx + width * v_scale
        for (width, _), v_scale, (_, _, transform) in zip(sizes, v_scales, resolved)
    ]
    y0 = [transform.dy for _, _, transform in resolved]
    y1 = [
        transform.dy + height * v_scale
        for (_, height), v_scale, (_, _, transform) in zip(sizes, v_scales, resolved)
    ]

    x_min, x_max = min(x0), max(x1)
    y_min, y_max = max(y0), min(y1)
    view_w = x_max - x_min
    view_h = y_max - y_min
    if not (view_w > 0.0 and view_h > 0.0):
        raise ValueError(
            f"{rel_folder}: degenerate viewer canvas {view_w:.6f}x{view_h:.6f}"
        )
    if target_height <= 0:
        raise ValueError(f"invalid target height {target_height}")

    out_h = int(target_height)
    out_scale = out_h / view_h
    out_w = max(1, round(view_w * out_scale))
    if out_w <= 0:
        raise ValueError(f"{rel_folder}: degenerate output width {out_w}")

    layers: list[LayerPlan] = []
    for (name, rel, transform), (width, height), v_scale in zip(
        resolved, sizes, v_scales
    ):
        total_scale = v_scale * out_scale
        if total_scale > MAX_TOTAL_SCALE:
            raise ValueError(
                f"{rel}: downscale-only guard violated (total_scale "
                f"{total_scale:.6f} > 1.0 for target height {out_h})"
            )
        layers.append(
            LayerPlan(
                name=name,
                rel_path=rel,
                src_size=(width, height),
                transform=transform,
                v_scale=v_scale,
                total_scale=total_scale,
                src_x_start=(x_min - transform.dx) / v_scale,
                src_y_start=(y_min - transform.dy) / v_scale,
            )
        )

    return CharacterPlan(
        rel_folder=rel_folder,
        layers=tuple(layers),
        view_x_min=x_min,
        view_x_max=x_max,
        view_y_min=y_min,
        view_y_max=y_max,
        out_size=(out_w, out_h),
    )


# ---------------------------------------------------------------------------
# Continuous shifted area resampler
# ---------------------------------------------------------------------------


def _gather(integral: np.ndarray, block: np.ndarray, k: np.ndarray,
            f: np.ndarray) -> np.ndarray:
    """Evaluate the cumulative integral ``I(t) = S[k] + f * v[k]`` per column."""
    return integral[k, :] + block[k, :] * f[:, None]


def area_resample_shifted_1d(
    plane: np.ndarray,
    axis: int,
    out_len: int,
    src_start: float,
    scale: float,
    is_rgb: bool = False,
) -> np.ndarray:
    """Exact area resample of ``plane`` along ``axis`` with a shifted origin.

    Source sample ``j`` covers ``[j, j + 1)``.  Output sample ``o`` covers
    ``[src_start + o / scale, src_start + (o + 1) / scale]``.  The integral is
    clamped to ``[0, in_len]``; alpha (``is_rgb=False``) is divided by the full
    span ``1 / scale`` (out of bounds contributes zero coverage) while linear
    RGB (``is_rgb=True``) is divided by the in-bounds span, so padded edges keep
    their colour instead of fringing towards black.
    """
    a = np.asarray(plane)
    if a.ndim == 0:
        raise ValueError("area_resample_shifted_1d needs at least one dimension")
    axis = int(axis)
    if axis < 0:
        axis += a.ndim
    if not (0 <= axis < a.ndim):
        raise ValueError(f"axis {axis} out of range for shape {a.shape}")
    in_len = int(a.shape[axis])
    out_len = int(out_len)
    scale = float(scale)
    src_start = float(src_start)
    if in_len <= 0 or out_len <= 0:
        raise ValueError(f"invalid lengths in={in_len} out={out_len}")
    if not (np.isfinite(scale) and scale > 0.0):
        raise ValueError(f"invalid resample scale {scale!r}")
    if not np.isfinite(src_start):
        raise ValueError(f"invalid resample origin {src_start!r}")

    span = 1.0 / scale
    raw = src_start + np.arange(out_len + 1, dtype=np.float64) / scale
    clamped = np.clip(raw, 0.0, float(in_len))

    floor = np.minimum(np.floor(clamped), float(in_len - 1))
    floor = np.maximum(floor, 0.0)
    k = floor.astype(np.int64)
    f = clamped - floor

    in_span = clamped[1:] - clamped[:-1]
    k_lo, k_hi = k[:-1], k[1:]
    f_lo, f_hi = f[:-1], f[1:]

    moved = np.moveaxis(a, axis, 0)
    rest = moved.shape[1:]
    flat = np.ascontiguousarray(moved.reshape(in_len, -1), dtype=np.float64)
    cols = flat.shape[1]
    out_flat = np.empty((out_len, cols), dtype=np.float64)

    # Chunk columns so the float64 cumulative sums stay small.
    chunk = max(1, int(2_000_000 // max(in_len, 1)))
    for c0 in range(0, cols, chunk):
        c1 = min(cols, c0 + chunk)
        block = flat[:, c0:c1]
        integral = np.empty((in_len + 1, block.shape[1]), dtype=np.float64)
        integral[0, :] = 0.0
        np.cumsum(block, axis=0, out=integral[1:, :])
        numerator = _gather(integral, block, k_hi, f_hi) - _gather(
            integral, block, k_lo, f_lo
        )
        if is_rgb:
            span_col = in_span[:, None]
            out_flat[:, c0:c1] = np.divide(
                numerator,
                span_col,
                out=np.zeros_like(numerator),
                where=span_col > 1e-12,
            )
        else:
            out_flat[:, c0:c1] = numerator / span

    return np.moveaxis(out_flat.reshape((out_len,) + rest), 0, axis)


# ---------------------------------------------------------------------------
# Rendering
# ---------------------------------------------------------------------------


def _render_layer_task(task: dict[str, Any]) -> dict[str, Any]:
    """Decode, resample, quantise and atomically write one aligned layer."""
    started = time.perf_counter()
    src_path = Path(task["src_path"])
    dst_path = Path(task["dst_path"])
    out_w, out_h = int(task["out_size"][0]), int(task["out_size"][1])
    scale = float(task["total_scale"])
    src_x_start = float(task["src_x_start"])
    src_y_start = float(task["src_y_start"])

    # READ ONLY: read_source never writes or re-saves the source.
    src = read_source(src_path)
    in_w, in_h = int(src.size[0]), int(src.size[1])

    rgb_out = np.empty((out_h, out_w, 3), dtype=np.float32)
    for channel in range(3):
        linear = srgb_to_linear(np.clip(src.rgb[:, :, channel], 0.0, 1.0))
        vertical = area_resample_shifted_1d(
            linear, 0, out_h, src_y_start, scale, is_rgb=True
        )
        del linear
        horizontal = area_resample_shifted_1d(
            vertical, 1, out_w, src_x_start, scale, is_rgb=True
        )
        del vertical
        encoded = linear_to_srgb(horizontal)
        del horizontal
        rgb_out[:, :, channel] = np.clip(encoded, 0.0, 1.0).astype(np.float32)
        del encoded

    alpha = area_resample_shifted_1d(
        src.alpha, 0, out_h, src_y_start, scale, is_rgb=False
    )
    alpha = area_resample_shifted_1d(
        alpha, 1, out_w, src_x_start, scale, is_rgb=False
    )

    pixels = quantize(rgb_out, alpha, dither=bool(task["dither"]), seed=int(task["seed"]))
    del rgb_out, alpha
    digest = write_png_atomic(
        dst_path,
        pixels,
        icc=src.icc,
        compress_level=int(task["compress_level"]),
    )
    return {
        "rel_path": str(task["rel_path"]),
        "out_rel": str(task["out_rel"]),
        "source": _posix(src_path),
        "src_size": [in_w, in_h],
        "out_size": [out_w, out_h],
        "sha256": digest,
        "resumed": False,
        "seconds": round(time.perf_counter() - started, 3),
    }


def _downscale_task(task: dict[str, Any]) -> dict[str, Any]:
    """Standalone PNG: the pipeline's tested exact-area downscale."""
    entry = downscale_one(
        Path(task["src_path"]),
        Path(task["dst_path"]),
        str(task["rel_path"]),
        int(task["target_height"]),
        bool(task["dither"]),
        int(task["seed"]),
        int(task["compress_level"]),
    )
    entry["out_rel"] = str(task["out_rel"])
    entry["resumed"] = False
    return entry


def _layer_task(
    plan: CharacterPlan,
    layer: LayerPlan,
    source_root: Path,
    output_root: Path,
    dither: bool,
    seed: int,
    compress_level: int,
) -> dict[str, Any]:
    out_rel = f"{plan.rel_folder}/{layer.name}"
    return {
        "kind": "aligned",
        "src_path": str(source_root / Path(layer.rel_path)),
        "dst_path": str(output_root / Path(out_rel)),
        "rel_path": layer.rel_path,
        "out_rel": out_rel,
        "out_size": list(plan.out_size),
        "target_height": plan.out_size[1],
        "transform": layer.transform.as_dict(),
        "total_scale": layer.total_scale,
        "src_x_start": layer.src_x_start,
        "src_y_start": layer.src_y_start,
        "dither": dither,
        "seed": seed,
        "compress_level": compress_level,
    }


def _manifest_entry(
    manifest: dict[str, Any] | None, out_rel: str
) -> dict[str, Any] | None:
    """Find the saved record for ``out_rel`` in a ``_render_manifest.json``."""
    if not manifest:
        return None
    for plan in manifest.get("characters", []):
        if not isinstance(plan, dict):
            continue
        for layer in plan.get("layers", []):
            if isinstance(layer, dict) and layer.get("out_rel") == out_rel:
                return layer
    for item in manifest.get("standalone", []):
        if isinstance(item, dict) and item.get("out_rel") == out_rel:
            return item
    return None


def _close(a: Any, b: Any, tol: float = 1e-12) -> bool:
    try:
        return abs(float(a) - float(b)) <= tol
    except (TypeError, ValueError):
        return False


def _transform_matches(saved: Any, current: Any) -> bool:
    if not isinstance(saved, dict) or not isinstance(current, dict):
        return False
    return all(
        _close(saved.get(key), current.get(key)) for key in ("dx", "dy", "scale")
    )


def _size_matches(saved: Any, actual: tuple[int, int]) -> bool:
    try:
        return (int(saved[0]), int(saved[1])) == (int(actual[0]), int(actual[1]))
    except (TypeError, ValueError, IndexError, KeyError):
        return False


def _manifest_matches(
    task: dict[str, Any],
    manifest: dict[str, Any],
    src_size: tuple[int, int],
) -> bool:
    """True when a saved manifest entry still describes this exact render."""
    saved = _manifest_entry(manifest, str(task["out_rel"]))
    if saved is None:
        return False
    for key in ("target_height", "dither", "seed"):
        if key not in manifest or key not in task:
            return False
    if int(manifest["target_height"]) != int(task["target_height"]):
        return False
    if bool(manifest["dither"]) != bool(task["dither"]):
        return False
    if int(manifest["seed"]) != int(task["seed"]):
        return False
    if not _size_matches(saved.get("src_size"), src_size):
        return False
    if task.get("kind") == "aligned":
        if not _transform_matches(saved.get("transform"), task.get("transform")):
            return False
    return True


def _resume_entry(
    task: dict[str, Any],
    expected_size: tuple[int, int],
    manifest: dict[str, Any] | None = None,
) -> dict[str, Any] | None:
    dst = Path(task["dst_path"])
    try:
        if read_png_size(dst) != expected_size:
            return None
        src_size = read_png_size(Path(task["src_path"]))
        digest = sha256_file(dst)
    except Exception:
        return None
    if manifest is not None and not _manifest_matches(task, manifest, src_size):
        return None
    out_w, out_h = expected_size
    return {
        "rel_path": str(task["rel_path"]),
        "out_rel": str(task["out_rel"]),
        "source": _posix(Path(task["src_path"])),
        "src_size": list(src_size),
        "out_size": [out_w, out_h],
        "sha256": digest,
        "resumed": True,
        "seconds": 0.0,
    }


def _run_tasks(tasks: list[dict[str, Any]], jobs: int,
               runner: Any) -> list[dict[str, Any]]:
    if not tasks:
        return []
    workers = max(1, min(int(jobs), len(tasks)))
    results: list[dict[str, Any]] = []
    total = len(tasks)
    if workers <= 1:
        for index, task in enumerate(tasks, 1):
            results.append(runner(task))
            _progress(index, total, task)
        return results
    with ProcessPoolExecutor(max_workers=workers) as pool:
        for index, entry in enumerate(pool.map(runner, tasks, chunksize=1), 1):
            results.append(entry)
            _progress(index, total, tasks[index - 1])
    return results


def _progress(index: int, total: int, task: dict[str, Any]) -> None:
    print(f"[{index}/{total}] {task['out_rel']}", file=sys.stderr, flush=True)


# ---------------------------------------------------------------------------
# Standalone PNGs
# ---------------------------------------------------------------------------


def find_standalone_pngs(
    source_root: Path, complete: list[Path]
) -> list[tuple[Path, str]]:
    """PNGs outside ``source/`` that are not one of the aligned layer files."""
    layer_keys = {
        os.path.normcase(str(folder / name)) for folder in complete for name in LAYERS
    }
    found: list[tuple[Path, str]] = []
    for path in sorted(
        source_root.rglob("*.png"),
        key=lambda p: p.relative_to(source_root).as_posix(),
    ):
        rel = path.relative_to(source_root)
        if any(part.lower() == "source" for part in rel.parts):
            continue
        if os.path.normcase(str(path)) in layer_keys:
            continue
        found.append((path, rel.as_posix()))
    return found


def plan_standalone(
    pairs: list[tuple[Path, str]], target_height: int
) -> list[dict[str, Any]]:
    planned: list[dict[str, Any]] = []
    for path, rel in pairs:
        width, height = read_png_size(path)
        if height <= target_height:
            planned.append(
                {
                    "rel_path": rel,
                    "src_path": str(path),
                    "src_size": [width, height],
                    "out_size": None,
                    "skip": True,
                    "reason": f"height {height} <= target {target_height}",
                }
            )
            continue
        out_w, out_h = target_size(width, height, target_height)
        planned.append(
            {
                "rel_path": rel,
                "src_path": str(path),
                "src_size": [width, height],
                "out_size": [out_w, out_h],
                "skip": False,
                "reason": "",
            }
        )
    return planned


def _standalone_task(
    item: dict[str, Any],
    output_root: Path,
    target_height: int,
    dither: bool,
    seed: int,
    compress_level: int,
) -> dict[str, Any]:
    out_rel = str(item["rel_path"])
    return {
        "kind": "standalone",
        "src_path": str(item["src_path"]),
        "dst_path": str(output_root / Path(out_rel)),
        "rel_path": out_rel,
        "out_rel": out_rel,
        "target_height": target_height,
        "out_size": item["out_size"],
        "dither": dither,
        "seed": seed,
        "compress_level": compress_level,
    }


# ---------------------------------------------------------------------------
# Output verification
# ---------------------------------------------------------------------------


def expected_outputs(
    plans: list[CharacterPlan], standalone: list[dict[str, Any]]
) -> list[tuple[str, tuple[int, int]]]:
    expected: list[tuple[str, tuple[int, int]]] = []
    for plan in plans:
        for layer in plan.layers:
            expected.append((f"{plan.rel_folder}/{layer.name}", plan.out_size))
    for item in standalone:
        if not item["skip"] and item["out_size"] is not None:
            expected.append((str(item["rel_path"]), tuple(item["out_size"])))
    return expected


def _digest_map(manifest: dict[str, Any] | None) -> dict[str, str]:
    digests: dict[str, str] = {}
    if not manifest:
        return digests
    for plan in manifest.get("characters", []):
        if not isinstance(plan, dict):
            continue
        for layer in plan.get("layers", []):
            if isinstance(layer, dict):
                rel = layer.get("out_rel")
                digest = layer.get("sha256")
                if isinstance(rel, str) and isinstance(digest, str):
                    digests[rel] = digest
    for item in manifest.get("standalone", []):
        if isinstance(item, dict):
            rel = item.get("out_rel")
            digest = item.get("sha256")
            if isinstance(rel, str) and isinstance(digest, str):
                digests[rel] = digest
    return digests


def verify_outputs(
    plans: list[CharacterPlan],
    standalone: list[dict[str, Any]],
    output_root: Path,
    manifest: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """Check every expected output's PNG size (and digest when known)."""
    digests = _digest_map(manifest)
    problems: list[str] = []
    checked = 0
    for rel, size in expected_outputs(plans, standalone):
        path = output_root / Path(rel)
        if not path.is_file():
            problems.append(f"missing output {rel}")
            continue
        try:
            actual = read_png_size(path)
        except Exception as exc:  # noqa: BLE001 - report, do not abort
            problems.append(f"unreadable output {rel}: {exc}")
            continue
        if actual != (int(size[0]), int(size[1])):
            problems.append(
                f"size mismatch {rel}: {actual[0]}x{actual[1]} != "
                f"{int(size[0])}x{int(size[1])}"
            )
            continue
        expected_digest = digests.get(rel)
        if expected_digest and sha256_file(path) != expected_digest:
            problems.append(f"sha256 mismatch {rel}")
            continue
        checked += 1
    return {
        "ok": not problems,
        "checked": checked,
        "expected": len(expected_outputs(plans, standalone)),
        "problems": problems,
    }


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------


def _memory_estimate(tasks: list[dict[str, Any]]) -> float:
    """Rough peak bytes per job (float64 source plane + output buffers)."""
    peak = 0
    for task in tasks:
        try:
            in_w, in_h = read_png_size(Path(task["src_path"]))
        except Exception:
            continue
        out_w, out_h = int(task["out_size"][0]), int(task["out_size"][1])
        peak = max(peak, in_w * in_h * 8 * 2 + out_w * out_h * 8 * 4)
    return float(peak)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Render sub-pixel layer alignments to an exact target height."
    )
    parser.add_argument("--source-root", default="upscaled-trimmed-asset")
    parser.add_argument("--output-root", default="upscaled-trimmed-asset-2280")
    parser.add_argument("--alignment", default="_layer_alignment.toml")
    parser.add_argument("--target-height", type=int, default=2280)
    parser.add_argument(
        "--dither",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="triangular +/-1 LSB RGB dither (default: on)",
    )
    parser.add_argument("--seed", type=int, default=0)
    parser.add_argument("--jobs", type=int, default=None)
    parser.add_argument("--compress-level", type=int, default=1)
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--verify-only", action="store_true")
    parser.add_argument("--skip-integrity", action="store_true")
    parser.add_argument("--selftest", action="store_true")
    return parser


def _utc_now() -> str:
    return _dt.datetime.now(_dt.timezone.utc).replace(microsecond=0).isoformat()


def _load_manifest(path: Path) -> dict[str, Any] | None:
    if not path.is_file():
        return None
    try:
        with open(path, "r", encoding="utf-8") as fh:
            data = json.load(fh)
    except (OSError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def _resume_standalone(
    task: dict[str, Any], manifest: dict[str, Any] | None = None
) -> dict[str, Any] | None:
    size = task.get("out_size")
    if not size:
        return None
    return _resume_entry(task, (int(size[0]), int(size[1])), manifest)


# ---------------------------------------------------------------------------
# Self-test
# ---------------------------------------------------------------------------


def _selftest() -> int:
    """Render a synthetic fractional-alignment character and verify it."""
    started = time.perf_counter()
    work = Path(tempfile.mkdtemp(prefix="render-aligned-selftest-"))
    try:
        source_root = work / "source-assets"
        output_root = work / "output-228"
        folder = source_root / "Test Faction" / "Test Character"
        folder.mkdir(parents=True)

        specs = [
            # name, width, height, dx, dy, scale
            ("image-c0.png", 300, 340, 9.6, 4.0, 1.0),
            ("image-c3.png", 320, 360, -23.4, 7.6, 0.96),
            ("image-c6.png", 280, 330, 12.7, -3.2, 0.98),
        ]
        # The layer content fills the whole image: a trimmed game layer has
        # alpha at its own edges, so the only padding is the shared canvas
        # outside a layer's image bounds (the fringe case under test).
        patch_w, patch_h = 40, 32
        patches: list[tuple[str, int, int]] = []
        for name, width, height, _dx, _dy, _scale in specs:
            rgba = np.full((height, width, 4), 255, dtype=np.uint8)
            px0 = width // 2 - patch_w // 2
            py0 = height // 2 - patch_h // 2
            rgba[py0:py0 + patch_h, px0:px0 + patch_w, 1] = 0
            rgba[py0:py0 + patch_h, px0:px0 + patch_w, 2] = 0
            write_png_atomic(folder / name, rgba, icc=None, compress_level=1)
            patches.append((name, px0, py0))

        alignment = work / "alignment.toml"
        lines = ["# selftest alignment"]
        for name, _width, _height, dx, dy, scale in specs:
            lines += [
                "",
                "[[layer]]",
                f'path = "Test Faction/Test Character/{name}"',
                f"dx = {dx}",
                f"dy = {dy}",
                f"scale = {scale}",
            ]
        alignment.write_text("\n".join(lines) + "\n", encoding="utf-8")

        transforms = load_alignment(alignment)
        target_height = 228

        # Independent geometry from the specification formulas.
        min_h = min(height for _n, _w, height, _dx, _dy, _s in specs)
        v_scale = [(min_h / height) * scale for _n, _w, height, _dx, _dy, scale in specs]
        vx0 = [dx for _n, _w, _h, dx, _dy, _s in specs]
        vx1 = [dx + width * vs for (n, width, h, dx, dy, s), vs in zip(specs, v_scale)]
        vy0 = [dy for _n, _w, _h, _dx, dy, _s in specs]
        vy1 = [dy + height * vs for (n, w, height, dx, dy, s), vs in zip(specs, v_scale)]
        x_min, x_max = min(vx0), max(vx1)
        y_min, y_max = max(vy0), min(vy1)
        view_w, view_h = x_max - x_min, y_max - y_min
        out_scale = target_height / view_h
        expected_w = max(1, round(view_w * out_scale))

        plans = [plan_character(folder, source_root, transforms, target_height)]
        plan = plans[0]
        failures: list[str] = []

        def check(condition: bool, message: str) -> None:
            if not condition:
                failures.append(message)

        check(view_w > 0.0 and view_h > 0.0, "synthetic canvas is degenerate")
        check(plan.out_size == (expected_w, target_height),
              f"plan size {plan.out_size} != expected {(expected_w, target_height)}")
        check(all(abs(a - b) < 1e-9 for a, b in zip(
            (plan.view_x_min, plan.view_x_max, plan.view_y_min, plan.view_y_max),
            (x_min, x_max, y_min, y_max))), "plan viewer bounds differ from expected")
        for layer, vs, total in zip(plan.layers, v_scale, [v * out_scale for v in v_scale]):
            check(abs(layer.v_scale - vs) < 1e-12, f"{layer.rel_path}: viewer scale mismatch")
            check(abs(layer.total_scale - total) < 1e-12, f"{layer.rel_path}: total scale mismatch")
            check(layer.total_scale <= 1.0, f"{layer.rel_path}: upscale guard")

        before = {p.relative_to(source_root).as_posix(): sha256_file(p) for p in folder.glob("*.png")}

        # The alignment measurements use dither=False: +/-1 LSB dither noise is
        # intentional and would only blur a centroid test.  The dither path is
        # smoked separately below.
        tasks = [
            _layer_task(plan, layer, source_root, output_root, False, 0, 1)
            for layer in plan.layers
        ]
        entries = [_render_layer_task(task) for task in tasks]
        check(len(entries) == 3, f"expected 3 rendered layers, got {len(entries)}")

        outputs: dict[str, Any] = {}
        for entry in entries:
            out_path = output_root / Path(str(entry["out_rel"]))
            size = read_png_size(out_path)
            check(size == plan.out_size,
                  f"{entry['out_rel']}: size {size} != {plan.out_size}")
            check(size[1] == target_height,
                  f"{entry['out_rel']}: height {size[1]} != {target_height}")
            outputs[str(entry["rel_path"])] = read_source(out_path)

        for (name, px0, py0), layer, vs in zip(patches, plan.layers, v_scale):
            rel = f"{plan.rel_folder}/{name}"
            image = outputs.get(rel)
            if image is None:
                failures.append(f"{rel}: missing rendered output")
                continue
            rgb = image.rgb
            height, width = rgb.shape[:2]
            # Linear light turns the red patch into an exact coverage plane
            # (R_linear = 1 over white and red content, G_linear = 0 only in
            # the patch), so the centroid is not biased by sRGB encoding.
            linear_rgb = srgb_to_linear(np.clip(rgb, 0.0, 1.0))
            weight = np.clip(
                linear_rgb[:, :, 0] - linear_rgb[:, :, 1], 0.0, None
            )
            total = float(weight.sum())
            if total <= 0.0:
                failures.append(f"{rel}: feature patch vanished")
                continue
            cx = float((weight * np.arange(width, dtype=np.float64)[None, :]).sum() / total)
            cy = float((weight * np.arange(height, dtype=np.float64)[:, None]).sum() / total)
            viewer_x = layer.transform.dx + vs * (px0 + patch_w / 2.0)
            viewer_y = layer.transform.dy + vs * (py0 + patch_h / 2.0)
            expected_cx = (viewer_x - x_min) * out_scale - 0.5
            expected_cy = (viewer_y - y_min) * out_scale - 0.5
            check(abs(cx - expected_cx) <= 0.25,
                  f"{rel}: x centroid {cx:.4f} != {expected_cx:.4f}")
            check(abs(cy - expected_cy) <= 0.25,
                  f"{rel}: y centroid {cy:.4f} != {expected_cy:.4f}")

            alpha = image.alpha
            edge = (alpha > 0.05) & (alpha < 0.95)
            if not edge.any():
                failures.append(f"{rel}: no partially covered pixels to fringe-test")
            else:
                red = rgb[:, :, 0][edge]
                check(float(red.min()) >= 0.9,
                      f"{rel}: black fringe on padded edge (min R {float(red.min()):.3f})")

        # Dither path smoke test: same geometry, +/-1 LSB noise only.
        dither_task = _layer_task(
            plan, plan.layers[0], source_root, output_root / "dither-check", True, 0, 1
        )
        dither_entry = _render_layer_task(dither_task)
        dither_image = read_source(
            output_root / "dither-check" / Path(str(dither_entry["out_rel"]))
        )
        check(
            (int(dither_image.size[0]), int(dither_image.size[1])) == plan.out_size,
            f"dithered size {dither_image.size} != {plan.out_size}",
        )
        dither_edge = (dither_image.alpha > 0.05) & (dither_image.alpha < 0.95)
        if dither_edge.any():
            check(
                float(dither_image.rgb[:, :, 0][dither_edge].min()) >= 0.9,
                "dither introduced a black fringe on the padded edge",
            )

        after = {p.relative_to(source_root).as_posix(): sha256_file(p) for p in folder.glob("*.png")}
        check(before == after, "source files were modified by the renderer")

        if failures:
            for message in failures:
                print(f"selftest: FAIL: {message}", file=sys.stderr)
            return 1
        print(
            "selftest: PASS "
            f"(out={plan.out_size[0]}x{plan.out_size[1]}, "
            f"fractional dx/negative dx/scale<1, no fringe, sources untouched, "
            f"{time.perf_counter() - started:.2f}s)"
        )
        return 0
    finally:
        import shutil

        shutil.rmtree(work, ignore_errors=True)


# ---------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if args.selftest:
        return _selftest()

    started = time.perf_counter()
    source_root = Path(args.source_root).resolve()
    output_root = Path(args.output_root).resolve()
    alignment_path = Path(args.alignment)
    target_height = int(args.target_height)

    if target_height <= 0:
        print(
            f"error: target height must be a positive integer, got {target_height}",
            file=sys.stderr,
        )
        return 2
    if not source_root.is_dir():
        print(f"error: source root not found: {source_root}", file=sys.stderr)
        return 2
    if source_output_conflict(source_root, output_root):
        print(
            f"error: output root {output_root} conflicts with source root "
            f"{source_root} (source is read-only)",
            file=sys.stderr,
        )
        return 2
    if not alignment_path.is_file():
        print(f"error: alignment file not found: {alignment_path}", file=sys.stderr)
        return 2

    transforms = load_alignment(alignment_path)
    complete, incomplete = discover(source_root)
    if incomplete:
        print(
            f"warning: {len(incomplete)} incomplete character folder(s) ignored "
            "(their PNGs are treated as standalone)",
            file=sys.stderr,
        )

    plans = [
        plan_character(folder, source_root, transforms, target_height)
        for folder in complete
    ]
    standalone = plan_standalone(find_standalone_pngs(source_root, complete), target_height)
    to_downscale = [item for item in standalone if not item["skip"]]

    jobs, job_info = choose_jobs(args.jobs)
    existing_manifest = _load_manifest(output_root / MANIFEST_NAME)

    if args.dry_run:
        layer_tasks = [
            _layer_task(plan, layer, source_root, output_root, args.dither, args.seed,
                        args.compress_level)
            for plan in plans
            for layer in plan.layers
        ]
        standalone_tasks = [
            _standalone_task(item, output_root, target_height, args.dither, args.seed,
                             args.compress_level)
            for item in to_downscale
        ]
        resumable = 0
        for task in layer_tasks:
            if _resume_entry(task, tuple(task["out_size"]), existing_manifest) is not None:
                resumable += 1
        for task in standalone_tasks:
            if _resume_standalone(task, existing_manifest) is not None:
                resumable += 1
        peak_gib = _memory_estimate(layer_tasks + standalone_tasks) / GiB
        print(f"dry run: source={source_root} output={output_root}")
        print(f"alignment: {alignment_path}")
        print(
            f"characters: {len(plans)} ({sum(len(p.layers) for p in plans)} layers) "
            f"-> exact height {target_height}"
        )
        if plans:
            heights = {plan.out_size[1] for plan in plans}
            widths = [plan.out_size[0] for plan in plans]
            print(
                f"output heights: {sorted(heights)}; widths "
                f"{min(widths)}..{max(widths)}"
            )
            sample = plans[0]
            print(
                f"sample: {sample.rel_folder} -> "
                f"{sample.out_size[0]}x{sample.out_size[1]} "
                f"(view {sample.view_x_max - sample.view_x_min:.2f}x"
                f"{sample.view_y_max - sample.view_y_min:.2f})"
            )
        print(
            f"standalone: {len(standalone)} png(s), {len(to_downscale)} to downscale, "
            f"{len(standalone) - len(to_downscale)} already <= target"
        )
        print(
            f"resumable outputs: {resumable} of "
            f"{len(layer_tasks) + len(standalone_tasks)}"
        )
        print(
            f"jobs: {min(jobs, max(1, len(layer_tasks) + len(standalone_tasks)))} "
            f"(estimated peak {peak_gib:.2f} GiB/job); no files written"
        )
        return 0

    if args.verify_only:
        manifest = _load_manifest(output_root / MANIFEST_NAME)
        result = verify_outputs(plans, standalone, output_root, manifest)
        print(
            f"verify-only: {result['checked']}/{result['expected']} outputs ok, "
            f"{len(result['problems'])} problem(s)"
        )
        for problem in result["problems"]:
            print(f"  {problem}", file=sys.stderr)
        return 0 if result["ok"] else 1

    output_root.mkdir(parents=True, exist_ok=True)

    before: dict[str, Any] | None = None
    if not args.skip_integrity:
        print(f"hashing source tree {source_root} ...", file=sys.stderr, flush=True)
        before = hash_tree(source_root)
        write_manifest_atomic(output_root / BEFORE_HASHES_NAME, before)

    layer_tasks: list[dict[str, Any]] = []
    for plan in plans:
        for layer in plan.layers:
            layer_tasks.append(
                _layer_task(plan, layer, source_root, output_root, args.dither,
                            args.seed, args.compress_level)
            )
    standalone_tasks = [
        _standalone_task(item, output_root, target_height, args.dither, args.seed,
                         args.compress_level)
        for item in to_downscale
    ]

    layer_entries: list[dict[str, Any]] = []
    pending_layers: list[dict[str, Any]] = []
    for task in layer_tasks:
        resumed = _resume_entry(task, tuple(task["out_size"]), existing_manifest)
        if resumed is not None:
            layer_entries.append(resumed)
        else:
            pending_layers.append(task)
    standalone_entries: list[dict[str, Any]] = []
    pending_standalone: list[dict[str, Any]] = []
    for task in standalone_tasks:
        resumed = _resume_standalone(task, existing_manifest)
        if resumed is not None:
            standalone_entries.append(resumed)
        else:
            pending_standalone.append(task)

    print(
        f"characters={len(plans)} layers={len(layer_tasks)} "
        f"(resume {len(layer_entries)}) standalone={len(standalone_tasks)} "
        f"(resume {len(standalone_entries)})",
        file=sys.stderr,
    )
    if pending_layers:
        layer_entries.extend(_run_tasks(pending_layers, jobs, _render_layer_task))
    if pending_standalone:
        standalone_entries.extend(
            _run_tasks(pending_standalone, jobs, _downscale_task)
        )
    layer_entries.sort(key=lambda entry: str(entry["out_rel"]))
    standalone_entries.sort(key=lambda entry: str(entry["out_rel"]))

    # Attach geometry to each layer entry in a stable order.
    layer_by_rel = {str(entry["out_rel"]): entry for entry in layer_entries}
    characters_payload: list[dict[str, Any]] = []
    for plan in plans:
        payload = plan.as_dict()
        for layer_payload in payload["layers"]:
            entry = layer_by_rel.get(layer_payload["out_rel"])
            if entry is not None:
                layer_payload["sha256"] = entry["sha256"]
                layer_payload["resumed"] = bool(entry["resumed"])
                layer_payload["seconds"] = entry["seconds"]
        characters_payload.append(payload)

    skipped_payload = [
        {key: item[key] for key in ("rel_path", "src_size", "reason")}
        for item in standalone
        if item["skip"]
    ]
    integrity: dict[str, Any]
    if before is None:
        integrity = {"skipped": True, "identical": None, "problems": []}
        compare_ok = True
    else:
        print(f"hashing source tree {source_root} again ...", file=sys.stderr, flush=True)
        after = hash_tree(source_root)
        write_manifest_atomic(output_root / AFTER_HASHES_NAME, after)
        comparison = compare_source_trees(before, after)
        compare_ok = bool(comparison["identical"])
        integrity = {
            "skipped": False,
            "identical": compare_ok,
            "before": BEFORE_HASHES_NAME,
            "after": AFTER_HASHES_NAME,
            "files_compared": comparison["files_compared"],
            "before_png_count": comparison["before_png_count"],
            "after_png_count": comparison["after_png_count"],
            "before_total_bytes": comparison["before_total_bytes"],
            "after_total_bytes": comparison["after_total_bytes"],
            "mismatches": comparison["mismatches"][:50],
        }
        if not compare_ok:
            print(
                f"error: source tree changed during the run "
                f"({len(comparison['mismatches'])} mismatch(es))",
                file=sys.stderr,
            )

    wall_seconds = round(time.perf_counter() - started, 3)
    manifest: dict[str, Any] = {
        "generated_at": _utc_now(),
        "method": METHOD,
        "source_root": _posix(source_root),
        "output_root": _posix(output_root),
        "alignment": _posix(alignment_path),
        "target_height": target_height,
        "dither": bool(args.dither),
        "seed": int(args.seed),
        "compress_level": int(args.compress_level),
        "jobs": int(jobs),
        "job_info": job_info,
        "counts": {
            "characters": len(plans),
            "aligned_layers": len(layer_tasks),
            "aligned_resumed": sum(1 for e in layer_entries if e["resumed"]),
            "standalone": len(standalone),
            "standalone_downscaled": len(standalone_tasks),
            "standalone_resumed": sum(1 for e in standalone_entries if e["resumed"]),
            "standalone_skipped": len(skipped_payload),
        },
        "characters": characters_payload,
        "standalone": standalone_entries,
        "standalone_skipped": skipped_payload,
        "integrity": integrity,
        "verification": None,
        "wall_seconds": wall_seconds,
    }
    # Verify against the manifest just built above so every SHA-256 digest is
    # checked, not only the PNG sizes.
    verification = verify_outputs(plans, standalone, output_root, manifest)
    manifest["verification"] = verification
    for problem in verification["problems"]:
        print(f"output problem: {problem}", file=sys.stderr)
    write_manifest_atomic(output_root / MANIFEST_NAME, manifest)

    ok = bool(verification["ok"]) and compare_ok
    print(
        f"{'done' if ok else 'FAILED'}: {len(characters_payload)} characters, "
        f"{len(layer_entries)} aligned layers, {len(standalone_entries)} standalone; "
        f"verification {verification['checked']}/{verification['expected']}; "
        f"source_identical={integrity['identical']}; {wall_seconds}s"
    )
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
