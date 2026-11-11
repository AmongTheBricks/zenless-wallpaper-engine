"""Verification metrics for sr6k.

Alpha (or metric) deviations are reported as ``problems[]`` strings and never
abort a run.  Only hard I/O failures raise.
"""

from __future__ import annotations

import numpy as np
from PIL import Image

from .errors import Sr6kJobError
from .io_png import nearest_index_map, read_png_size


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
    """Return a list of alpha invariant problems (never raises)."""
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
