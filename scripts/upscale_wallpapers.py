#!/usr/bin/env python3
"""Thin entry point for the wallpaper upscaler.

The implementation lives in :mod:`zzz_upscale`; this shim only makes the
package importable when the file is launched as a script and preserves the
``python scripts/upscale_wallpapers.py ...`` command line.
"""

from __future__ import annotations

import sys
from pathlib import Path

if __package__ in (None, ""):
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from zzz_upscale.cli import main  # noqa: E402

if __name__ == "__main__":
    raise SystemExit(main())
