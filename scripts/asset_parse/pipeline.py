"""Run orchestration: checks, per-source processing and the final report."""
from __future__ import annotations

import fnmatch
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any

from . import reporting
from .copier import apply_destination, resolve_claim_collision
from .ledger import RunLedger
from .mapping import MappingError, load_mapping
from .naming import parse_background
from .paths import collect_sources, rel_posix, resolve_cli_path, sha256_file
from .planning import plan_agent_destination, plan_background_destination


@dataclass(frozen=True)
class MappingConfig:
    """The validated mapping fields the pipeline actually uses."""

    variants: dict[str, str]
    output_filename: str
    backgrounds_folder: str
    global_filename: str
    owned_filename: str
    variant_suffixes: dict[str, str]
    ignore_patterns: list[str]
    characters: dict[str, dict[str, str]]

    @classmethod
    def from_mapping(cls, mapping: dict[str, Any]) -> "MappingConfig":
        backgrounds_config = mapping["backgrounds"]
        return cls(
            variants=mapping["variants"],
            output_filename=mapping["output_filename"],
            backgrounds_folder=backgrounds_config["folder"],
            global_filename=backgrounds_config["global_filename"],
            owned_filename=backgrounds_config["owned_filename"],
            variant_suffixes=backgrounds_config["variant_suffixes"],
            ignore_patterns=mapping.get("ignore", []),
            characters=mapping["characters"],
        )


def process_source(
    source: Path,
    *,
    args: Any,
    ledger: RunLedger,
    config: MappingConfig,
    output_root: Path,
) -> None:
    """Plan and apply one dump file, recording exactly one report entry."""
    name = source.name
    # Background detection runs before variant validation: ``Blur`` is not a
    # key of ``variants`` and must not be reported as an unknown variant.
    background = parse_background(name)
    entry = ledger.new_entry(
        rel_posix(source),
        "background" if background is not None else "agent",
    )

    def finish(
        status: str,
        count_key: str | None,
        *,
        reason: str | None = None,
        note: str | None = None,
        hard: bool = False,
        background_written: bool = False,
    ) -> None:
        ledger.record(
            entry,
            status,
            count_key,
            reason=reason,
            note=note,
            hard=hard,
            background_written=background_written,
        )
        reporting.emit_verbose(entry, args.verbose)

    matched_glob = next(
        (
            pattern
            for pattern in config.ignore_patterns
            if fnmatch.fnmatchcase(name, pattern)
        ),
        None,
    )
    if matched_glob is not None:
        finish("ignored", "ignored", reason=f"matched ignore glob {matched_glob!r}")
        return

    if background is not None:
        plan = plan_background_destination(
            background,
            variants=config.variants,
            characters=config.characters,
            output_root=output_root,
            backgrounds_folder=config.backgrounds_folder,
            global_filename=config.global_filename,
            owned_filename=config.owned_filename,
            variant_suffixes=config.variant_suffixes,
        )
        entry["token"] = plan.token
        entry["variant"] = plan.variant
    else:
        plan = plan_agent_destination(
            name,
            variants=config.variants,
            characters=config.characters,
            output_root=output_root,
            output_filename=config.output_filename,
        )
        if plan.token is not None:
            entry["token"] = plan.token
            entry["variant"] = plan.variant
            # The file exists, so it is never "missing" for this token, even
            # when it is unmapped or unresolved.
            if plan.variant in config.variants:
                ledger.seen_variants.setdefault(plan.token, set()).add(
                    plan.variant
                )
        if plan.layer is not None:
            entry["layer"] = plan.layer

    entry["dest"] = plan.dest_rel

    if plan.status is not None:
        finish(
            plan.status,
            plan.count_key,
            reason=plan.reason,
            note=plan.note,
            hard=plan.hard,
        )
        return

    try:
        digest = sha256_file(source)
    except OSError as exc:
        finish("error", "error", reason=f"cannot hash source: {exc}", hard=True)
        return
    entry["sha256"] = digest

    outcome = resolve_claim_collision(
        ledger,
        plan.dest,
        plan.dest_rel,
        source,
        name,
        digest,
        force=args.force,
        dry_run=args.dry_run,
        kind=plan.kind,
    )
    if outcome is None:
        outcome = apply_destination(
            ledger,
            plan.dest,
            plan.dest_rel,
            source,
            name,
            digest,
            force=args.force,
            dry_run=args.dry_run,
            kind=plan.kind,
        )

    finish(
        outcome.status,
        outcome.count_key,
        reason=outcome.reason,
        hard=outcome.hard,
        background_written=outcome.background_written,
    )


def run(args: Any) -> int:
    """Run the import and return a process exit code."""
    mapping_path = args.mapping.expanduser().resolve()
    asset_dump = resolve_cli_path(args.input)
    output_root = resolve_cli_path(args.output)

    if args.verbose:
        print(f"input:   {asset_dump}")
        print(f"output:  {output_root}")
        print(f"mapping: {mapping_path}")

    try:
        mapping = load_mapping(mapping_path)
    except MappingError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1

    if not asset_dump.is_dir():
        print(f"error: asset dump is not a directory: {asset_dump}", file=sys.stderr)
        return 1
    if output_root == asset_dump or asset_dump in output_root.parents:
        print(
            "error: output root must not be inside the asset dump "
            f"({asset_dump})",
            file=sys.stderr,
        )
        return 1

    config = MappingConfig.from_mapping(mapping)
    ledger = RunLedger()

    for source in collect_sources(asset_dump):
        process_source(
            source,
            args=args,
            ledger=ledger,
            config=config,
            output_root=output_root,
        )

    missing = reporting.missing_assets(
        config.characters, config.variants, ledger.seen_variants
    )
    report = reporting.build_report(
        asset_dump=rel_posix(asset_dump),
        output_root=rel_posix(output_root),
        mapping=rel_posix(mapping_path),
        counts=ledger.counts,
        entries=ledger.entries,
        unresolved_tokens=ledger.unresolved_tokens,
        missing_assets=missing,
    )

    if args.dry_run:
        print("dry-run: no files written")
    else:
        try:
            reporting.write_report(report, output_root)
        except OSError as exc:
            print(f"error: cannot write report: {exc}", file=sys.stderr)
            return 1

    if ledger.hard_error:
        exit_code = 1
    elif ledger.incomplete:
        exit_code = 2
    elif missing:
        exit_code = 3
    else:
        exit_code = 0

    lines = reporting.issues_lines(ledger.entries, missing)
    if lines:
        print("\n".join(lines))

    print(reporting.counts_line(ledger.counts))

    return exit_code
