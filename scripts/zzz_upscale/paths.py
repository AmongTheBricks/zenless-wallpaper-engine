"""File discovery and exact output geometry."""

from __future__ import annotations

import os
from fractions import Fraction
from pathlib import Path

from .config import MAX_PASSES


def _is_within(path: Path, parent: Path) -> bool:
    """True when ``path`` is ``parent`` or lives below it (case-aware on Windows)."""
    try:
        path.relative_to(parent)
        return True
    except ValueError:
        return False


def _as_exclude_list(exclude):
    if exclude is None:
        return []
    if isinstance(exclude, (list, tuple, set)):
        raw = list(exclude)
    else:
        raw = [exclude]
    result = []
    for item in raw:
        if item is not None:
            result.append(Path(item).resolve())
    return result


def find_pngs(root, originals_root, only=None, limit=None, exclude=()):
    """Return the deterministic, sorted list of PNGs to process.

    Deterministic: directory names and file names are sorted case-insensitively
    while walking, and the final list is sorted by library-relative POSIX path.
    Any file inside ``originals_root`` or an ``exclude`` path is skipped so a
    previous run's originals / compare output are never upscaled by accident.
    When ``originals_root`` equals ``root`` there is nothing to exclude (the
    originals ARE the scan tree), so the prune is skipped.
    ``only`` is a case-insensitive substring match against the library-relative
    path.  ``limit`` trims the final list.
    """
    root = Path(root).resolve()
    originals_root = Path(originals_root).resolve()
    exclude_originals = originals_root != root
    excludes = _as_exclude_list(exclude)
    only_folded = only.casefold() if only else None

    def excluded(candidate: Path) -> bool:
        if exclude_originals and _is_within(candidate, originals_root):
            return True
        return any(_is_within(candidate, extra) for extra in excludes)

    found = []
    for dirpath, dirnames, filenames in os.walk(root):
        current = Path(dirpath)

        # Prune the originals tree (and anything below it) from the walk.
        dirnames[:] = sorted(
            (name for name in dirnames if not excluded((current / name).resolve())),
            key=str.casefold,
        )

        for name in sorted(filenames, key=str.casefold):
            if not name.lower().endswith(".png"):
                continue

            path = current / name
            if excluded(path.resolve()):
                continue

            rel = path.relative_to(root)
            if only_folded is not None and only_folded not in rel.as_posix().casefold():
                continue
            found.append(path)

    found.sort(key=lambda p: p.relative_to(root).as_posix().casefold())

    if limit is not None:
        found = found[: max(0, limit)]
    return found


def target_size(src_w, src_h, target):
    """Return ``(width, height)`` for an exact target height, aspect preserved.

    The width is computed as an exact rational and rounded once (half up) so
    there is no intermediate float error.  Height is exactly ``target``.
    """
    if src_w < 1 or src_h < 1:
        raise ValueError(f"invalid source dimensions: {src_w}x{src_h}")
    if target < 1:
        raise ValueError(f"invalid target height: {target}")

    exact_width = Fraction(src_w * target, src_h)
    width = int(exact_width + Fraction(1, 2))  # round half up, exactly once
    width = max(1, width)
    assert width >= 1
    return width, target


def passes_needed(src_height, target_height):
    """How many chained x4 model passes to run (minimum 1, maximum 2)."""
    passes = 1
    while passes < MAX_PASSES and src_height * (4**passes) < target_height:
        passes += 1
    return passes
