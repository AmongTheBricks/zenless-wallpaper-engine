"""Manifest read/write/merge helpers (JSON, atomic, tamper detectable)."""

from __future__ import annotations

import datetime as _dt
import json
import os
import tempfile
from pathlib import Path
from typing import Any

from .io_png import read_png_size, sha256_file


def _utc_now() -> str:
    return _dt.datetime.now(_dt.timezone.utc).replace(microsecond=0).isoformat()


def _jsonable(value: Any) -> Any:
    """Convert numpy scalars/arrays and Paths into plain JSON types."""
    if isinstance(value, dict):
        return {str(k): _jsonable(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [_jsonable(v) for v in value]
    if isinstance(value, Path):
        return str(value)
    if isinstance(value, (str, int, float, bool)) or value is None:
        return value
    # numpy scalar / array without importing numpy at module scope
    if hasattr(value, "item"):
        return value.item()
    if hasattr(value, "tolist"):
        return value.tolist()
    return str(value)


def empty_manifest(
    pipeline: dict | None = None,
    source_root: str = "",
    gpu: str = "",
    models: list[dict] | None = None,
    sources: list[dict] | None = None,
) -> dict:
    return {
        "generated_at": _utc_now(),
        "gpu": gpu,
        "pipeline": dict(pipeline or {}),
        "no_crop": True,
        "no_alignment": True,
        "no_feather": True,
        "source_root": str(source_root).replace(os.sep, "/"),
        "sources": list(sources or []),
        "models": list(models or []),
        "layers": [],
        "wall_seconds": 0.0,
        "verification": {
            "ok": False,
            "problems": [],
            "widths": {},
        },
    }


def write_manifest_atomic(
    path: str | os.PathLike[str], data: dict
) -> None:
    dest = Path(path)
    dest.parent.mkdir(parents=True, exist_ok=True)
    payload = json.dumps(
        _jsonable(data),
        indent=2,
        ensure_ascii=False,
        allow_nan=False,
        sort_keys=False,
    )
    fd, tmp_name = tempfile.mkstemp(
        suffix=".json", prefix=".sr6k-manifest-", dir=str(dest.parent)
    )
    os.close(fd)
    tmp = Path(tmp_name)
    try:
        tmp.write_text(payload + "\n", encoding="utf-8")
        os.replace(tmp, dest)
    finally:
        if tmp.exists():
            tmp.unlink()


def load_manifest(path: str | os.PathLike[str]) -> dict | None:
    """Return the manifest dict, or ``None`` when missing/corrupt."""
    p = Path(path)
    if not p.is_file():
        return None
    try:
        with open(p, "r", encoding="utf-8") as fh:
            data = json.load(fh)
    except (OSError, ValueError, UnicodeDecodeError):
        return None
    if not isinstance(data, dict):
        return None
    return data


def existing_output_valid(
    out_path: str | os.PathLike[str],
    expected_size: tuple[int, int] | list[int],
    expected_sha: str | None,
) -> bool:
    p = Path(out_path)
    if not expected_sha or not p.is_file():
        return False
    try:
        if tuple(read_png_size(p)) != (int(expected_size[0]), int(expected_size[1])):
            return False
        return sha256_file(p) == str(expected_sha)
    except Exception:
        return False


def layer_key(entry: dict) -> tuple[Any, Any, Any]:
    """Upsert/lookup key: ``(character, layer, label)``.

    ``--tree`` entries carry ``rel_path``; it is the shard/merge identity and
    keeps same-named characters in different folders apart.  Older manifests
    have no ``label``; fall back to ``model`` so existing
    ``model-testing-6k-test1`` manifests keep working unchanged.
    """
    rel_path = entry.get("rel_path")
    if rel_path:
        return ("rel_path", str(rel_path))
    label = entry.get("label")
    if not label:
        label = entry.get("model")
    return (entry.get("character"), entry.get("layer"), label)


def entry_output_rel(entry: dict) -> str | None:
    """Relative output path of a layer entry (``<character>/<layer>/<stem>``).

    Uses ``path`` when present (both schemas record it) and otherwise derives
    it from ``character``/``layer``/``label`` (falling back to ``model``).
    """
    path = entry.get("path")
    if path:
        return str(path)
    character = entry.get("character")
    layer = entry.get("layer")
    _, _, label = layer_key(entry)
    if character and layer and label:
        return f"{character}/{layer}/{label}.png"
    return None


def merge_layer_result(manifest: dict, entry: dict) -> dict:
    """Upsert a layer entry keyed on ``(character, layer, label)``."""
    layers = manifest.setdefault("layers", [])
    key = layer_key(entry)
    for index, existing in enumerate(layers):
        if layer_key(existing) == key:
            layers[index] = entry
            return manifest
    layers.append(entry)
    return manifest


def verification_block(
    layers: list[dict],
    problems: list[str] | None = None,
    widths: dict | None = None,
) -> dict:
    problems = list(problems or [])
    return {
        "ok": bool(layers) and not problems,
        "problems": problems,
        "widths": dict(widths or {}),
    }


def append_run_log(path: str | os.PathLike[str], message: str) -> None:
    p = Path(path)
    try:
        p.parent.mkdir(parents=True, exist_ok=True)
        stamp = _utc_now()
        with open(p, "a", encoding="utf-8") as fh:
            for line in str(message).splitlines() or [""]:
                fh.write(f"{stamp} {line}\n")
    except OSError:
        # Logging must never break a run.
        pass
