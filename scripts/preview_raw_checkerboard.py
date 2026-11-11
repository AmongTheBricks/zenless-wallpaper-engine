"""Write checkerboard previews for the raw 6K model outputs.

For every ``root/<Character>/<c0|c3|c6>/<model>.png`` this writes
``root/_preview/<Character>/<c0|c3|c6>/<model>.png``: the RGBA render
composited over a 32 px ``#FFFFFF`` / ``#B4B4B4`` checkerboard and saved as an
RGB PNG with ``compress_level=6``.

Raw renders are only ever opened for reading; ``_alpha-pass`` (and its own
``_preview``), ``source``, ``_compare`` and ``_tmp`` are ignored.  ``originalArt``,
the asset library and ``model-testing`` are never touched.
"""

from __future__ import annotations

import argparse
import io
import os
import sys
from pathlib import Path
from uuid import uuid4

import numpy as np
from PIL import Image

REPO_ROOT = Path(__file__).resolve().parent.parent
PREVIEW_NAME = "_preview"
CHECKER_SQUARE = 32
CHECKER_COLORS = ((255, 255, 255), (180, 180, 180))  # #FFFFFF / #B4B4B4
COMPRESS_LEVEL = 6

# Raw-output roots (relative to the repo root).
ROOTS = (
    "model-testing-6k",
    "model-testing-6k-denoised/Archiver-Soft",
    "model-testing-6k-denoised/Archiver-Medium",
    "model-testing-6k-denoised/SCUNet",
)
CHARACTERS = ("Anby", "Nicole")
VARIANT_DIRS = ("c0", "c3", "c6")

EXPECTED_SIZE = {
    "Anby": (8166, 3456),
    "Nicole": (6144, 3456),
}

_CACHE: dict[tuple[int, int], Image.Image] = {}


def checkerboard(size: tuple[int, int]) -> Image.Image:
    """Cached RGBA 32 px white/#B4B4B4 checkerboard for *size*."""
    cached = _CACHE.get(size)
    if cached is not None:
        return cached
    w, h = size
    yy = (np.arange(h) // CHECKER_SQUARE)[:, None]
    xx = (np.arange(w) // CHECKER_SQUARE)[None, :]
    tiles = np.where(
        ((yy + xx) & 1)[..., None], CHECKER_COLORS[0], CHECKER_COLORS[1]
    ).astype(np.uint8)
    board = Image.fromarray(tiles, "RGB").convert("RGBA")
    _CACHE[size] = board
    return board


def atomic_write_bytes(data: bytes, dst: Path) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    temp = dst.with_name(f".{dst.name}.{os.getpid()}.{uuid4().hex[:8]}.tmp")
    try:
        temp.write_bytes(data)
        os.replace(temp, dst)
    finally:
        temp.unlink(missing_ok=True)


def raw_files(root: Path):
    """Yield raw render paths for the known character/variant layout."""
    for character in CHARACTERS:
        for variant in VARIANT_DIRS:
            folder = root / character / variant
            if not folder.is_dir():
                continue
            for path in sorted(folder.glob("*.png")):
                if path.is_file():
                    yield path


def render_preview(src_path: Path) -> tuple[tuple[int, int], bytes]:
    """Return (size, png bytes) for the composited preview."""
    with Image.open(src_path) as opened:
        size = opened.size
        rgba = opened.convert("RGBA")
    if rgba.size != size:
        raise RuntimeError(f"unexpected resize for {src_path}")
    preview = Image.alpha_composite(checkerboard(size), rgba).convert("RGB")
    if preview.size != size or preview.mode != "RGB":
        raise RuntimeError(f"bad preview {preview.mode} {preview.size} for {src_path}")
    buf = io.BytesIO()
    preview.save(buf, format="PNG", compress_level=COMPRESS_LEVEL, optimize=False)
    return size, buf.getvalue()


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--root",
        action="append",
        metavar="PATH",
        help="Limit to specific raw-output root(s); defaults to every known root.",
    )
    args = parser.parse_args(argv)

    roots = [REPO_ROOT / r for r in (args.root or ROOTS)]
    for root in roots:
        if not root.is_dir():
            print(f"error: missing root {root}", file=sys.stderr)
            return 2

    total = 0
    total_png = 0
    errors: list[str] = []
    for root in roots:
        count = 0
        png_bytes = 0
        for src in raw_files(root):
            rel = src.relative_to(root)
            dst = root / PREVIEW_NAME / rel
            size, data = render_preview(src)
            expected = EXPECTED_SIZE.get(rel.parts[0])
            if expected is not None and size != expected:
                errors.append(f"{rel}: {size[0]}x{size[1]} != {expected[0]}x{expected[1]}")
            dst.parent.mkdir(parents=True, exist_ok=True)
            atomic_write_bytes(data, dst)
            count += 1
            png_bytes += len(data)
            print(f"  [{count:3d}] {rel.as_posix()}  {size[0]}x{size[1]}  {len(data) / 1e6:.2f} MB")
        print(f"{root.relative_to(REPO_ROOT).as_posix()}: {count} previews, {png_bytes / 1e6:.1f} MB")
        total += count
        total_png += png_bytes

    print(f"TOTAL: {total} previews, {total_png / 1e6:.1f} MB")
    if errors:
        print("ERRORS:", *errors, sep="\n  ", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
