"""Verification metrics for sr6k.

Hard checks (missing file, size mismatch, sha256 mismatch) are the only things
reported as ``problems[]``.  Alpha (or metric) deviations are soft-mask
reporting only and never abort or fail a run.  Only hard I/O failures raise.
"""

from __future__ import annotations

from pathlib import Path

import numpy as np
from PIL import Image

from .errors import Sr6kJobError
from .io_png import nearest_index_map, read_png_size, sha256_file
from .manifest import entry_output_rel
from .resample import is_auto_target, native_target_size, target_size


def find_layer(
    entries: list[dict],
    character: str,
    layer: str,
    label: str | None = None,
    model: str | None = None,
) -> dict | None:
    """Look up a layer entry keyed on ``(character, layer, label)``.

    ``label`` falls back to ``model``; entries written before ``label``
    existed are matched by their ``model`` field.
    """
    wanted = label if label else model
    fallback: dict | None = None
    for entry in entries:
        if (entry.get("character"), entry.get("layer")) != (character, layer):
            continue
        entry_label = entry.get("label")
        if entry_label:
            if entry_label == wanted:
                return entry
            continue
        # Older schema without ``label``: match on the model name.
        if fallback is None and (wanted is None or entry.get("model") == wanted):
            fallback = entry
    return fallback


def check_layer_entries(
    output_root: str | Path,
    entries: list[dict],
) -> tuple[list[str], dict[str, list[int]]]:
    """Re-check size + sha256 of every output entry in a manifest.

    Handles both manifest schemas (``label`` present or absent).  Returns
    ``(problems, widths)`` where ``widths`` is keyed on
    ``<character>/<layer>/<label>``.
    """
    root = Path(output_root)
    problems: list[str] = []
    widths: dict[str, list[int]] = {}
    for entry in entries:
        character = entry.get("character")
        layer = entry.get("layer")
        label = entry.get("label") or entry.get("model")
        key = f"{character}/{layer}/{label}"
        if entry.get("error"):
            problems.append(f"{key}: recorded error: {entry['error']}")
            continue
        rel = entry_output_rel(entry)
        if not rel:
            problems.append(f"{key}: layer entry has no output path")
            continue
        path = root / rel
        expected = tuple(entry.get("output_size") or entry.get("target_size") or (0, 0))
        ok, actual, problem = check_size(str(path), expected)
        if not ok:
            problems.append(str(problem))
            continue
        digest = entry.get("sha256")
        if digest and sha256_file(path) != digest:
            problems.append(f"sha256 mismatch for {path}: recorded {digest}")
            continue
        widths[key] = [int(actual[0]), int(actual[1])]
    return problems, widths


def _auto_scale(entry: dict) -> int:
    """Model scale used by an ``auto`` run: recorded output_w / source_w."""
    recorded_source = entry.get("source_size") or (0, 0)
    recorded_output = entry.get("output_size") or entry.get("target_size") or (0, 0)
    try:
        rec_src_w = int(recorded_source[0])
        rec_tgt_w = int(recorded_output[0])
    except (IndexError, TypeError, ValueError):
        rec_src_w = rec_tgt_w = 0
    if rec_src_w > 0 and rec_tgt_w > 0:
        scale = int(round(rec_tgt_w / rec_src_w))
        if scale > 0:
            return scale
    try:
        scale = int(entry.get("scale") or 0)
    except (TypeError, ValueError):
        scale = 0
    return scale if scale > 0 else 4


def refresh_source_sizes(
    entries: list[dict],
    source_root: str | Path,
    pipeline: dict | None = None,
) -> int:
    """Recompute ``source_size``/``target_size`` from the source PNGs on disk.

    The source tree can change after a run started (trimmed heights), which
    makes the sizes recorded at planning time stale and turns the merge/verify
    size check into bogus ``size mismatch`` problems.  The expected output size
    is re-derived from the pipeline rule, never from the stale archived ratio:

    * ``target_height == "auto"``: ``(src_w * scale, src_h * scale)`` where
      ``scale`` is the recorded ``output_w / source_w`` ratio (normally 4);
    * ``target_height == T``: ``(round(src_w * T / src_h), T)``.

    Entries whose source is missing or unreadable are left untouched.  Returns
    the number of entries refreshed.
    """
    root = Path(source_root) if source_root else Path()
    pipeline = pipeline or {}
    target_height = pipeline.get("target_height")
    auto = is_auto_target(target_height)
    fixed_height: int | None = None
    if not auto:
        try:
            fixed_height = int(target_height)  # type: ignore[arg-type]
        except (TypeError, ValueError):
            fixed_height = None

    refreshed = 0
    for entry in entries:
        rel = entry.get("rel_path") or entry_output_rel(entry)
        if not rel:
            continue
        try:
            actual = read_png_size(str(root / str(rel)))
        except (Sr6kJobError, OSError):
            continue
        src_w, src_h = int(actual[0]), int(actual[1])
        if src_w <= 0 or src_h <= 0:
            continue
        try:
            if auto:
                width, height = native_target_size(src_w, src_h, _auto_scale(entry))
            elif fixed_height is not None and fixed_height > 0:
                width, height = target_size(src_w, src_h, fixed_height)
            else:
                continue  # unknown pipeline rule: leave the entry untouched
        except Sr6kJobError:
            continue
        entry["source_size"] = [src_w, src_h]
        entry["output_size"] = [int(width), int(height)]
        if "target_size" in entry:
            entry["target_size"] = [int(width), int(height)]
        refreshed += 1
    return refreshed


def check_size(
    path: str, expected_size: tuple[int, int]
) -> tuple[bool, tuple[int, int] | None, str | None]:
    """Header-only size check.  Returns ``(ok, actual, problem)``."""
    try:
        actual = read_png_size(path)
    except Sr6kJobError as exc:
        return False, None, exc.message
    if tuple(actual) != tuple(int(v) for v in expected_size):
        return (
            False,
            actual,
            f"size mismatch for {path}: {actual[0]}x{actual[1]} != "
            f"{expected_size[0]}x{expected_size[1]}",
        )
    return True, actual, None


def _nearest(src_alpha: np.ndarray, out_w: int, out_h: int) -> np.ndarray:
    src_h, src_w = src_alpha.shape
    my = nearest_index_map(out_h, src_h)
    mx = nearest_index_map(out_w, src_w)
    return src_alpha[np.ix_(my, mx)]


def _widths_along(a: np.ndarray, lo: int, hi: int) -> list[int]:
    lo_mask = a >= lo
    hi_mask = a >= hi
    if not hi_mask.any():
        return []
    has_hi = hi_mask.any(axis=1)
    first_lo = lo_mask.argmax(axis=1)
    first_hi = hi_mask.argmax(axis=1)
    widths = first_hi[has_hi].astype(np.int64) - first_lo[has_hi].astype(np.int64) + 1
    return [int(v) for v in widths]


def ramp_widths(alpha_u8: np.ndarray, lo: int = 64, hi: int = 192) -> list[int]:
    """Widths (px) of every ``lo -> hi`` crossing, scanning rows and columns."""
    a = np.asarray(alpha_u8)
    if a.ndim != 2:
        raise Sr6kJobError(f"ramp_widths expects 2D alpha, got {a.shape}")
    widths = _widths_along(a, lo, hi)
    widths.extend(_widths_along(np.ascontiguousarray(a.T), lo, hi))
    return widths


def _mask_bbox(mask: np.ndarray) -> tuple[int, int, int, int] | None:
    if not mask.any():
        return None
    rows = np.flatnonzero(mask.any(axis=1))
    cols = np.flatnonzero(mask.any(axis=0))
    return int(rows[0]), int(cols[0]), int(rows[-1]), int(cols[-1])


def silhouette_metrics(
    alpha_u8: np.ndarray,
    src_alpha: np.ndarray | None = None,
    out_w: int | None = None,
    out_h: int | None = None,
) -> dict:
    a = np.asarray(alpha_u8)
    if a.ndim != 2:
        raise Sr6kJobError(f"silhouette_metrics expects 2D alpha, got {a.shape}")
    height, width = a.shape
    out_w = int(out_w) if out_w is not None else width
    out_h = int(out_h) if out_h is not None else height

    widths = ramp_widths(a)
    if widths:
        median = float(np.median(widths))
        p90 = float(np.percentile(widths, 90))
    else:
        median = 0.0
        p90 = 0.0

    exterior_max = 0
    growth = 0.0
    if src_alpha is not None:
        src = np.asarray(src_alpha, dtype=np.float32)
        nearest = _nearest(src, out_w, out_h)
        exterior = nearest <= 0.0
        if exterior.any():
            exterior_max = int(a[exterior].max())

        out_bbox = _mask_bbox(a > 0)
        src_bbox = _mask_bbox(src > 0.0)
        if out_bbox is not None and src_bbox is not None:
            y0, x0, y1, x1 = src_bbox
            my = nearest_index_map(out_h, src.shape[0])
            mx = nearest_index_map(out_w, src.shape[1])
            mapped_y0 = int(np.searchsorted(my, y0, side="left"))
            mapped_y1 = int(np.searchsorted(my, y1, side="right")) - 1
            mapped_x0 = int(np.searchsorted(mx, x0, side="left"))
            mapped_x1 = int(np.searchsorted(mx, x1, side="right")) - 1
            oy0, ox0, oy1, ox1 = out_bbox
            per_side = [
                oy0 - mapped_y0,
                ox0 - mapped_x0,
                mapped_y1 - oy1,
                mapped_x1 - ox1,
            ]
            growth = float(max(0, max(per_side)))

    return {
        "bbox_growth_px_per_side": growth,
        "exterior_max_u8": exterior_max,
        "ramp_width_median_px": median,
        "ramp_width_p90_px": p90,
        "ramp_samples": int(len(widths)),
    }


def check_alpha_invariants(
    alpha_u8: np.ndarray,
    src_alpha: np.ndarray | None = None,
    out_w: int | None = None,
    out_h: int | None = None,
) -> list[str]:
    """Return alpha deviation notes (never raises, never fails a run).

    Reporting-only helper.  The production alpha path is a soft mask: exterior
    and interior extremes are measured, not forced, so the returned strings are
    diagnostics and must not be appended to ``verification.problems``.
    """
    problems: list[str] = []
    a = np.asarray(alpha_u8)
    if a.ndim != 2:
        return [f"alpha is not 2D: shape {a.shape}"]
    if a.size == 0:
        return ["alpha is empty"]
    if src_alpha is not None:
        src = np.asarray(src_alpha, dtype=np.float32)
        h, w = a.shape
        ow = int(out_w) if out_w is not None else w
        oh = int(out_h) if out_h is not None else h
        if (ow, oh) != (w, h):
            problems.append(
                f"alpha size {w}x{h} != target {ow}x{oh}"
            )
            return problems
        nearest = _nearest(src, ow, oh)
        exterior = nearest <= 0.0
        interior = nearest >= 1.0
        if exterior.any():
            exterior_max = int(a[exterior].max())
            if exterior_max > 0:
                problems.append(
                    f"alpha exterior is not fully transparent (max={exterior_max})"
                )
        if interior.any():
            interior_min = int(a[interior].min())
            if interior_min < 255:
                problems.append(
                    f"alpha interior is not fully opaque (min={interior_min})"
                )
        if src.size and float(np.max(src)) > 0.0 and int(a.max()) == 0:
            problems.append("alpha output is fully transparent for a visible source")
    return problems


def compare_reference(
    src_rgb: np.ndarray,
    out_rgb: np.ndarray,
    method: str = "LANCZOS",
) -> dict:
    """Old-path Pillow proxy comparison (only used for ``--metrics reference``)."""
    src = np.asarray(src_rgb, dtype=np.float32)
    out = np.asarray(out_rgb, dtype=np.float32)
    if src.ndim != 3 or src.shape[2] != 3 or out.ndim != 3 or out.shape[2] != 3:
        raise Sr6kJobError("compare_reference expects two HxWx3 images")
    out_h, out_w = out.shape[0], out.shape[1]
    filters = {
        "LANCZOS": Image.Resampling.LANCZOS,
        "BICUBIC": Image.Resampling.BICUBIC,
        "BILINEAR": Image.Resampling.BILINEAR,
        "NEAREST": Image.Resampling.NEAREST,
    }
    key = str(method).upper()
    if key not in filters:
        raise Sr6kJobError(
            f"unknown reference method {method!r}",
            hints=["choose LANCZOS, BICUBIC, BILINEAR or NEAREST"],
        )
    src_u8 = np.clip(np.rint(src * 255.0), 0, 255).astype(np.uint8)
    img = Image.fromarray(src_u8, mode="RGB").resize(
        (int(out_w), int(out_h)), filters[key]
    )
    ref = np.asarray(img, dtype=np.float32) / np.float32(255.0)
    diff = out - ref
    mae = float(np.mean(np.abs(diff)))
    max_abs = float(np.max(np.abs(diff)))
    mse = float(np.mean(diff.astype(np.float64) ** 2))
    if mse <= 0.0:
        psnr = 99.0
    else:
        psnr = min(99.0, float(-10.0 * np.log10(mse)))
    return {
        "method": key,
        "mae": round(mae, 6),
        "max_abs": round(max_abs, 6),
        "psnr_db": round(psnr, 3),
    }
