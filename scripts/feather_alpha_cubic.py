#!/usr/bin/env python3
"""Feather the outermost band of an RGBA image's real alpha with a cubic ramp.

Standalone: Pillow + numpy only. No repo imports, no scipy, no sr6k.

Algorithm
---------
1. A = alpha / 255 (float32, [0, 1]).  The real alpha is never thresholded for
   the output; thresholding is only used to locate the outer boundary.
2. S = A > 0.  S is geometry only (where the distance transform runs).
3. d = approximate Euclidean distance (px) to the nearest pixel with A == 0,
   from a two-pass chamfer transform with weights 1 and sqrt(2).
   - Only the real array is considered.  Out-of-bounds is *not* "outside the
     shape": a subject cropped by the frame keeps full alpha on that border.
   - Pixels with A == 0 have d = 0.
   - If every pixel has A > 0 (no A == 0 anywhere) the transform is skipped and
     ramp == 1 everywhere, so the output alpha is identical to the input.
4. t = clip(d / W, 0, 1)
5. ramp = 1 - (1 - t) ** 3          (cubic ease-out)
6. A_out = A * ramp                 (ramp == 1 for d >= W: interior untouched)
   W == 0 disables feathering entirely: the distance transform is skipped,
   ramp == 1 everywhere and the output alpha is bit-identical to the input.
7. alpha_u8 = clip(rint(A_out * 255), 0, 255).astype(uint8); RGB copied as-is.
8. Composite over a panel-sized checkerboard (58,58,58)/(86,86,86), no resize.
9. Lay the panels out side by side at native size (inputs may differ), gap
   background (34,34,38), top-aligned, strip height = max panel height + 26 px
   header band with a label per panel at that panel's x offset.
10. Assert every composited panel keeps its own source dimensions exactly, then
    write the strip and each individual composited panel atomically.

``--feather-out`` (default 0) optionally lets the feather extend outward by a
percentage of W.  It is an approximation: the outward alpha is the nearest
inside alpha propagated outward and decayed with the same cubic curve.
The default (0) is strictly inward and never invents alpha outside the support.

Usage
-----
    python scripts/feather_alpha_cubic.py \
        --inputs A.png B.png C.png --labels c0 c3 c6 --output out.png \
        [--feather-width 4] [--feather-out 0] [--checker 16] [--gap 8]

    python scripts/feather_alpha_cubic.py --self-test

Inputs do not need to share dimensions: every panel is laid out at its own
native size (never resampled) and the strip width is the sum of the panel
widths plus gaps.
"""
from __future__ import annotations

import argparse
import os
import re
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFont

SQRT2 = 1.41421356
INF = np.float32(1.0e20)
HEADER_H = 26
GAP_BG = (34, 34, 38)
CHECKER_DARK = 58
CHECKER_LIGHT = 86


# --------------------------------------------------------------------------- #
# distance transform
# --------------------------------------------------------------------------- #
def chamfer_distance(support: np.ndarray) -> np.ndarray:
    """Two-pass chamfer DT: distance from each pixel to the nearest !support px.

    ``support`` is a boolean array (True = inside the shape).  The transform is
    computed strictly over the real array; nothing outside the image is treated
    as background.  That is what keeps a frame-cropped subject at full alpha on
    the crop border.
    """
    h, w = support.shape
    d = np.where(support, INF, np.float32(0.0)).astype(np.float32)
    if h == 0 or w == 0:
        return d

    xs = np.arange(w, dtype=np.float32)

    # forward pass (top-left -> bottom-right)
    for y in range(h):
        row = d[y]
        if y > 0:
            top = d[y - 1]
            np.minimum(row, top + np.float32(1.0), out=row)
            row[1:] = np.minimum(row[1:], top[:-1] + np.float32(SQRT2))
            row[:-1] = np.minimum(row[:-1], top[1:] + np.float32(SQRT2))
        # left-to-right: min_k<=x (base[k] + (x - k))
        row[:] = np.minimum(row, np.minimum.accumulate(row - xs) + xs)

    # backward pass (bottom-right -> top-left)
    for y in range(h - 1, -1, -1):
        row = d[y]
        if y < h - 1:
            bot = d[y + 1]
            np.minimum(row, bot + np.float32(1.0), out=row)
            row[1:] = np.minimum(row[1:], bot[:-1] + np.float32(SQRT2))
            row[:-1] = np.minimum(row[:-1], bot[1:] + np.float32(SQRT2))
        # right-to-left: same 1D scan on the reversed row
        rev = row[::-1]
        rev[:] = np.minimum(rev, np.minimum.accumulate(rev - xs) + xs)

    return d


def cubic_ramp(d: np.ndarray, width: float) -> np.ndarray:
    t = np.clip(d / np.float32(width), 0.0, 1.0).astype(np.float32)
    return (1.0 - (1.0 - t) ** 3).astype(np.float32)


# --------------------------------------------------------------------------- #
# core feathered alpha
# --------------------------------------------------------------------------- #
def feathered_alpha(
    alpha_u8: np.ndarray, width: float, feather_out: float = 0.0
) -> tuple[np.ndarray, np.ndarray | None, np.ndarray | None]:
    """Return (alpha_out_u8, d, ramp).  d/ramp are None for a fully opaque image.

    ``width == 0`` disables feathering: the alpha is returned bit-identical and
    d/ramp are None (nothing was computed).
    """
    if width < 0:
        raise ValueError("--feather-width must be >= 0")
    if width == 0:
        return alpha_u8.copy(), None, None

    a = alpha_u8.astype(np.float32) / np.float32(255.0)
    support = a > 0.0

    # Degenerate: no A == 0 pixel at all -> nothing to feather.
    if not np.any(~support):
        out = np.clip(np.rint(a * 255.0), 0, 255).astype(np.uint8)
        return out, None, None

    d = chamfer_distance(support)
    ramp = cubic_ramp(d, width)

    a_out = a * ramp

    if feather_out > 0.0:
        margin = float(width) * float(feather_out) / 100.0
        if margin > 0.0:
            # distance from each non-support pixel to the nearest support pixel
            d_out = chamfer_distance(~support)
            outside = (~support) & (d_out <= np.float32(margin))
            if np.any(outside):
                # nearest-alpha fill, one pixel per iteration
                filled = a.copy()
                known = support.copy()
                for _ in range(int(np.ceil(margin))):
                    nbr = np.zeros_like(known)
                    nbr[1:, :] |= known[:-1, :]
                    nbr[:-1, :] |= known[1:, :]
                    nbr[:, 1:] |= known[:, :-1]
                    nbr[:, :-1] |= known[:, 1:]
                    vals = np.zeros_like(filled)
                    cnt = np.zeros_like(filled)
                    for src, dst in (
                        ((slice(1, None), slice(None)), (slice(None, -1), slice(None))),
                        ((slice(None, -1), slice(None)), (slice(1, None), slice(None))),
                        ((slice(None), slice(1, None)), (slice(None), slice(None, -1))),
                        ((slice(None), slice(None, -1)), (slice(None), slice(1, None))),
                    ):
                        m = ~known[dst] & known[src]
                        vals[dst] += np.where(m, filled[src], 0.0)
                        cnt[dst] += m
                    newly = (~known) & (cnt > 0)
                    filled[newly] = vals[newly] / cnt[newly]
                    known |= newly
                    if np.all(known | ~outside):
                        break
                t_out = np.clip(d_out / np.float32(margin), 0.0, 1.0)
                ramp_out = (1.0 - t_out) ** 3  # 1 at the support, 0 at margin
                a_out = np.where(outside, filled * ramp_out, a_out)

    alpha_out = np.clip(np.rint(a_out * 255.0), 0, 255).astype(np.uint8)
    return alpha_out, d, ramp


# --------------------------------------------------------------------------- #
# rendering
# --------------------------------------------------------------------------- #
def checker_image(w: int, h: int, square: int) -> Image.Image:
    if square < 1:
        square = 1
    yy = np.arange(h) // square
    xx = np.arange(w) // square
    parity = ((yy[:, None] + xx[None, :]) & 1).astype(np.uint8)
    rgb = np.empty((h, w, 3), dtype=np.uint8)
    rgb[parity == 0] = CHECKER_DARK
    rgb[parity == 1] = CHECKER_LIGHT
    return Image.fromarray(rgb, "RGB").convert("RGBA")


def composite_panel(im: Image.Image, alpha_u8: np.ndarray, checker: int) -> Image.Image:
    r, g, b, _ = im.split()
    feathered = Image.merge("RGBA", (r, g, b, Image.fromarray(alpha_u8, "L")))
    board = checker_image(im.width, im.height, checker)
    return Image.alpha_composite(board, feathered)


def safe_label(label: str) -> str:
    return re.sub(r"[^A-Za-z0-9._-]+", "_", label).strip("_") or "panel"


def save_png(img: Image.Image, path: Path) -> None:
    """Save a PNG atomically: write a sibling .tmp, then replace the target.

    A failed encode never truncates an existing output or leaves a 0-byte file.
    """
    tmp = path.with_name(path.name + ".tmp")
    img.save(tmp, format="PNG", compress_level=1)
    os.replace(tmp, path)


def stats(alpha_in: np.ndarray, alpha_out: np.ndarray, d, width: float):
    diff = np.abs(alpha_out.astype(np.int16) - alpha_in.astype(np.int16))
    changed = int(np.count_nonzero(diff))
    max_delta = int(diff.max()) if diff.size else 0
    if d is None:
        interior_changed, interior_max = 0, 0
    else:
        mask = d >= np.float32(width)
        if np.any(mask):
            idiff = diff[mask]
            interior_changed = int(np.count_nonzero(idiff))
            interior_max = int(idiff.max())
        else:
            interior_changed, interior_max = 0, 0
    return changed, max_delta, interior_changed, interior_max


# --------------------------------------------------------------------------- #
# self test
# --------------------------------------------------------------------------- #
def run_self_test() -> int:
    ok = True

    # --- soft-edged disc touching the left and top frame edges ---------------
    yy, xx = np.mgrid[0:64, 0:64]
    r = np.sqrt(xx.astype(np.float64) ** 2 + yy.astype(np.float64) ** 2)
    a = np.clip((70.0 - r) / 20.0, 0.0, 1.0)  # alpha > 0 at x=0 and y=0
    a_u8 = np.clip(np.rint(a * 255.0), 0, 255).astype(np.uint8)

    out, d, ramp = feathered_alpha(a_u8, 4.0)
    diff = np.abs(out.astype(np.int16) - a_u8.astype(np.int16))

    edge_delta = max(int(diff[0, :].max()), int(diff[:, 0].max()))
    interior_mask = d >= np.float32(4.0)
    interior_delta = int(diff[interior_mask].max()) if np.any(interior_mask) else 0
    changed = diff > 0
    rim = (r >= 49.0) & (r <= 71.0)
    outside_rim = int(np.count_nonzero(changed & ~rim))
    finite = bool(np.isfinite(d).all() and np.isfinite(ramp).all())
    edge_alpha_present = bool(a_u8[0, :].max() > 0 and a_u8[:, 0].max() > 0)

    checks = [
        ("disc: alpha touches left/top edge", edge_alpha_present),
        ("disc: frame-edge alpha unchanged (max delta 0)", edge_delta == 0),
        ("disc: interior (d >= W) unchanged (max delta 0)", interior_delta == 0),
        ("disc: only the interior rim tapered", int(np.count_nonzero(changed)) > 0 and outside_rim == 0),
        ("disc: no non-finite values", finite),
    ]

    # --- fully opaque 32x32 ---------------------------------------------------
    rng = np.random.default_rng(0)
    opaque = np.full((32, 32), 255, dtype=np.uint8)
    out2, d2, ramp2 = feathered_alpha(opaque, 4.0)
    opaque_identity = bool(np.array_equal(out2, opaque) and d2 is None and ramp2 is None)
    checks.append(("opaque 32x32: output alpha identical", opaque_identity))

    # --- W=0: feathering disabled, alpha passes through bit-identical --------
    noise = rng.integers(0, 256, size=(40, 48), dtype=np.uint8)
    out0, d0, ramp0 = feathered_alpha(noise, 0)
    zero_identity = bool(np.array_equal(out0, noise) and d0 is None and ramp0 is None)
    checks.append(("W=0: alpha bit-identical, no transform", zero_identity))

    print("self-test:")
    for name, passed in checks:
        ok &= passed
        print(f"  [{'PASS' if passed else 'FAIL'}] {name}")
    print(
        f"  disc: changed px={int(np.count_nonzero(changed))}, "
        f"edge max delta={edge_delta}, interior max delta={interior_delta}"
    )
    return 0 if ok else 1


# --------------------------------------------------------------------------- #
# main
# --------------------------------------------------------------------------- #
def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--inputs", nargs="+", help="input RGBA PNGs")
    p.add_argument("--labels", nargs="+", help="one label per input")
    p.add_argument("--output", help="output strip path")
    p.add_argument("--feather-width", type=int, default=4, help="feather width in px, 0 disables feathering (default 4)")
    p.add_argument("--feather-out", type=float, default=0.0, help="allow outward feather, percent of W (default 0)")
    p.add_argument("--checker", type=int, default=16, help="checker square size in px (default 16)")
    p.add_argument("--gap", type=int, default=8, help="gap between panels in px (default 8)")
    p.add_argument("--self-test", action="store_true", help="run synthetic correctness tests and exit")
    args = p.parse_args(argv)

    if args.self_test:
        return run_self_test()

    if not args.inputs or not args.output:
        p.error("--inputs and --output are required (or use --self-test)")
    if args.feather_width < 0:
        print("error: --feather-width must be >= 0", file=sys.stderr)
        return 2
    if args.labels is None:
        args.labels = [Path(x).stem for x in args.inputs]
    if len(args.labels) != len(args.inputs):
        print("error: --labels must have one entry per input", file=sys.stderr)
        return 2

    paths = [Path(x) for x in args.inputs]
    for path in paths:
        if not path.is_file():
            print(f"error: input not found: {path}", file=sys.stderr)
            return 2

    images = [Image.open(path) for path in paths]
    for im in images:
        im.load()

    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    stem = output.stem

    panels: list[Image.Image] = []
    panel_paths: list[Path] = []
    print(f"feather width: {args.feather_width}px  feather-out: {args.feather_out}%  checker: {args.checker}px  gap: {args.gap}px")
    for path, label, im in zip(paths, args.labels, images):
        native_size = im.size
        if im.mode != "RGBA":
            im = im.convert("RGBA")
        alpha_in = np.ascontiguousarray(np.asarray(im.getchannel("A"), dtype=np.uint8))
        alpha_out, d, ramp = feathered_alpha(alpha_in, args.feather_width, args.feather_out)
        changed, max_delta, int_changed, int_max = stats(alpha_in, alpha_out, d, args.feather_width)
        panel = composite_panel(im, alpha_out, args.checker)
        if panel.size != native_size:
            print(
                f"error: panel for {path} is {panel.width}x{panel.height}, "
                f"expected its source size {native_size[0]}x{native_size[1]} (no resampling allowed)",
                file=sys.stderr,
            )
            return 2
        panel_path = output.with_name(f"{stem}__{safe_label(label)}.png")
        save_png(panel, panel_path)
        panels.append(panel)
        panel_paths.append(panel_path)
        print(
            f"{path}: {im.width}x{im.height}  changed={changed:,}  max_delta={max_delta}  "
            f"interior_changed={int_changed}  interior_max_delta={int_max}  -> {panel_path}"
        )

    gap = max(0, args.gap)
    strip_w = sum(panel.width for panel in panels) + gap * (len(panels) - 1)
    strip_h = max(panel.height for panel in panels) + HEADER_H
    strip = Image.new("RGB", (strip_w, strip_h), GAP_BG)
    draw = ImageDraw.Draw(strip)
    try:
        font = ImageFont.load_default()
    except Exception:  # pragma: no cover
        font = None
    text_color = (225, 225, 230)

    x = 0
    for panel, label in zip(panels, args.labels):
        text = f"{label} \u00b7 no feather" if args.feather_width == 0 else f"{label} \u00b7 {args.feather_width}px"
        draw.text((x + 6, 7), text, fill=text_color, font=font)
        strip.paste(panel.convert("RGB"), (x, HEADER_H))
        x += panel.width + gap

    save_png(strip, output)

    # Prove panes are byte-identical to the individually written files.
    x = 0
    mismatch = 0
    for panel, panel_path in zip(panels, panel_paths):
        saved = np.asarray(Image.open(panel_path).convert("RGB"))
        region = np.asarray(strip.crop((x, HEADER_H, x + panel.width, HEADER_H + panel.height)))
        mismatch += int(np.count_nonzero(saved != region))
        x += panel.width + gap
    print(f"strip size: {strip_w}x{strip_h} (header {HEADER_H}px, gap {gap}px)")
    print(f"panel pixels vs individual files: {mismatch} differing bytes")
    return 0 if mismatch == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
