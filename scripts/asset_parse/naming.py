"""Filename parsing and slug helpers for dump assets."""
from __future__ import annotations

import re
from typing import Any

from .constants import PREFIX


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
