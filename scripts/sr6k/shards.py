"""Shard planning and shard-manifest merging (pure, no torch).

By default a sharded run processes job ``i`` of the sorted plan iff
``i % shard_count == shard_index``.  ``--shard-ratio`` instead splits the same
sorted list into contiguous blocks proportional to integer weights, which lets
a slow/new shard take fewer jobs.  Each shard writes its own lock file and
manifest so two shards can run concurrently in one output root; the merged
manifest is produced by :func:`merge_shard_manifests`.
"""

from __future__ import annotations

import datetime as _dt
from typing import Any

from .errors import Sr6kConfigError
from .manifest import layer_key


def validate_shard(shard_index: int, shard_count: int) -> tuple[int, int]:
    """Validate ``--shard-index`` / ``--shard-count`` and return them as ints."""
    try:
        index = int(shard_index)
        count = int(shard_count)
    except (TypeError, ValueError) as exc:
        raise Sr6kConfigError(
            f"invalid shard arguments: index={shard_index!r} count={shard_count!r}",
            hints=["pass --shard-index 0 and --shard-count 1 for a single run"],
        ) from exc
    if count < 1:
        raise Sr6kConfigError(
            f"--shard-count must be >= 1, got {count}",
            hints=["split a run across N GPUs with --shard-count N"],
        )
    if index < 0 or index >= count:
        raise Sr6kConfigError(
            f"--shard-index must be in [0, {count - 1}], got {index}",
            hints=[f"shard indices are 0..{count - 1} for --shard-count {count}"],
        )
    return index, count


def validate_shard_ratio(
    ratio: object, shard_count: int
) -> list[int] | None:
    """Validate ``--shard-ratio``; returns integer weights or ``None``.

    ``ratio`` may be a comma string (CLI form) or a sequence of integers.  It
    must hold exactly one positive weight per shard.
    """
    count = int(shard_count)
    if ratio is None:
        return None
    if isinstance(ratio, str):
        parts: list[object] = [part.strip() for part in ratio.split(",") if part.strip()]
    else:
        try:
            parts = list(ratio)  # type: ignore[arg-type]
        except TypeError as exc:
            raise Sr6kConfigError(
                f"invalid --shard-ratio {ratio!r}",
                hints=["pass one positive integer per shard, e.g. --shard-ratio 62,38"],
            ) from exc
    try:
        weights = [int(part) for part in parts]
    except (TypeError, ValueError) as exc:
        raise Sr6kConfigError(
            f"invalid --shard-ratio {ratio!r}: weights must be integers",
            hints=["pass one positive integer per shard, e.g. --shard-ratio 62,38"],
        ) from exc
    if len(weights) != count:
        raise Sr6kConfigError(
            f"--shard-ratio needs {count} weight(s) for --shard-count {count}, "
            f"got {len(weights)}",
            hints=["one weight per shard, e.g. --shard-count 2 --shard-ratio 62,38"],
        )
    if any(weight <= 0 for weight in weights):
        raise Sr6kConfigError(
            f"--shard-ratio weights must all be > 0, got {weights}",
        )
    return weights


def ratio_shard_bounds(
    total: int, weights: list[int]
) -> list[tuple[int, int]]:
    """Contiguous ``[start, end)`` blocks from cumulative rounding.

    Block ``i`` ends at ``round(total * cumulative_i / sum(weights))`` using
    integer half-up rounding, so the union is exactly ``range(total)`` with no
    overlap and every job appears once.  The last block always ends at
    ``total``.
    """
    total = int(total)
    denominator = sum(int(weight) for weight in weights)
    if total < 0 or denominator <= 0:
        raise Sr6kConfigError(
            f"invalid shard-ratio geometry total={total} weights={weights}"
        )
    bounds: list[tuple[int, int]] = []
    previous = 0
    cumulative = 0
    for index, weight in enumerate(weights):
        cumulative += int(weight)
        if index == len(weights) - 1:
            boundary = total
        else:
            boundary = (2 * total * cumulative + denominator) // (2 * denominator)
        boundary = max(previous, min(total, boundary))
        bounds.append((previous, boundary))
        previous = boundary
    return bounds


def shard_jobs(
    jobs: list[Any],
    shard_index: int,
    shard_count: int,
    ratio: object = None,
) -> list[Any]:
    """Return the jobs of this shard.

    Default: ``index % count == shard_index`` (round-robin).  With ``ratio``:
    contiguous proportional blocks (see :func:`ratio_shard_bounds`).
    """
    index, count = validate_shard(shard_index, shard_count)
    weights = validate_shard_ratio(ratio, count)
    if weights is None:
        return [
            job for position, job in enumerate(jobs) if position % count == index
        ]
    bounds = ratio_shard_bounds(len(jobs), weights)
    start, end = bounds[index]
    return list(jobs[start:end])


def shard_lock_name(shard_index: int, shard_count: int) -> str:
    """``.sr6k.lock`` for one shard, ``.sr6k.shard<N>.lock`` otherwise."""
    index, count = validate_shard(shard_index, shard_count)
    if count == 1:
        return ".sr6k.lock"
    return f".sr6k.shard{index}.lock"


def shard_manifest_name(base_name: str, shard_index: int) -> str:
    """``manifest.json`` -> ``manifest.shard<N>.json``."""
    text = str(base_name)
    if text.lower().endswith(".json"):
        return f"{text[:-5]}.shard{int(shard_index)}.json"
    return f"{text}.shard{int(shard_index)}.json"


def _utc_now() -> str:
    return _dt.datetime.now(_dt.timezone.utc).replace(microsecond=0).isoformat()


def _source_identity(entry: dict) -> str:
    path = entry.get("path")
    if path:
        return str(path)
    rel = entry.get("rel_path")
    if rel:
        return str(rel)
    return repr(sorted(entry.items()))


def merge_shard_manifests(
    manifests: list[dict],
    shard_names: list[str] | None = None,
) -> dict:
    """Union shard manifests into one manifest dict.

    Layers are unioned on :func:`sr6k.manifest.layer_key` (the relative path for
    ``--tree`` runs), ``sources[]`` are deduplicated by path, ``models[]`` by
    model name, and ``pipeline`` gets ``shards`` + ``variants`` metadata.  The
    caller recomputes ``verification`` with
    :func:`sr6k.verify.check_layer_entries`.
    """
    if not manifests:
        raise Sr6kConfigError(
            "no shard manifests to merge",
            hints=["pass --output <root> and --shard-count N"],
        )

    layers: list[dict] = []
    layer_position: dict[tuple, int] = {}
    for manifest in manifests:
        for entry in manifest.get("layers") or []:
            if not isinstance(entry, dict):
                continue
            key = layer_key(entry)
            if key not in layer_position:
                layer_position[key] = len(layers)
                layers.append(entry)
                continue
            # A successful entry wins over a recorded error from another shard.
            existing = layers[layer_position[key]]
            if existing.get("error") and not entry.get("error"):
                layers[layer_position[key]] = entry

    sources: list[dict] = []
    seen_sources: set[str] = set()
    for manifest in manifests:
        for entry in manifest.get("sources") or []:
            if not isinstance(entry, dict):
                continue
            identity = _source_identity(entry)
            if identity in seen_sources:
                continue
            seen_sources.add(identity)
            sources.append(entry)

    models: list[dict] = []
    seen_models: set[str] = set()
    for manifest in manifests:
        for entry in manifest.get("models") or []:
            if not isinstance(entry, dict):
                continue
            name = str(entry.get("model") or "")
            if name in seen_models:
                continue
            seen_models.add(name)
            models.append(entry)

    pipeline: dict = dict((manifests[0].get("pipeline") or {}))
    pipeline["shards"] = {
        "count": len(manifests),
        "indices": list(range(len(manifests))),
        "manifests": list(shard_names or []),
        "merged": True,
    }
    pipeline["variants"] = sorted(
        {
            str(entry.get("label") or entry.get("model") or "")
            for entry in layers
            if entry.get("label") or entry.get("model")
        }
    )

    merged: dict = {
        "generated_at": _utc_now(),
        "gpu": next(
            (m.get("gpu") for m in manifests if m.get("gpu")),
            manifests[0].get("gpu") or "",
        ),
        "pipeline": pipeline,
        "no_crop": all(bool(m.get("no_crop", True)) for m in manifests),
        "no_alignment": all(bool(m.get("no_alignment", True)) for m in manifests),
        "no_feather": all(bool(m.get("no_feather", True)) for m in manifests),
        "source_root": next(
            (m.get("source_root") for m in manifests if m.get("source_root")),
            manifests[0].get("source_root") or "",
        ),
        "sources": sources,
        "models": models,
        "layers": layers,
        "wall_seconds": round(
            max(float(m.get("wall_seconds") or 0.0) for m in manifests), 3
        ),
        "verification": {
            "ok": False,
            "problems": [],
            "widths": {},
        },
    }
    return merged
