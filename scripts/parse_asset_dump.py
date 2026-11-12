#!/usr/bin/env python3
"""Thin entry point for the asset-dump importer.

The implementation lives in :mod:`asset_parse`; this shim only makes the
package importable when the file is launched as a script and preserves the
``python scripts/parse_asset_dump.py ...`` command line.
"""

from __future__ import annotations

import sys
from pathlib import Path

if __package__ in (None, ""):
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from asset_parse.cli import main  # noqa: E402

if __name__ == "__main__":
    raise SystemExit(main())
