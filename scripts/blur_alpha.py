#!/usr/bin/env python3
"""Alpha-only Gaussian blur for library PNGs, backed by immutable sources.

The first run snapshots image-c0/c3/c6.png into ``asset_backups/alpha-blur``;
every later run recomputes from that snapshot, so ``--radius`` never compounds.
RGB is copied through untouched and library PNGs are replaced atomically.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import sys
from datetime import datetime, timezone
from pathlib import Path
from uuid import uuid4

import numpy as np
from PIL import Image, ImageChops, ImageFilter, ImageStat

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
DEFAULT_ROOT = REPO_ROOT / "ZZZ Mindscape Cinema Wallpapers"
DEFAULT_BACKUP_ROOT = REPO_ROOT / "asset_backups" / "alpha-blur"
LAYER_NAMES = ("image-c0.png", "image-c3.png", "image-c6.png")
ALPHA_THRESHOLD = 8
PNG_COMPRESS_LEVEL = 6


def parse_args(argv=None):
    parser = argparse.ArgumentParser(description="Blur only the alpha channel of matched library PNGs.")
    parser.add_argument("--root", type=Path, default=DEFAULT_ROOT, help=f"library root (default: {DEFAULT_ROOT})")
    parser.add_argument("--character", default="Nicole", help="substring of the character path (default: Nicole)")
    parser.add_argument("--radius", type=float, default=3.0, help="Gaussian radius in pixels (default: 3.0; <=0 is a no-op)")
    parser.add_argument("--mode", choices=("inner", "both"), default="inner",
                        help="alpha mode: inner = Gaussian clamped to the source alpha (softens inward only); "
                             "both = symmetric Gaussian (default: inner)")
    parser.add_argument("--backup-root", type=Path, default=DEFAULT_BACKUP_ROOT, help=f"backup root (default: {DEFAULT_BACKUP_ROOT})")
    parser.add_argument("--restore", action="store_true", help="copy backup sources back to the library and exit")
    parser.add_argument("--force-backup", action="store_true", help="overwrite existing backups with current library files")
    parser.add_argument("--dry-run", action="store_true", help="apply and verify in memory, write no files")
    return parser.parse_args(argv)


def find_characters(root: Path, needle: str) -> list[Path]:
    folders = {p.parent for name in LAYER_NAMES for p in root.rglob(name) if p.is_file()}
    matched = [f for f in folders if needle.casefold() in f.relative_to(root).as_posix().casefold()]
    return sorted(matched, key=lambda p: p.relative_to(root).as_posix().casefold())


def sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def atomic_copy(src: Path, dst: Path) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    temp = dst.with_name(f".{dst.name}.{os.getpid()}.{uuid4().hex[:8]}.tmp")
    try:
        shutil.copyfile(src, temp)
        os.replace(temp, dst)
    finally:
        temp.unlink(missing_ok=True)


def atomic_save_png(image: Image.Image, dst: Path, icc: bytes | None) -> None:
    temp = dst.with_name(f".{dst.name}.{os.getpid()}.{uuid4().hex[:8]}.tmp")
    kwargs = {"format": "PNG", "compress_level": PNG_COMPRESS_LEVEL, "optimize": False}
    if icc:
        kwargs["icc_profile"] = icc
    try:
        image.save(temp, **kwargs)
        os.replace(temp, dst)
    finally:
        temp.unlink(missing_ok=True)


def load_manifest(path: Path) -> dict:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}


def write_manifest(path: Path, radius: float, files: dict[str, Path], existing: dict, force: bool) -> dict:
    previous = existing.get("files") if isinstance(existing.get("files"), dict) else {}
    entries = {}
    for name, source in files.items():
        kept = previous.get(name)
        if not force and isinstance(kept, dict) and kept.get("sha256"):
            entries[name] = {"sha256": kept["sha256"], "size": kept.get("size")}
        else:
            entries[name] = {"sha256": sha256_file(source), "size": source.stat().st_size}
    manifest = {"timestamp": datetime.now(timezone.utc).astimezone().isoformat(timespec="seconds"),
                "radius": radius, "files": entries}
    temp = path.with_name(f".{path.name}.{os.getpid()}.{uuid4().hex[:8]}.tmp")
    try:
        temp.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
        os.replace(temp, path)
    finally:
        temp.unlink(missing_ok=True)
    return manifest


def alpha_bbox(alpha: Image.Image):
    return alpha.point(lambda v: 255 if v > ALPHA_THRESHOLD else 0).getbbox()


def bbox_growth(source_bbox, output_bbox) -> dict[str, int]:
    """Pixels each bbox side grew by; positive means the output expanded."""
    if output_bbox is None:
        return {"left": 0, "upper": 0, "right": 0, "lower": 0}
    if source_bbox is None:
        return {"left": 1, "upper": 1, "right": 1, "lower": 1}
    return {
        "left": source_bbox[0] - output_bbox[0],
        "upper": source_bbox[1] - output_bbox[1],
        "right": output_bbox[2] - source_bbox[2],
        "lower": output_bbox[3] - source_bbox[3],
    }


def verify(name, source, output, source_size, before_size, mode="inner") -> bool:
    """Print per-file evidence; return False when a required invariant fails."""
    rgb_diff = ImageChops.difference(source.convert("RGB"), output.convert("RGB")).getbbox()
    source_alpha, output_alpha = source.getchannel("A"), output.getchannel("A")
    alpha_diff = ImageChops.difference(source_alpha, output_alpha)
    mad = ImageStat.Stat(alpha_diff).mean[0]
    source_bbox, output_bbox = alpha_bbox(source_alpha), alpha_bbox(output_alpha)
    print(f"  {name}")
    print(f"    dims before={before_size[0]}x{before_size[1]} after={output.size[0]}x{output.size[1]} "
          f"source={source_size[0]}x{source_size[1]}")
    print(f"    RGB diff: {'None (bit-identical)' if rgb_diff is None else f'ERROR bbox={rgb_diff}'}")
    print(f"    alpha MAD: {mad:.4f}")
    print(f"    alpha bbox >{ALPHA_THRESHOLD}: source={source_bbox} after={output_bbox}")
    print(f"    alpha changed: {'yes' if alpha_diff.getbbox() else 'no'}")
    ok = source_size == output.size and rgb_diff is None
    if not ok:
        print("    ERROR dimensions or RGB changed")
    if mode == "inner":
        excess = np.asarray(output_alpha, dtype=np.int16) - np.asarray(source_alpha, dtype=np.int16)
        max_excess = int(excess.max()) if excess.size else 0
        growth = bbox_growth(source_bbox, output_bbox)
        grew = {side: amount for side, amount in growth.items() if amount > 0}
        print(f"    inner check: max(output - source) alpha={max_excess} "
              f"({'ok' if max_excess <= 0 else 'ERROR alpha expanded'})")
        print(f"    inner check: bbox growth {growth} "
              f"({'ok (inside/equal)' if not grew else f'ERROR grew {grew}'})")
        ok = ok and max_excess <= 0 and not grew
    return ok


def render_alpha(alpha: Image.Image, radius: float, mode: str) -> Image.Image:
    blurred = alpha.filter(ImageFilter.GaussianBlur(radius))
    if mode == "both":
        return blurred
    # Clamp the blur to the source alpha so the silhouette can only erode,
    # never expand. Both operands are mode "L", so uint8 minimum is exact.
    new_alpha = Image.fromarray(np.minimum(np.asarray(blurred), np.asarray(alpha)))
    if np.any(np.asarray(new_alpha) > np.asarray(alpha)):
        raise RuntimeError("inner clamp invariant violated: output alpha exceeds source")
    return new_alpha


def process_file(name, library_path: Path, source_path: Path, radius: float, mode: str,
                 dry_run: bool) -> bool:
    with Image.open(source_path) as opened:
        icc = opened.info.get("icc_profile")
        source, source_size = opened.convert("RGBA"), opened.size
    with Image.open(library_path) as opened:
        before_size = opened.size
    red, green, blue, alpha = source.split()
    result = Image.merge("RGBA", (red, green, blue, render_alpha(alpha, radius, mode)))
    if dry_run:
        return verify(name, source, result, source_size, before_size, mode)
    atomic_save_png(result, library_path, icc)
    with Image.open(library_path) as opened:
        output = opened.convert("RGBA")
    return verify(name, source, output, source_size, before_size, mode)


def restore_all(folders, root: Path, backup_root: Path, dry_run: bool) -> int:
    failures = 0
    for folder in folders:
        rel = folder.relative_to(root)
        print(f"[{rel.as_posix()}]")
        backup_dir = backup_root / rel
        for name in LAYER_NAMES:
            library_path, backup_path = folder / name, backup_dir / name
            if not backup_path.is_file():
                print(f"  {name}: ERROR backup missing: {backup_path}")
                failures += 1
            elif dry_run:
                print(f"  {name}: would restore {backup_path} -> {library_path}")
            else:
                atomic_copy(backup_path, library_path)
                same = sha256_file(library_path) == sha256_file(backup_path)
                print(f"  {name}: restored; sha256 {'match' if same else 'MISMATCH'}")
                failures += 0 if same else 1
    print(f"\nRestore summary: {len(folders)} character(s), {failures} failure(s)")
    return 1 if failures else 0


def main(argv=None) -> int:
    args = parse_args(argv)
    root, backup_root = args.root, args.backup_root
    if not root.is_dir():
        print(f"error: root is not a directory: {root}", file=sys.stderr)
        return 2
    folders = find_characters(root, args.character)
    if not folders:
        print(f"error: no character folders matched {args.character!r}", file=sys.stderr)
        return 2
    if args.restore:
        return restore_all(folders, root, backup_root, args.dry_run)
    if args.radius <= 0:
        print(f"radius={args.radius:g} <= 0: no-op; no files written.")
        return 0

    failures = written = 0
    for folder in folders:
        rel = folder.relative_to(root)
        print(f"[{rel.as_posix()}]")
        backup_dir = backup_root / rel
        sources: dict[str, tuple[Path, Path]] = {}
        for name in LAYER_NAMES:
            library_path = folder / name
            if not library_path.is_file():
                continue
            backup_path = backup_dir / name
            existed = backup_path.is_file()
            if args.dry_run:
                if args.force_backup or not existed:
                    source_path = library_path
                    state = "would overwrite" if existed else "would create"
                else:
                    source_path, state = backup_path, "existing"
            elif args.force_backup or not existed:
                atomic_copy(library_path, backup_path)
                source_path = backup_path
                state = "refreshed" if existed else "created"
            else:
                source_path, state = backup_path, "existing"
            print(f"  {name}: backup {state}")
            sources[name] = (library_path, source_path)
        if not sources:
            print("  no layers found")
            continue
        if not args.dry_run:
            manifest_path = backup_dir / "manifest.json"
            manifest = write_manifest(manifest_path, args.radius,
                                      {n: p for n, (_, p) in sources.items()},
                                      load_manifest(manifest_path), args.force_backup)
            print(f"  manifest: {manifest_path} ({len(manifest['files'])} file(s), radius={args.radius:g})")
        for name, (library_path, source_path) in sources.items():
            try:
                if process_file(name, library_path, source_path, args.radius, args.mode, args.dry_run):
                    written += 1
                else:
                    failures += 1
            except Exception as exc:
                print(f"  {name}: ERROR {exc}")
                failures += 1
    print(f"\nSummary: {len(folders)} character(s), {written} file(s) "
          f"{'verified' if args.dry_run else 'written'}, {failures} failure(s), "
          f"radius={args.radius:g}, alpha-mode={args.mode}, "
          f"{'dry-run' if args.dry_run else 'write'}")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
