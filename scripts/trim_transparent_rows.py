#!/usr/bin/env python3
"""Trim fully transparent rows from PNGs, top and bottom only.

Every ``*.png`` (case-insensitive extension) under ``--input`` is scanned
recursively.  Pillow stores alpha as an integer on a 0-255 scale, where ``0``
is fully transparent and ``255`` is fully opaque.  A row survives while it
contains at least one pixel with ``alpha >= --min-alpha``, and the fully
transparent rows above and below the surviving band are removed.  The default
``255`` therefore requires a fully opaque pixel in the row.  Values below 8
are effectively invisible, so ``--min-alpha 8`` implements the "any visible
pixel" rule, while ``--min-alpha 1`` keeps any row with a single non-zero
alpha value.  Scanning stops at the first surviving row from the top and from
the bottom, so the width and every remaining pixel are left untouched; left
and right are never cropped.

Each file is trimmed independently: no row budget is shared between images in
the same directory.

Images without an alpha channel are skipped as ``no_alpha``; images with no
row reaching ``--min-alpha`` are skipped as ``empty``.  Untrimmed images are
copied byte-for-byte, which preserves ICC profiles and any other PNG chunks.
Trimmed images are written as RGBA PNGs (ICC preserved when present) through a
temporary file in the destination directory and an atomic ``os.replace``.

The input tree is never modified.  Runs are idempotent: identical destinations
are skipped, and differing destinations are overwritten by default; pass
``--no-force`` (or ``--no-overwrite``) to report them as conflicts instead.  A
``_trim_report.json`` summary is written inside the output root, and
``--dry-run`` writes nothing at all, not even the report.

Exit codes
----------
``0``
    Complete success: every PNG was trimmed or copied, and no skip or error was
    recorded.
``1``
    A hard failure: bad input directory, an output root inside the input, an
    unreadable/unwritable file, an I/O error, or a conflict with ``--no-force``.
``2``
    The run completed but at least one PNG could not be trimmed: it had no
    alpha channel (``no_alpha``) or no row reached ``--min-alpha`` (``empty``).

Precedence is ``1`` over ``2`` over ``0``.

    python scripts/trim_transparent_rows.py --dry-run --verbose
    python scripts/trim_transparent_rows.py --verbose
    python scripts/trim_transparent_rows.py \
        --output originalArt-trimmed --verbose
"""
from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import shutil
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable

from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_INPUT = ROOT / "originalArt"
DEFAULT_OUTPUT = ROOT / "originalArt-trimmed"
REPORT_NAME = "_trim_report.json"
COUNT_KEYS: tuple[str, ...] = (
    "scanned",
    "trimmed",
    "unchanged",
    "copied",
    "skipped_identical",
    "overwritten",
    "no_alpha",
    "empty",
    "conflict",
    "error",
)
ISSUE_STATUSES = {"no_alpha", "empty", "error", "conflict"}
CONTENT_STATUSES = {"trimmed", "unchanged"}


def sha256_file(path: Path) -> str:
    """Return the SHA-256 hex digest of a file."""
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def rel_posix(path: Path) -> str:
    """Return a forward-slash path relative to ROOT when possible."""
    resolved = path.resolve()
    try:
        return resolved.relative_to(ROOT).as_posix()
    except ValueError:
        return resolved.as_posix()


def resolve_cli_path(value: Path) -> Path:
    """Resolve a CLI path against the current working directory."""
    path = value.expanduser()
    return path if path.is_absolute() else path.resolve()


def collect_sources(input_dir: Path) -> list[Path]:
    """Return every PNG under ``input_dir``, sorted case-insensitively."""
    return sorted(
        (
            path
            for path in input_dir.rglob("*")
            if path.is_file() and path.suffix.lower() == ".png"
        ),
        key=lambda path: path.relative_to(input_dir).as_posix().casefold(),
    )


def alpha_value(text: str) -> int:
    """Parse and validate an alpha threshold in the 0..255 range."""
    try:
        value = int(text)
    except ValueError as exc:
        raise argparse.ArgumentTypeError(f"invalid int value: {text!r}") from exc
    if not 0 <= value <= 255:
        raise argparse.ArgumentTypeError("--min-alpha must be between 0 and 255")
    return value


def write_atomic(dest: Path, data: bytes) -> None:
    """Write ``data`` to ``dest`` via a temporary file and ``os.replace``."""
    dest.parent.mkdir(parents=True, exist_ok=True)
    handle, temporary = tempfile.mkstemp(
        prefix=dest.name + ".", suffix=".tmp", dir=dest.parent
    )
    try:
        with os.fdopen(handle, "wb") as stream:
            stream.write(data)
        os.replace(temporary, dest)
    except BaseException:
        try:
            os.unlink(temporary)
        except OSError:
            pass
        raise


def decide(
    dest: Path,
    expected_digest: str,
    writer: Callable[[], None],
    *,
    force: bool,
    dry_run: bool,
) -> tuple[str, str | None]:
    """Classify the destination and apply ``writer`` when needed.

    Return ``(outcome, reason)`` where outcome is one of ``created``,
    ``skipped_identical``, ``overwritten``, ``conflict`` or ``error``.
    """
    exists = dest.exists()
    current_digest: str | None = None
    if exists:
        try:
            current_digest = sha256_file(dest)
        except OSError as exc:
            return "error", f"cannot hash destination: {exc}"

    if exists and current_digest == expected_digest:
        return "skipped_identical", None

    if exists and not force:
        return "conflict", "destination exists with different content"

    if not dry_run:
        try:
            writer()
        except Exception as exc:  # noqa: BLE001 - surface every write failure
            return "error", f"cannot write destination: {exc}"

    return ("overwritten" if exists else "created"), None


def process_source(
    source: Path,
    *,
    input_dir: Path,
    output_root: Path,
    min_alpha: int,
    force: bool,
    dry_run: bool,
) -> tuple[dict[str, Any], bool, bool]:
    """Trim one PNG and return ``(entry, hard_error, untrimmable)``."""
    relative = source.relative_to(input_dir)
    dest = output_root / relative
    entry: dict[str, Any] = {
        "source": rel_posix(source),
        "dest": rel_posix(dest),
        "sha256": None,
        "top": None,
        "bottom": None,
        "height_before": None,
        "height_after": None,
    }

    def finish(
        status: str, reason: str | None = None, *, hard: bool = False
    ) -> tuple[dict[str, Any], bool, bool]:
        entry["status"] = status
        if reason is not None:
            entry["reason"] = reason
        return entry, hard, status in {"no_alpha", "empty"}

    try:
        source_digest = sha256_file(source)
    except OSError as exc:
        return finish("error", f"cannot hash source: {exc}", hard=True)
    entry["sha256"] = source_digest

    lut = [255 if value >= min_alpha else 0 for value in range(256)]

    try:
        with Image.open(source) as image:
            entry["height_before"] = image.height
            if "A" not in image.getbands():
                return finish("no_alpha", "no alpha channel")

            work = image if image.mode == "RGBA" else image.convert("RGBA")
            try:
                mask = work.getchannel("A").point(lut)
                bbox = mask.getbbox()
                if bbox is None:
                    return finish(
                        "empty",
                        f"no row reaches alpha >= {min_alpha}",
                    )

                top, bottom = bbox[1], bbox[3]
                entry["top"] = top
                entry["bottom"] = bottom
                entry["height_after"] = bottom - top

                if top == 0 and bottom == image.height:
                    content_status = "unchanged"
                    expected_digest = source_digest

                    def writer() -> None:
                        dest.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(source, dest)

                else:
                    cropped = work.crop((0, top, work.width, bottom))
                    try:
                        buffer = io.BytesIO()
                        save_options: dict[str, Any] = {"format": "PNG"}
                        icc_profile = image.info.get("icc_profile")
                        if icc_profile:
                            save_options["icc_profile"] = icc_profile
                        cropped.save(buffer, **save_options)
                        data = buffer.getvalue()
                    finally:
                        cropped.close()

                    content_status = "trimmed"
                    expected_digest = hashlib.sha256(data).hexdigest()

                    def writer() -> None:
                        write_atomic(dest, data)

                entry["sha256"] = expected_digest
            finally:
                if work is not image:
                    work.close()
    except Exception as exc:  # noqa: BLE001 - one bad file must not stop the run
        return finish("error", f"cannot read image: {exc}", hard=True)

    outcome, reason = decide(
        dest,
        expected_digest,
        writer,
        force=force,
        dry_run=dry_run,
    )
    if outcome == "created":
        return finish(content_status, reason)
    return finish(outcome, reason, hard=outcome in {"conflict", "error"})


def issues_lines(entries: list[dict[str, Any]]) -> list[str]:
    """Return the ``issues:`` block, or an empty list when there is none."""
    issues = sorted(
        (entry for entry in entries if entry["status"] in ISSUE_STATUSES),
        key=lambda entry: entry["source"],
    )
    if not issues:
        return []

    lines = ["issues:"]
    for entry in issues:
        reason = f"  ({entry['reason']})" if entry.get("reason") else ""
        lines.append(f"  {entry['status']:<10}  {entry['source']}{reason}")
    return lines


def counts_line(counts: dict[str, int]) -> str:
    """Return the one-line counter summary in ``COUNT_KEYS`` order."""
    return "counts: " + ", ".join(f"{key}={counts[key]}" for key in COUNT_KEYS)


def emit_verbose(entry: dict[str, Any]) -> None:
    """Print one per-file status line when ``--verbose`` is active."""
    reason = f" ({entry['reason']})" if entry.get("reason") else ""
    before = entry.get("height_before")
    after = entry.get("height_after")
    note = f" [{before}->{after}px]" if before is not None and after is not None else ""
    print(f"{entry['status']:<17} {entry['source']}{reason}{note}")


def build_report(
    *,
    input_dir: Path,
    output_root: Path,
    min_alpha: int,
    counts: dict[str, int],
    entries: list[dict[str, Any]],
) -> dict[str, Any]:
    """Assemble the report with its stable top-level key order."""
    return {
        "generated_at": datetime.now(timezone.utc).isoformat(),
        "input": rel_posix(input_dir),
        "output": rel_posix(output_root),
        "min_alpha": min_alpha,
        "counts": counts,
        "entries": entries,
    }


def write_report(report: dict[str, Any], output_root: Path) -> None:
    """Write ``_trim_report.json`` atomically inside ``output_root``."""
    output_root.mkdir(parents=True, exist_ok=True)
    report_path = output_root / REPORT_NAME
    temporary = report_path.with_name(report_path.name + ".tmp")
    with temporary.open("w", encoding="utf-8", newline="\n") as handle:
        json.dump(report, handle, indent=2, ensure_ascii=False)
        handle.write("\n")
    os.replace(temporary, report_path)


def build_parser() -> argparse.ArgumentParser:
    """Build the command-line parser."""
    parser = argparse.ArgumentParser(
        description=(
            "Trim fully transparent rows from the top and bottom of every PNG "
            "under --input, mirroring the tree under --output. Left/right and "
            "all remaining pixels are untouched."
        ),
        epilog=(
            "Exit codes (precedence: 1 over 2 over 0):\n"
            "  0  complete success\n"
            "  1  hard error: bad input, output inside input, unreadable or "
            "unwritable file, I/O failure, or a conflict with --no-force\n"
            "  2  at least one file could not be trimmed (no_alpha or empty)\n"
            "\n"
            "Relative --input/--output paths are resolved against the current "
            "working directory; omitted paths default to the repository root. "
            "Example:\n"
            "  python scripts/trim_transparent_rows.py --dry-run --verbose"
        ),
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument(
        "--input",
        dest="input",
        type=Path,
        default=DEFAULT_INPUT,
        help="source tree (default: %(default)s)",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=DEFAULT_OUTPUT,
        help="destination root (default: %(default)s)",
    )
    parser.add_argument(
        "--min-alpha",
        type=alpha_value,
        default=255,
        metavar="N",
        help=(
            "minimum alpha a row must contain to survive trimming, on "
            "Pillow's integer 0-255 scale (0 = fully transparent, "
            "255 = fully opaque); a row is kept when it has at least one "
            "pixel with alpha >= N. The default 255 requires a fully opaque "
            "pixel. Values below 8 are effectively invisible, so "
            "--min-alpha 8 is the 'any visible pixel' rule and "
            "--min-alpha 1 keeps any non-zero alpha "
            "(default: %(default)s)"
        ),
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="report what would happen without creating files or the report",
    )
    parser.add_argument(
        "--no-force",
        "--no-overwrite",
        dest="force",
        action="store_false",
        default=True,
        help=(
            "report destinations that differ as conflicts instead of overwriting "
            "them (default: overwrite)"
        ),
    )
    parser.add_argument(
        "--verbose",
        action="store_true",
        help="print the resolved input/output and one line per source file",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    """Run the trimmer and return a process exit code."""
    args = build_parser().parse_args(argv)
    input_dir = resolve_cli_path(args.input)
    output_root = resolve_cli_path(args.output)

    if args.verbose:
        print(f"input:   {input_dir}")
        print(f"output:  {output_root}")
        print(f"min-alpha: {args.min_alpha}")

    if not input_dir.is_dir():
        print(f"error: input is not a directory: {input_dir}", file=sys.stderr)
        return 1
    if output_root == input_dir or input_dir in output_root.parents:
        print(
            f"error: output root must not be inside the input ({input_dir})",
            file=sys.stderr,
        )
        return 1

    counts = {key: 0 for key in COUNT_KEYS}
    entries: list[dict[str, Any]] = []
    hard_error = False
    untrimmable = False

    sources = collect_sources(input_dir)

    for source in sources:
        counts["scanned"] += 1
        entry, hard, untrim = process_source(
            source,
            input_dir=input_dir,
            output_root=output_root,
            min_alpha=args.min_alpha,
            force=args.force,
            dry_run=args.dry_run,
        )
        entries.append(entry)
        counts[entry["status"]] += 1
        if entry["status"] in CONTENT_STATUSES:
            counts["copied"] += 1
        hard_error = hard_error or hard
        untrimmable = untrimmable or untrim
        if args.verbose:
            emit_verbose(entry)

    report = build_report(
        input_dir=input_dir,
        output_root=output_root,
        min_alpha=args.min_alpha,
        counts=counts,
        entries=entries,
    )

    if args.dry_run:
        print("dry-run: no files written")
    else:
        try:
            write_report(report, output_root)
        except OSError as exc:
            print(f"error: cannot write report: {exc}", file=sys.stderr)
            return 1

    if hard_error:
        exit_code = 1
    elif untrimmable:
        exit_code = 2
    else:
        exit_code = 0

    lines = issues_lines(entries)
    if lines:
        print("\n".join(lines))

    print(counts_line(counts))

    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
