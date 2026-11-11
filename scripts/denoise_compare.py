#!/usr/bin/env python3
"""Build the denoiser comparison sheets for ``model-testing-6k-denoised``.

One sheet per character/layer with four 480 px tall rows on a 16 px
white/#B4B4B4 checkerboard:

    source, Archiver-Soft, Archiver-Medium, SCUNet

The layout mirrors ``model_ab_test.contact_sheet`` (190 px label column,
4 px gaps, dark (20, 20, 20) background).  Rows are the 1080p denoised
sources, so the sheets can be built before the 6K A/B passes finish.

    python scripts/denoise_compare.py
"""
from __future__ import annotations

import argparse
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
TREE = "model-testing-6k-denoised"
CHARACTERS = ("Anby", "Nicole")
LAYERS = ("c0", "c3", "c6")
ROW_HEIGHT = 480
LABEL_WIDTH = 190
CHECKER_SQUARE = 16
CHECKER_COLORS = ((255, 255, 255), (180, 180, 180))  # white / #B4B4B4
GAP = 4
BACKGROUND = (20, 20, 20)

ROWS = (
    ("source", Path("originalArt") / "Cunning Hares"),
    ("Archiver-Soft", Path(TREE) / "Archiver-Soft" / "source"),
    ("Archiver-Medium", Path(TREE) / "Archiver-Medium" / "source"),
    ("SCUNet", Path(TREE) / "SCUNet" / "source"),
)


def checkerboard(size: tuple[int, int]) -> Image.Image:
    w, h = size
    yy = (np.arange(h) // CHECKER_SQUARE)[:, None]
    xx = (np.arange(w) // CHECKER_SQUARE)[None, :]
    tiles = np.where(((yy + xx) & 1)[..., None], CHECKER_COLORS[0], CHECKER_COLORS[1])
    return Image.fromarray(tiles.astype(np.uint8), "RGB")


def build_sheet(character: str, layer: str, out_dir: Path) -> tuple[Path, tuple[int, int]]:
    rows = []
    for label, base in ROWS:
        path = ROOT / base / character / f"image-{layer}.png"
        if not path.is_file():
            raise FileNotFoundError(f"missing row {label!r}: {path}")
        with Image.open(path) as im:
            im.load()
            im = im.convert("RGBA")
            new_w = max(1, round(im.width * ROW_HEIGHT / im.height))
            im = im.resize((new_w, ROW_HEIGHT), Image.Resampling.LANCZOS)
        bg = checkerboard(im.size).convert("RGBA")
        bg.alpha_composite(im)
        rows.append((label, bg.convert("RGB")))

    width = LABEL_WIDTH + max(im.width for _, im in rows)
    height = ROW_HEIGHT * len(rows) + GAP * (len(rows) - 1)
    sheet = Image.new("RGB", (width, height), BACKGROUND)
    draw = ImageDraw.Draw(sheet)
    try:
        font = ImageFont.truetype("C:/Windows/Fonts/arial.ttf", 22)
        small = ImageFont.truetype("C:/Windows/Fonts/arial.ttf", 16)
    except Exception:
        font = ImageFont.load_default()
        small = font

    y = 0
    for label, im in rows:
        sheet.paste(im, (LABEL_WIDTH, y))
        draw.text((12, y + 18), label, fill=(240, 240, 240), font=font)
        draw.text((12, y + 46), f"{im.width}x{im.height}", fill=(160, 160, 160), font=small)
        y += ROW_HEIGHT + GAP

    out_dir.mkdir(parents=True, exist_ok=True)
    dst = out_dir / f"{character}_image-{layer}.png"
    sheet.save(dst, format="PNG", compress_level=6)
    return dst, sheet.size


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", default=f"{TREE}/_compare-denoise",
                        help="output directory (default: %(default)s)")
    args = parser.parse_args(argv)
    out_dir = Path(args.output)
    if not out_dir.is_absolute():
        out_dir = ROOT / out_dir
    for character in CHARACTERS:
        for layer in LAYERS:
            dst, size = build_sheet(character, layer, out_dir)
            print(f"{dst.relative_to(ROOT)}: {size[0]}x{size[1]}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
