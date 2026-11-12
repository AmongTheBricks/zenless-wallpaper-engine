"""Report assembly, atomic writing and stdout formatting."""
from __future__ import annotations

import json
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Mapping

from .constants import COUNT_KEYS, REPORT_NAME


def missing_assets(
    characters: Mapping[str, Mapping[str, str]],
    variants: Mapping[str, str],
    seen_variants: Mapping[str, set[str]],
) -> list[dict[str, Any]]:
    """List every mapped character that did not supply all three variants."""
    missing_assets: list[dict[str, Any]] = []
    for token in sorted(characters):
        spec = characters[token]
        missing = sorted(set(variants) - seen_variants.get(token, set()))
        if missing:
            missing_assets.append(
                {
                    "token": token,
                    "faction": spec["faction"],
                    "character": spec["character"],
                    "variants": missing,
                }
            )
    return missing_assets


def build_report(
    *,
    asset_dump: str,
    output_root: str,
    mapping: str,
    counts: dict[str, int],
    entries: list[dict[str, Any]],
    unresolved_tokens: list[str],
    missing_assets: list[dict[str, Any]],
) -> dict[str, Any]:
    """Assemble the report with its stable top-level key order."""
    return {
        "generated_at": datetime.now(timezone.utc).isoformat(),
        "asset_dump": asset_dump,
        "output_root": output_root,
        "mapping": mapping,
        "counts": counts,
        "entries": entries,
        "unresolved_tokens": unresolved_tokens,
        "missing_assets": missing_assets,
    }


def write_report(report: dict[str, Any], output_root: Path) -> None:
    """Write ``_parse_report.json`` atomically inside ``output_root``."""
    output_root.mkdir(parents=True, exist_ok=True)
    report_path = output_root / REPORT_NAME
    temporary = report_path.with_name(report_path.name + ".tmp")
    with temporary.open("w", encoding="utf-8", newline="\n") as handle:
        json.dump(report, handle, indent=2, ensure_ascii=False)
        handle.write("\n")
    temporary.replace(report_path)


def issues_lines(
    entries: list[dict[str, Any]],
    missing_assets: list[dict[str, Any]],
) -> list[str]:
    """Return the ``issues:`` block, or an empty list when there is none."""
    issue_entries = sorted(
        (
            entry
            for entry in entries
            if entry["status"] in {"unresolved", "unmapped", "error", "conflict"}
        ),
        key=lambda entry: entry["source"],
    )
    if not issue_entries and not missing_assets:
        return []

    lines = ["issues:"]
    for entry in issue_entries:
        reason = f"  ({entry['reason']})" if entry.get("reason") else ""
        lines.append(f"  {entry['status']:<10}  {entry['source']}{reason}")
    for item in missing_assets:
        lines.append(
            f"  {'missing':<10}  {item['token']}  "
            f"({item['faction']}/{item['character']})  "
            f"variants {', '.join(item['variants'])}"
        )
    return lines


def counts_line(counts: Mapping[str, int]) -> str:
    """Return the one-line counter summary, in ``COUNT_KEYS`` order."""
    return "counts: " + ", ".join(f"{key}={counts[key]}" for key in COUNT_KEYS)


def emit_verbose(entry: dict[str, Any], enabled: bool = True) -> None:
    """Print one per-file status line when ``--verbose`` is active."""
    if not enabled:
        return
    reason = f" ({entry['reason']})" if entry.get("reason") else ""
    note = f" [{entry['note']}]" if entry.get("note") else ""
    print(f"{entry['status']:<17} {entry['source']}{reason}{note}")
