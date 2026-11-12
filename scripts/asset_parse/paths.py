"""Filesystem helpers: hashing, relative paths and source collection."""
from __future__ import annotations

import hashlib
from pathlib import Path

from . import config
from .constants import PREFIX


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
        return resolved.relative_to(config.ROOT).as_posix()
    except ValueError:
        return resolved.as_posix()


def resolve_cli_path(value: Path) -> Path:
    """Resolve a CLI path against the current working directory.

    Absolute paths are kept as given (after ``~`` expansion); relative paths
    are resolved from the current working directory, matching normal CLI
    behaviour.  Parser defaults are already anchored to the repository root.
    """
    path = value.expanduser()
    return path if path.is_absolute() else path.resolve()


def collect_sources(input_dir: Path) -> list[Path]:
    """Return the dump files to process, sorted by name.

    Ignore manifest.tsv and other unrelated files; the asset stream is the
    set of PNGs plus any Mindscape_* file that should be validated or ignored.
    """
    return sorted(
        (
            path
            for path in input_dir.iterdir()
            if path.is_file()
            and (path.name.startswith(PREFIX) or path.name.lower().endswith(".png"))
        ),
        key=lambda path: path.name,
    )
