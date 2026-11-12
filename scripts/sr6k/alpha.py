"""Alpha handling.

Alpha is NEVER sent through the generative model and NEVER linearised.  It is
reconstructed by:

1. a coarse float resize of the source alpha (HAMMING by default),
2. a narrow band around the 0<alpha<1 ramp,
3. a guided-filter refinement of the band,
4. re-assertion of exact 0 / 1 in the exterior / interior.
"""

from __future__ import annotations

import numpy as np
from PIL import Image, ImageFilter

from .errors import Sr6kConfigError, Sr6kJobError
from .guided import guided_filter
from .io_png import nearest_index_map

_COARSE_FILTERS = {
    "HAMMING": Image.Resampling.HAMMING,
    "LANCZOS": Image.Resampling.LANCZOS,
}


def _check_filter(name: str) -> str:
    key = str(name).upper()
    if key not in _COARSE_FILTERS:
        raise Sr6kConfigError(
            f"unknown coarse alpha filter {name!r}",
            hints=["choose one of: HAMMING, LANCZOS"],
        )
    return key


def coarse_alpha(
    src_alpha: np.ndarray,
    out_w: int,
    out_h: int,
    coarse_filter: str = "HAMMING",
) -> np.ndarray:
    """Pillow mode-F resize of the source alpha to the target size."""
    key = _check_filter(coarse_filter)
    a = np.asarray(src_alpha, dtype=np.float32)
    if a.ndim != 2:
        raise Sr6kJobError(f"coarse_alpha expects 2D alpha, got {a.shape}")
    if not np.all(np.isfinite(a)):
        raise Sr6kJobError("coarse_alpha received non-finite alpha")
    img = Image.fromarray(np.ascontiguousarray(a), mode="F")
    resized = img.resize((int(out_w), int(out_h)), _COARSE_FILTERS[key])
    out = np.asarray(resized, dtype=np.float32)
    return np.clip(out, 0.0, 1.0)


def _nearest_alpha(src_alpha: np.ndarray, out_w: int, out_h: int) -> np.ndarray:
    src = np.asarray(src_alpha, dtype=np.float32)
    src_h, src_w = src.shape
    my = nearest_index_map(out_h, src_h)
    mx = nearest_index_map(out_w, src_w)
    return src[np.ix_(my, mx)]


def band_mask(
    src_alpha: np.ndarray, out_w: int, out_h: int, band_px: int = 3
) -> np.ndarray:
    """Nearest-upsampled alpha in ``(0, 1)``, dilated, excluding exact 0/1."""
    band_px = int(band_px)
    if band_px < 0:
        raise Sr6kJobError(f"band_px must be >= 0, got {band_px}")
    nearest = _nearest_alpha(src_alpha, out_w, out_h)
    inband = (nearest > 0.0) & (nearest < 1.0)
    h, w = inband.shape
    if not inband.any() or band_px == 0:
        return inband

    ys, xs = np.nonzero(inband)
    y0 = max(0, int(ys.min()) - band_px)
    y1 = min(h, int(ys.max()) + band_px + 1)
    x0 = max(0, int(xs.min()) - band_px)
    x1 = min(w, int(xs.max()) + band_px + 1)
    del ys, xs

    crop = inband[y0:y1, x0:x1]
    size = 2 * band_px + 1
    limit = min(crop.shape[0], crop.shape[1])
    if size > limit:
        size = limit if limit % 2 == 1 else max(1, limit - 1)
    if size >= 3:
        img = Image.fromarray((crop.astype(np.uint8) * 255), mode="L")
        img = img.filter(ImageFilter.MaxFilter(size))
        dilated = np.asarray(img) > 0
    else:  # pragma: no cover - tiny images only
        dilated = crop

    band = np.zeros((h, w), dtype=bool)
    band[y0:y1, x0:x1] = dilated
    band &= (nearest > 0.0) & (nearest < 1.0)
    return band


def reassert_extremes(
    alpha: np.ndarray,
    src_alpha: np.ndarray,
    out_w: int,
    out_h: int,
) -> np.ndarray:
    """Force nearest-1 pixels to exactly 1.0 and nearest-0 pixels to 0.0."""
    out = np.array(alpha, dtype=np.float32, copy=True)
    nearest = _nearest_alpha(src_alpha, out_w, out_h)
    interior = nearest >= 1.0
    exterior = nearest <= 0.0
    out[interior] = 1.0
    out[exterior] = 0.0
    return out


def opaque_alpha(w: int, h: int) -> np.ndarray:
    return np.ones((int(h), int(w)), dtype=np.float32)


def reconstruct_alpha(
    src_alpha: np.ndarray,
    out_w: int,
    out_h: int,
    coarse_filter: str = "HAMMING",
    radius: int = 6,
    eps: float = 1e-3,
    band_px: int = 3,
    guide: bool = True,
    guide_luma: np.ndarray | None = None,
) -> tuple[np.ndarray, np.ndarray, dict]:
    """Coarse -> band -> guided refine -> blend -> clamp -> reassert.

    ``guide_luma`` is the display-referred (sRGB encoded, never linearised)
    Rec.709 luma of the final resolved RGB, at ``out_w x out_h``.  When it is
    ``None`` the filter falls back to self-guidance by the coarse alpha.  Alpha
    itself stays in display space throughout.

    Returns ``(alpha, band, meta)``.
    """
    key = _check_filter(coarse_filter)
    coarse = coarse_alpha(src_alpha, out_w, out_h, coarse_filter=key)
    band = band_mask(src_alpha, out_w, out_h, band_px=band_px)
    band_pixels = int(np.count_nonzero(band))

    refined_pixels = 0
    guide_mode = "disabled"
    if band_pixels == 0:
        guide_mode = "no-band"
        blended = coarse
    elif not guide:
        blended = coarse
    else:
        h, w = coarse.shape
        ys, xs = np.nonzero(band)
        pad = int(radius) + 2
        y0 = max(0, int(ys.min()) - pad)
        y1 = min(h, int(ys.max()) + pad + 1)
        x0 = max(0, int(xs.min()) - pad)
        x1 = min(w, int(xs.max()) + pad + 1)
        del ys, xs
        crop = np.ascontiguousarray(coarse[y0:y1, x0:x1])
        if guide_luma is not None:
            gl = np.asarray(guide_luma, dtype=np.float32)
            if gl.shape != (out_h, out_w):
                raise Sr6kJobError(
                    f"guide_luma shape {gl.shape} != {(out_h, out_w)}"
                )
            if not np.all(np.isfinite(gl)):
                raise Sr6kJobError("guide_luma contains non-finite values")
            guide_crop = np.ascontiguousarray(gl[y0:y1, x0:x1])
            refined_crop = guided_filter(guide_crop, crop, radius=radius, eps=eps)
            guide_mode = "rec709-luma-srgb-final"
        else:
            refined_crop = guided_filter(crop, crop, radius=radius, eps=eps)
            guide_mode = "self"
        blended = np.array(coarse, dtype=np.float32, copy=True)
        sub_band = band[y0:y1, x0:x1]
        sub = blended[y0:y1, x0:x1]
        sub[sub_band] = refined_crop[sub_band].astype(np.float32)
        blended[y0:y1, x0:x1] = sub
        refined_pixels = band_pixels

    alpha = np.clip(blended, 0.0, 1.0).astype(np.float32)
    if not np.all(np.isfinite(alpha)):
        raise Sr6kJobError("alpha reconstruction produced non-finite values")
    alpha = reassert_extremes(alpha, src_alpha, out_w, out_h)

    nearest = _nearest_alpha(src_alpha, out_w, out_h)
    exterior = nearest <= 0.0
    interior = nearest >= 1.0
    exterior_max = float(alpha[exterior].max()) if exterior.any() else 0.0
    interior_min = float(alpha[interior].min()) if interior.any() else 1.0

    meta = {
        "coarse_filter": key,
        "radius": int(radius),
        "eps": float(eps),
        "band_px": int(band_px),
        "band_pixels": band_pixels,
        "refined_pixels": int(refined_pixels),
        "exterior_max": exterior_max,
        "interior_min": interior_min,
        "guide": guide_mode,
    }
    return alpha, band, meta
