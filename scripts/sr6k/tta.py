"""Test-time augmentation over the 8 dihedral orientations.

The channel axis is never touched: only ``np.flip`` / ``np.rot90`` are used.
"""

from __future__ import annotations

import numpy as np

from .errors import Sr6kConfigError, Sr6kJobError

TTA_ORIENTATIONS = (
    "id",
    "hflip",
    "vflip",
    "hvflip",
    "r90",
    "r90_hflip",
    "r90_vflip",
    "r90_hvflip",
)

_TTA_AXES = (0, 1)


def apply_orientation(x: np.ndarray, orientation: str) -> np.ndarray:
    a = np.asarray(x)
    if a.ndim < 2:
        raise Sr6kJobError(f"orientation needs at least 2 dims, got {a.shape}")
    if orientation == "id":
        return a
    if orientation == "hflip":
        return np.flip(a, axis=1)
    if orientation == "vflip":
        return np.flip(a, axis=0)
    if orientation == "hvflip":
        return np.flip(np.flip(a, axis=0), axis=1)
    if orientation == "r90":
        return np.rot90(a, 1, axes=_TTA_AXES)
    if orientation == "r90_hflip":
        return np.flip(np.rot90(a, 1, axes=_TTA_AXES), axis=1)
    if orientation == "r90_vflip":
        return np.flip(np.rot90(a, 1, axes=_TTA_AXES), axis=0)
    if orientation == "r90_hvflip":
        return np.flip(np.flip(np.rot90(a, 1, axes=_TTA_AXES), axis=0), axis=1)
    raise Sr6kConfigError(
        f"unknown TTA orientation {orientation!r}",
        hints=[f"valid: {', '.join(TTA_ORIENTATIONS)}"],
    )


def invert_orientation(x: np.ndarray, orientation: str) -> np.ndarray:
    a = np.asarray(x)
    if a.ndim < 2:
        raise Sr6kJobError(f"orientation needs at least 2 dims, got {a.shape}")
    if orientation == "id":
        return a
    if orientation == "hflip":
        return np.flip(a, axis=1)
    if orientation == "vflip":
        return np.flip(a, axis=0)
    if orientation == "hvflip":
        return np.flip(np.flip(a, axis=0), axis=1)
    if orientation == "r90":
        return np.rot90(a, -1, axes=_TTA_AXES)
    if orientation == "r90_hflip":
        return np.rot90(np.flip(a, axis=1), -1, axes=_TTA_AXES)
    if orientation == "r90_vflip":
        return np.rot90(np.flip(a, axis=0), -1, axes=_TTA_AXES)
    if orientation == "r90_hvflip":
        return np.rot90(
            np.flip(np.flip(a, axis=0), axis=1), -1, axes=_TTA_AXES
        )
    raise Sr6kConfigError(
        f"unknown TTA orientation {orientation!r}",
        hints=[f"valid: {', '.join(TTA_ORIENTATIONS)}"],
    )


def tta_upscale(
    forward,
    rgb: np.ndarray,
    orientations,
    on_orientation=None,
) -> tuple[np.ndarray, int]:
    """Average ``forward(orient(x))`` over ``orientations``.

    ``forward`` receives an HxWx3 float32 array and must return the same spatial
    layout (native model output).  A preallocated float32 accumulator is used.
    """
    arr = np.asarray(rgb, dtype=np.float32)
    if arr.ndim != 3:
        raise Sr6kJobError(f"tta_upscale expects HxWxC, got {arr.shape}")
    orients = tuple(orientations)
    if not orients:
        raise Sr6kConfigError(
            "tta_upscale requires at least one orientation",
        )
    if not np.all(np.isfinite(arr)):
        raise Sr6kJobError("tta_upscale received non-finite input")

    acc: np.ndarray | None = None
    scratch: np.ndarray | None = None
    count = 0
    for index, orientation in enumerate(orients):
        forward_input = apply_orientation(arr, orientation)
        output = forward(forward_input)
        out_arr = np.asarray(output)
        if out_arr.ndim != arr.ndim or out_arr.shape[2] != arr.shape[2]:
            raise Sr6kJobError(
                f"forward returned incompatible shape {out_arr.shape} "
                f"for input {arr.shape}"
            )
        inverted = np.asarray(
            invert_orientation(out_arr, orientation), dtype=np.float32
        )
        if acc is None:
            acc = np.zeros(inverted.shape, dtype=np.float32)
            scratch = np.empty(inverted.shape, dtype=np.float32)
        elif acc.shape != inverted.shape:
            raise Sr6kJobError(
                f"inconsistent forward output shapes: {acc.shape} vs "
                f"{inverted.shape}"
            )
        # ``np.add(..., out=acc)`` is exactly ``acc += inverted``; flipping /
        # rotating yields a strided view, so materialise it once per
        # orientation into the reused scratch buffer (same values, same order).
        if inverted.flags.c_contiguous:
            np.add(acc, inverted, out=acc)
        else:
            np.copyto(scratch, inverted)
            np.add(acc, scratch, out=acc)
        count += 1
        if on_orientation is not None:
            on_orientation(index, orientation)

    if acc is None or count == 0:  # pragma: no cover - guarded above
        raise Sr6kJobError("tta_upscale produced no output")
    result = acc / np.float32(count)
    # ONE finiteness scan on the final accumulator (never per orientation).
    if not np.all(np.isfinite(result)):
        raise Sr6kJobError("tta_upscale produced non-finite output")
    return result, count
