#!/usr/bin/env python3
"""Re-generate every PNG in ``originalArt`` at exactly 2160px tall.

The source tree is never modified: cropped, transparent-trimmed art is written
into the existing library tree instead.  Blur protection and A/B compare output
are deliberately never enabled by this driver.
"""

from __future__ import annotations

import argparse
import sys
import time
from pathlib import Path

from PIL import Image

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

from zzz_upscale.cli import main as cli_main  # noqa: E402
from zzz_upscale.config import resolve_gpus  # noqa: E402

SOURCE_ROOT = REPO_ROOT / "originalArt"
OUTPUT_ROOT = REPO_ROOT / "ZZZ Mindscape Cinema Wallpapers"
TARGET_HEIGHT = 2160
WORKERS_PER_GPU = 2


def build_argv(source: Path, output: Path, target: int) -> list[str]:
    """The exact CLI invocation; no blur or compare flags are ever added."""
    return [
        "--root", str(source),
        "--output-root", str(output),
        "--originals-root", str(source),
        "--target-height", str(target),
        "--crop-transparent",
        "--no-move-originals",
        "--workers-per-gpu", str(WORKERS_PER_GPU),
        "--gpus", "auto",
        "--png-compress-level", "1",
    ]


def source_pngs(source: Path) -> list[Path]:
    """Every source PNG, deterministically ordered."""
    found = [p for p in source.rglob("*") if p.is_file() and p.suffix.lower() == ".png"]
    found.sort(key=lambda p: p.relative_to(source).as_posix().casefold())
    return found


def planned_workers() -> tuple[list[int], int]:
    """Resolve GPUs and the worker count without touching any image."""
    ns = argparse.Namespace(gpus="auto", fake_upscaler=False, backend="auto")
    try:
        gpus = resolve_gpus(ns)
    except Exception:
        gpus = [0]
    workers = max(1, len(gpus) * WORKERS_PER_GPU)
    return gpus, workers


def check_outputs(source: Path, output: Path, target: int):
    """Return ``(source_count, failures)`` after checking every output height."""
    pngs = source_pngs(source)
    failures: list[str] = []
    for src in pngs:
        dest = output / src.relative_to(source)
        if not dest.is_file():
            failures.append(f"missing: {dest}")
            continue
        try:
            with Image.open(dest) as img:
                width, height = img.size
        except Exception as exc:
            failures.append(f"unreadable: {dest}: {exc}")
            continue
        if height != target:
            failures.append(f"height {height} != {target}: {dest} ({width}px wide)")
    return len(pngs), failures


def main(argv=None) -> int:
    """Run the re-upscale in-process and verify every output height."""
    source = SOURCE_ROOT.expanduser().resolve()
    output = OUTPUT_ROOT.expanduser().resolve()
    gpus, workers = planned_workers()

    print(f"Source originals : {source}")
    print(f"Output library   : {output}")
    print(f"Target height    : {TARGET_HEIGHT}px (crop transparent padding first)")
    print(
        f"Worker plan      : {workers} worker(s), {WORKERS_PER_GPU} per GPU, "
        f"GPU(s) {', '.join(str(gpu) for gpu in gpus)}"
    )

    if not source.is_dir():
        print(f"ERROR: source root does not exist or is not a directory: {source}")
        return 2
    if not output.is_dir():
        print(f"ERROR: output root does not exist or is not a directory: {output}")
        return 2

    pngs = source_pngs(source)
    if not pngs:
        print(f"ERROR: no PNG files found under {source}; aborting.")
        return 2
    print(f"Source PNGs      : {len(pngs)}")

    command = build_argv(source, output, TARGET_HEIGHT)
    print("Driver argv      : " + " ".join(command))

    started = time.monotonic()
    exit_code = cli_main(command)
    elapsed = time.monotonic() - started

    total, failures = check_outputs(source, output, TARGET_HEIGHT)
    rewritten = max(0, total - len(failures))
    print(
        f"Verification: rewritten={rewritten} failed={len(failures)} "
        f"total={total} elapsed={elapsed:.1f}s cli_exit={exit_code}"
    )
    for failure in failures[:20]:
        print(f"  FAILED {failure}")
    if len(failures) > 20:
        print(f"  ... and {len(failures) - 20} more failure(s)")

    if exit_code:
        return int(exit_code)
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
