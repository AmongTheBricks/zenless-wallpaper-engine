#!/usr/bin/env python3
"""Find character folders whose ``image-c0/c3/c6.png`` share one aspect ratio.

Every directory under ``--input`` is inspected recursively.  One holding all of
``image-c0.png``, ``image-c3.png`` and ``image-c6.png`` is a *character*; one
holding only one or two of them is reported as ``incomplete``.  Only the PNG
header is read (``Image.size``), so pixel data is never decoded.

Mirrored copies are ignored: a folder with a ``source`` path component (e.g.
``upscaled-trimmed-asset/source/<Faction>/<Character>``) is skipped, and any
character still seen twice is reported once (the largest resolution wins), so
the TOML holds exactly one ``[[character]]`` block per faction/character.

For ratios ``r = width / height`` the pairwise relative difference is
``abs(ri - rj) / max(ri, rj)``; a *pair* of variants matches when that pair's
relative difference is at most ``--tolerance / 100`` (``1e-5`` for the
``0.001`` default).  A character is reported when at least one of the three
pairs (c0-c3, c0-c6, c3-c6) matches, and the matching pairs are listed for
each character.  Near misses are ranked by their largest deviation from the
mean.

The TOML report holds a ``[[character]]`` block for every character with at
least one matching pair, and a ``[[no_match]]`` block for every character with
none, the latter ordered by increasing deviation from the mean.

The TOML report at ``--output`` is written even when nothing matches (header
comments only).

Exit codes: ``0`` once the scan completes (even with zero matches); ``1`` when
the input directory is missing or a PNG cannot be read.

    python scripts/check_aspect_ratio.py --input trimmed-organized-asset-dump
"""
from __future__ import annotations

import argparse
import sys
from dataclasses import dataclass
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_INPUT = "upscaled-trimmed-asset"
DEFAULT_OUTPUT = ROOT / "_perfect_aspect_ratio_matches.toml"
LAYERS = ("image-c0.png", "image-c3.png", "image-c6.png")
LABELS = tuple(layer.removeprefix("image-").removesuffix(".png") for layer in LAYERS)
MIRROR_COMPONENTS = frozenset({"source"})
CLOSEST = 10


@dataclass(frozen=True)
class Character:
    faction: str
    name: str
    ratios: tuple[float, float, float]
    sizes: tuple[tuple[int, int], ...]
    matches: tuple[tuple[str, str], ...]  # variant pairs within tolerance
    deviation: float  # max relative deviation from the mean, as a fraction
    is_match: bool

    @property
    def mean(self) -> float:
        return sum(self.ratios) / len(self.ratios)


def fmt_ratio(value: float) -> str:
    return f"{value:.9g}"


def fmt_threshold(value: float) -> str:
    return f"{value:.0e}".replace("e-0", "e-").replace("e+0", "e+")


def fmt_pct(value: float) -> str:
    return f"{value * 100:.4f}%"


def toml_str(value: str) -> str:
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'


def fmt_pairs(pairs: tuple[tuple[str, str], ...]) -> str:
    return "[" + ", ".join(
        "[" + ", ".join(toml_str(item) for item in pair) + "]" for pair in pairs
    ) + "]"


def size_of(path: Path) -> tuple[int, int]:
    with Image.open(path) as image:  # header only, pixels stay undecoded
        width, height = image.size
    if width <= 0 or height <= 0:
        raise ValueError(f"invalid dimensions {width}x{height}")
    return width, height


def is_mirror(input_dir: Path, folder: Path) -> bool:
    """True for duplicated trees such as ``<input>/source/<Faction>/<Character>``."""
    parts = folder.relative_to(input_dir).parts
    return any(part.lower() in MIRROR_COMPONENTS for part in parts)


def discover(input_dir: Path) -> tuple[list[Path], list[Path]]:
    """Return folders holding all three layers, and folders holding only some."""
    found: dict[Path, dict[str, Path]] = {}
    for layer in LAYERS:
        for path in input_dir.rglob(layer):
            if is_mirror(input_dir, path.parent):
                continue
            found.setdefault(path.parent, {})[layer] = path

    complete = sorted(p for p, files in found.items() if len(files) == len(LAYERS))
    incomplete = sorted(p for p, files in found.items() if 0 < len(files) < len(LAYERS))
    return complete, incomplete


def label(input_dir: Path, folder: Path) -> tuple[str, str]:
    parts = folder.relative_to(input_dir).parts
    if len(parts) >= 2:
        return parts[-2], parts[-1]
    return "", parts[-1]


def inspect(input_dir: Path, folder: Path, threshold: float) -> Character:
    sizes = tuple(size_of(folder / layer) for layer in LAYERS)
    ratios = tuple(width / height for width, height in sizes)
    matches = tuple(
        (LABELS[i], LABELS[j])
        for i, j in ((0, 1), (0, 2), (1, 2))
        if abs(ratios[i] - ratios[j]) / max(ratios[i], ratios[j]) <= threshold
    )
    mean = sum(ratios) / len(ratios)
    deviation = max(abs(r - mean) / mean for r in ratios)
    faction, name = label(input_dir, folder)
    return Character(faction, name, ratios, sizes, matches, deviation, bool(matches))


def fold(characters: list[Character]) -> tuple[list[Character], int]:
    """Keep exactly one entry per (faction, character), preferring more pixels.

    ``discover`` already drops mirrored trees, but a duplicate can still appear
    (e.g. a copy outside a ``source`` component).  The largest resolution wins,
    so the TOML holds one ``[[character]]`` block per character.
    """
    kept: dict[tuple[str, str], Character] = {}
    for character in characters:
        key = (character.faction, character.name)
        best = kept.get(key)
        width, height = character.sizes[0]
        area = width * height
        if best is None:
            kept[key] = character
            continue
        best_area = best.sizes[0][0] * best.sizes[0][1]
        if area > best_area or (area == best_area
                                and character.deviation < best.deviation):
            kept[key] = character
    return list(kept.values()), len(characters) - len(kept)


def render_block(table: str, character: Character) -> list[str]:
    """Render one TOML table-array block without its trailing keys."""
    widths = ", ".join(str(w) for w, _ in character.sizes)
    heights = ", ".join(str(h) for _, h in character.sizes)
    return [
        "",
        f"[[{table}]]",
        f"faction = {toml_str(character.faction)}",
        f"character = {toml_str(character.name)}",
        f"ratio = {fmt_ratio(character.mean)}",
        f"widths = [{widths}]",
        f"heights = [{heights}]",
    ]


def render_toml(input_dir: Path, scanned: int, matches: list[Character],
                unmatched: list[Character], tolerance: float,
                threshold: float) -> str:
    lines = [
        f"# Aspect-ratio audit of image-c0/c3/c6 within {tolerance:g}% "
        f"(relative difference <= {fmt_threshold(threshold)}).",
        "# Generated by scripts/check_aspect_ratio.py.",
        f"# input = {toml_str(input_dir.as_posix())}",
        f"# scanned = {scanned} characters, matches = {len(matches)}, "
        f"no_match = {len(unmatched)}",
    ]
    for character in matches:
        lines += render_block("character", character)
        lines.append(
            f"_perfect_aspect_ratio_matches = {fmt_pairs(character.matches)}")
    for character in unmatched:
        lines += render_block("no_match", character)
        lines.append(f"deviation = {fmt_ratio(character.deviation)}")
    return "\n".join(lines) + "\n"


def main(argv: list[str] | None = None) -> int:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--input", default=DEFAULT_INPUT, help="root to scan recursively")
    parser.add_argument("--tolerance", type=float, default=0.001,
                        help="maximum relative difference for two variants to "
                             "count as a perfect-ratio pair, in percent")
    parser.add_argument("--output", default=str(DEFAULT_OUTPUT), help="TOML report path")
    args = parser.parse_args(argv)

    input_dir = Path(args.input)
    if not input_dir.is_absolute():
        input_dir = (Path.cwd() / input_dir).resolve()
    if not input_dir.is_dir():
        print(f"error: input directory not found: {input_dir}", file=sys.stderr)
        return 1

    threshold = args.tolerance / 100.0
    folders, incomplete = discover(input_dir)

    characters: list[Character] = []
    for folder in folders:
        try:
            characters.append(inspect(input_dir, folder, threshold))
        except (OSError, ValueError) as exc:
            print(f"error: cannot read image in {folder}: {exc}", file=sys.stderr)
            return 1

    characters, duplicates = fold(characters)
    matches = sorted((c for c in characters if c.is_match),
                     key=lambda c: (c.faction, c.name))
    unmatched = sorted((c for c in characters if not c.is_match),
                       key=lambda c: c.deviation)
    near = unmatched[:CLOSEST]

    output = Path(args.output)
    if not output.is_absolute():
        output = Path.cwd() / output
    output.parent.mkdir(parents=True, exist_ok=True)
    try:
        shown = input_dir.relative_to(ROOT).as_posix()
    except ValueError:
        shown = input_dir.as_posix()
    output.write_text(
        render_toml(Path(shown), len(characters), matches, unmatched,
                    args.tolerance, threshold),
        encoding="utf-8",
    )

    print(f"scanned={len(characters)} matches={len(matches)} incomplete={len(incomplete)}")
    for character in matches:
        sizes = ", ".join(f"{w}×{h}" for w, h in character.sizes)
        print(f"MATCH {character.faction}/{character.name} "
              f"ratio={fmt_ratio(character.mean)} ({sizes})")
    if near:
        print(f"closest non-matches (max deviation from mean):")
        for character in near:
            print(f"  {fmt_pct(character.deviation):>9} "
                  f"{character.faction}/{character.name}")
    if incomplete:
        print("incomplete:")
        for folder in incomplete:
            print(f"  {folder.relative_to(input_dir).as_posix()}")
    print(f"wrote {output} ({output.stat().st_size} bytes)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
