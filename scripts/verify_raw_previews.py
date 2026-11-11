"""Verify the raw 6K checkerboard previews produced by preview_raw_checkerboard.py."""

from __future__ import annotations

import hashlib
import sys
from pathlib import Path

from PIL import Image

REPO_ROOT = Path(__file__).resolve().parent.parent
ROOTS = (
    "model-testing-6k",
    "model-testing-6k-denoised/Archiver-Soft",
    "model-testing-6k-denoised/Archiver-Medium",
    "model-testing-6k-denoised/SCUNet",
)
CHARACTERS = ("Anby", "Nicole")
VARIANTS = ("c0", "c3", "c6")
EXPECTED_SIZE = {"Anby": (8166, 3456), "Nicole": (6144, 3456)}
EXPECTED_PHASE = {(0, 0): (180, 180, 180), (32, 0): (255, 255, 255),
                  (0, 32): (255, 255, 255), (32, 32): (180, 180, 180)}

BASELINE = {
    "model-testing-6k/Anby/c0/4x-UltraSharp.png": "60F23269825E360A9C5F01D4471253D071ABC0AAA5076A995AF3C89B9E05423D",
    "model-testing-6k-denoised/Archiver-Soft/Anby/c3/4x-UltraSharp.png": "1524BF2CA8DB5FC4B1972309BBFA355BEAEDECCF7D40D1D26B1640E3E8D3C957",
    "model-testing-6k-denoised/SCUNet/Nicole/c0/realesrgan-x4plus.png": "430CC51EF75F44FBCF21B5320860FEC8D0935A250FF613BA65BEC0EBAFEFDC0F",
}


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def main() -> int:
    failures: list[str] = []
    grand = 0
    grand_bytes = 0
    for root_rel in ROOTS:
        root = REPO_ROOT / root_rel
        preview_root = root / "_preview"
        count = 0
        size_bytes = 0
        per_char = {c: 0 for c in CHARACTERS}
        for character in CHARACTERS:
            for variant in VARIANTS:
                for raw in sorted((root / character / variant).glob("*.png")):
                    rel = raw.relative_to(root)
                    prev = preview_root / rel
                    count += 1
                    per_char[character] += 1
                    if not prev.is_file():
                        failures.append(f"missing {prev.relative_to(REPO_ROOT).as_posix()}")
                        continue
                    size_bytes += prev.stat().st_size
                    with Image.open(prev) as im, Image.open(raw) as rim:
                        im.load()
                        if im.mode != "RGB":
                            failures.append(f"{prev.name}: mode {im.mode} != RGB ({rel.as_posix()})")
                        if im.size != EXPECTED_SIZE[character]:
                            failures.append(f"{rel.as_posix()}: size {im.size} != {EXPECTED_SIZE[character]}")
                        if im.size != rim.size:
                            failures.append(f"{rel.as_posix()}: preview size differs from raw")
                        for xy, want in EXPECTED_PHASE.items():
                            got = im.getpixel(xy)
                            if got != want:
                                failures.append(f"{rel.as_posix()}: checkerboard {xy} {got} != {want}")
                        # Transparent regions of the raw must show the checkerboard itself.
                        alpha = rim.convert("RGBA").getchannel("A")
                        if alpha.getpixel((0, 0)) == 0 and im.getpixel((0, 0)) != EXPECTED_PHASE[(0, 0)]:
                            failures.append(f"{rel.as_posix()}: alpha 0 px not showing checkerboard")
        if count != 24 or per_char != {c: 12 for c in CHARACTERS}:
            failures.append(f"{root_rel}: {count} previews {per_char} != 24 (12/12)")
        print(f"{root_rel}: {count} previews ({per_char['Anby']} Anby / {per_char['Nicole']} Nicole), "
              f"{size_bytes / 1e6:.1f} MB")
        grand += count
        grand_bytes += size_bytes

    for rel, want in BASELINE.items():
        got = sha256(REPO_ROOT / rel)
        status = "OK" if got == want else "CHANGED"
        if got != want:
            failures.append(f"raw hash changed: {rel}")
        print(f"raw hash {status}: {rel}")

    print(f"TOTAL: {grand} previews, {grand_bytes / 1e6:.1f} MB ({grand_bytes / 2**20:.1f} MiB)")
    if failures:
        print("FAILURES:", *failures, sep="\n  ", file=sys.stderr)
        return 1
    print("ALL CHECKS PASSED")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
