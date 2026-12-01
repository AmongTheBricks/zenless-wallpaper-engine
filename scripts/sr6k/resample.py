"""Geometry + resampling in linear light.

Area (box) resampling is implemented as an exact piecewise-linear integral of
the source signal (cumulative sum), accumulated in float64.  This is numeric-
ally identical to the dense per-output-pixel overlap matrix but O(n) instead of
O(n * scale) and therefore usable on 6K+ images.

All colour transforms use the exact IEC 61966-2-1 piecewise formulas, never the
2.2 power approximation.
"""

from __future__ import annotations

import numpy as np

from .errors import Sr6kConfigError, Sr6kJobError

_SRGB_LO = 0.04045
_SRGB_LO_LINEAR = 0.0031308


AUTO_TARGET = "auto"


def is_auto_target(value: object) -> bool:
    """``True`` when ``value`` is the literal ``auto`` target-height request."""
    return isinstance(value, str) and value.strip().lower() == AUTO_TARGET


def native_target_size(src_w: int, src_h: int, scale: int) -> tuple[int, int]:
    """Native model output size: both axes multiplied by the model ``scale``."""
    src_w = int(src_w)
    src_h = int(src_h)
    scale = int(scale)
    if src_w <= 0 or src_h <= 0 or scale <= 0:
        raise Sr6kConfigError(
            f"invalid native_target_size inputs src={src_w}x{src_h} scale={scale}"
        )
    return int(src_w * scale), int(src_h * scale)


def target_size(src_w: int, src_h: int, target_h: int) -> tuple[int, int]:
    """Target width by integer rounding of ``src_w * target_h / src_h``."""
    src_w = int(src_w)
    src_h = int(src_h)
    target_h = int(target_h)
    if src_w <= 0 or src_h <= 0 or target_h <= 0:
        raise Sr6kConfigError(
            f"invalid target_size inputs src={src_w}x{src_h} target_h={target_h}"
        )
    width = (src_w * target_h * 2 + src_h) // (2 * src_h)
    return int(width), target_h


def srgb_to_linear(x: np.ndarray) -> np.ndarray:
    """Exact IEC 61966-2-1 sRGB -> linear (float64, segment-masked power).

    The two branches are evaluated into a preallocated output only where they
    apply, which avoids computing both full-size branches; the selected values
    are the same operations (and therefore the same floats) as the ``np.where``
    form.
    """
    x = np.asarray(x, dtype=np.float64)
    if x.ndim == 0:
        return np.where(
            x <= _SRGB_LO, x / 12.92, ((x + 0.055) / 1.055) ** 2.4
        )
    out = np.empty_like(x)
    lo = x <= _SRGB_LO
    hi = ~lo
    np.divide(x, 12.92, out=out, where=lo)
    curve = (x + 0.055) / 1.055
    np.power(curve, 2.4, out=curve, where=hi)
    np.copyto(out, curve, where=hi)
    return out


def linear_to_srgb(x: np.ndarray) -> np.ndarray:
    """Exact IEC 61966-2-1 linear -> sRGB (float64, segment-masked power)."""
    x = np.asarray(x, dtype=np.float64)
    if x.ndim == 0:
        return np.where(
            x <= _SRGB_LO_LINEAR,
            x * 12.92,
            1.055 * np.power(np.maximum(x, 0.0), 1.0 / 2.4) - 0.055,
        )
    out = np.empty_like(x)
    lo = x <= _SRGB_LO_LINEAR
    hi = ~lo
    np.multiply(x, 12.92, out=out, where=lo)
    curve = np.power(np.maximum(x, 0.0), 1.0 / 2.4)
    np.multiply(curve, 1.055, out=curve)
    np.subtract(curve, 0.055, out=curve)
    np.copyto(out, curve, where=hi)
    return out


def luma_srgb(rgb: np.ndarray) -> np.ndarray:
    """Rec.709 luma on display-referred (sRGB encoded) values."""
    a = np.asarray(rgb, dtype=np.float64)
    if a.shape[-1] < 3:
        raise Sr6kJobError(f"luma_srgb needs at least 3 channels, got {a.shape}")
    return 0.2126 * a[..., 0] + 0.7152 * a[..., 1] + 0.0722 * a[..., 2]


def area_axis_weights(out_len: int, in_len: int) -> np.ndarray:
    """Dense per-output-pixel overlap weights, shape ``(out_len, in_len)``."""
    out_len = int(out_len)
    in_len = int(in_len)
    if out_len <= 0 or in_len <= 0:
        raise Sr6kConfigError(f"invalid area_axis_weights {out_len}<-{in_len}")
    if out_len > in_len:
        raise Sr6kConfigError(
            f"area_axis_weights is downscale-only: axis {in_len}->{out_len} "
            f"(ratio {out_len / in_len:.4f})"
        )
    scale = in_len / out_len
    weights = np.zeros((out_len, in_len), dtype=np.float64)
    for i in range(out_len):
        lo = i * scale
        hi = (i + 1) * scale
        j0 = int(np.floor(lo))
        j1 = min(in_len, int(np.ceil(hi)))
        for j in range(j0, j1):
            overlap = min(hi, j + 1.0) - max(lo, float(j))
            if overlap > 0.0:
                weights[i, j] = overlap / scale
    sums = weights.sum(axis=1)
    if not np.all(np.abs(sums - 1.0) <= 1e-6):
        raise Sr6kJobError(
            f"area weight rows do not sum to 1 (max error "
            f"{float(np.max(np.abs(sums - 1.0))):.3e})"
        )
    return weights


def _area_resample_axis0(x: np.ndarray, out_len: int) -> np.ndarray:
    """Resample axis 0 of ``x`` with exact area weights (float64 accumulate)."""
    in_len = x.shape[0]
    scale = in_len / out_len
    bounds = np.arange(out_len + 1, dtype=np.float64) * scale

    k0 = np.floor(bounds[:-1]).astype(np.int64)
    k1 = np.floor(bounds[1:]).astype(np.int64)
    f0 = bounds[:-1] - k0
    f1 = bounds[1:] - k1

    # Numeric safety at the tail: bounds[-1] must equal in_len.
    k0 = np.clip(k0, 0, in_len - 1)
    k1 = np.clip(k1, 0, in_len)
    f0 = np.clip(f0, 0.0, 1.0)
    f1 = np.where(k1 < in_len, np.clip(f1, 0.0, 1.0), 0.0)
    k1_x = np.minimum(k1, in_len - 1)

    rest = x.shape[1:]
    flat = x.reshape(in_len, -1)
    cols = flat.shape[1]
    out_flat = np.empty((out_len, cols), dtype=np.float32)

    # Chunk columns to keep the float64 cumulative sums small.
    chunk = max(1, int(2_000_000 // max(in_len, 1)))
    for c0 in range(0, cols, chunk):
        c1 = min(cols, c0 + chunk)
        block = np.asarray(flat[:, c0:c1], dtype=np.float64)
        integral = np.empty((in_len + 1, block.shape[1]), dtype=np.float64)
        integral[0, :] = 0.0
        np.cumsum(block, axis=0, out=integral[1:, :])

        inner = integral[k1, :] - integral[k0, :]
        right = block[k1_x, :] * f1[:, None]
        left = block[k0, :] * f0[:, None]
        out_flat[:, c0:c1] = ((inner + right - left) / scale).astype(np.float32)

    return out_flat.reshape((out_len,) + rest)


def area_resample_1d(x: np.ndarray, axis: int, out_len: int) -> np.ndarray:
    """Area-resample ``x`` along ``axis`` down to ``out_len`` samples."""
    a = np.asarray(x)
    if a.ndim == 0:
        raise Sr6kJobError("area_resample_1d needs at least 1 dimension")
    axis = int(axis)
    if axis < 0:
        axis += a.ndim
    if not (0 <= axis < a.ndim):
        raise Sr6kJobError(f"axis {axis} out of range for shape {a.shape}")
    in_len = a.shape[axis]
    out_len = int(out_len)
    if out_len <= 0:
        raise Sr6kJobError(f"invalid out_len {out_len}")
    if out_len > in_len:
        raise Sr6kConfigError(
            f"area_resample_1d is downscale-only: axis {axis} "
            f"{in_len}->{out_len} (ratio {out_len / in_len:.4f})"
        )
    if not np.all(np.isfinite(a)):
        raise Sr6kJobError("area_resample_1d received non-finite input")
    if out_len == in_len:
        return a.copy()

    moved = np.moveaxis(a, axis, 0)
    out = _area_resample_axis0(moved, out_len)
    return np.moveaxis(out, 0, axis)


def resolve_to_target(
    rgb_linear: np.ndarray, out_w: int, out_h: int
) -> np.ndarray:
    """Resolve a linear-light image to ``out_w x out_h`` (vertical, horizontal)."""
    arr = np.asarray(rgb_linear)
    if arr.ndim != 3 or arr.shape[2] != 3:
        raise Sr6kJobError(
            f"resolve_to_target expects HxWx3, got {arr.shape}",
        )
    out_w = int(out_w)
    out_h = int(out_h)
    in_h, in_w = arr.shape[0], arr.shape[1]
    if out_h > in_h:
        raise Sr6kConfigError(
            f"vertical axis is downscale-only: {in_h}->{out_h} "
            f"(ratio {out_h / in_h:.4f})"
        )
    if out_w > in_w:
        raise Sr6kConfigError(
            f"horizontal axis is downscale-only: {in_w}->{out_w} "
            f"(ratio {out_w / in_w:.4f})"
        )
    if not np.all(np.isfinite(arr)):
        raise Sr6kJobError("resolve_to_target received non-finite input")

    arr32 = np.ascontiguousarray(arr, dtype=np.float32)
    if out_h == in_h and out_w == in_w:
        return arr32.copy()

    vertical = area_resample_1d(arr32, 0, out_h)
    horizontal = area_resample_1d(vertical, 1, out_w)
    result = np.clip(horizontal, 0.0, 1.0).astype(np.float32)
    if not np.all(np.isfinite(result)):
        raise Sr6kJobError("resolve_to_target produced non-finite output")
    return result


def resolve_rgb(rgb_srgb: np.ndarray, out_w: int, out_h: int) -> np.ndarray:
    """sRGB -> linear -> area resolve -> sRGB."""
    a = np.asarray(rgb_srgb, dtype=np.float32)
    if a.ndim != 3 or a.shape[2] != 3:
        raise Sr6kJobError(f"resolve_rgb expects HxWx3, got {a.shape}")
    if not np.all(np.isfinite(a)):
        raise Sr6kJobError("resolve_rgb received non-finite input")
    out_w = int(out_w)
    out_h = int(out_h)
    if a.shape[0] == out_h and a.shape[1] == out_w:
        # Identity resolve (``--target-height auto``): the area resample is a
        # copy and sRGB -> linear -> sRGB is the identity map, so skip the
        # round trip.  The general path clips to [0, 1] before encoding.
        return np.clip(a, 0.0, 1.0).astype(np.float32)
    linear = srgb_to_linear(np.clip(a, 0.0, 1.0))
    resolved = resolve_to_target(linear, out_w, out_h)
    encoded = linear_to_srgb(resolved)
    return np.clip(encoded, 0.0, 1.0).astype(np.float32)
