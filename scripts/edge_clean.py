#!/usr/bin/env python3
"""Hard-edge cleanup for the raw 6K model outputs.

Remove (alpha = 0, RGB = 0) every pixel that is *all* of ``alpha <
--alpha-threshold``, ``max(R,G,B) - min(R,G,B) <= --sat-threshold`` and
``0.299R + 0.587G + 0.114B <= --lum-threshold``: a non-almost-opaque,
untinted black/grey halo pixel.  RGBA results go to
``<root>/_edge-clean/`` with 32 px ``#FFFFFF``/``#B4B4B4`` checkerboard
previews under ``_edge-clean/_preview``; sources are read-only.  Report:
``_edge-clean/_edge.json``.
"""

from __future__ import annotations

import argparse, io, json, os, sys
from pathlib import Path
from uuid import uuid4

import numpy as np
from PIL import Image

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_ROOT = "model-testing-6k"
OUT_NAME, PREVIEW_NAME = "_edge-clean", "_preview"
LAYERS = ("c0", "c3", "c6")
SKIP = {"_preview", OUT_NAME, "_alpha-pass", "source", "_compare", "_tmp"}
CHECKER_SQUARE, COMPRESS_LEVEL = 32, 6
CHECKER_COLORS = ((255, 255, 255), (180, 180, 180))  # #FFFFFF / #B4B4B4


def parse_args(argv=None):
    p = argparse.ArgumentParser(description="Remove dark grey, non-opaque edge pixels.")
    p.add_argument("--root", default=DEFAULT_ROOT, help="raw-output root")
    p.add_argument("--alpha-threshold", type=int, default=250, help="alpha below this (250)")
    p.add_argument("--sat-threshold", type=int, default=16, help="max chroma (16)")
    p.add_argument("--lum-threshold", type=int, default=128, help="max luma (128)")
    p.add_argument("--dry-run", action="store_true", help="report without writing")
    return p.parse_args(argv)


def find_raw(root: Path) -> list[Path]:
    paths: list[Path] = []
    for character in sorted(p for p in root.iterdir() if p.is_dir()):
        if character.name not in SKIP:
            for layer in LAYERS:
                folder = character / layer
                if folder.is_dir():
                    paths += sorted(p for p in folder.glob("*.png") if p.is_file())
    return paths


def remove_mask(rgba, alpha, sat, lum):
    rgb = rgba[:, :, :3].astype(np.int16)
    chroma = rgb.max(axis=2) - rgb.min(axis=2)
    luma = rgb[:, :, 0] * 0.299 + rgb[:, :, 1] * 0.587 + rgb[:, :, 2] * 0.114
    return (rgba[:, :, 3] < alpha) & (chroma <= sat) & (luma <= lum)


def alpha_bbox(alpha):
    ys, xs = np.nonzero(alpha > 0)
    return None if not ys.size else [int(xs.min()), int(ys.min()),
                                     int(xs.max()) + 1, int(ys.max()) + 1]


def sample_of(mask, rgba):
    visible = mask & (rgba[:, :, 3] > 0)
    ys, xs = np.nonzero(visible if visible.any() else mask)
    if not ys.size:
        return None
    y, x = int(ys[0]), int(xs[0])
    return {"x": x, "y": y, "rgba": [int(v) for v in rgba[y, x]]}


def checkerboard(size):
    w, h = size
    yy = (np.arange(h) // CHECKER_SQUARE)[:, None]
    xx = (np.arange(w) // CHECKER_SQUARE)[None, :]
    tiles = np.where(((yy + xx) & 1)[..., None], CHECKER_COLORS[0], CHECKER_COLORS[1])
    return Image.fromarray(tiles.astype(np.uint8), "RGB").convert("RGBA")


def atomic_write_bytes(data, dst):
    dst.parent.mkdir(parents=True, exist_ok=True)
    temp = dst.with_name(f".{dst.name}.{os.getpid()}.{uuid4().hex[:8]}.tmp")
    try:
        temp.write_bytes(data)
        os.replace(temp, dst)
    finally:
        temp.unlink(missing_ok=True)


def png_bytes(image, icc=None):
    buffer = io.BytesIO()
    kwargs = {"format": "PNG", "compress_level": COMPRESS_LEVEL, "optimize": False}
    if icc:
        kwargs["icc_profile"] = icc
    image.save(buffer, **kwargs)
    return buffer.getvalue()


def process(path, root, out_root, args):
    with Image.open(path) as opened:
        icc = opened.info.get("icc_profile")
        rgba = np.asarray(opened.convert("RGBA")).copy()
    mask = remove_mask(rgba, args.alpha_threshold, args.sat_threshold, args.lum_threshold)
    alpha_before = rgba[:, :, 3].copy()
    alpha_positive = int((alpha_before > 0).sum())
    removed_visible = int((mask & (alpha_before > 0)).sum())
    sample = sample_of(mask, rgba)
    before = alpha_bbox(alpha_before)
    rgba[mask] = 0
    after = alpha_bbox(rgba[:, :, 3])
    grew = after is not None and (before is None or after[0] < before[0]
                                  or after[1] < before[1] or after[2] > before[2]
                                  or after[3] > before[3])
    result = Image.fromarray(rgba, "RGBA")
    rel = path.relative_to(root)
    if not args.dry_run:
        atomic_write_bytes(png_bytes(result, icc), out_root / rel)
        pre = Image.alpha_composite(checkerboard(result.size), result).convert("RGB")
        atomic_write_bytes(png_bytes(pre), out_root / PREVIEW_NAME / rel)
    return {"path": rel.as_posix(), "removed": int(mask.sum()),
            "removed_visible": removed_visible, "alpha_positive": alpha_positive,
            "removed_fraction": removed_visible / alpha_positive if alpha_positive else 0.0,
            "alpha_bbox_before": before, "alpha_bbox_after": after,
            "bbox_grew": grew, "sample": sample}


def main(argv=None):
    args = parse_args(argv)
    root = Path(args.root)
    root = root if root.is_absolute() else REPO_ROOT / root
    if not root.is_dir():
        print(f"error: root is not a directory: {root}", file=sys.stderr)
        return 2
    paths = find_raw(root)
    if not paths:
        print(f"error: no <Character>/<c0|c3|c6>/<model>.png under {root}", file=sys.stderr)
        return 2
    out_root = root / OUT_NAME
    print(f"Edge clean{' [dry-run]' if args.dry_run else ''}: alpha<{args.alpha_threshold} "
          f"sat<={args.sat_threshold} luma<={args.lum_threshold} -> alpha=0, RGB=0")
    records, failures = [], 0
    for path in paths:
        rel = path.relative_to(root).as_posix()
        try:
            record = process(path, root, out_root, args)
        except Exception as exc:
            failures += 1
            print(f"FAIL {rel}: {type(exc).__name__}: {exc}")
            continue
        records.append(record)
        sample = record["sample"]
        hint = f" sample={sample['rgba']}@{sample['x']},{sample['y']}" if sample else ""
        print(f"OK   {rel}: removed={record['removed']} "
              f"({record['removed_fraction'] * 100:.2f}% of alpha>0) bbox "
              f"{record['alpha_bbox_before']}->{record['alpha_bbox_after']}"
              f"{' BBOX-GREW' if record['bbox_grew'] else ''}{hint}")
    total_removed = sum(r["removed"] for r in records)
    total_visible = sum(r["removed_visible"] for r in records)
    total_alpha = sum(r["alpha_positive"] for r in records)
    grown = sum(r["bbox_grew"] for r in records)
    pct = total_visible / total_alpha * 100 if total_alpha else 0.0
    print(f"\nSummary: {len(records)} file(s), {failures} failure(s), {total_removed} removed "
          f"({total_visible} from alpha>0, {pct:.2f}% of {total_alpha}), {grown} bbox growth(s)")
    if not args.dry_run:
        report_path = out_root / "_edge.json"
        report_path.parent.mkdir(parents=True, exist_ok=True)
        report_path.write_text(json.dumps({
            "thresholds": {"alpha": args.alpha_threshold, "saturation": args.sat_threshold,
                           "luma": args.lum_threshold},
            "root": str(root), "files": records}, indent=2, ensure_ascii=False),
            encoding="utf-8")
        print(f"report: {report_path}")
    return 1 if failures or grown else 0


if __name__ == "__main__":
    raise SystemExit(main())
