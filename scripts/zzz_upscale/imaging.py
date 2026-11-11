"""Image loading, alpha handling, and atomic PNG output."""

from __future__ import annotations

import logging
import os
from dataclasses import dataclass, field
from pathlib import Path
from uuid import uuid4

import numpy as np
from PIL import Image

logger = logging.getLogger("upscale_wallpapers")


def is_16bit_mode(mode):
    return mode.startswith("I;16") or mode in ("I", "F")


def split_rgba(img):
    """Split a PIL image into ``(rgb uint8 HxWx3, alpha uint8 HxW or None)``.

    The alpha band is returned exactly as stored by Pillow: straight alpha,
    never premultiplied.
    """
    if img.mode == "RGBA":
        arr = np.asarray(img, dtype=np.uint8)
        rgb = np.ascontiguousarray(arr[:, :, :3])
        alpha = np.ascontiguousarray(arr[:, :, 3])
        return rgb, alpha

    rgb = np.asarray(img.convert("RGB"), dtype=np.uint8)
    return np.ascontiguousarray(rgb), None


@dataclass
class SourceImage:
    """A loaded source normalised to 8-bit RGB plus optional straight alpha."""

    rgb: np.ndarray
    alpha: np.ndarray | None
    icc_profile: bytes | None
    width: int
    height: int
    had_alpha: bool
    notes: list[str] = field(default_factory=list)


def load_source(path, rel=None):
    """Open ``path`` and normalise anything non-RGB/RGBA to 8-bit RGBA.

    A source with a tRNS transparency chunk also needs RGBA to keep its alpha.
    The 16-bit precision loss is reported here, once, before any model work.
    """
    path = Path(path)
    label = rel.as_posix() if rel is not None else path.as_posix()
    notes = []

    with Image.open(path) as src:
        icc_profile = src.info.get("icc_profile")
        src_mode = src.mode
        width, height = src.size
        has_transparency = src.info.get("transparency") is not None

        had_alpha = src_mode in ("RGBA", "LA", "PA", "La", "RGBa") or has_transparency
        if src_mode not in ("RGB", "RGBA") or (
            src_mode == "RGB" and has_transparency
        ):
            precision_note = (
                " (16-bit source reduced to 8-bit)" if is_16bit_mode(src_mode) else ""
            )
            logger.warning(
                "converting %s image to RGBA%s: %s",
                src_mode,
                precision_note,
                label,
            )
            notes.append(f"converted {src_mode} to RGBA{precision_note}")
            img = src.convert("RGBA")
        else:
            img = src

        try:
            rgb, alpha = split_rgba(img)
        finally:
            if img is not src:
                img.close()

        if not had_alpha:
            # A palette image converted to RGBA has an all-opaque alpha band we
            # do not want to invent an alpha channel for.
            alpha = None

    return SourceImage(
        rgb=rgb,
        alpha=alpha,
        icc_profile=icc_profile,
        width=width,
        height=height,
        had_alpha=had_alpha,
        notes=notes,
    )


def crop_transparent_rows(source: SourceImage, threshold: int):
    """Trim fully transparent rows above and below the artwork.

    Returns ``(cropped_source, top, bottom)``; the original is never mutated.
    A source without alpha, or one whose alpha is entirely at/below the
    threshold, is returned unchanged with ``(0, 0)``.
    """
    alpha = source.alpha
    if alpha is None:
        return source, 0, 0

    # Anti-aliased/glow edges and stray near-invisible pixels can keep a row
    # "occupied" long after the visible artwork has stopped: a single pixel at
    # alpha 9 must not anchor the crop.  A row only counts as content when it
    # has a few clearly visible pixels (alpha above a floor of 252, i.e. 0.99 x
    # 255), so faint fringes are trimmed instead of preserved.
    min_pixels = max(2, round(source.width * 0.0005))
    visible_floor = max(threshold, 252)
    visible = (alpha > visible_floor).sum(axis=1) >= min_pixels
    rows = np.flatnonzero(visible)
    if rows.size == 0:
        # Nothing is clearly visible; fall back to the caller's threshold so
        # faint-but-present and fully transparent images behave as before.
        rows = np.flatnonzero((alpha > threshold).any(axis=1))
    if rows.size == 0:
        return source, 0, 0

    height = source.height
    top = int(rows[0])
    last = int(rows[-1])
    bottom = height - 1 - last
    assert top >= 0
    assert bottom >= 0
    assert top + bottom < height

    stop = height - bottom
    cropped = SourceImage(
        rgb=np.ascontiguousarray(source.rgb[top:stop]),
        alpha=np.ascontiguousarray(alpha[top:stop]),
        icc_profile=source.icc_profile,
        width=source.width,
        height=last - top + 1,
        had_alpha=source.had_alpha,
        notes=[*source.notes, f"cropped {top}px top / {bottom}px bottom"],
    )
    return cropped, top, bottom


def write_temp_png(img, final_path, icc_profile, expected_size, compress_level: int = 6):
    """Write ``img`` to a unique sibling temp file, validate it, and return it.

    The name is unique per process/attempt so parallel workers (or retries)
    can never collide.  The temp file is deleted on any failure so a partial
    PNG is never left behind.  ``img`` is always closed, even when saving
    fails.
    """
    final_path = Path(final_path)
    tmp_path = final_path.parent / (
        f"{final_path.name}.{os.getpid()}.{uuid4().hex[:8]}.tmp"
    )
    save_kwargs = {
        "format": "PNG",
        "compress_level": int(compress_level),
        "optimize": False,
    }
    if icc_profile:
        save_kwargs["icc_profile"] = icc_profile

    try:
        try:
            img.save(tmp_path, **save_kwargs)
        finally:
            img.close()

        try:
            written_size = tmp_path.stat().st_size
        except OSError as exc:
            raise RuntimeError(f"temporary file was not written: {tmp_path}") from exc
        if written_size <= 1024:
            raise RuntimeError(
                f"written PNG is suspiciously small ({written_size} bytes): {tmp_path}"
            )
        with Image.open(tmp_path) as check:
            if check.size != tuple(expected_size):
                raise RuntimeError(
                    f"written PNG has size {check.size}, expected "
                    f"{tuple(expected_size)}"
                )
    except Exception:
        tmp_path.unlink(missing_ok=True)
        raise
    return tmp_path


def atomic_replace(tmp_path, final_path):
    """Atomically move a fully validated temp file into its final place."""
    os.replace(str(tmp_path), str(final_path))


def run_model_pipeline(
    rgb, alpha, upscaler, passes, target_w, target_h, had_alpha, alpha_upscale
):
    """Run the x4 passes for RGB and alpha, then Lanczos to the target size.

    Returns ``(rgb_image, alpha_image)``; ``alpha_image`` is None when the
    source had no alpha channel.
    """
    result = rgb
    for _pass_index in range(passes):
        result = upscaler.upscale_rgb(result)

    # Alpha: run the model on three replicated gray channels, then average back
    # to one band with integer math.  Fully opaque alphas skip the model pass
    # entirely; a fully opaque output is recreated at the target size.  The
    # "smooth" strategy skips the model for alpha and resizes the source alpha
    # straight to the target instead, preserving soft halos/glows.
    alpha_via_model = (
        alpha_upscale == "model"
        and alpha is not None
        and not (alpha.min() == 255 and alpha.max() == 255)
    )
    alpha_result = None
    if alpha_via_model:
        alpha_rgb = np.repeat(alpha[:, :, None], 3, axis=2)
        for _pass_index in range(passes):
            alpha_rgb = upscaler.upscale_rgb(alpha_rgb)

        # (a + b + c) // 3 in uint16 -> uint8.  This avoids a float32 copy of
        # the whole 4x buffer and the values are exact at every step.
        accumulator = alpha_rgb[:, :, 0].astype(np.uint16)
        accumulator += alpha_rgb[:, :, 1]
        accumulator += alpha_rgb[:, :, 2]
        accumulator //= 3
        alpha_result = accumulator.astype(np.uint8)
        del alpha_rgb, accumulator

    # Lanczos to the exact target, same for the upscaled alpha.
    rgb_img = Image.fromarray(np.ascontiguousarray(result)).resize(
        (target_w, target_h), Image.LANCZOS
    )
    result = None

    alpha_img = None
    if had_alpha:
        if alpha_via_model:
            alpha_img = Image.fromarray(np.ascontiguousarray(alpha_result)).resize(
                (target_w, target_h), Image.LANCZOS
            )
            alpha_result = None
        elif alpha is None or int(alpha.min()) == 255:
            # fully opaque (or defensive no-alpha): no model, no gradient to keep
            alpha_img = Image.new("L", (target_w, target_h), 255)
        else:
            # smooth strategy: direct Lanczos from source alpha to target.
            # This preserves wide soft alpha ramps (halos/glows) that the model
            # would otherwise sharpen into a hard outer edge.
            alpha_img = Image.fromarray(np.ascontiguousarray(alpha)).resize(
                (target_w, target_h), Image.LANCZOS
            )
    return rgb_img, alpha_img
