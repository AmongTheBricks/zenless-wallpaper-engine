"""Contact sheets (index) and 1:1 native-pixel crops (evidence).

The contact sheet is deliberately an *index*: panels are area-downscaled with
:data:`Image.Resampling.BOX` (ring-free, no Lanczos overshoot) and the label
block says so.  Detail judgement must be done on the native-resolution crops
written by :func:`write_crops`, which are pure array slices (no resampling at
all) from identical coordinates for every input.
"""

from __future__ import annotations

from pathlib import Path

import numpy as np
from PIL import Image

from .guided import box_mean
from .io_png import write_png_atomic

_PANEL_H = 480
_LABEL_W = 340
_GAP = 10
_CHECK = 16
_DARK = (58, 58, 58)
_LIGHT = (86, 86, 86)
_LABEL_MAX = 52
_INDEX_NOTE = "INDEX (downscaled) - use crops/ for 1:1"


def _checkerboard(width: int, height: int) -> Image.Image:
    yy = (np.arange(height) // _CHECK)[:, None]
    xx = (np.arange(width) // _CHECK)[None, :]
    mask = ((yy + xx) % 2).astype(bool)
    arr = np.where(mask[:, :, None], np.array(_LIGHT), np.array(_DARK)).astype(
        np.uint8
    )
    return Image.fromarray(arr, mode="RGB")


def _panel(path: str, height: int) -> Image.Image:
    with Image.open(path) as im:
        rgba = im.convert("RGBA")
    width = max(1, int(round(rgba.width * (height / rgba.height))))
    # BOX is an area-like filter: no ringing, no invented edges.  The sheet is
    # an index only; 1:1 evidence lives in ``_compare/crops``.
    resized = rgba.resize((width, height), Image.Resampling.BOX)
    bg = _checkerboard(width, height).convert("RGBA")
    bg.alpha_composite(resized)
    return bg.convert("RGB")


def make_contact_sheet(
    output_root: str | Path,
    character: str,
    layer: str,
    source_path: str,
    outputs: list[tuple[str, str]],
    height: int = _PANEL_H,
    suffix: str = "",
) -> tuple[str | None, list[str]]:
    """Render one index sheet to ``<output>/_compare/<Char>_image-<cN><suffix>.png``.

    Returns ``(sheet_path_or_None, problems)``.  Individual panel failures are
    collected, never raised.
    """
    problems: list[str] = []
    height = max(1, int(height))
    panels: list[Image.Image] = []
    labels: list[str] = [_INDEX_NOTE, f"{character} {layer}", "source"]

    try:
        panels.append(_panel(source_path, height))
    except Exception as exc:
        problems.append(f"source panel failed for {source_path}: {exc}")

    for model, out_path in outputs:
        try:
            panels.append(_panel(out_path, height))
            labels.append(model)
        except Exception as exc:
            problems.append(f"output panel failed for {out_path}: {exc}")

    if not panels:
        return None, problems

    width = _LABEL_W + sum(p.width for p in panels) + _GAP * (len(panels) + 1)
    canvas = Image.new("RGB", (width, height), _DARK)
    x = _LABEL_W
    for panel in panels:
        canvas.paste(panel, (x, 0))
        x += panel.width + _GAP

    from PIL import ImageDraw

    draw = ImageDraw.Draw(canvas)
    y = max(8, height // 2 - 9 * len(labels))
    for line in labels:
        text = line if len(line) <= _LABEL_MAX else line[: _LABEL_MAX - 3] + "..."
        draw.text((12, y), text, fill=(235, 235, 235))
        y += 18

    out_dir = Path(output_root) / "_compare"
    out_path = out_dir / f"{character}_image-{layer}{suffix}.png"
    try:
        out_dir.mkdir(parents=True, exist_ok=True)
        canvas.save(out_path, format="PNG", compress_level=6)
        return str(out_path), problems
    except Exception as exc:
        problems.append(f"contact sheet write failed for {out_path}: {exc}")
        return None, problems


# --------------------------------------------------------------------------- #
# 1:1 native-pixel crops
# --------------------------------------------------------------------------- #

_CRITERIA = ("detail", "edge", "glow", "soft")


def _integral_image(values: np.ndarray) -> np.ndarray:
    arr = np.asarray(values, dtype=np.float64)
    integral = np.zeros((arr.shape[0] + 1, arr.shape[1] + 1), dtype=np.float64)
    np.cumsum(np.cumsum(arr, axis=0), axis=1, out=integral[1:, 1:])
    return integral


def _window_sums(
    integral: np.ndarray, px: np.ndarray, py: np.ndarray, size: int
) -> np.ndarray:
    """Sum of ``size x size`` windows at (px, py) top-left corners."""
    px = np.asarray(px, dtype=np.intp)
    py = np.asarray(py, dtype=np.intp)
    return (
        integral[py + size, px + size]
        - integral[py, px + size]
        - integral[py + size, px]
        + integral[py, px]
    )


def _positions(lo: int, hi: int, limit: int, size: int, step: int) -> list[int]:
    """Deterministic top-left positions covering ``[lo, hi)`` inside ``limit``."""
    lo = min(max(int(lo), 0), limit - size)
    hi = min(max(int(hi) - size, lo), limit - size)
    values = list(range(lo, hi + 1, max(1, int(step))))
    if values[-1] != hi:
        values.append(hi)
    return values


def _overlaps(chosen: list[dict], x: int, y: int, size: int) -> bool:
    area = float(size * size)
    for region in chosen:
        dx = abs(int(x) - int(region["x"]))
        dy = abs(int(y) - int(region["y"]))
        if dx < size and dy < size:
            if float((size - dx) * (size - dy)) > 0.5 * area:
                return True
    return False


def pick_regions(
    alpha_u8: np.ndarray,
    luma_u8: np.ndarray,
    size: int,
    count: int = 4,
    step: int = 128,
) -> list[dict]:
    """Pick deterministic ``size x size`` windows, one per criterion.

    Candidates are top-left corners inside the content bbox (``alpha > 8``)
    stepped by ``step`` px.  Scoring maps are integral images of full-image
    maps, so large 6K inputs stay linear-time:

    1. ``detail`` - max mean local variance of ``luma_u8`` (7x7 window).
    2. ``edge``   - max mean gradient magnitude of the alpha silhouette.
    3. ``glow``   - max fraction of ``0 < alpha < 1`` (soft band).
    4. ``soft``   - min mean local variance, restricted to windows whose
       content fraction (``alpha > 8``) is at least 0.5.

    A window overlapping an already-chosen region by more than 50% of its
    area is skipped in favour of the next-best score.  Windows are clamped to
    the image bounds; ``size`` is clamped down to ``min(h, w)`` when needed.
    """
    alpha = np.asarray(alpha_u8)
    luma = np.asarray(luma_u8)
    if alpha.ndim != 2 or luma.ndim != 2 or alpha.shape != luma.shape:
        raise ValueError(
            f"pick_regions expects matching 2D arrays, got {alpha.shape} and "
            f"{luma.shape}"
        )
    height, width = alpha.shape
    size = int(size)
    if size < 1:
        raise ValueError(f"pick_regions size must be >= 1, got {size}")
    size = min(size, int(height), int(width))
    if size < 1:
        raise ValueError(f"pick_regions got an empty image {alpha.shape}")
    step = max(1, int(step))

    if alpha.dtype != np.uint8:
        alpha = np.clip(np.rint(alpha), 0, 255).astype(np.uint8)
    luma_f = np.asarray(luma, dtype=np.float64)

    content = alpha > 8
    ys, xs = np.nonzero(content)
    if ys.size:
        bx0, bx1 = int(xs.min()), int(xs.max()) + 1
        by0, by1 = int(ys.min()), int(ys.max()) + 1
    else:
        bx0, by0, bx1, by1 = 0, 0, width, height

    xs_pos = _positions(bx0, bx1, width, size, step)
    ys_pos = _positions(by0, by1, height, size, step)
    px_list = [x for _y in ys_pos for x in xs_pos]
    py_list = [y for y in ys_pos for _x in xs_pos]
    if not px_list:
        return []

    mean = box_mean(luma_f, 3)
    variance = box_mean(luma_f * luma_f, 3) - mean * mean
    np.maximum(variance, 0.0, out=variance)
    del mean

    alpha_f = alpha.astype(np.float64)
    grad_y, grad_x = np.gradient(alpha_f)
    gradient = np.hypot(grad_y, grad_x)
    del grad_y, grad_x, alpha_f

    band = ((alpha > 0) & (alpha < 255)).astype(np.float64)
    content_f = content.astype(np.float64)

    area = float(size * size)
    variance_i = _integral_image(variance)
    del variance
    gradient_i = _integral_image(gradient)
    del gradient
    band_i = _integral_image(band)
    del band
    content_i = _integral_image(content_f)
    del content_f

    mean_variance = _window_sums(variance_i, px_list, py_list, size) / area
    mean_gradient = _window_sums(gradient_i, px_list, py_list, size) / area
    mean_band = _window_sums(band_i, px_list, py_list, size) / area
    content_fraction = _window_sums(content_i, px_list, py_list, size) / area

    criteria = (
        ("detail", mean_variance, True, None),
        ("edge", mean_gradient, True, None),
        ("glow", mean_band, True, None),
        ("soft", mean_variance, False, content_fraction),
    )
    regions: list[dict] = []
    chosen: list[dict] = []
    limit = max(0, min(int(count), len(criteria)))
    for name, scores, maximize, gate in criteria[:limit]:
        valid = np.ones(scores.shape, dtype=bool)
        if gate is not None:
            valid = np.asarray(gate) >= 0.5
            if not valid.any():
                valid = np.ones(scores.shape, dtype=bool)
        order = np.argsort(-scores if maximize else scores, kind="stable")
        for index in order:
            if not valid[index]:
                continue
            x = int(px_list[index])
            y = int(py_list[index])
            if _overlaps(chosen, x, y, size):
                continue
            region = {"name": name, "x": x, "y": y, "size": int(size)}
            regions.append(region)
            chosen.append(region)
            break
    return regions


def _icc_bytes(im: Image.Image) -> bytes | None:
    icc = im.info.get("icc_profile")
    if isinstance(icc, str):
        icc = icc.encode("latin-1")
    return icc or None


def _safe_label(label: str) -> str:
    return str(label).replace("/", "_").replace("\\", "_").replace(":", "_")


def write_crops(
    output_root: str | Path,
    character: str,
    layer: str,
    source_path: str,
    outputs: list[tuple[str, str]],
    regions: list[dict],
    size: int,
) -> tuple[list[str], list[str]]:
    """Write one native-resolution crop per input and region.

    Crops are pure array slices (no resampling); every crop is asserted to be
    exactly ``region["size"] x region["size"]`` and saved as RGBA to
    ``<output>/_compare/crops/<Char>_image-<cN>__<region>__<label>.png``.
    Source ICC is preserved on the source crop, output ICC on output crops.
    Returns ``(written_paths, problems)``; failures never raise.
    """
    problems: list[str] = []
    written: list[str] = []
    default_size = int(size)
    if default_size < 1:
        return written, [f"crop size must be >= 1, got {default_size}"]

    out_dir = Path(output_root) / "_compare" / "crops"
    base = f"{character}_image-{layer}"
    inputs: list[tuple[str, str]] = [("source", str(source_path))]
    inputs.extend((str(model), str(path)) for model, path in outputs)

    for label, path in inputs:
        src = Path(path)
        if not src.is_file():
            problems.append(
                f"crop skipped, missing file for {character}/{layer} "
                f"({label}): {src}"
            )
            continue
        try:
            with Image.open(src) as im:
                im.load()
                width, height = im.size
                icc = _icc_bytes(im)
                arr = np.asarray(im.convert("RGBA"), dtype=np.uint8)
        except Exception as exc:
            problems.append(f"crop read failed for {src}: {exc}")
            continue
        safe = _safe_label(label)
        for region in regions:
            region_size = int(region.get("size", default_size))
            if region_size != default_size:
                region_size = default_size
            if width < region_size or height < region_size:
                problems.append(
                    f"crop window {region_size}px exceeds {label} "
                    f"{width}x{height} for {character}/{layer}; skipped"
                )
                continue
            x = min(max(int(region["x"]), 0), width - region_size)
            y = min(max(int(region["y"]), 0), height - region_size)
            crop = arr[y : y + region_size, x : x + region_size]
            if crop.shape != (region_size, region_size, 4):
                problems.append(
                    f"crop shape {crop.shape} != "
                    f"{(region_size, region_size, 4)} for {src} "
                    f"region {region.get('name')}"
                )
                continue
            dest = out_dir / f"{base}__{region['name']}__{safe}.png"
            try:
                write_png_atomic(dest, crop, icc, compress_level=1)
            except Exception as exc:
                problems.append(f"crop write failed for {dest}: {exc}")
                continue
            written.append(str(dest))
    return written, problems
