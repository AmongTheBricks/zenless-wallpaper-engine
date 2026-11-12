"""Detail protection for intentionally soft / blurred anime artwork.

GAN super-resolution hallucinates texture and adds grain into deliberately flat
regions (depth-of-field backgrounds, glow, soft shading).  This stage builds a
local-variance detail map from the *source* RGB and blends the model output
toward a non-generative Pillow-LANCZOS 4x upsample where the source is flat.
Linework, faces and crisp texture keep the model output.

The detail map is computed at source resolution and bilinearly upsampled to the
native x4 grid.  Everything is float32; no extra 8-bit quantisation is added.
"""

from __future__ import annotations

import numpy as np
from PIL import Image

from .guided import box_mean
from .resample import luma_srgb

DETAIL_WINDOW = 7
DETAIL_LO = 0.15
DETAIL_HI = 0.35

DETAIL_SETTINGS = {
    "enabled": True,
    "window": DETAIL_WINDOW,
    "normalise": "p95 of local luma variance",
    "ramp": [DETAIL_LO, DETAIL_HI],
    "ramp_kind": "smoothstep",
    "fallback": "Pillow mode-F LANCZOS 4x upsample of source RGB",
    "mask_upsample": "Pillow mode-F BILINEAR",
    "rationale": (
        "GAN SR hallucinates texture/grain in intentionally flat or blurred "
        "regions; blending toward interpolation preserves depth-of-field and "
        "avoids AI crunch in backgrounds."
    ),
}


def detail_map(
    src_rgb: np.ndarray,
    window: int = DETAIL_WINDOW,
    lo: float = DETAIL_LO,
    hi: float = DETAIL_HI,
) -> tuple[np.ndarray, dict]:
    """High-detail weight in 0..1 (1 = keep model output).

    Local luma variance over a ``window`` square, normalised by its 95th
    percentile, then smoothstepped through ``lo -> hi``.
    """
    rgb = np.asarray(src_rgb, dtype=np.float32)
    if rgb.ndim != 3 or rgb.shape[2] != 3:
        raise ValueError(f"detail_map expects HxWx3, got {rgb.shape}")
    luma = luma_srgb(np.clip(rgb, 0.0, 1.0)).astype(np.float64)
    radius = max(1, int(window) // 2)
    mean = box_mean(luma, radius)
    mean_sq = box_mean(luma * luma, radius)
    variance = np.maximum(mean_sq - mean * mean, 0.0)

    p95 = float(np.percentile(variance, 95)) if variance.size else 0.0
    if p95 <= 1e-12:
        normalised = np.zeros_like(variance)
    else:
        normalised = np.clip(variance / p95, 0.0, 1.0)

    t = np.clip((normalised - float(lo)) / max(float(hi) - float(lo), 1e-9), 0.0, 1.0)
    smooth = t * t * (3.0 - 2.0 * t)
    blur_ratio = float(np.mean(normalised < float(lo))) if normalised.size else 0.0
    stats = {
        "p95_variance": p95,
        "blur_ratio": blur_ratio,
        "detail_p50": float(np.percentile(normalised, 50)) if normalised.size else 0.0,
        "detail_p95": float(np.percentile(normalised, 95)) if normalised.size else 0.0,
    }
    return smooth.astype(np.float32), stats


def _resize_f32(plane: np.ndarray, out_w: int, out_h: int, resample) -> np.ndarray:
    img = Image.fromarray(np.ascontiguousarray(plane, dtype=np.float32), mode="F")
    return np.asarray(img.resize((int(out_w), int(out_h)), resample), dtype=np.float32)


def upsample_bilinear(mask: np.ndarray, out_w: int, out_h: int) -> np.ndarray:
    return np.clip(
        _resize_f32(mask, out_w, out_h, Image.Resampling.BILINEAR), 0.0, 1.0
    )


def lanczos_upsample_rgb(
    src_rgb: np.ndarray, out_w: int, out_h: int
) -> np.ndarray:
    """Non-generative Pillow LANCZOS upsample in float32 (mode F, no u8 step)."""
    rgb = np.asarray(src_rgb, dtype=np.float32)
    channels = [
        _resize_f32(rgb[:, :, c], out_w, out_h, Image.Resampling.LANCZOS)
        for c in range(3)
    ]
    return np.clip(np.stack(channels, axis=2), 0.0, 1.0)


def protect_detail(
    model_rgb: np.ndarray,
    src_rgb: np.ndarray,
    window: int = DETAIL_WINDOW,
    lo: float = DETAIL_LO,
    hi: float = DETAIL_HI,
) -> tuple[np.ndarray, dict]:
    """Blend the 4x model output toward interpolation in low-detail regions."""
    model = np.asarray(model_rgb, dtype=np.float32)
    if model.ndim != 3 or model.shape[2] != 3:
        raise ValueError(f"protect_detail expects HxWx3 model output, got {model.shape}")
    out_h, out_w = model.shape[0], model.shape[1]

    high, stats = detail_map(src_rgb, window=window, lo=lo, hi=hi)
    high_full = upsample_bilinear(high, out_w, out_h)
    soft_weight = np.clip(1.0 - high_full, 0.0, 1.0).astype(np.float32)
    fallback = lanczos_upsample_rgb(src_rgb, out_w, out_h)

    blended = model * (1.0 - soft_weight[:, :, None]) + fallback * soft_weight[
        :, :, None
    ]
    blended = np.clip(blended, 0.0, 1.0).astype(np.float32)

    settings = dict(DETAIL_SETTINGS)
    settings.update(
        {
            "enabled": True,
            "window": int(window),
            "ramp": [float(lo), float(hi)],
        }
    )
    result_stats = {
        "settings": settings,
        "detail_mask_fraction": float(np.mean(soft_weight > 0.5)),
        "blur_ratio": float(stats["blur_ratio"]),
        "mask_mean": float(np.mean(soft_weight)),
        "p95_variance": float(stats["p95_variance"]),
    }
    return blended, result_stats
