"""Entry point for the sr6k test-1 pipeline.

Usage:
    python scripts/sr6k_test.py --dry-run
    $env:PYTHONPATH="$PWD\\scripts"; python -m sr6k.selftest
"""

from __future__ import annotations

import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from sr6k import cli  # noqa: E402


if __name__ == "__main__":
    raise SystemExit(cli.main(sys.argv[1:]))
