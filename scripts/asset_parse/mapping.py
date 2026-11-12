"""TOML mapping loading and validation."""
from __future__ import annotations

import re
import tomllib
from pathlib import Path
from typing import Any


class MappingError(ValueError):
    """Raised when the TOML mapping is unreadable or invalid."""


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
    """Validate the TOML mapping and its path-traversal guard."""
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
    """Read, decode and validate a TOML mapping file."""
    try:
        raw = path.read_bytes()
    except OSError as exc:
        raise MappingError(f"cannot read mapping {path}: {exc}") from exc
    text = raw.decode("utf-8-sig")
    try:
        data = tomllib.loads(text)
    except tomllib.TOMLDecodeError as exc:
        raise MappingError(f"invalid TOML in {path}: {exc}") from exc
    validate_mapping(data)
    return data
