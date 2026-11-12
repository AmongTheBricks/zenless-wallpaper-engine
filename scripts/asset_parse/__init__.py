"""Reusable asset-dump importer for the ZZZ Mindscape Cinema library.

The CLI is a thin wrapper around these modules; import them directly to drive
the same mapping, naming and file-copy logic without the command line.
"""

from .cli import build_parser, main
from .config import (
    DEFAULT_INPUT,
    DEFAULT_MAPPING,
    DEFAULT_OUTPUT,
    PACKAGE_DIR,
    REPO_ROOT,
    ROOT,
    SCRIPT_DIR,
)
from .constants import COUNT_KEYS, PREFIX, REPORT_NAME
from .copier import WriteOutcome
from .ledger import RunLedger
from .mapping import MappingError, load_mapping, validate_mapping
from .naming import is_todo, parse_background, parse_name, slugify
from .paths import (
    collect_sources,
    rel_posix,
    resolve_cli_path,
    sha256_file,
)
from .pipeline import MappingConfig, process_source, run
from .planning import PlannedWrite

__all__ = [
    "PREFIX",
    "REPORT_NAME",
    "COUNT_KEYS",
    "PACKAGE_DIR",
    "SCRIPT_DIR",
    "REPO_ROOT",
    "ROOT",
    "DEFAULT_INPUT",
    "DEFAULT_OUTPUT",
    "DEFAULT_MAPPING",
    "MappingError",
    "load_mapping",
    "validate_mapping",
    "parse_name",
    "is_todo",
    "slugify",
    "parse_background",
    "sha256_file",
    "rel_posix",
    "resolve_cli_path",
    "collect_sources",
    "build_parser",
    "main",
    "RunLedger",
    "MappingConfig",
    "PlannedWrite",
    "WriteOutcome",
    "process_source",
    "run",
]
