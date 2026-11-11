#!/usr/bin/env python3
"""Distance-based alpha feather for library PNGs, backed by immutable sources.

A signed Euclidean distance field turns the silhouette into a multiplicative
factor ramp of ``--width`` px shaped by ``--easing`` and its ``--ease-power``
exponent: the original alpha is
scaled by that factor, so interior pixels stay bit-identical (factor 1) and
edge pixels keep their source subpixel variation. Exterior stays 0 and
holes/thin parts keep their shape (no Gaussian bleed). The first run snapshots image-c0/c3/c6.png
into ``asset_backups/alpha-blur``; every later run recomputes from that
snapshot, so changing ``--width`` never compounds. RGB is copied through
untouched and library PNGs are replaced atomically.
"""

from __future__ import annotations

import argparse, os, shutil, sys
from pathlib import Path
from uuid import uuid4

import numpy as np
from PIL import Image, ImageChops, ImageStat

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
DEFAULT_ROOT = REPO_ROOT / "ZZZ Mindscape Cinema Wallpapers"
DEFAULT_BACKUP_ROOT = REPO_ROOT / "asset_backups" / "alpha-blur"
LAYER_NAMES = ("image-c0.png", "image-c3.png", "image-c6.png")
ALPHA_THRESHOLD, PNG_COMPRESS_LEVEL = 8, 6

try:
    import scipy
    from scipy.ndimage import distance_transform_edt as _edt
    SCIPY_VERSION = scipy.__version__
except Exception:  # pragma: no cover - optional dependency
    _edt, SCIPY_VERSION = None, None
METHOD = (f"scipy distance_transform_edt {SCIPY_VERSION}" if _edt is not None
          else "two-pass chamfer 3-4 (approximate)")
def parse_args(argv=None):
    p = argparse.ArgumentParser(description="Distance-based linear alpha feather.")
    p.add_argument("--root", type=Path, default=DEFAULT_ROOT,
                   help=f"library root (default: {DEFAULT_ROOT})")
    p.add_argument("--character", default="Nicole", help="character path substring (default: Nicole)")
    p.add_argument("--all", action="store_true",
                   help="process every character folder (ignores --character)")
    p.add_argument("--width", type=float, default=4.0,
                   help="feather width in px (default: 4.0; <=0 disables the ramp)")
    p.add_argument("--mode", choices=("symmetric", "inner"), default="symmetric",
                   help="symmetric straddles the edge; inner softens inward (default: symmetric)")
    p.add_argument("--easing", choices=("linear", "ease-in", "ease-out", "ease-in-out"),
                   default="ease-out",
                   help="ramp curve after the distance clamp (default: ease-out)")
    p.add_argument("--ease-power", type=float, default=2.0,
                   help="curve exponent for ease-in/ease-out, must be > 0 (default: 2.0)")
    p.add_argument("--backup-root", type=Path, default=DEFAULT_BACKUP_ROOT,
                   help=f"backup root (default: {DEFAULT_BACKUP_ROOT})")
    p.add_argument("--restore", action="store_true", help="copy backups back and exit")
    p.add_argument("--dry-run", action="store_true", help="verify in memory, write nothing")
    return p.parse_args(argv)
def find_characters(root: Path, needle: str) -> list[Path]:
    folders = {p.parent for name in LAYER_NAMES for p in root.rglob(name) if p.is_file()}
    matched = [f for f in folders if needle.casefold() in f.relative_to(root).as_posix().casefold()]
    return sorted(matched, key=lambda p: p.relative_to(root).as_posix().casefold())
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
def _line_scan(vals: np.ndarray, step: float, reverse: bool = False) -> np.ndarray:
    v = vals[::-1] if reverse else vals
    idx = np.arange(v.size, dtype=np.float64)
    out = np.minimum.accumulate(v - step * idx) + step * idx
    return out[::-1] if reverse else out
def _chamfer(mask: np.ndarray) -> np.ndarray:
    """Approximate distance to the nearest False pixel using a 3-4 chamfer."""
    h, w = mask.shape
    inf = 1e12
    d = np.where(mask, inf, 0.0)
    for direction in (1, -1):
        for y in (range(h) if direction > 0 else range(h - 1, -1, -1)):
            cur = _line_scan(d[y].copy(), 3.0, reverse=direction < 0)
            ny = y - direction
            if 0 <= ny < h:
                p = d[ny]
                left, right = np.full(w, inf), np.full(w, inf)
                left[1:], right[:-1] = p[:-1], p[1:]
                cur = np.minimum(cur, np.minimum(p + 3.0, np.minimum(left + 4.0, right + 4.0)))
            d[y] = cur
    return d / 3.0
def signed_distance(mask: np.ndarray) -> np.ndarray:
    """Positive inside the silhouette, negative outside, in pixels."""
    if _edt is not None:
        inside, outside = _edt(mask), _edt(~mask)
    else:
        inside, outside = _chamfer(mask), _chamfer(~mask)
    signed = inside.astype(np.float32)
    signed -= outside.astype(np.float32)
    return signed
def apply_easing(t: np.ndarray, easing: str, power: float = 2.0) -> np.ndarray:
    if easing == "linear":
        return t
    if easing == "ease-in":
        return t ** power
    if easing == "ease-out":
        return 1.0 - (1.0 - t) ** power
    if easing == "ease-in-out":
        return t * t * (3.0 - 2.0 * t)
    raise ValueError(f"unknown easing: {easing!r}")
def render_alpha(alpha: Image.Image, width: float, mode: str, easing: str,
                 ease_power: float = 2.0):
    # Attenuate the *original* alpha instead of rebuilding a ramp so the
    # source's anti-aliased subpixel detail is preserved: interior pixels
    # (t == 1) stay bit-identical, edge pixels are scaled smoothly.
    original = np.asarray(alpha, dtype=np.float64)
    mask = original > ALPHA_THRESHOLD
    signed = signed_distance(mask)
    t = ((signed + width / 2.0) / width) if mode == "symmetric" else (np.maximum(signed, 0.0) / width)
    np.clip(t, 0.0, 1.0, out=t)
    t = apply_easing(t, easing, ease_power)
    out = np.rint(original * t)
    np.clip(out, 0.0, 255.0, out=out)
    return out.astype(np.uint8), signed
def alpha_bbox(alpha: np.ndarray):
    return Image.fromarray((alpha > ALPHA_THRESHOLD).astype(np.uint8) * 255, "L").getbbox()
def bbox_growth(source_bbox, output_bbox) -> dict[str, int]:
    if output_bbox is None:
        return {"left": 0, "upper": 0, "right": 0, "lower": 0}
    if source_bbox is None:
        return {"left": 1, "upper": 1, "right": 1, "lower": 1}
    return {"left": source_bbox[0] - output_bbox[0], "upper": source_bbox[1] - output_bbox[1],
            "right": output_bbox[2] - source_bbox[2], "lower": output_bbox[3] - source_bbox[3]}
def verify(name, source, output, source_size, before_size, before_alpha,
           new_alpha, signed, width, mode) -> bool:
    rgb_diff = ImageChops.difference(source.convert("RGB"), output.convert("RGB")).getbbox()
    sa, oa = np.asarray(source.getchannel("A")), np.asarray(output.getchannel("A"))
    mad_backup = float(np.abs(oa.astype(np.int16) - sa.astype(np.int16)).mean())
    mad_before = float(np.abs(oa.astype(np.int16) - before_alpha.astype(np.int16)).mean())
    sb, bb, ob = alpha_bbox(sa), alpha_bbox(before_alpha), alpha_bbox(oa)
    partial = int(((oa > 0) & (oa < 255)).sum())
    interior = signed >= width
    interior_bad = int((interior & (oa != sa)).sum())
    interior_max_change = int(np.abs(oa.astype(np.int16) - sa.astype(np.int16))[interior].max()) \
        if interior.any() else 0
    exterior_bad = int(((signed < -width) & (oa != 0)).sum())
    ok = (source_size == output.size == before_size and rgb_diff is None
          and np.array_equal(oa, new_alpha) and interior_bad == 0
          and interior_max_change == 0 and exterior_bad == 0)
    print(f"  {name}\n    dims before={before_size} after={output.size} source={source_size}")
    print(f"    RGB diff: {'None (bit-identical)' if rgb_diff is None else f'ERROR bbox={rgb_diff}'}")
    print(f"    alpha MAD: vs-backup={mad_backup:.4f} vs-library-before={mad_before:.4f}")
    print(f"    alpha bbox >{ALPHA_THRESHOLD}: backup={sb} library-before={bb} after={ob} "
          f"growth(vs backup)={bbox_growth(sb, ob)}")
    print(f"    alpha partial (0<alpha<255): {partial}")
    print(f"    interior (signed>={width:g}): not-original={interior_bad}, "
          f"max-abs-change={interior_max_change}")
    print(f"    exterior (signed<-{width:g}): not-0={exterior_bad}")
    if not ok:
        print("    ERROR invariant failed")
    return ok
def process_file(name, library_path: Path, source_path: Path, width: float, mode: str,
                 easing: str, ease_power: float, dry_run: bool) -> bool:
    with Image.open(source_path) as opened:
        icc = opened.info.get("icc_profile")
        source, source_size = opened.convert("RGBA"), opened.size
    with Image.open(library_path) as opened:
        before_size = opened.size
        before_alpha = np.asarray(opened.convert("RGBA").getchannel("A"))
    red, green, blue, alpha = source.split()
    new_alpha, signed = render_alpha(alpha, width, mode, easing, ease_power)
    result = Image.merge("RGBA", (red, green, blue, Image.fromarray(new_alpha, "L")))
    if dry_run:
        output = result
    else:
        atomic_save_png(result, library_path, icc)
        with Image.open(library_path) as opened:
            output = opened.convert("RGBA")
    return verify(name, source, output, source_size, before_size, before_alpha,
                  new_alpha, signed, width, mode)
def restore_all(folders, root: Path, backup_root: Path, dry_run: bool) -> int:
    failures = 0
    for folder in folders:
        rel = folder.relative_to(root)
        print(f"[{rel.as_posix()}]")
        for name in LAYER_NAMES:
            library_path, backup_path = folder / name, backup_root / rel / name
            if not backup_path.is_file():
                print(f"  {name}: ERROR backup missing: {backup_path}")
                failures += 1
            elif dry_run:
                print(f"  {name}: would restore {backup_path} -> {library_path}")
            else:
                atomic_copy(backup_path, library_path)
                same = library_path.read_bytes() == backup_path.read_bytes()
                print(f"  {name}: restored; bytes {'match' if same else 'MISMATCH'}")
                failures += 0 if same else 1
    print(f"\nRestore summary: {len(folders)} character(s), {failures} failure(s)")
    return 1 if failures else 0
def main(argv=None) -> int:
    args = parse_args(argv)
    root, backup_root = args.root, args.backup_root
    if args.ease_power <= 0:
        print(f"error: --ease-power must be > 0 (got {args.ease_power:g})", file=sys.stderr)
        return 2
    if not root.is_dir():
        print(f"error: root is not a directory: {root}", file=sys.stderr)
        return 2
    print(f"distance method: {METHOD}")
    folders = find_characters(root, "" if args.all else args.character)
    if not folders:
        needle = "every character folder" if args.all else repr(args.character)
        print(f"error: no character folders matched {needle}", file=sys.stderr)
        return 2
    if args.restore:
        return restore_all(folders, root, backup_root, args.dry_run)
    if args.width <= 0:
        print(f"width={args.width:g} <= 0: no-op; no files written.")
        return 0
    failures = written = 0
    for folder in folders:
        rel = folder.relative_to(root)
        print(f"[{rel.as_posix()}]")
        sources: dict[str, Path] = {}
        for name in LAYER_NAMES:
            library_path = folder / name
            if not library_path.is_file():
                continue
            backup_path = backup_root / rel / name
            if backup_path.is_file():
                source_path, state = backup_path, "existing"
            elif args.dry_run:
                source_path, state = library_path, "would create"
            else:
                atomic_copy(library_path, backup_path)
                source_path, state = backup_path, "created"
            print(f"  {name}: backup {state}")
            sources[name] = source_path
        if not sources:
            print("  no layers found")
            continue
        for name, source_path in sources.items():
            try:
                if process_file(name, folder / name, source_path, args.width, args.mode,
                                args.easing, args.ease_power, args.dry_run):
                    written += 1
                else:
                    failures += 1
            except Exception as exc:
                print(f"  {name}: ERROR {exc}")
                failures += 1
    print(f"\nSummary: {len(folders)} character(s), {written} file(s) "
          f"{'verified' if args.dry_run else 'written'}, {failures} failure(s), "
          f"width={args.width:g}, mode={args.mode}, easing={args.easing}, "
          f"ease-power={args.ease_power:g}, method={METHOD}, "
          f"{'dry-run' if args.dry_run else 'write'}")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
