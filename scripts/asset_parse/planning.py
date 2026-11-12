"""Pure destination planning for dump sources.

Nothing here touches the filesystem beyond resolving a path to its display
form; the copier performs every write.
"""
from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Any, Mapping

from .naming import is_todo, parse_name, slugify
from .paths import rel_posix


@dataclass(frozen=True)
class PlannedWrite:
    """What a single source should become, before any bytes are copied.

    ``status is None`` means the plan is writable and the pipeline should hand
    it to the copier; any other status is terminal and recorded as-is.
    """

    kind: str
    status: str | None
    count_key: str | None
    hard: bool
    dest: Path | None
    dest_rel: str | None
    reason: str | None
    note: str | None
    layer: str | None
    token: str | None
    variant: str | None
    layout: str | None


def _terminal(
    *,
    kind: str,
    status: str,
    count_key: str | None,
    hard: bool,
    token: str | None,
    variant: str | None,
    reason: str,
    layer: str | None = None,
    note: str | None = None,
    dest: Path | None = None,
    dest_rel: str | None = None,
    layout: str | None = None,
) -> PlannedWrite:
    return PlannedWrite(
        kind=kind,
        status=status,
        count_key=count_key,
        hard=hard,
        dest=dest,
        dest_rel=dest_rel,
        reason=reason,
        note=note,
        layer=layer,
        token=token,
        variant=variant,
        layout=layout,
    )


def plan_background_destination(
    background: Mapping[str, Any],
    *,
    variants: Mapping[str, str],
    characters: Mapping[str, Mapping[str, str]],
    output_root: Path,
    backgrounds_folder: str,
    global_filename: str,
    owned_filename: str,
    variant_suffixes: Mapping[str, str],
) -> PlannedWrite:
    """Plan where a ``Bg`` plate goes, or why it cannot be written."""
    token = background["token"]
    variant = background["variant"]
    owner = background["owner"]
    extras = background["extras"]

    if owner:
        layout = (
            "background-owned" if owner in characters else "background-fallback"
        )
    else:
        layout = "background-global"

    if variant not in variants:
        return _terminal(
            kind="background",
            status="unmapped",
            count_key="unmapped",
            hard=False,
            token=token,
            variant=variant,
            reason=f"unknown-variant ({variant!r})",
            layout=layout,
        )

    suffix = "".join(
        variant_suffixes.get(extra, "_" + extra.lower()) for extra in extras
    )
    note: str | None = None
    if owner:
        spec = characters.get(owner)
        if spec is None:
            # Unknown owner token: still emit a deterministic filename.
            filename = f"{owner}_bg_v{variant}{suffix}.png"
            note = (
                f"owner token {owner!r} has no mapping entry; "
                "used the fallback filename"
            )
        else:
            try:
                slug = slugify(spec["character"])
            except ValueError:
                return _terminal(
                    kind="background",
                    status="error",
                    count_key="error",
                    hard=True,
                    token=token,
                    variant=variant,
                    reason=f"cannot slugify character {spec['character']!r}",
                    layout=layout,
                )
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
    return PlannedWrite(
        kind="background",
        status=None,
        count_key=None,
        hard=False,
        dest=dest,
        dest_rel=rel_posix(dest),
        reason=None,
        note=note,
        layer=None,
        token=token,
        variant=variant,
        layout=layout,
    )


def plan_agent_destination(
    name: str,
    *,
    variants: Mapping[str, str],
    characters: Mapping[str, Mapping[str, str]],
    output_root: Path,
    output_filename: str,
) -> PlannedWrite:
    """Plan where an agent layer goes, or why it cannot be written."""
    parsed = parse_name(name)
    if parsed is None:
        return _terminal(
            kind="agent",
            status="error",
            count_key="error",
            hard=True,
            token=None,
            variant=None,
            reason=(
                "filename must start with 'Mindscape_' and end with '.png'"
            ),
            layout="agent",
        )

    token, variant = parsed
    if variant not in variants:
        return _terminal(
            kind="agent",
            status="unmapped",
            count_key="unmapped",
            hard=False,
            token=token,
            variant=variant,
            reason=f"unknown-variant ({variant!r})",
            layout="agent",
        )

    layer = variants[variant]
    spec = characters.get(token)
    if spec is None:
        return _terminal(
            kind="agent",
            status="unmapped",
            count_key="unmapped",
            hard=False,
            token=token,
            variant=variant,
            reason="no-mapping",
            layer=layer,
            layout="agent",
        )

    faction = spec["faction"]
    character = spec["character"]
    dest = (
        output_root
        / faction
        / character
        / output_filename.format(layer=layer)
    )
    if is_todo(faction) or is_todo(character):
        return _terminal(
            kind="agent",
            status="unresolved",
            count_key=None,
            hard=False,
            token=token,
            variant=variant,
            reason="mapping still contains TODO",
            layer=layer,
            dest=dest,
            dest_rel=rel_posix(dest),
            layout="agent",
        )

    return PlannedWrite(
        kind="agent",
        status=None,
        count_key=None,
        hard=False,
        dest=dest,
        dest_rel=rel_posix(dest),
        reason=None,
        note=None,
        layer=layer,
        token=token,
        variant=variant,
        layout="agent",
    )
