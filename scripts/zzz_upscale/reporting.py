"""Dry-run reporting, live progress and final summaries."""

from __future__ import annotations

import time
from pathlib import Path

from PIL import Image

from .config import Settings
from .imaging import crop_transparent_rows, load_source
from .paths import passes_needed, target_size


def run_dry_run(files, settings: Settings):
    """Describe the full batch without touching anything (no backend needed)."""
    compare_dir = settings.compare_dir
    out_root = Path(settings.output_root or settings.root)
    print("DRY RUN - no files will be created, modified, or moved.")
    print(f"  library root   : {settings.root}")
    print(f"  output root    : {out_root}")
    print(f"  originals root : {settings.originals_root}")
    print(f"  target height  : {settings.target_height}px")
    print(f"  blur protect   : {settings.blur_protect}")
    print(f"  crop transparent: {settings.crop_transparent}"
          f" (threshold {settings.crop_alpha_threshold})")
    if compare_dir:
        print(f"  compare dir    : {compare_dir}")
    print("  backend        : not initialized during a dry run")

    would_process = 0
    would_skip = 0
    unreadable = 0
    would_alternate = 0

    for path in files:
        rel = path.relative_to(settings.root)
        try:
            with Image.open(path) as img:
                width, height = img.size
        except Exception as exc:
            unreadable += 1
            print(f"  [error] {rel.as_posix()}: cannot read image: {exc}")
            continue

        crop_note = ""
        if settings.crop_transparent:
            try:
                cropped, top, bottom = crop_transparent_rows(
                    load_source(path, rel), settings.crop_alpha_threshold
                )
            except Exception as exc:
                unreadable += 1
                print(f"  [error] {rel.as_posix()}: cannot inspect alpha: {exc}")
                continue
            width, height = cropped.width, cropped.height
            if top or bottom:
                crop_note = f" (cropped {top}px top / {bottom}px bottom)"

        out_path = out_root / rel
        if height >= settings.target_height and not settings.force:
            would_skip += 1
            print(
                f"  [skip ] {rel.as_posix()}: {width}x{height}{crop_note} is "
                f"already >= {settings.target_height}px tall -> {out_path}"
            )
            continue

        target_w, target_h = target_size(width, height, settings.target_height)
        passes = passes_needed(height, target_h)
        cap_note = ""
        if height * (4**passes) < target_h:
            cap_note = " (pass cap reached; Lanczos will enlarge further)"

        if out_root.resolve() != Path(settings.root).resolve():
            move_text = "original kept (--output-root)"
        elif settings.no_move_originals:
            move_text = "original kept (--no-move-originals)"
        else:
            original_dest = settings.originals_root / rel
            conflict = (
                " [DESTINATION EXISTS - move would fail]" if original_dest.exists() else ""
            )
            move_text = f"original -> {original_dest}{conflict}"

        would_process += 1
        print(
            f"  [scale] {rel.as_posix()}: {width}x{height}{crop_note} -> "
            f"{target_w}x{target_h} via {passes} x4 pass(es){cap_note}; "
            f"write -> {out_path}; {move_text}"
        )
        if compare_dir:
            would_alternate += 1
            alternate = Path(compare_dir) / rel
            print(f"  [alt  ] {rel.as_posix()}: would write alternate -> {alternate}")

    print(
        f"DRY RUN summary: would_process={would_process} would_skip={would_skip} "
        f"unreadable={unreadable} would_write_alternates={would_alternate}; "
        "nothing was modified."
    )
    return 0


class ProgressReporter:
    """One progress line per completed file, with percent, elapsed and ETA."""

    def __init__(self, total, gpu_label=""):
        self.total = int(total)
        self.gpu_label = gpu_label
        self.completed = 0
        self.started = time.monotonic()

    def record(self, rel, label=None):
        self.completed += 1
        elapsed = time.monotonic() - self.started
        percent = (100.0 * self.completed / self.total) if self.total else 100.0
        remaining = max(0, self.total - self.completed)
        eta = (elapsed / self.completed) * remaining if self.completed else 0.0
        print(
            f"[{self.completed}/{self.total}] {percent:.1f}% elapsed {elapsed:.1f}s "
            f"eta {eta:.1f}s gpu={label or self.gpu_label} {rel}"
        )


def print_summary(counts, moved, alternates, elapsed, compare_dir=None):
    """Print the canonical processed/skipped/failed/moved summary."""
    print(
        f"Summary: processed={counts['processed']} skipped={counts['skipped']} "
        f"failed={counts['failed']} moved={moved} elapsed={elapsed:.1f}s"
    )
    if compare_dir:
        print(
            f"Compare dir: {Path(compare_dir).resolve()} "
            f"({alternates} alternates written)"
        )
