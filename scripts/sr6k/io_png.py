"""PNG I/O helpers for sr6k.

All failures raised to callers are :class:`Sr6kJobError` (never raw Pillow or
OSError), and always mention the offending path.
"""

from __future__ import annotations

import hashlib
import io
import os
import shutil
import struct
import tempfile
from pathlib import Path

import numpy as np
from PIL import Image, UnidentifiedImageError

from .errors import Sr6kJobError
from .types import LoadedImage

_PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def _f32_u8_to_unit(arr: np.ndarray) -> np.ndarray:
    return (np.asarray(arr, dtype=np.uint8).astype(np.float32) / np.float32(255.0))


def read_source(path: str | os.PathLike[str]) -> LoadedImage:
    """Decode ``path`` into sRGB float32 RGB + float32 alpha.

    Supported modes: RGBA, RGB, LA, L, P, PA, plus tRNS transparency.
    Palette images without a ``tRNS`` chunk are treated as having no alpha.
    """
    p = Path(path)
    try:
        nbytes = p.stat().st_size
        with Image.open(p) as im:
            im.load()
            size = (int(im.size[0]), int(im.size[1]))
            mode = im.mode
            info = dict(im.info)
            if size[0] <= 0 or size[1] <= 0:
                raise Sr6kJobError(
                    f"degenerate image size {size} for {p}",
                    hints=["re-export the source image from the game assets"],
                )

            if mode in ("I", "I;16", "I;16B", "I;16L", "I;16N", "F") or mode.startswith(
                "I;16"
            ):
                raise Sr6kJobError(
                    f"unsupported non-8-bit PNG mode {mode!r} for {p}",
                    hints=[
                        "sr6k only accepts 8-bit PNGs (RGB/RGBA/LA/L/P/PA + tRNS)",
                        "down-convert to 8 bits before running the pipeline",
                    ],
                )

            had_alpha = False
            icc = info.get("icc_profile")
            if isinstance(icc, str):
                icc = icc.encode("latin-1")
            if not icc:
                icc = None

            if mode == "RGBA":
                rgba = np.asarray(im.convert("RGBA"), dtype=np.uint8)
                rgb_u8 = rgba[:, :, :3]
                alpha_u8 = rgba[:, :, 3]
                had_alpha = True
            elif mode in ("RGB", "LA", "L", "1"):
                has_transparency = "transparency" in info
                if mode == "LA" or has_transparency:
                    rgba = np.asarray(im.convert("RGBA"), dtype=np.uint8)
                    rgb_u8 = rgba[:, :, :3]
                    alpha_u8 = rgba[:, :, 3]
                    had_alpha = True
                elif mode == "RGB":
                    rgb_u8 = np.asarray(im.convert("RGB"), dtype=np.uint8)
                    alpha_u8 = np.full(size[::-1], 255, dtype=np.uint8)
                else:
                    lum = np.asarray(im.convert("L"), dtype=np.uint8)
                    rgb_u8 = np.repeat(lum[:, :, None], 3, axis=2)
                    alpha_u8 = np.full(size[::-1], 255, dtype=np.uint8)
            elif mode in ("P", "PA"):
                has_transparency = mode == "PA" or "transparency" in info
                had_alpha = bool(has_transparency)
                if has_transparency:
                    rgba = np.asarray(im.convert("RGBA"), dtype=np.uint8)
                    rgb_u8 = rgba[:, :, :3]
                    alpha_u8 = rgba[:, :, 3]
                else:
                    rgb_u8 = np.asarray(im.convert("RGB"), dtype=np.uint8)
                    alpha_u8 = np.full(size[::-1], 255, dtype=np.uint8)
            else:
                # Defensive fallback for CMYK etc.: go through Pillow.
                try:
                    rgba = np.asarray(im.convert("RGBA"), dtype=np.uint8)
                except Exception as exc:  # pragma: no cover - exotic mode
                    raise Sr6kJobError(
                        f"unsupported PNG mode {mode!r} for {p}: {exc}",
                        hints=["re-export the source as 8-bit RGB or RGBA"],
                    ) from exc
                rgb_u8 = rgba[:, :, :3]
                alpha_u8 = rgba[:, :, 3]
                had_alpha = bool("transparency" in info or mode in ("PA",))

    except Sr6kJobError:
        raise
    except (OSError, UnidentifiedImageError, ValueError) as exc:
        raise Sr6kJobError(
            f"cannot read image {p}: {exc}",
            hints=[
                "check the file exists and is a valid PNG",
                "re-export the source image from the game assets",
            ],
        ) from exc

    rgb = _f32_u8_to_unit(rgb_u8)
    alpha = _f32_u8_to_unit(alpha_u8)
    fully_opaque = bool(np.min(alpha_u8) == 255) if alpha_u8.size else False
    return LoadedImage(
        rgb=np.ascontiguousarray(rgb),
        alpha=np.ascontiguousarray(alpha),
        had_alpha=had_alpha,
        fully_opaque=fully_opaque,
        icc=icc,
        size=size,
        nbytes=int(nbytes),
        src_mode=mode,
    )


def write_png_atomic(
    path: str | os.PathLike[str],
    pixels_u8: np.ndarray,
    icc: bytes | None,
    compress_level: int = 1,
    tmp_dir: str | os.PathLike[str] | None = None,
) -> str:
    """Write a PNG atomically and return the sha256 of the encoded bytes.

    The file is encoded once into memory, hashed there and then written to the
    temporary file (``os.replace`` publishes it).  The digest is therefore
    identical to :func:`sha256_file` of the final file without a second read.
    """
    dest = Path(path)
    arr = np.asarray(pixels_u8)
    if arr.dtype != np.uint8:
        raise Sr6kJobError(
            f"write_png_atomic expects uint8 pixels, got {arr.dtype}",
            hints=["quantise once, immediately before writing"],
        )
    dest.parent.mkdir(parents=True, exist_ok=True)
    tmp_parent = Path(tmp_dir) if tmp_dir is not None else dest.parent
    tmp_parent.mkdir(parents=True, exist_ok=True)

    if arr.ndim == 2:
        mode = "L"
    elif arr.ndim == 3 and arr.shape[2] == 4:
        mode = "RGBA"
    elif arr.ndim == 3 and arr.shape[2] == 3:
        mode = "RGB"
    else:
        raise Sr6kJobError(
            f"write_png_atomic unsupported pixel shape {arr.shape}",
            hints=["expected HxW, HxWx3 or HxWx4 uint8"],
        )

    img = Image.fromarray(np.ascontiguousarray(arr), mode=mode)
    save_kwargs: dict = {"format": "PNG", "compress_level": int(compress_level)}
    if icc:
        save_kwargs["icc_profile"] = icc

    buffer = io.BytesIO()
    img.save(buffer, **save_kwargs)
    payload = buffer.getvalue()
    digest = hashlib.sha256(payload).hexdigest()

    fd, tmp_name = tempfile.mkstemp(suffix=".png", prefix=".sr6k-", dir=str(tmp_parent))
    os.close(fd)
    tmp_path = Path(tmp_name)
    try:
        with open(tmp_path, "wb") as fh:
            fh.write(payload)
        try:
            os.replace(tmp_path, dest)
        except OSError:
            # Cross-volume rename: stage a sibling tmp next to the destination.
            fd2, tmp_name2 = tempfile.mkstemp(
                suffix=".png", prefix=".sr6k-", dir=str(dest.parent)
            )
            os.close(fd2)
            tmp_path2 = Path(tmp_name2)
            try:
                shutil.copyfile(tmp_path, tmp_path2)
                os.replace(tmp_path2, dest)
            finally:
                if tmp_path2.exists():
                    tmp_path2.unlink()
    finally:
        if tmp_path.exists():
            tmp_path.unlink()
    return digest


def read_png_size(path: str | os.PathLike[str]) -> tuple[int, int]:
    """Read image dimensions from the PNG IHDR header only."""
    p = Path(path)
    try:
        with open(p, "rb") as fh:
            head = fh.read(24)
    except OSError as exc:
        raise Sr6kJobError(f"cannot open PNG {p}: {exc}") from exc
    if len(head) < 24 or head[:8] != _PNG_SIGNATURE:
        raise Sr6kJobError(
            f"not a PNG file: {p}",
            hints=["source layers must be PNG files"],
        )
    if head[12:16] != b"IHDR":
        raise Sr6kJobError(f"missing IHDR chunk in {p}")
    width, height = struct.unpack(">II", head[16:24])
    if width <= 0 or height <= 0:
        raise Sr6kJobError(f"degenerate PNG size {(width, height)} in {p}")
    return int(width), int(height)


def sha256_file(path: str | os.PathLike[str], chunk_size: int = 1 << 20) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as fh:
        while True:
            chunk = fh.read(chunk_size)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def nearest_index_map(out_len: int, in_len: int) -> np.ndarray:
    """Nearest-neighbour source index for every output position."""
    out_len = int(out_len)
    in_len = int(in_len)
    if out_len <= 0 or in_len <= 0:
        raise Sr6kJobError(
            f"invalid nearest_index_map geometry out={out_len} in={in_len}",
        )
    idx = np.floor((np.arange(out_len, dtype=np.float64) + 0.5) * in_len / out_len)
    return np.clip(idx, 0, in_len - 1).astype(np.intp)


def copy_source(src: str | os.PathLike[str], dst: str | os.PathLike[str]) -> None:
    """Copy a source PNG to ``dst`` (parents created)."""
    s = Path(src)
    d = Path(dst)
    try:
        d.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(s, d)
    except OSError as exc:
        raise Sr6kJobError(f"cannot copy source {s} -> {d}: {exc}") from exc
