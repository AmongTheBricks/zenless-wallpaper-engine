#!/usr/bin/env python3
"""Align the mindscape layers of every character to one common geometry.

For each character folder (a directory that contains ``image-c0.png``) the
script puts ``image-c0.png``, ``image-c3.png`` and ``image-c6.png`` on a
shared canvas:

* the same ``W x H`` canvas for all layers of that character,
* content top-aligned at row ``ty0`` (``image-c0``'s content top, normally 0),
* content anchored at x=0 (``--anchor top-left``, the default) or
  horizontally centred on ``W / 2`` (``--anchor top-center``).

With ``top-left`` every layer's content left edge lands at x=0, preserving the
authored relative position. ``top-center`` instead centres each layer's content
on the same axis (``W / 2``) even when the layers have different widths.

No visible content is cropped, scaled or recoloured: the whole original image
is composited onto the canvas and only transparent margins may fall outside.
``image-c0.png`` is the reference and determines the vertical anchor.

PNG files are written atomically (temp file in the same directory followed by
``os.replace``), keeping the ICC profile.
"""

from __future__ import annotations

import argparse
import os
import sys
import tempfile
from dataclasses import dataclass, field
from pathlib import Path

from PIL import Image

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
DEFAULT_ROOT = REPO_ROOT / "ZZZ Mindscape Cinema Wallpapers"

LAYER_NAMES = ("image-c0.png", "image-c3.png", "image-c6.png")
REFERENCE_LAYER = LAYER_NAMES[0]
ALPHA_THRESHOLD = 8  # ignore the faint anti-aliasing fringe
MIN_HEIGHT = 2160
PNG_COMPRESS_LEVEL = 6


@dataclass
class LayerPlan:
    """Everything needed to place one layer, computed before any write."""

    name: str
    path: Path
    image: Image.Image
    size: tuple[int, int]
    bbox: tuple[int, int, int, int]
    has_content: bool
    offset: tuple[int, int] = (0, 0)
    final_bbox: tuple[int, int, int, int] = (0, 0, 0, 0)
    icc_profile: bytes | None = None

    @property
    def content_size(self) -> tuple[int, int]:
        x0, y0, x1, y1 = self.bbox
        return (x1 - x0, y1 - y0)


@dataclass
class CharacterPlan:
    folder: Path
    rel: str
    layers: list[LayerPlan] = field(default_factory=list)
    canvas: tuple[int, int] | None = None
    errors: list[str] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)
    written: bool = False


def content_bbox(image: Image.Image) -> tuple[int, int, int, int] | None:
    """Bounding box of pixels whose alpha is strictly greater than 8."""
    alpha = image.getchannel("A")
    mask = alpha.point(lambda value: 255 if value > ALPHA_THRESHOLD else 0)
    return mask.getbbox()


def find_character_dirs(root: Path, only: str | None) -> list[Path]:
    """Every directory directly containing ``image-c0.png``, sorted by path."""
    found = {p.parent for p in root.rglob(REFERENCE_LAYER) if p.is_file()}
    dirs = sorted(found, key=lambda p: p.relative_to(root).as_posix().casefold())
    if only:
        needle = only.casefold()
        dirs = [d for d in dirs if needle in d.relative_to(root).as_posix().casefold()]
    return dirs


def load_layer(path: Path) -> LayerPlan:
    with Image.open(path) as source:
        image = source.convert("RGBA")
        size = source.size
        icc = source.info.get("icc_profile")
    bbox = content_bbox(image)
    has_content = bbox is not None
    if bbox is None:
        bbox = (0, 0, size[0], size[1])
    return LayerPlan(
        name=path.name,
        path=path,
        image=image,
        size=size,
        bbox=bbox,
        has_content=has_content,
        icc_profile=icc,
    )


def plan_character(
    folder: Path, rel: str, anchor: str = "top-left"
) -> CharacterPlan:
    plan = CharacterPlan(folder=folder, rel=rel)

    for name in LAYER_NAMES:
        path = folder / name
        if path.is_file():
            plan.layers.append(load_layer(path))
        elif name == REFERENCE_LAYER:
            plan.errors.append(f"missing reference layer {name}")
        else:
            plan.warnings.append(f"missing optional layer {name}")

    reference = next((l for l in plan.layers if l.name == REFERENCE_LAYER), None)
    if reference is None:
        return plan

    if not reference.has_content:
        plan.warnings.append("reference layer image-c0.png has no content (alpha > 8)")
    if reference.bbox[1] != 0:
        plan.warnings.append(
            f"image-c0.png content top is y={reference.bbox[1]} (expected 0)"
        )

    for layer in plan.layers:
        if not layer.has_content:
            plan.warnings.append(
                f"{layer.name} has no content (alpha > {ALPHA_THRESHOLD}); "
                "using its full canvas as bbox"
            )

    ty0 = reference.bbox[1]
    width = max(layer.content_size[0] for layer in plan.layers)
    height = max(MIN_HEIGHT, max(layer.content_size[1] for layer in plan.layers))
    plan.canvas = (width, height)

    for layer in plan.layers:
        x0, y0, x1, y1 = layer.bbox
        if anchor == "top-left":
            dx = -x0
        elif anchor == "top-center":
            dx = round(width / 2 - (x0 + x1) / 2)
        else:  # pragma: no cover - guarded by argparse choices
            raise ValueError(f"unknown anchor: {anchor}")
        dy = ty0 - y0
        layer.offset = (dx, dy)
        layer.final_bbox = (x0 + dx, y0 + dy, x1 + dx, y1 + dy)
        fx0, fy0, fx1, fy1 = layer.final_bbox
        if fx0 < 0 or fy0 < 0 or fx1 > width or fy1 > height:
            plan.errors.append(
                f"{layer.name} content bbox {layer.final_bbox} is outside the "
                f"{width}x{height} canvas after offset ({dx:+d}, {dy:+d}); "
                "aborting character"
            )

    return plan


def atomic_write(canvas: Image.Image, target: Path, icc: bytes | None) -> Path:
    """Write ``canvas`` to a temp file in ``target``'s directory; return it."""
    descriptor, temp_name = tempfile.mkstemp(
        prefix=f".{target.name}.", suffix=".tmp", dir=str(target.parent)
    )
    os.close(descriptor)
    temp_path = Path(temp_name)
    try:
        canvas.save(
            temp_path,
            format="PNG",
            compress_level=PNG_COMPRESS_LEVEL,
            optimize=False,
            icc_profile=icc,
        )
    except BaseException:
        temp_path.unlink(missing_ok=True)
        raise
    return temp_path


def apply_plan(plan: CharacterPlan, verbose: bool) -> list[Path]:
    """Render every layer, then atomically replace all targets together."""
    assert plan.canvas is not None
    width, height = plan.canvas
    temp_paths: list[tuple[Path, Path]] = []
    try:
        for layer in plan.layers:
            canvas = Image.new("RGBA", (width, height), (0, 0, 0, 0))
            # Direct paste (no mask): the canvas is already transparent, and
            # using the image as its own mask would square the alpha channel.
            canvas.paste(layer.image, layer.offset)
            temp = atomic_write(canvas, layer.path, layer.icc_profile)
            temp_paths.append((temp, layer.path))
            if verbose:
                print(f"      staged {temp.name} -> {layer.name}")
        for temp, target in temp_paths:
            os.replace(temp, target)
        plan.written = True
    finally:
        for temp, _ in temp_paths:
            temp.unlink(missing_ok=True)
    return [target for _, target in temp_paths]


def format_bbox(bbox: tuple[int, int, int, int]) -> str:
    return f"({bbox[0]},{bbox[1]},{bbox[2]},{bbox[3]})"


def report_character(plan: CharacterPlan, index: int, total: int, dry_run: bool) -> None:
    assert plan.canvas is not None
    width, height = plan.canvas
    suffix = " [dry-run]" if dry_run else ""
    print(f"[{index}/{total}] {plan.rel}{suffix}")

    for layer in plan.layers:
        content_w, content_h = layer.content_size
        print(
            f"    {layer.name:<13} size={layer.size[0]}x{layer.size[1]} "
            f"bbox={format_bbox(layer.bbox)} content={content_w}x{content_h} "
            f"offset=({layer.offset[0]:+d},{layer.offset[1]:+d}) "
            f"final_bbox={format_bbox(layer.final_bbox)}"
        )
    print(f"    canvas={width}x{height}")

    for warning in plan.warnings:
        print(f"    WARN  {warning}")
    for error in plan.errors:
        print(f"    ERROR {error}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description=(
            "Top-align image-c0/c3/c6 layers of every character (centre or "
            "left) without cropping, scaling or recolouring content."
        )
    )
    parser.add_argument(
        "--root",
        type=Path,
        default=DEFAULT_ROOT,
        help=f"library root (default: {DEFAULT_ROOT})",
    )
    parser.add_argument(
        "--anchor",
        choices=("top-left", "top-center"),
        default="top-left",
        help=(
            "horizontal anchor: 'top-left' puts the content left edge at x=0 "
            "(default); 'top-center' centres each layer's content on W/2"
        ),
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="plan and validate everything, write no files",
    )
    parser.add_argument(
        "--only",
        metavar="SUBSTRING",
        help="only process character paths containing SUBSTRING (case-insensitive)",
    )
    parser.add_argument(
        "--verbose",
        action="store_true",
        help="extra per-layer detail",
    )
    args = parser.parse_args(argv)

    root: Path = args.root
    if not root.is_dir():
        print(f"error: root is not a directory: {root}", file=sys.stderr)
        return 2

    folders = find_character_dirs(root, args.only)
    if not folders:
        print(f"error: no character folders found under {root}", file=sys.stderr)
        return 2

    if args.verbose:
        print(f"root: {root.resolve()}")
        print(f"characters: {len(folders)}")

    total = len(folders)
    planned = 0
    written = 0
    failed_chars = 0
    warning_count = 0
    error_count = 0
    valid_plans: list[CharacterPlan] = []

    for index, folder in enumerate(folders, start=1):
        rel = folder.relative_to(root).as_posix()
        try:
            plan = plan_character(folder, rel, args.anchor)
        except Exception as exc:  # unreadable / corrupt image, etc.
            failed_chars += 1
            print(f"[{index}/{total}] {rel}")
            print(f"    ERROR failed to read layers: {exc}")
            continue

        if plan.canvas is None:
            failed_chars += 1
            error_count += len(plan.errors)
            print(f"[{index}/{total}] {rel}")
            for error in plan.errors:
                print(f"    ERROR {error}")
            continue

        report_character(plan, index, total, args.dry_run)
        warning_count += len(plan.warnings)
        error_count += len(plan.errors)

        if plan.errors:
            failed_chars += 1
            continue

        planned += len(plan.layers)

        if not args.dry_run:
            try:
                apply_plan(plan, args.verbose)
                written += len(plan.layers)
                print(f"    wrote {len(plan.layers)} layer(s)")
            except Exception as exc:
                failed_chars += 1
                error_count += 1
                print(f"    ERROR write failed, original files left untouched: {exc}")
                continue
        else:
            valid_plans.append(plan)

    if args.verbose and args.dry_run:
        print("planned characters:")
        for plan in valid_plans:
            assert plan.canvas is not None
            print(f"  {plan.rel}: {plan.canvas[0]}x{plan.canvas[1]}")

    print()
    print(
        "Summary: "
        f"{total} characters, {planned} layers planned, "
        f"{written} layers written, {warning_count} warnings, "
        f"{error_count} errors, {failed_chars} failed characters, "
        f"mode={'dry-run' if args.dry_run else 'write'}"
    )
    return 1 if (failed_chars or error_count) else 0


if __name__ == "__main__":
    raise SystemExit(main())
