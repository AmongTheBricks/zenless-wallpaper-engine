#!/usr/bin/env python3
"""Import the Mindscape asset dump into an originalArt-style tree.

Reads ``asset_dump/Mindscape_<token>_<variant>.png`` files, resolves ``<token>``
through ``scripts/asset_dump_mapping.jsonc``, and copies each layer to
``<output>/<Faction>/<Character>/image-c{0,3,6}.png``.

Dump files whose stem contains a ``Bg`` segment are background plates.  They
are normalized into a flat ``<output>/backgrounds/`` folder instead, such as
``white_bg_v2_blur.png`` or ``remielle_dan_bg_v1.png``.

The dump is never modified.  Runs are idempotent: identical destinations are
skipped, differing destinations are conflicts unless ``--force`` is given.  A
``_parse_report.json`` summary is written inside the output root, and
``--dry-run`` writes nothing at all.

    python scripts/parse_asset_dump.py --dry-run --verbose
    python scripts/parse_asset_dump.py --verbose
"""
from __future__ import annotations

import argparse
import fnmatch
import hashlib
import json
import re
import shutil
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent.parent

PREFIX = "Mindscape_"
REPORT_NAME = "_parse_report.json"
COUNT_KEYS = (
    "copied",
    "skipped_identical",
    "overwritten",
    "unmapped",
    "ignored",
    "duplicate",
    "conflict",
    "error",
    "backgrounds",
)


class MappingError(ValueError):
    """Raised when the JSONC mapping is unreadable or invalid."""


def strip_jsonc(text: str) -> str:
    """Remove ``//`` and ``/* */`` comments plus trailing commas.

    Quoted strings are tracked so comment markers inside them are preserved.
    """
    without_comments: list[str] = []
    index = 0
    length = len(text)
    in_string = False
    escaped = False
    while index < length:
        char = text[index]
        if in_string:
            without_comments.append(char)
            if escaped:
                escaped = False
            elif char == "\\":
                escaped = True
            elif char == '"':
                in_string = False
            index += 1
            continue
        if char == '"':
            in_string = True
            without_comments.append(char)
            index += 1
            continue
        if char == "/" and index + 1 < length:
            following = text[index + 1]
            if following == "/":
                index += 2
                while index < length and text[index] not in "\r\n":
                    index += 1
                continue
            if following == "*":
                index += 2
                while index + 1 < length and not (
                    text[index] == "*" and text[index + 1] == "/"
                ):
                    index += 1
                index = min(index + 2, length)
                continue
        without_comments.append(char)
        index += 1

    cleaned = "".join(without_comments)
    without_trailing_commas: list[str] = []
    index = 0
    length = len(cleaned)
    in_string = False
    escaped = False
    while index < length:
        char = cleaned[index]
        if in_string:
            without_trailing_commas.append(char)
            if escaped:
                escaped = False
            elif char == "\\":
                escaped = True
            elif char == '"':
                in_string = False
            index += 1
            continue
        if char == '"':
            in_string = True
            without_trailing_commas.append(char)
            index += 1
            continue
        if char == ",":
            lookahead = index + 1
            while lookahead < length and cleaned[lookahead] in " \t\r\n":
                lookahead += 1
            if lookahead < length and cleaned[lookahead] in "}]":
                index += 1
                continue
        without_trailing_commas.append(char)
        index += 1
    return "".join(without_trailing_commas)


def _reject_path_component(value: Any, field: str) -> None:
    """Reject empty values and anything that could escape the output root."""
    if not isinstance(value, str) or not value.strip():
        raise MappingError(f"{field} must be a non-empty string")
    if (
        value in {".", ".."}
        or "/" in value
        or "\\" in value
        or ".." in value
        or Path(value).is_absolute()
        or re.match(r"^[A-Za-z]:", value)
    ):
        raise MappingError(f"{field} must not contain a path: {value!r}")


def validate_mapping(data: Any) -> None:
    """Validate the JSONC mapping and its path-traversal guard."""
    if not isinstance(data, dict):
        raise MappingError("mapping root must be an object")

    variants = data.get("variants")
    if not isinstance(variants, dict):
        raise MappingError("'variants' must be an object")
    if set(variants) != {"1", "2", "3"}:
        raise MappingError("'variants' keys must be exactly \"1\", \"2\", \"3\"")
    for key, value in variants.items():
        if not isinstance(value, str) or not value.strip():
            raise MappingError(f"variant {key!r} must map to a non-empty string")

    output_filename = data.get("output_filename")
    if not isinstance(output_filename, str) or "{layer}" not in output_filename:
        raise MappingError("'output_filename' must be a string containing {layer}")

    backgrounds = data.get("backgrounds")
    if not isinstance(backgrounds, dict):
        raise MappingError("'backgrounds' must be an object")
    _reject_path_component(backgrounds.get("folder"), "backgrounds.folder")
    for field in ("global_filename", "owned_filename"):
        template = backgrounds.get(field)
        if not isinstance(template, str) or "{variant}" not in template:
            raise MappingError(f"'backgrounds.{field}' must contain {{variant}}")
        if "{suffix}" not in template:
            raise MappingError(f"'backgrounds.{field}' must contain {{suffix}}")
        _reject_path_component(template, f"backgrounds.{field}")
        try:
            template.format(
                variant="1",
                owner="owner",
                character="Character",
                character_slug="character",
                suffix="",
            )
        except (KeyError, IndexError, ValueError) as exc:
            raise MappingError(
                f"'backgrounds.{field}' has an invalid placeholder: {exc}"
            ) from exc
    if "{character_slug}" not in backgrounds["owned_filename"]:
        raise MappingError(
            "'backgrounds.owned_filename' must contain {character_slug}"
        )
    variant_suffixes = backgrounds.get("variant_suffixes")
    if not isinstance(variant_suffixes, dict):
        raise MappingError("'backgrounds.variant_suffixes' must be an object")
    for key, value in variant_suffixes.items():
        if not isinstance(key, str) or not key:
            raise MappingError(
                "background variant suffix keys must be non-empty strings"
            )
        if not isinstance(value, str) or not value:
            raise MappingError(
                f"background variant suffix {key!r} must be a non-empty string"
            )
        if "/" in value or "\\" in value or ".." in value:
            raise MappingError(
                f"background variant suffix must not contain a path: {value!r}"
            )

    ignore = data.get("ignore", [])
    if not isinstance(ignore, list) or not all(
        isinstance(pattern, str) and pattern for pattern in ignore
    ):
        raise MappingError("'ignore' must be a list of non-empty glob strings")
    for pattern in ignore:
        if "/" in pattern or "\\" in pattern or ".." in pattern:
            raise MappingError(f"ignore glob must not contain a path: {pattern!r}")

    characters = data.get("characters")
    if not isinstance(characters, dict) or not characters:
        raise MappingError("'characters' must be a non-empty object")
    for token, entry in characters.items():
        if not isinstance(token, str) or not token:
            raise MappingError("character token keys must be non-empty strings")
        if not isinstance(entry, dict):
            raise MappingError(f"character {token!r} must be an object")
        for field in ("faction", "character"):
            _reject_path_component(entry.get(field), f"{token}.{field}")


def load_mapping(path: Path) -> dict[str, Any]:
    """Read, strip and validate a JSONC mapping file."""
    try:
        raw = path.read_text(encoding="utf-8")
    except OSError as exc:
        raise MappingError(f"cannot read mapping {path}: {exc}") from exc
    try:
        data = json.loads(strip_jsonc(raw))
    except json.JSONDecodeError as exc:
        raise MappingError(f"invalid JSONC in {path}: {exc}") from exc
    validate_mapping(data)
    return data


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
        return resolved.relative_to(ROOT).as_posix()
    except ValueError:
        return resolved.as_posix()


def parse_name(name: str) -> tuple[str, str] | None:
    """Split ``Mindscape_<token>_<variant>.png`` into ``(token, variant)``.

    The variant is always the final ``_`` segment before ``.png``; the token is
    everything between the ``Mindscape_`` prefix and that segment.  This also
    handles tokens that themselves contain underscores, such as ``1551_Female``.
    """
    if not name.startswith(PREFIX) or not name.endswith(".png"):
        return None
    stem = name[: -len(".png")]
    head, separator, variant = stem.rpartition("_")
    if not separator or not variant or not head.startswith(PREFIX):
        return None
    token = head[len(PREFIX) :]
    if not token:
        return None
    return token, variant


def is_todo(value: str) -> bool:
    """Return True when a mapping value still contains a TODO marker."""
    return "TODO" in value.upper()


def slugify(value: str) -> str:
    """Return a lowercase, path-safe slug for a character name.

    Every run of non-alphanumeric characters becomes a single ``_``; leading
    and trailing underscores are stripped.  ``Remielle Dan`` -> ``remielle_dan``.
    """
    slug = re.sub(r"[^a-z0-9]+", "_", value.lower()).strip("_")
    if not slug:
        raise ValueError(f"cannot build a slug from {value!r}")
    return slug


def parse_background(name: str) -> dict[str, Any] | None:
    """Split a dump filename that contains a ``Bg`` segment into its parts.

    ``Mindscape_1581_Bg_1.png`` -> owner ``1581``, variant ``1``.
    ``Mindscape_Bg_2_Blur.png`` -> owner ``, variant ``2``, extras ``Blur``.

    Returns ``None`` when the name is not a dump PNG or has no ``Bg`` segment,
    so ordinary agent files such as ``Mindscape_1551_Male_2.png`` are untouched.
    """
    if not name.startswith(PREFIX) or not name.endswith(".png"):
        return None
    stem = name[len(PREFIX) : -len(".png")]
    segments = stem.split("_")
    try:
        index = segments.index("Bg")
    except ValueError:
        return None
    following = segments[index + 1 :]
    variant = following[0] if following else ""
    return {
        "token": "_".join(segments[: index + 1]),
        "owner": "_".join(segments[:index]),
        "variant": variant,
        "extras": following[1:],
    }


def build_parser() -> argparse.ArgumentParser:
    """Build the command-line parser."""
    parser = argparse.ArgumentParser(
        description=(
            "Map Mindscape dump files into <Faction>/<Character>/image-<layer>.png "
            "or <output>/backgrounds/, using scripts/asset_dump_mapping.jsonc."
        ),
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=ROOT / "originalArtScriptDemo",
        help="output root (default: %(default)s)",
    )
    parser.add_argument(
        "--asset-dump",
        type=Path,
        default=ROOT / "asset_dump",
        help="source dump directory (default: %(default)s)",
    )
    parser.add_argument(
        "--mapping",
        type=Path,
        default=ROOT / "scripts" / "asset_dump_mapping.jsonc",
        help="JSONC mapping file (default: %(default)s)",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="report what would happen without creating files or the report",
    )
    parser.add_argument(
        "--force",
        "--overwrite",
        dest="force",
        action="store_true",
        help="overwrite destinations that differ (alias: --overwrite)",
    )
    parser.add_argument(
        "--strict",
        action="store_true",
        help="exit 2 when unmapped, unresolved or conflict entries remain",
    )
    parser.add_argument(
        "--verbose",
        action="store_true",
        help="print one line per source file",
    )
    return parser


def main() -> int:
    """Run the import and return a process exit code."""
    args = build_parser().parse_args()

    mapping_path = args.mapping.expanduser().resolve()
    asset_dump = args.asset_dump.expanduser().resolve()
    output_root = args.output.expanduser().resolve()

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

    variants: dict[str, str] = mapping["variants"]
    output_filename: str = mapping["output_filename"]
    backgrounds_config: dict[str, Any] = mapping["backgrounds"]
    ignore_patterns: list[str] = mapping.get("ignore", [])
    characters: dict[str, dict[str, str]] = mapping["characters"]

    backgrounds_folder: str = backgrounds_config["folder"]
    global_filename: str = backgrounds_config["global_filename"]
    owned_filename: str = backgrounds_config["owned_filename"]
    variant_suffixes: dict[str, str] = backgrounds_config["variant_suffixes"]

    # Ignore manifest.tsv and other unrelated files; the asset stream is the
    # set of PNGs plus any Mindscape_* file that should be validated or ignored.
    sources = sorted(
        (
            path
            for path in asset_dump.iterdir()
            if path.is_file()
            and (path.name.startswith(PREFIX) or path.name.lower().endswith(".png"))
        ),
        key=lambda path: path.name,
    )

    counts = {key: 0 for key in COUNT_KEYS}
    entries: list[dict[str, Any]] = []
    unresolved_tokens: list[str] = []
    # dest relative path -> (owner source name, SHA-256 of what is at dest).
    claimed: dict[str, tuple[str, str]] = {}
    hard_error = False

    for source in sources:
        name = source.name
        # Background detection runs before variant validation: ``Blur`` is not a
        # key of ``variants`` and must not be reported as an unknown variant.
        background = parse_background(name)
        entry: dict[str, Any] = {
            "source": rel_posix(source),
            "kind": "background" if background is not None else "agent",
            "token": None,
            "variant": None,
            "layer": None,
            "dest": None,
            "sha256": None,
            "status": None,
        }

        matched_glob = next(
            (
                pattern
                for pattern in ignore_patterns
                if fnmatch.fnmatchcase(name, pattern)
            ),
            None,
        )
        if matched_glob is not None:
            entry["status"] = "ignored"
            entry["reason"] = f"matched ignore glob {matched_glob!r}"
            counts["ignored"] += 1
            entries.append(entry)
            if args.verbose:
                print(f"{'ignored':<17} {entry['source']} ({entry['reason']})")
            continue

        if background is not None:
            token = background["token"]
            variant = background["variant"]
            owner = background["owner"]
            extras = background["extras"]
            entry["token"] = token
            entry["variant"] = variant

            if variant not in variants:
                entry["status"] = "unmapped"
                entry["reason"] = f"unknown-variant ({variant!r})"
                counts["unmapped"] += 1
                entries.append(entry)
                if args.verbose:
                    print(f"{'unmapped':<17} {entry['source']} ({entry['reason']})")
                continue

            suffix = "".join(
                variant_suffixes.get(extra, "_" + extra.lower()) for extra in extras
            )
            if owner:
                spec = characters.get(owner)
                if spec is None:
                    # Unknown owner token: still emit a deterministic filename.
                    filename = f"{owner}_bg_v{variant}{suffix}.png"
                    entry["note"] = (
                        f"owner token {owner!r} has no mapping entry; "
                        "used the fallback filename"
                    )
                else:
                    try:
                        slug = slugify(spec["character"])
                    except ValueError:
                        entry["status"] = "error"
                        entry["reason"] = (
                            f"cannot slugify character {spec['character']!r}"
                        )
                        counts["error"] += 1
                        hard_error = True
                        entries.append(entry)
                        if args.verbose:
                            print(
                                f"{'error':<17} {entry['source']} "
                                f"({entry['reason']})"
                            )
                        continue
                    filename = owned_filename.format(
                        variant=variant,
                        owner=owner,
                        character=spec["character"],
                        character_slug=slug,
                        suffix=suffix,
                    )
            else:
                filename = global_filename.format(
                    variant=variant,
                    owner="",
                    character="",
                    character_slug="",
                    suffix=suffix,
                )
            dest = output_root / backgrounds_folder / filename
        else:
            parsed = parse_name(name)
            if parsed is None:
                entry["status"] = "error"
                entry["reason"] = (
                    "filename must start with 'Mindscape_' and end with '.png'"
                )
                counts["error"] += 1
                hard_error = True
                entries.append(entry)
                if args.verbose:
                    print(f"{'error':<17} {entry['source']} ({entry['reason']})")
                continue

            token, variant = parsed
            entry["token"] = token
            entry["variant"] = variant

            if variant not in variants:
                entry["status"] = "unmapped"
                entry["reason"] = f"unknown-variant ({variant!r})"
                counts["unmapped"] += 1
                entries.append(entry)
                if args.verbose:
                    print(f"{'unmapped':<17} {entry['source']} ({entry['reason']})")
                continue

            layer = variants[variant]
            entry["layer"] = layer
            spec = characters.get(token)
            if spec is None:
                entry["status"] = "unmapped"
                entry["reason"] = "no-mapping"
                counts["unmapped"] += 1
                entries.append(entry)
                if args.verbose:
                    print(f"{'unmapped':<17} {entry['source']} ({entry['reason']})")
                continue

            faction = spec["faction"]
            character = spec["character"]
            if is_todo(faction) or is_todo(character):
                entry["dest"] = rel_posix(
                    output_root
                    / faction
                    / character
                    / output_filename.format(layer=layer)
                )
                entry["status"] = "unresolved"
                entry["reason"] = "mapping still contains TODO"
                if token not in unresolved_tokens:
                    unresolved_tokens.append(token)
                entries.append(entry)
                if args.verbose:
                    print(f"{'unresolved':<17} {entry['source']} ({entry['reason']})")
                continue

            dest = (
                output_root
                / faction
                / character
                / output_filename.format(layer=layer)
            )

        dest_rel = rel_posix(dest)
        entry["dest"] = dest_rel

        try:
            digest = sha256_file(source)
        except OSError as exc:
            entry["status"] = "error"
            entry["reason"] = f"cannot hash source: {exc}"
            counts["error"] += 1
            hard_error = True
            entries.append(entry)
            if args.verbose:
                print(f"{'error':<17} {entry['source']} ({entry['reason']})")
            continue
        entry["sha256"] = digest

        existing_claim = claimed.get(dest_rel)
        if existing_claim is not None:
            owner, claimed_digest = existing_claim
            if digest == claimed_digest:
                entry["status"] = "duplicate"
                entry["reason"] = f"identical bytes already produced from {owner}"
                counts["duplicate"] += 1
            elif args.force:
                try:
                    if not args.dry_run:
                        dest.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(source, dest)
                except OSError as exc:
                    entry["status"] = "error"
                    entry["reason"] = f"cannot overwrite destination: {exc}"
                    counts["error"] += 1
                    hard_error = True
                    entries.append(entry)
                    if args.verbose:
                        print(f"{'error':<17} {entry['source']} ({entry['reason']})")
                    continue
                entry["status"] = "overwritten"
                entry["reason"] = f"different bytes from {owner}; forced overwrite"
                counts["overwritten"] += 1
                if entry["kind"] == "background":
                    counts["backgrounds"] += 1
                claimed[dest_rel] = (name, digest)
            else:
                entry["status"] = "conflict"
                entry["reason"] = f"different bytes already produced from {owner}"
                counts["conflict"] += 1
                hard_error = True
            entries.append(entry)
            if args.verbose:
                print(f"{entry['status']:<17} {entry['source']} ({entry['reason']})")
            continue

        exists = dest.exists()
        current_digest: str | None = None
        if exists:
            try:
                current_digest = sha256_file(dest)
            except OSError as exc:
                entry["status"] = "error"
                entry["reason"] = f"cannot hash destination: {exc}"
                counts["error"] += 1
                hard_error = True
                entries.append(entry)
                if args.verbose:
                    print(f"{'error':<17} {entry['source']} ({entry['reason']})")
                continue

        if exists and current_digest == digest:
            entry["status"] = "skipped_identical"
            counts["skipped_identical"] += 1
            claimed[dest_rel] = (name, digest)
        elif exists and not args.force:
            entry["status"] = "conflict"
            entry["reason"] = "destination exists with different content"
            counts["conflict"] += 1
            hard_error = True
            if current_digest is not None:
                claimed[dest_rel] = (name, current_digest)
        else:
            try:
                if not args.dry_run:
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(source, dest)
            except OSError as exc:
                entry["status"] = "error"
                entry["reason"] = f"cannot copy: {exc}"
                counts["error"] += 1
                hard_error = True
                entries.append(entry)
                if args.verbose:
                    print(f"{'error':<17} {entry['source']} ({entry['reason']})")
                continue
            if exists:
                entry["status"] = "overwritten"
                counts["overwritten"] += 1
            else:
                entry["status"] = "copied"
                counts["copied"] += 1
            if entry["kind"] == "background":
                counts["backgrounds"] += 1
            claimed[dest_rel] = (name, digest)

        entries.append(entry)
        if args.verbose:
            reason = f" ({entry['reason']})" if entry.get("reason") else ""
            note = f" [{entry['note']}]" if entry.get("note") else ""
            print(f"{entry['status']:<17} {entry['source']}{reason}{note}")

    report = {
        "generated_at": datetime.now(timezone.utc).isoformat(),
        "asset_dump": rel_posix(asset_dump),
        "output_root": rel_posix(output_root),
        "mapping": rel_posix(mapping_path),
        "counts": counts,
        "entries": entries,
        "unresolved_tokens": unresolved_tokens,
    }

    if args.dry_run:
        print("dry-run: no files written")
    else:
        try:
            output_root.mkdir(parents=True, exist_ok=True)
            report_path = output_root / REPORT_NAME
            temporary = report_path.with_name(report_path.name + ".tmp")
            with temporary.open("w", encoding="utf-8", newline="\n") as handle:
                json.dump(report, handle, indent=2, ensure_ascii=False)
                handle.write("\n")
            temporary.replace(report_path)
        except OSError as exc:
            print(f"error: cannot write report: {exc}", file=sys.stderr)
            return 1

    print("counts: " + ", ".join(f"{key}={counts[key]}" for key in COUNT_KEYS))
    if unresolved_tokens:
        print("unresolved tokens: " + ", ".join(unresolved_tokens))

    if hard_error:
        return 1
    unresolved_count = sum(1 for entry in entries if entry["status"] == "unresolved")
    if args.strict and (
        counts["unmapped"] + counts["conflict"] + unresolved_count > 0
    ):
        return 2
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
