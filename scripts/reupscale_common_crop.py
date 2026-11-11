#!/usr/bin/env python3
"""Crop all layers of a character to one common vertical band, then upscale.

Per-layer crops give different heights (Piper 834/833/832), so upscaled widths
differ and the layers stop sharing a canvas.  This driver intersects the opaque
row sets, crops c0/c3/c6 with that one band (full width, ICC preserved), stages
the result and runs ``zzz_upscale.cli.main`` with ``--no-move-originals``.
"""
from __future__ import annotations

import argparse, shutil, sys, tempfile
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np
from PIL import Image

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

from zzz_upscale.cli import main as cli_main  # noqa: E402

LAYER_NAMES = ("image-c0.png", "image-c3.png", "image-c6.png")
REFERENCE_LAYER = LAYER_NAMES[0]
DEFAULT_SOURCE = REPO_ROOT / "originalArt"
DEFAULT_OUTPUT = REPO_ROOT / "ZZZ Mindscape Cinema Wallpapers"
DEFAULT_STAGING = Path(tempfile.gettempdir()) / "zzz_common_crop"
VISIBLE_ALPHA, VISIBLE_MIN, FALLBACK_ALPHA = 252, 2, 8
PNG_COMPRESS_LEVEL = 1

@dataclass
class LayerCrop:
    name: str
    image: Image.Image
    width: int
    height: int
    icc: bytes | None
    top: int | None
    bottom: int | None

@dataclass
class CharacterPlan:
    rel: Path
    layers: list[LayerCrop] = field(default_factory=list)
    band: tuple[int, int] | None = None
    mode: str = ""
    errors: list[str] = field(default_factory=list)
    skip_reason: str | None = None

def find_character_dirs(root: Path, only: str | None) -> list[Path]:
    found = {p.parent for p in root.rglob(REFERENCE_LAYER) if p.is_file()}
    dirs = sorted(found, key=lambda p: p.relative_to(root).as_posix().casefold())
    if only:
        needle = only.casefold()
        dirs = [d for d in dirs if needle in d.relative_to(root).as_posix().casefold()]
    return dirs

def load_layer(path: Path) -> LayerCrop:
    with Image.open(path) as src:
        image, size, icc = src.convert("RGBA"), src.size, src.info.get("icc_profile")
    alpha = np.asarray(image, dtype=np.uint8)[:, :, 3]
    rows = np.flatnonzero((alpha >= VISIBLE_ALPHA).sum(axis=1) >= VISIBLE_MIN)
    if rows.size == 0:
        rows = np.flatnonzero((alpha > FALLBACK_ALPHA).any(axis=1))
    return LayerCrop(path.name, image, size[0], size[1], icc,
                     int(rows[0]) if rows.size else None,
                     int(rows[-1]) if rows.size else None)

def layer_label(name: str) -> str:
    """'image-c0.png' -> 'c0', for compact canvas-mismatch reports."""
    return Path(name).stem.replace("image-", "")

def plan_character(folder: Path, root: Path) -> CharacterPlan:
    """Load present layers and compute the common band."""
    plan = CharacterPlan(folder.relative_to(root))
    for name in LAYER_NAMES:
        path = folder / name
        if path.is_file():
            try:
                plan.layers.append(load_layer(path))
            except Exception as exc:
                plan.errors.append(f"{name}: {exc}")
    if len({(l.width, l.height) for l in plan.layers}) > 1:
        detail = ", ".join(f"{layer_label(l.name)}={l.width}x{l.height}"
                           for l in plan.layers)
        plan.skip_reason = (f"source canvases differ ({detail}); "
                            "refusing a common band.")
        return plan
    bounds = [(l.top, l.bottom) for l in plan.layers if l.top is not None]
    if not bounds:
        plan.errors.append("no opaque rows in any layer")
        return plan
    top, bottom = max(b[0] for b in bounds), min(b[1] for b in bounds)
    plan.mode = "intersection"
    if top > bottom:  # disjoint layers: keep all content via the union
        top, bottom = min(b[0] for b in bounds), max(b[1] for b in bounds)
        plan.mode = "union (empty intersection)"
    plan.band = (top, bottom)
    return plan

def write_crops(plan: CharacterPlan, staging: Path) -> int:
    """Write every layer cropped to the common band; return the layer count."""
    assert plan.band is not None
    top, bottom = plan.band
    out_dir = staging / plan.rel
    out_dir.mkdir(parents=True, exist_ok=True)
    for layer in plan.layers:
        if not 0 <= top <= bottom < layer.height:
            raise ValueError(f"band {top}..{bottom} outside {layer.name}")
        cropped = layer.image.crop((0, top, layer.width, bottom + 1))
        try:
            kwargs = {"format": "PNG", "compress_level": PNG_COMPRESS_LEVEL}
            if layer.icc:
                kwargs["icc_profile"] = layer.icc
            cropped.save(out_dir / layer.name, **kwargs)
        finally:
            cropped.close()
    return len(plan.layers)

def close_plan(plan: CharacterPlan) -> None:
    for layer in plan.layers:
        layer.image.close()

def reset_staging(staging: Path) -> None:
    """Empty the disposable staging root so stale characters never leak in."""
    if not staging.exists():
        staging.mkdir(parents=True, exist_ok=True)
        return
    for child in staging.iterdir():
        if child.is_dir() and not child.is_symlink():
            shutil.rmtree(child)
        else:
            child.unlink()

def build_argv(a) -> list[str]:
    return ["--root", str(a.staging), "--originals-root", str(a.staging),
            "--output-root", str(a.output), "--target-height", str(a.target_height),
            "--no-move-originals", "--workers-per-gpu", str(a.workers_per_gpu),
            "--gpus", a.gpus, "--png-compress-level", "1"]

def check_outputs(plans, output: Path, target: int):
    """Return (canvases, failures): outputs exist, exact height, same canvas."""
    canvases, failures = {}, []
    for plan in plans:
        if plan.band is None:
            continue
        rel, sizes = plan.rel.as_posix(), []
        for layer in plan.layers:
            dest = output / plan.rel / layer.name
            if not dest.is_file():
                failures.append(f"{rel}/{layer.name}: missing {dest}")
                continue
            try:
                with Image.open(dest) as img:
                    size = img.size
            except Exception as exc:
                failures.append(f"{rel}/{layer.name}: unreadable: {exc}")
                continue
            sizes.append((layer.name, size))
            if size[1] != target:
                failures.append(f"{rel}/{layer.name}: height {size[1]} != {target}")
        if not sizes:
            failures.append(f"{rel}: no outputs to compare")
        elif len({s for _, s in sizes}) != 1:
            failures.append(f"{rel}: canvases differ: "
                            + ", ".join(f"{n}={w}x{h}" for n, (w, h) in sizes))
        else:
            canvases[rel] = sizes[0][1]
    return canvases, failures

def overlap(first: Path, second: Path) -> bool:
    return first.is_relative_to(second) or second.is_relative_to(first)

def parse_args(argv=None):
    p = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    p.add_argument("--source", type=Path, default=DEFAULT_SOURCE); p.add_argument("--output", type=Path, default=DEFAULT_OUTPUT)
    p.add_argument("--target-height", type=int, default=2160); p.add_argument("--only", metavar="SUBSTRING")
    p.add_argument("--dry-run", action="store_true"); p.add_argument("--staging", type=Path, default=DEFAULT_STAGING)
    p.add_argument("--workers-per-gpu", type=int, default=2); p.add_argument("--gpus", default="auto", metavar="auto|ID[,ID...]")
    return p.parse_args(argv)

def main(argv=None) -> int:
    args = parse_args(argv)
    if args.target_height < 1 or args.workers_per_gpu < 1:
        print("error: --target-height and --workers-per-gpu must be >= 1",
              file=sys.stderr)
        return 2
    args.source, args.output, args.staging = (p.expanduser().resolve() for p in (args.source, args.output, args.staging))
    if not args.source.is_dir():
        print(f"error: source is not a directory: {args.source}", file=sys.stderr)
        return 2
    if overlap(args.staging, args.source) or overlap(args.staging, args.output):
        print(f"error: staging {args.staging} must not overlap source or output",
              file=sys.stderr)
        return 2
    folders = find_character_dirs(args.source, args.only)
    if not folders:
        print(f"error: no character folders found under {args.source}",
              file=sys.stderr)
        return 2
    print(f"Source    : {args.source}\nOutput    : {args.output}\n"
          f"Staging   : {args.staging}\nTarget    : {args.target_height}px tall\n"
          f"Characters: {len(folders)}")

    plans = [plan_character(folder, args.source) for folder in folders]
    failures = staged_layers = skipped = 0
    if not args.dry_run:
        reset_staging(args.staging)
    for index, plan in enumerate(plans, start=1):
        print(f"[{index}/{len(plans)}] {plan.rel.as_posix()}"
              + (" [dry-run]" if args.dry_run else ""))
        if plan.band is not None:
            top, bottom = plan.band
            print(f"    band top={top} bottom={bottom} height={bottom - top + 1}"
                  f" ({plan.mode})")
        for layer in plan.layers:
            staged_h = plan.band[1] - plan.band[0] + 1 if plan.band else 0
            rows = f"opaque={layer.top}..{layer.bottom}" if layer.top is not None else "opaque=none"
            print(f"    {layer.name:<13} {layer.width}x{layer.height} -> "
                  f"staged {layer.width}x{staged_h} ({rows})")
        for error in plan.errors:
            print(f"    ERROR {error}")
        if plan.skip_reason:
            print(f"    SKIP {plan.rel.as_posix()}: {plan.skip_reason}")
            skipped += 1
            close_plan(plan)
            continue
        if plan.band is None or plan.errors:
            failures += 1
            close_plan(plan)
            continue
        if not args.dry_run:
            try:
                staged_layers += write_crops(plan, args.staging)
            except Exception as exc:
                print(f"    ERROR staging failed: {exc}")
                failures += 1
        close_plan(plan)

    if args.dry_run:
        print(f"\nDry run: {len(plans)} character(s), {skipped} skipped, "
              f"{failures} failure(s); wrote nothing.")
        return 1 if failures else 0
    if staged_layers == 0:
        print("error: nothing was staged; aborting.", file=sys.stderr)
        return 1
    command = build_argv(args)
    print("\nUpscale argv: " + " ".join(command))
    cli_exit = cli_main(command)
    canvases, check_failures = check_outputs(plans, args.output, args.target_height)
    for rel, (width, height) in canvases.items():
        print(f"  canvas {rel}: {width}x{height}")
    total = failures + len(check_failures)
    print(f"\nSummary: {len(plans)} character(s), {staged_layers} layer(s) staged, "
          f"{len(canvases)} verified canvas(es), {skipped} skipped, "
          f"{total} failure(s), cli_exit={cli_exit}")
    for failure in check_failures[:20]:
        print(f"  FAILED {failure}")
    if len(check_failures) > 20:
        print(f"  ... and {len(check_failures) - 20} more failure(s)")
    return 1 if (cli_exit or total) else 0

if __name__ == "__main__":
    raise SystemExit(main())
