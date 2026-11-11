"""Self-contained guided filter (He et al.) and box mean.

No scipy / cv2 dependency: box means are computed with float64 integral
images using TRUE per-pixel window counts, so borders are not biased.
"""

from __future__ import annotations

import numpy as np

from .errors import Sr6kJobError


def box_mean(x: np.ndarray, radius: int) -> np.ndarray:
    """Mean over a ``(2*radius+1)`` square window with true border counts."""
    arr = np.asarray(x, dtype=np.float64)
    if arr.ndim != 2:
        raise Sr6kJobError(f"box_mean expects a 2D array, got shape {arr.shape}")
    radius = int(radius)
    if radius < 0:
        raise Sr6kJobError(f"box_mean radius must be >= 0, got {radius}")
    h, w = arr.shape
    if radius == 0:
        return arr.copy()

    ys = np.arange(h)
    xs = np.arange(w)
    y0 = np.maximum(ys - radius, 0)
    y1 = np.minimum(ys + radius + 1, h)
    x0 = np.maximum(xs - radius, 0)
    x1 = np.minimum(xs + radius + 1, w)

    integral = np.zeros((h + 1, w + 1), dtype=np.float64)
    np.cumsum(np.cumsum(arr, axis=0), axis=1, out=integral[1:, 1:])

    total = (
        integral[y1][:, x1]
        - integral[y0][:, x1]
        - integral[y1][:, x0]
        + integral[y0][:, x0]
    )
    counts = (y1 - y0)[:, None].astype(np.float64) * (x1 - x0)[None, :].astype(
        np.float64
    )
    return total / counts


def guided_filter(
    guide: np.ndarray, src: np.ndarray, radius: int, eps: float
) -> np.ndarray:
    """He et al. guided filter with a single box window.

    ``a = cov / (var + eps)``, ``b = mean_p - a * mean_I``,
    ``q = box_mean(a) * I + box_mean(b)``.
    """
    i = np.asarray(guide, dtype=np.float64)
    p = np.asarray(src, dtype=np.float64)
    if i.shape != p.shape:
        raise Sr6kJobError(
            f"guided_filter guide/src shape mismatch: {i.shape} vs {p.shape}"
        )
    eps = float(eps)
    if not np.isfinite(eps) or eps <= 0.0:
        raise Sr6kJobError(f"guided_filter eps must be > 0, got {eps}")
    radius = int(radius)
    if radius < 0:
        raise Sr6kJobError(f"guided_filter radius must be >= 0, got {radius}")
    if radius == 0:
        return p.copy()

    mean_i = box_mean(i, radius)
    mean_p = box_mean(p, radius)
    corr_i = box_mean(i * i, radius)
    corr_ip = box_mean(i * p, radius)
    var_i = corr_i - mean_i * mean_i
    cov_ip = corr_ip - mean_i * mean_p
    del corr_i, corr_ip

    a = cov_ip / (var_i + eps)
    b = mean_p - a * mean_i
    del cov_ip, var_i, mean_i, mean_p

    qa = box_mean(a, radius)
    qb = box_mean(b, radius)
    result = qa * i + qb
    return result
