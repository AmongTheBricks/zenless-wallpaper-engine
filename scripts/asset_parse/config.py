"""Filesystem locations used by the asset-dump importer.

Everything is anchored to the package location so the script works no matter
which directory it is launched from.
"""
from __future__ import annotations

from pathlib import Path

PACKAGE_DIR = Path(__file__).resolve().parent
SCRIPT_DIR = PACKAGE_DIR.parent
REPO_ROOT = PACKAGE_DIR.parents[1]
ROOT = REPO_ROOT
DEFAULT_INPUT = ROOT / "asset-dump"
DEFAULT_OUTPUT = ROOT / "organized-asset-dump"
DEFAULT_MAPPING = ROOT / "scripts" / "asset_dump_mapping.toml"
