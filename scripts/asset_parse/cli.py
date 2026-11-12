"""Import the Mindscape asset dump into an originalArt-style tree.

Reads ``asset-dump/Mindscape_<token>_<variant>.png`` files, resolves ``<token>``
through ``scripts/asset_dump_mapping.toml``, and copies each layer to
``<output>/<Faction>/<Character>/image-c{0,3,6}.png``.

Dump files whose stem contains a ``Bg`` segment are background plates.  They
are normalized into a flat ``<output>/_backgrounds/`` folder instead, such as
``white_bg_v2_blur.png`` or ``remielle_dan_bg_v1.png``.

The dump is never modified.  Runs are idempotent: identical destinations are
skipped, and differing destinations are overwritten by default; pass
``--no-force`` to report them as conflicts instead.  A ``_parse_report.json``
summary is written inside the output root, and ``--dry-run`` writes nothing at
all.  Problems (unresolved, unmapped, error, conflict and missing assets) are
always summarized in an ``issues:`` block on stdout, even without ``--verbose``.

Exit codes
----------
``0``
    Complete success: every mapped token produced all three layers and no
    errors were recorded.
``1``
    Something genuinely failed: an ``error`` or ``conflict`` entry, invalid
    TOML or mapping, a path-traversal guard, an output root inside the input,
    or an I/O failure.
``2``
    The mapping is incomplete: an ``unmapped`` entry (``no-mapping`` or
    ``unknown-variant``) or an ``unresolved`` entry (the mapping still contains
    ``TODO``).
``3``
    An asset the mapping expects is absent from the dump: a token listed in
    ``characters`` did not supply every key of ``variants``.

Precedence is ``1`` over ``2`` over ``3`` over ``0``.

    python scripts/parse_asset_dump.py --dry-run --verbose
    python scripts/parse_asset_dump.py --verbose
    python scripts/parse_asset_dump.py \
        --output organized-asset-dump --verbose
"""
from __future__ import annotations

import argparse
from pathlib import Path

from . import pipeline
from .config import DEFAULT_INPUT, DEFAULT_MAPPING, DEFAULT_OUTPUT


def build_parser() -> argparse.ArgumentParser:
    """Build the command-line parser."""
    parser = argparse.ArgumentParser(
        description=(
            "Map Mindscape dump files into <Faction>/<Character>/image-<layer>.png "
            "or <output>/_backgrounds/, using scripts/asset_dump_mapping.toml. "
            "Exit codes: 0 success, 1 failure, 2 incomplete mapping, "
            "3 missing asset."
        ),
        epilog=(
            "Exit codes (precedence: 1 over 2 over 3 over 0):\n"
            "  0  complete success: every mapped token produced all three layers\n"
            "  1  failure: errors, conflicts, invalid mapping, unsafe paths or I/O\n"
            "  2  incomplete mapping: unmapped files or TODO placeholders remain\n"
            "  3  missing asset: a mapped token is absent or lacks a variant\n"
            "\n"
            "Relative --input/--output/--mapping paths are resolved against the "
            "current working directory; omitted paths default to the repository "
            "root. Example:\n"
            "  python scripts/parse_asset_dump.py --verbose"
        ),
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument(
        "--input",
        dest="input",
        type=Path,
        default=DEFAULT_INPUT,
        help="source dump directory (default: %(default)s)",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=DEFAULT_OUTPUT,
        help="output root (default: %(default)s)",
    )
    parser.add_argument(
        "--mapping",
        type=Path,
        default=DEFAULT_MAPPING,
        help="TOML mapping file (default: %(default)s)",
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
        help="print one line per source file",
    )
    return parser


def main() -> int:
    """Run the import and return a process exit code."""
    return pipeline.run(build_parser().parse_args())
