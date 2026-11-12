"""Mutable run state shared by the pipeline phases."""
from __future__ import annotations

from typing import Any

from .constants import COUNT_KEYS


class RunLedger:
    """Counters, report entries and collision bookkeeping for one run."""

    def __init__(self) -> None:
        self.counts: dict[str, int] = {key: 0 for key in COUNT_KEYS}
        self.entries: list[dict[str, Any]] = []
        self.unresolved_tokens: list[str] = []
        # token -> variants observed in the dump, whatever their outcome.  Used
        # to detect assets the mapping expects but the dump never supplies.
        self.seen_variants: dict[str, set[str]] = {}
        # dest relative path -> (owner source name, SHA-256 of what is at dest).
        self.claimed: dict[str, tuple[str, str]] = {}
        self.hard_error = False
        # True once an unmapped or unresolved entry was recorded (exit code 2).
        self.incomplete = False

    def new_entry(self, source: str, kind: str) -> dict[str, Any]:
        """Create a report entry with the stable key order used on disk."""
        return {
            "source": source,
            "kind": kind,
            "token": None,
            "variant": None,
            "layer": None,
            "dest": None,
            "sha256": None,
            "status": None,
        }

    def record(
        self,
        entry: dict[str, Any],
        status: str,
        count_key: str | None,
        *,
        reason: str | None = None,
        note: str | None = None,
        hard: bool = False,
        background_written: bool = False,
    ) -> None:
        """Finalize an entry, update counters and append it to the report."""
        entry["status"] = status
        # Note precedes reason here so the JSON keys keep the original order
        # for the one path that records both.
        if note is not None:
            entry["note"] = note
        if reason is not None:
            entry["reason"] = reason
        if count_key is not None:
            self.counts[count_key] += 1
        if background_written:
            self.counts["backgrounds"] += 1
        if hard:
            self.hard_error = True
        if status == "unresolved":
            token = entry["token"]
            if token not in self.unresolved_tokens:
                self.unresolved_tokens.append(token)
            self.incomplete = True
        elif status == "unmapped":
            self.incomplete = True
        self.entries.append(entry)

    def claim(self, dest_rel: str, source_name: str, digest: str) -> None:
        """Remember that ``source_name`` produced ``digest`` at ``dest_rel``."""
        self.claimed[dest_rel] = (source_name, digest)

    def claimed_digest(self, dest_rel: str) -> str | None:
        """Return the digest already claimed for ``dest_rel``, if any."""
        claim = self.claimed.get(dest_rel)
        return claim[1] if claim is not None else None
