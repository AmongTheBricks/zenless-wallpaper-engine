"""Alpha handling: the AAA model path.

Alpha is NEVER linearised and NEVER binarised.  The coverage plane is:

1. replicated to three identical channels (AAA),
2. run through the same x4 backend exactly once (``passes=1``),
3. collapsed back to one grey plane with the plain arithmetic mean of the
   three channels (accumulated in float64, stored as float32),
4. resolved with the exact-area resampler (identity when the target is the
   native model output),
5. clamped to ``[0, 1]``.

There is no hybrid hard-mask blend, no guided-filter refinement and no binary
re-assert: exterior/interior extremes are measured for reporting only, so the
mask stays soft.
"""

from __future__ import annotations

import numpy as np
from PIL import Image, ImageFilter

from .errors import Sr6kJobError
from .io_png import nearest_index_map

#: Metadata label for the alpha channel collapse.  Used by both per-layer
#: ``alpha_meta`` and the manifest ``pipeline.alpha`` block so the two can
#: never drift apart.
ALPHA_COLLAPSE = "arithmetic-mean-rgb"


def _nearest_alpha(src_alpha: np.ndarray, out_w: int, out_h: int) -> np.ndarray:
    src = np.asarray(src_alpha, dtype=np.float32)
    src_h, src_w = src.shape
    my = nearest_index_map(out_h, src_h)
    mx = nearest_index_map(out_w, src_w)
    return src[np.ix_(my, mx)]


def opaque_alpha(w: int, h: int) -> np.ndarray:
    return np.ones((int(h), int(w)), dtype=np.float32)


def _filter_extreme(
    mask: np.ndarray, operation: ImageFilter.Filter
) -> tuple[np.ndarray, bool]:
    """Apply a 3x3 min filter to a binary source mask.

    Returns ``(filtered_mask, fell_back)``.  ``fell_back`` is true when the
    filter emptied a non-empty mask; the caller then keeps the un-eroded
    nearest behaviour (documented fallback).
    """
    if not mask.any():
        return mask, False
    img = Image.fromarray((mask.astype(np.uint8) * 255), mode="L")
    filtered = np.asarray(img.filter(operation)) > 0
    if not filtered.any():
        return mask, True
    return filtered, False


def _extreme_masks(
    src_alpha: np.ndarray, out_w: int, out_h: int
) -> tuple[np.ndarray, np.ndarray, str]:
    """Conservative interior / exterior masks at output resolution.

    * interior: source ``alpha == 1`` eroded by one source pixel
    * exterior: source ``alpha == 0`` eroded by one source pixel

    Both are nearest-upsampled to the output.  They are a source-native
    statement about where the alpha is unambiguously opaque or transparent.
    If erosion empties a non-empty mask, the un-eroded source mask is used
    instead (documented fallback).

    These masks are used for *reporting only* (:func:`_extreme_stats`); the
    production path never forces either extreme.
    """
    src = np.asarray(src_alpha, dtype=np.float32)
    if src.ndim != 2:
        raise Sr6kJobError(f"_extreme_masks expects 2D alpha, got {src.shape}")
    src_h, src_w = src.shape
    interior_src = src >= 1.0
    exterior_src = src <= 0.0

    interior_src, fallback_i = _filter_extreme(
        interior_src, ImageFilter.MinFilter(3)
    )
    exterior_src, fallback_e = _filter_extreme(
        exterior_src, ImageFilter.MinFilter(3)
    )

    my = nearest_index_map(out_h, src_h)
    mx = nearest_index_map(out_w, src_w)
    interior = interior_src[np.ix_(my, mx)]
    exterior = exterior_src[np.ix_(my, mx)]
    mode = "nearest-fallback" if (fallback_i or fallback_e) else (
        "conservative-erode1-both"
    )
    return interior, exterior, mode


def _extreme_stats(
    alpha: np.ndarray, src_alpha: np.ndarray, out_w: int, out_h: int
) -> dict:
    """Conservative and full-nearest exterior/interior statistics."""
    interior, exterior, _mode = _extreme_masks(src_alpha, out_w, out_h)
    exterior_max = float(alpha[exterior].max()) if exterior.any() else 0.0
    interior_min = float(alpha[interior].min()) if interior.any() else 1.0

    nearest = _nearest_alpha(src_alpha, out_w, out_h)
    full_exterior = nearest <= 0.0
    full_interior = nearest >= 1.0
    exterior_max_full = (
        float(alpha[full_exterior].max()) if full_exterior.any() else 0.0
    )
    interior_min_full = (
        float(alpha[full_interior].min()) if full_interior.any() else 1.0
    )
    return {
        "exterior_max": exterior_max,
        "interior_min": interior_min,
        "exterior_max_full": exterior_max_full,
        "interior_min_full": interior_min_full,
    }


def _mask_bbox(mask: np.ndarray) -> tuple[int, int, int, int] | None:
    if not mask.any():
        return None
    rows = np.flatnonzero(mask.any(axis=1))
    cols = np.flatnonzero(mask.any(axis=0))
    return int(rows[0]), int(cols[0]), int(rows[-1]), int(cols[-1])


def _bbox_growth_px_per_side(
    src_alpha: np.ndarray, alpha: np.ndarray
) -> float:
    """Positive bbox growth of ``alpha > 0`` vs the source bbox mapped out."""
    src = np.asarray(src_alpha, dtype=np.float32)
    out_h, out_w = alpha.shape
    out_bbox = _mask_bbox(alpha > 0.0)
    src_bbox = _mask_bbox(src > 0.0)
    if out_bbox is None or src_bbox is None:
        return 0.0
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
    return float(max(0, max(per_side)))


def alpha_via_model(
    src_alpha: np.ndarray,
    backend,
    passes: int,
    out_w: int,
    out_h: int,
    back=None,
    ratio: tuple[float, float] | None = None,
) -> tuple[np.ndarray, dict]:
    """AAA model alpha path.

    ``aaa = repeat(src_alpha, 3)`` is run through the backend ``passes`` times
    (results are averaged).  Each pass is collapsed to grey with the plain
    arithmetic mean of its three channels, accumulated in float64 and stored as
    float32.  The collapsed plane is resolved with the exact 2D area resampler
    and clamped to [0, 1].  Alpha is coverage: no sRGB transfer, no
    linearisation and no binary re-assert is applied anywhere.

    ``back`` is an optional model/backend label used in the metadata; it may be
    a string or an object exposing ``info.kind`` / ``name``.  ``ratio`` is the
    output/source ratio and is recorded for diagnostics.
    """
    src = np.asarray(src_alpha, dtype=np.float32)
    if src.ndim != 2:
        raise Sr6kJobError(f"alpha_via_model expects 2D alpha, got {src.shape}")
    if not np.all(np.isfinite(src)):
        raise Sr6kJobError("alpha_via_model received non-finite source alpha")
    src_h, src_w = src.shape
    n_passes = int(passes)
    if n_passes < 1:
        raise Sr6kJobError(f"alpha_via_model passes must be >= 1, got {passes}")

    forward = getattr(backend, "forward", None)
    if not callable(forward):
        forward = getattr(backend, "upscale", None)
    if not callable(forward):
        raise Sr6kJobError(
            "alpha_via_model backend has neither forward() nor upscale()"
        )

    aaa = np.repeat(src[:, :, None], 3, axis=2)
    acc: np.ndarray | None = None
    for _ in range(n_passes):
        out = np.asarray(forward(aaa), dtype=np.float32)
        if out.ndim != 3 or out.shape[2] != 3:
            raise Sr6kJobError(
                f"alpha model returned shape {out.shape}, expected HxWx3"
            )
        if out.shape[0] % src_h or out.shape[1] % src_w:
            raise Sr6kJobError(
                f"alpha model output {out.shape[1]}x{out.shape[0]} is not an "
                f"integer multiple of source {src_w}x{src_h}"
            )
        if not np.all(np.isfinite(out)):
            raise Sr6kJobError("alpha model produced non-finite values")
        # Plain arithmetic mean of the three channels, accumulated in float64
        # and stored as float32.  This is NOT integer floor division and NOT
        # luminance weighting.
        plane = (
            out[:, :, 0].astype(np.float64)
            + out[:, :, 1].astype(np.float64)
            + out[:, :, 2].astype(np.float64)
        ) / 3.0
        plane = plane.astype(np.float32)
        del out
        acc = plane if acc is None else acc + plane
        del plane
    if acc is None:  # pragma: no cover - guarded by n_passes
        raise Sr6kJobError("alpha_via_model produced no output")
    plane = (acc / np.float32(n_passes)).astype(np.float32)
    del acc

    # Exact area resolve on the coverage plane itself.  ``resolve_to_target``
    # is the 3-channel wrapper around the same axis resampler; applying the
    # axis resampler directly to 2D coverage avoids a needless 3x allocation
    # and is numerically identical for a single plane.
    from .resample import area_resample_1d

    vertical = area_resample_1d(plane, 0, int(out_h))
    resolved = area_resample_1d(vertical, 1, int(out_w))
    del vertical, plane
    alpha = np.clip(resolved, 0.0, 1.0).astype(np.float32)
    if not np.all(np.isfinite(alpha)):
        raise Sr6kJobError("alpha model resolve produced non-finite values")

    stats = _extreme_stats(alpha, src, out_w, out_h)
    label = None
    if isinstance(back, str):
        label = back
    elif back is not None:
        label = getattr(getattr(back, "info", None), "kind", None) or getattr(
            back, "name", None
        )
    if not label:
        label = getattr(getattr(backend, "info", None), "kind", None) or getattr(
            backend, "name", None
        )
    band_pixels = int(np.count_nonzero((alpha > 0.0) & (alpha < 1.0)))
    meta = {
        "guide": "aaa-model",
        "passes": n_passes,
        "collapse": ALPHA_COLLAPSE,
        "model": label or "unknown",
        "upscale": "model-aaa",
        "resolve": "exact-area-2d-coverage",
        "alpha_linearised": False,
        "binary": False,
        "ratio": [float(v) for v in ratio] if ratio is not None else None,
        "band_pixels": band_pixels,
        "bbox_growth_px_per_side": _bbox_growth_px_per_side(src, alpha),
        **stats,
    }
    return alpha, meta
