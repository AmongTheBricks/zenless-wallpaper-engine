#!/usr/bin/env python3
"""Blur, cut and feather the alpha of every model-testing PNG.

For each ``model-testing/<Character>/<c0|c3|c6>/<model>.png`` the pipeline is:

1. Gaussian-blur the original alpha (``--blur-radius``, default 6 px).
2. Cut the blurred alpha (``--cutoff``):

   * ``clamp`` (default): ``min(blurred, original)`` - no pixel can exceed
     the original alpha, so the blur cannot bleed outward.
   * ``mask``: ``blurred * (original > 0)`` - keeps only pixels that were
     already (partly) opaque.
   * ``none``: the raw blurred alpha.

3. Feather the *cut* alpha inward: the silhouette (``cut > 8``) is converted
   to a Euclidean inside-distance, scaled by ``--width``, eased with
   ``--easing``/``--ease-power`` and multiplied into the cut alpha:

       t = clip(edt(cut > 8) / width, 0, 1)
       t = easing(t, ease_power)          # default ease-out: t = 1-(1-t)**3
       alpha_out = round(cut * t)

   The ease-out default with ``--ease-power 3`` is therefore exactly
   ``t = 1 - (1 - t) ** 3``, applied multiplicatively to the blurred+clamped
   (``cut = min(blurred, source)``) alpha.

RGB is copied through bit-identically.  Results go to
``model-testing/_alpha-pass/`` (RGBA) with checkerboard previews under
``_alpha-pass/_preview/``.  Sources are never written.

Verification: the output alpha never exceeds the source, the ``alpha > 8``
bounding box never grows, and pixels that were fully transparent stay fully
transparent.  The interior is intentionally *not* required to be unchanged -
the blur is meant to soften it.
"""
from __future__ import annotations

import argparse
import os
import sys
import time
from pathlib import Path
from uuid import uuid4

import numpy as np
from PIL import Image, ImageChops, ImageFilter
from scipy.ndimage import distance_transform_edt as edt

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
DEFAULT_ROOT = REPO_ROOT / "model-testing"
OUT_NAME = "_alpha-pass"
PREVIEW_NAME = "_preview"
SKIP_TOP = {"_alpha-preview", OUT_NAME, "_compare", "_models", "_tmp", "source"}
LAYERS = ("c0", "c3", "c6")
ALPHA_THRESHOLD = 8
COMPRESS_LEVEL = 6
CHECKER_SQUARE = 32
CHECKER_COLORS = ((255, 255, 255), (180, 180, 180))


def parse_args(argv=None):
    p = argparse.ArgumentParser(description="Blur, cut and feather model-testing alpha channels.")
    p.add_argument("--root", type=Path, default=DEFAULT_ROOT,
                   help=f"model-testing root (default: {DEFAULT_ROOT})")
    p.add_argument("--width", type=float, default=4.0, help="inner feather width in px (default: 4.0)")
    p.add_argument("--mode", choices=("inner",), default="inner",
                   help="inner = soften inward only (default: inner)")
    p.add_argument("--easing", choices=("linear", "ease-in", "ease-out", "ease-in-out"),
                   default="ease-out", help="ramp curve (default: ease-out)")
    p.add_argument("--ease-power", type=float, default=3.0,
                   help="exponent for ease-in/ease-out, must be > 0 (default: 3.0)")
    p.add_argument("--blur-radius", type=float, default=6.0,
                   help="Gaussian radius in px (default: 6.0; <= 0 disables the blur)")
    p.add_argument("--cutoff", choices=("clamp", "mask", "none"), default="clamp",
                   help="how the blurred alpha is limited before feathering (default: clamp)")
    return p.parse_args(argv)


def find_images(root: Path) -> list[Path]:
    found = []
    for path in sorted(root.rglob("*.png")):
        rel = path.relative_to(root)
        if len(rel.parts) != 3 or rel.parts[0].casefold() in SKIP_TOP or rel.parts[1] not in LAYERS:
            continue
        found.append(path)
    return found


def apply_easing(t: np.ndarray, easing: str, power: float) -> np.ndarray:
    if easing == "linear":
        return t
    if easing == "ease-in":
        return t ** power
    if easing == "ease-out":
        return 1.0 - (1.0 - t) ** power
    if easing == "ease-in-out":
        return t * t * (3.0 - 2.0 * t)
    raise ValueError(f"unknown easing: {easing!r}")


def easing_formula(easing: str, power: float) -> str:
    """Human readable formula for the selected easing curve."""
    if easing == "linear":
        return "t"
    if easing == "ease-in":
        return f"t**{power:g}"
    if easing == "ease-out":
        return f"1-(1-t)**{power:g}"
    if easing == "ease-in-out":
        return "t*t*(3-2*t)"
    raise ValueError(f"unknown easing: {easing!r}")


def cut_alpha(alpha: np.ndarray, blur: float, cutoff: str) -> np.ndarray:
    """Blur the alpha, then limit it according to ``cutoff``."""
    source = alpha.astype(np.float32)
    if blur > 0:
        blurred = np.asarray(
            Image.fromarray(alpha, "L").filter(ImageFilter.GaussianBlur(blur)),
            dtype=np.float32,
        )
    else:
        blurred = source.copy()
    if cutoff == "clamp":
        return np.minimum(blurred, source)
    if cutoff == "mask":
        return blurred * (alpha > 0)
    if cutoff == "none":
        return blurred
    raise ValueError(f"unknown cutoff: {cutoff!r}")


def render_alpha(alpha: np.ndarray, width: float, easing: str, power: float,
                 blur: float, cutoff: str) -> np.ndarray:
    """Return the feathered uint8 alpha plane for one source alpha plane."""
    cut = cut_alpha(alpha, blur, cutoff)
    mask = cut > ALPHA_THRESHOLD
    inside = edt(mask).astype(np.float32)
    t = np.clip(inside / width, 0.0, 1.0)
    t = apply_easing(t, easing, power).astype(np.float32)
    return np.rint(cut * t).clip(0, 255).astype(np.uint8)


def alpha_bbox(alpha: np.ndarray):
    ys, xs = np.nonzero(alpha > ALPHA_THRESHOLD)
    if not ys.size:
        return None
    return int(xs.min()), int(ys.min()), int(xs.max()) + 1, int(ys.max()) + 1


def bbox_growth(before, after) -> dict[str, int]:
    if after is None:
        return {"left": 0, "upper": 0, "right": 0, "lower": 0}
    if before is None:
        return {"left": 1, "upper": 1, "right": 1, "lower": 1}
    return {"left": before[0] - after[0], "upper": before[1] - after[1],
            "right": after[2] - before[2], "lower": after[3] - before[3]}


def alpha_stats(src_a: np.ndarray, out_a: np.ndarray) -> dict:
    """Numeric comparison of source and output alpha planes."""
    delta = out_a.astype(np.int16) - src_a.astype(np.int16)
    exterior = out_a[src_a == 0]
    return {
        "mad": float(np.abs(delta).mean(dtype=np.float64)),
        "max_delta": int(np.abs(delta).max()),
        "bbox_before": alpha_bbox(src_a),
        "bbox_after": alpha_bbox(out_a),
        "exterior_pixels": int((exterior != 0).sum()),
        "exterior_max": int(exterior.max()) if exterior.size else 0,
    }


def atomic_save(image: Image.Image, dst: Path, icc: bytes | None = None) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    temp = dst.with_name(f".{dst.name}.{os.getpid()}.{uuid4().hex[:8]}.tmp")
    kwargs = {"format": "PNG", "compress_level": COMPRESS_LEVEL, "optimize": False}
    if icc:
        kwargs["icc_profile"] = icc
    try:
        image.save(temp, **kwargs)
        os.replace(temp, dst)
    finally:
        temp.unlink(missing_ok=True)


def checkerboard(size: tuple[int, int]) -> Image.Image:
    w, h = size
    yy = (np.arange(h) // CHECKER_SQUARE)[:, None]
    xx = (np.arange(w) // CHECKER_SQUARE)[None, :]
    tiles = np.where(((yy + xx) & 1)[..., None], CHECKER_COLORS[0], CHECKER_COLORS[1]).astype(np.uint8)
    return Image.fromarray(tiles, "RGB")


def verify(src: Image.Image, out: Image.Image, preview: Image.Image,
           expected: np.ndarray) -> list[str]:
    errors = []
    if src.size != out.size:
        errors.append(f"dims {src.size} -> {out.size}")
    if ImageChops.difference(src.convert("RGB"), out.convert("RGB")).getbbox() is not None:
        errors.append("RGB changed")
    src_a = np.asarray(src.getchannel("A"))
    out_a = np.asarray(out.getchannel("A"))
    if not np.array_equal(out_a, expected):
        errors.append("saved alpha differs from rendered alpha")
    if int((out_a > src_a).sum()):
        errors.append("alpha exceeds source")
    growth = bbox_growth(alpha_bbox(src_a), alpha_bbox(out_a))
    if any(v > 0 for v in growth.values()):
        errors.append(f"alpha bbox grew {growth}")
    exterior = out_a[src_a == 0]
    if exterior.size and int((exterior != 0).sum()):
        errors.append(f"exterior alpha not zero ({int((exterior != 0).sum())} px, "
                      f"max {int(exterior.max())})")
    if preview.size != src.size or preview.mode != "RGB":
        errors.append(f"preview {preview.mode} {preview.size}")
    return errors


def fmt_bbox(box) -> str:
    return "none" if box is None else f"{box[0]},{box[1]},{box[2]},{box[3]}"


def process(path: Path, root: Path, out_root: Path, args) -> tuple[list[str], dict]:
    with Image.open(path) as opened:
        icc = opened.info.get("icc_profile")
        src = opened.convert("RGBA")
    red, green, blue, alpha = src.split()
    new_alpha = render_alpha(np.asarray(alpha), args.width, args.easing,
                             args.ease_power, args.blur_radius, args.cutoff)
    result = Image.merge("RGBA", (red, green, blue, Image.fromarray(new_alpha, "L")))
    rel = path.relative_to(root)
    preview = Image.alpha_composite(checkerboard(src.size).convert("RGBA"), result).convert("RGB")
    atomic_save(result, out_root / rel, icc)
    atomic_save(preview, out_root / PREVIEW_NAME / rel)
    with Image.open(out_root / rel) as opened:
        saved = opened.convert("RGBA")
    src_a = np.asarray(src.getchannel("A"))
    out_a = np.asarray(saved.getchannel("A"))
    return verify(src, saved, preview, new_alpha), alpha_stats(src_a, out_a)


def main(argv=None) -> int:
    args = parse_args(argv)
    if args.width <= 0:
        print("error: --width must be > 0", file=sys.stderr)
        return 2
    if args.ease_power <= 0:
        print("error: --ease-power must be > 0", file=sys.stderr)
        return 2
    formula = easing_formula(args.easing, args.ease_power)
    probe = np.linspace(0.0, 1.0, 11, dtype=np.float32)
    expected = apply_easing(probe, args.easing, args.ease_power)
    if not np.allclose(expected, 1.0 - (1.0 - probe) ** args.ease_power) \
            and args.easing == "ease-out":
        print("error: ease-out does not match 1-(1-t)**power", file=sys.stderr)
        return 2
    cut_desc = ("min(blur(source), source)" if args.cutoff == "clamp"
                else "blur(source) * (source > 0)" if args.cutoff == "mask"
                else "blur(source)")
    print(f"Feather: easing={args.easing} (power={args.ease_power:g}) -> {formula}; "
          f"width={args.width:g}px mode={args.mode} blur-radius={args.blur_radius:g}px "
          f"cutoff={args.cutoff} [{cut_desc}]; alpha_out = round(cut * eased)")
    root, out_root = args.root, args.root / OUT_NAME
    if not root.is_dir():
        print(f"error: root is not a directory: {root}", file=sys.stderr)
        return 2
    paths = find_images(root)
    if not paths:
        print(f"error: no <Character>/<c0|c3|c6>/<model>.png files under {root}", file=sys.stderr)
        return 2
    started, failures = time.perf_counter(), 0
    for path in paths:
        rel = path.relative_to(root).as_posix()
        try:
            errors, stats = process(path, root, out_root, args)
        except Exception as exc:  # keep going, report the file
            failures += 1
            print(f"FAIL {rel}: {type(exc).__name__}: {exc}")
            continue
        if errors:
            failures += 1
        status = "FAIL" if errors else "OK  "
        print(f"{status} {rel}: MAD={stats['mad']:.3f} "
              f"bbox={fmt_bbox(stats['bbox_before'])}->{fmt_bbox(stats['bbox_after'])} "
              f"max|d|={stats['max_delta']} "
              f"exterior={stats['exterior_pixels']}px/max{stats['exterior_max']}")
        for error in errors:
            print(f"       - {error}")
    elapsed = time.perf_counter() - started
    print(f"\nSummary: {len(paths)} file(s) processed, {failures} failure(s), {elapsed:.2f} s "
          f"(width={args.width:g}, mode={args.mode}, easing={args.easing}, "
          f"ease-power={args.ease_power:g}, formula={formula}, "
          f"blur-radius={args.blur_radius:g}, cutoff={args.cutoff})")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
