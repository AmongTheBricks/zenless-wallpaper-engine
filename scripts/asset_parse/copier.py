"""Copy engine: destination collision handling and safe byte transfers."""
from __future__ import annotations

import shutil
from dataclasses import dataclass
from pathlib import Path

from .ledger import RunLedger
from .paths import sha256_file


@dataclass(frozen=True)
class WriteOutcome:
    """Result of one attempt to put a source at its destination."""

    status: str
    count_key: str | None
    hard: bool
    reason: str | None = None
    background_written: bool = False


def copy_file(
    source: Path,
    dest: Path,
    *,
    dry_run: bool,
    error_prefix: str = "cannot copy",
) -> str | None:
    """Copy ``source`` onto ``dest``; return a reason string on failure."""
    try:
        if not dry_run:
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, dest)
    except OSError as exc:
        return f"{error_prefix}: {exc}"
    return None


def resolve_claim_collision(
    ledger: RunLedger,
    dest: Path,
    dest_rel: str,
    source: Path,
    source_name: str,
    digest: str,
    *,
    force: bool,
    dry_run: bool,
    kind: str,
) -> WriteOutcome | None:
    """Handle a destination already claimed earlier in this same run."""
    existing_claim = ledger.claimed.get(dest_rel)
    if existing_claim is None:
        return None

    owner, claimed_digest = existing_claim
    if digest == claimed_digest:
        return WriteOutcome(
            "duplicate",
            "duplicate",
            False,
            f"identical bytes already produced from {owner}",
        )
    if not force:
        return WriteOutcome(
            "conflict",
            "conflict",
            True,
            f"different bytes already produced from {owner}",
        )

    error = copy_file(
        source,
        dest,
        dry_run=dry_run,
        error_prefix="cannot overwrite destination",
    )
    if error is not None:
        return WriteOutcome("error", "error", True, error)

    ledger.claim(dest_rel, source_name, digest)
    return WriteOutcome(
        "overwritten",
        "overwritten",
        False,
        f"different bytes from {owner}; forced overwrite",
        background_written=kind == "background",
    )


def apply_destination(
    ledger: RunLedger,
    dest: Path,
    dest_rel: str,
    source: Path,
    source_name: str,
    digest: str,
    *,
    force: bool,
    dry_run: bool,
    kind: str,
) -> WriteOutcome:
    """Compare against an existing destination and copy/skip/conflict."""
    exists = dest.exists()
    current_digest: str | None = None
    if exists:
        try:
            current_digest = sha256_file(dest)
        except OSError as exc:
            return WriteOutcome(
                "error", "error", True, f"cannot hash destination: {exc}"
            )

    if exists and current_digest == digest:
        ledger.claim(dest_rel, source_name, digest)
        return WriteOutcome("skipped_identical", "skipped_identical", False)

    if exists and not force:
        if current_digest is not None:
            ledger.claim(dest_rel, source_name, current_digest)
        return WriteOutcome(
            "conflict",
            "conflict",
            True,
            "destination exists with different content",
        )

    error = copy_file(source, dest, dry_run=dry_run)
    if error is not None:
        return WriteOutcome("error", "error", True, error)

    status = "overwritten" if exists else "copied"
    ledger.claim(dest_rel, source_name, digest)
    return WriteOutcome(
        status, status, False, background_written=kind == "background"
    )
