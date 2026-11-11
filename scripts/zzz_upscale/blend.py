"""Blur / sharpness mask and the integer-exact soft/sharp blend.

``compute_blur_mask`` returns a *sharpness* weight: ~1 where the source has
fine detail and ~0 where it is out of focus.  ``blend_soft_sharp`` therefore
keeps the model output in detailed regions and the plain Lanczos enlargement
in blurred ones.  Everything here is numpy/Pillow only (no scipy).
"""

from __future__ import annotations

import math

import numpy as np
from PIL import Image

from .config import BLUR_EPS, BLUR_GATE, FEATHER_DIVISOR


def box_blur_gray(a, radius):
    """Separable edge-clamped box blur of a 2-D array, float64 accumulate."""
    arr = np.asarray(a, dtype=np.float32)
    if arr.ndim != 2:
        raise ValueError(f"expected a 2-D array, got shape {arr.shape}")
    radius = int(radius)
    if radius < 1 or arr.size == 0:
        return np.ascontiguousarray(arr, dtype=np.float32)

    def blur_axis(src, r, axis):
        n = src.shape[axis]
        if n == 0 or r < 1:
            return src.astype(np.float64, copy=True)

        # Prefix sums with a leading zero so a window [lo, hi) is one subtract.
        cumulative = np.cumsum(src, axis=axis, dtype=np.float64)
        zeros_shape = list(src.shape)
        zeros_shape[axis] = 1
        cumulative = np.concatenate(
            [np.zeros(zeros_shape, dtype=np.float64), cumulative], axis=axis
        )

        idx = np.arange(n)
        lo = np.maximum(idx - r, 0)
        hi = np.minimum(idx + r, n - 1) + 1
        upper = np.take(cumulative, hi, axis=axis)
        lower = np.take(cumulative, lo, axis=axis)
        counts = (hi - lo).astype(np.float64)
        count_shape = [1, 1]
        count_shape[axis] = n
        return (upper - lower) / counts.reshape(count_shape)

    rows = blur_axis(arr, radius, axis=1)
    out = blur_axis(rows, radius, axis=0)
    return np.ascontiguousarray(out, dtype=np.float32)


def _box_radii_for_sigma(sigma, boxes=3):
    """Kovesi's three-box approximation radii for a Gaussian of ``sigma``."""
    sigma = float(sigma)
    if sigma <= 0.0:
        return [0] * boxes

    w_ideal = math.sqrt((12.0 * sigma * sigma / boxes) + 1.0)
    wl = int(math.floor(w_ideal))
    if wl % 2 == 0:
        wl -= 1
    if wl < 1:
        wl = 1
    wu = wl + 2
    m_ideal = (
        (12.0 * sigma * sigma) - (boxes * wl * wl) - (4 * boxes * wl) - (3 * boxes)
    ) / (-4.0 * wl - 4.0)
    m = int(round(m_ideal))
    sizes = [wl if i < m else wu for i in range(boxes)]
    return [max(0, (size - 1) // 2) for size in sizes]


def gaussian_blur_gray(a, sigma):
    """Approximate a Gaussian blur with three successive box blurs."""
    out = np.asarray(a, dtype=np.float32)
    for radius in _box_radii_for_sigma(sigma):
        out = box_blur_gray(out, radius)
    return np.ascontiguousarray(out, dtype=np.float32)


def smoothstep(x, lo, hi):
    """Classic Hermite smoothstep, float32, clamped to [0, 1]."""
    values = np.asarray(x, dtype=np.float32)
    lo = float(lo)
    hi = float(hi)
    if hi <= lo:
        return np.ascontiguousarray((values >= hi).astype(np.float32))
    t = np.clip((values - lo) / (hi - lo), 0.0, 1.0)
    result = t * t * (3.0 - 2.0 * t)
    return np.ascontiguousarray(result, dtype=np.float32)


def compute_blur_mask(rgb_uint8, window=0, lo=0.25, hi=0.60):
    """Return a float32 HxW sharpness mask in [0, 1].

    The fine/coarse high-frequency ratio is large for detailed pixels and small
    for defocused ones.  ``window`` is the box-averaging window; 0 auto-sizes it
    to roughly 2 % of the shorter side (minimum 9).
    """
    rgb = np.asarray(rgb_uint8)
    if rgb.ndim != 3 or rgb.shape[2] < 3:
        raise ValueError(f"expected an HxWx3 RGB array, got shape {rgb.shape}")
    height, width = rgb.shape[:2]
    if height < 1 or width < 1:
        raise ValueError("empty image")

    red = rgb[:, :, 0].astype(np.float32)
    green = rgb[:, :, 1].astype(np.float32)
    blue = rgb[:, :, 2].astype(np.float32)
    luminance = (0.299 * red) + (0.587 * green) + (0.114 * blue)

    fine_deviation = np.abs(luminance - gaussian_blur_gray(luminance, 1.0))
    coarse_deviation = np.abs(luminance - gaussian_blur_gray(luminance, 6.0))

    shorter = min(height, width)
    if window and int(window) > 0:
        win = int(window)
    else:
        win = max(9, int(round(shorter * 0.02)) | 1)
    if win > shorter:
        win = shorter if shorter % 2 == 1 else shorter - 1
    win = max(1, win)
    radius = (win - 1) // 2

    fine = box_blur_gray(fine_deviation, radius)
    coarse = box_blur_gray(coarse_deviation, radius)
    ratio = fine / (coarse + np.float32(BLUR_EPS))

    mask = smoothstep(ratio, lo, hi) * smoothstep(fine, BLUR_GATE[0], BLUR_GATE[1])
    return np.ascontiguousarray(np.clip(mask, 0.0, 1.0), dtype=np.float32)


def resize_and_feather_mask(mask, tw, th):
    """Resize a float mask to the target geometry and feather its edges."""
    source = np.ascontiguousarray(mask, dtype=np.float32)
    image = Image.fromarray(source, mode="F")
    try:
        resized_img = image.resize((int(tw), int(th)), Image.LANCZOS)
    finally:
        image.close()
    try:
        resized = np.asarray(resized_img, dtype=np.float32)
    finally:
        resized_img.close()

    radius = max(2, int(round(min(int(tw), int(th)) / FEATHER_DIVISOR)))
    feathered = box_blur_gray(resized, radius)
    return np.ascontiguousarray(np.clip(feathered, 0.0, 1.0), dtype=np.float32)


def _image_to_rgb_array(image):
    if isinstance(image, Image.Image):
        if image.mode != "RGB":
            converted = image.convert("RGB")
            try:
                return np.asarray(converted, dtype=np.uint8)
            finally:
                converted.close()
        return np.asarray(image, dtype=np.uint8)
    return np.asarray(image, dtype=np.uint8)


def blend_soft_sharp(soft_img, sharp_img, mask):
    """Integer-math blend of two RGB images through a [0, 1] float mask.

    ``mask == 0`` reproduces ``soft_img`` byte-for-byte and ``mask == 1``
    reproduces ``sharp_img`` byte-for-byte.  Returns a new PIL RGB image.
    """
    soft = _image_to_rgb_array(soft_img)
    sharp = _image_to_rgb_array(sharp_img)
    if soft.shape != sharp.shape:
        raise ValueError(f"soft/sharp shapes differ: {soft.shape} vs {sharp.shape}")
    if soft.ndim != 3 or soft.shape[2] != 3:
        raise ValueError(f"expected HxWx3 RGB images, got {soft.shape}")

    weights = np.rint(np.clip(np.asarray(mask, dtype=np.float32), 0.0, 1.0) * 256.0)
    weights = weights.astype(np.uint16)
    if weights.shape != soft.shape[:2]:
        raise ValueError(
            f"mask shape {weights.shape} does not match image {soft.shape[:2]}"
        )
    weight = weights[:, :, None]

    # All intermediate buffers are uint16 (never a float32 full-image copy).
    soft16 = soft.astype(np.uint16)
    sharp16 = sharp.astype(np.uint16)
    blended = (soft16 * (256 - weight) + sharp16 * weight + np.uint16(128)) >> 8
    return Image.fromarray(blended.astype(np.uint8))


def guided_filter_gray(image, guide, radius, eps):
    """Edge-preserving denoise of a 2-D float image.

    ``guide`` is HxW float32 in [0, 1] (e.g. smooth source luminance / 255).
    Flat guide regions are smoothed; guide edges are preserved. float32 out.
    """
    p = np.ascontiguousarray(np.asarray(image, dtype=np.float32))
    guide = np.ascontiguousarray(np.asarray(guide, dtype=np.float32))
    if p.ndim != 2 or guide.shape != p.shape:
        raise ValueError(f"expected matching 2-D arrays, got {p.shape} and {guide.shape}")
    radius = int(radius)
    eps = float(eps)
    mean_i = box_blur_gray(guide, radius)
    var_i = box_blur_gray(guide * guide, radius) - mean_i * mean_i
    mean_p = box_blur_gray(p, radius)
    cov_ip = box_blur_gray(guide * p, radius) - mean_i * mean_p
    a = cov_ip / (var_i + np.float32(eps))
    b = mean_p - a * mean_i
    out = box_blur_gray(a, radius) * guide + box_blur_gray(b, radius)
    return np.ascontiguousarray(out, dtype=np.float32)


def _triangular_noise(shape, amplitude, seed):
    """Deterministic HxW triangular noise in [-amplitude, amplitude]."""
    height, width = shape
    y = np.arange(height, dtype=np.uint32)[:, None]
    x = np.arange(width, dtype=np.uint32)[None, :]
    def one(offset):
        h = (x * np.uint32(374761393) + y * np.uint32(668265263) + np.uint32(seed + offset))
        h = (h ^ (h >> np.uint32(13))) * np.uint32(1274126177)
        h = h ^ (h >> np.uint32(16))
        return (h & np.uint32(0xFFFF)).astype(np.float32) / np.float32(65535.0)
    return (one(0) - one(7919)) * np.float32(amplitude)


def halo_dither_rgba(image, low=8, high=247, amplitude=1.0, seed=12345):
    """Add deterministic triangular dither to RGBA inside the halo band only.

    Only pixels with ``low <= alpha <= high`` are touched; RGB and alpha each
    move by at most ``ceil(amplitude)`` level(s). Opaque/transparent pixels are
    byte-identical. Returns a new PIL ``RGBA`` image.
    """
    arr = np.array(image.convert("RGBA"), dtype=np.uint8, copy=True)
    alpha = arr[:, :, 3]
    mask = (alpha >= int(low)) & (alpha <= int(high))
    if not mask.any():
        return Image.fromarray(arr)
    noise = _triangular_noise(arr.shape[:2], amplitude, seed)
    rgb = arr[:, :, :3].astype(np.float32) + noise[:, :, None]
    dithered_rgb = np.clip(np.rint(rgb), 0.0, 255.0).astype(np.uint8)
    arr[:, :, :3] = np.where(mask[:, :, None], dithered_rgb, arr[:, :, :3])
    dithered_alpha = np.clip(np.rint(alpha.astype(np.float32) + noise), 0.0, 255.0).astype(np.uint8)
    arr[:, :, 3] = np.where(mask, dithered_alpha, alpha)
    return Image.fromarray(arr)
