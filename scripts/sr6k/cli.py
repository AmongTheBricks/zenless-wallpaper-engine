"""Command line interface for sr6k."""

from __future__ import annotations

import argparse
import datetime
import json
import os
import sys
import tempfile
import time
import traceback
from pathlib import Path

import numpy as np

from . import (
    DEFAULT_MODELS,
    DEFAULT_OUTPUT,
    DEFAULT_TARGET_HEIGHT,
    PIPELINE_ID,
    SOURCE_FAMILY,
)
from .errors import Sr6kConfigError, Sr6kEnvError, Sr6kError, Sr6kJobError
from .io_png import read_png_size, read_source, sha256_file
from .manifest import (
    append_run_log,
    empty_manifest,
    entry_output_rel,
    existing_output_valid,
    layer_key,
    load_manifest,
    merge_layer_result,
    verification_block,
    write_manifest_atomic,
)
from .resample import AUTO_TARGET
from .shards import (
    merge_shard_manifests,
    shard_jobs,
    shard_lock_name,
    shard_manifest_name,
    validate_shard,
    validate_shard_ratio,
)
from .stages import (
    PROTECTED_DIRS,
    PipelineConfig,
    plan_jobs,
    plan_tree_jobs,
    run_job,
    skipped_existing_entry,
)
from .verify import (
    check_layer_entries,
    check_size,
    compare_reference,
    refresh_source_sizes,
)

_MODELS_DIR = Path(__file__).resolve().parent.parent / "models"

_DEFAULT_CHARACTERS = "Anby,Nicole"
_DEFAULT_LAYERS = "c0,c3,c6"

# ``--tree`` derives these from the source tree, so supplying them is an error.
_TREE_FORBIDDEN = (
    ("characters", "--characters"),
    ("layers", "--layers"),
    ("family", "--family"),
    ("label", "--label"),
)


def _target_height_value(text: str) -> int | str:
    """``--target-height`` value: a positive int, or the literal ``auto``."""
    value = str(text).strip()
    if value.lower() == AUTO_TARGET:
        return AUTO_TARGET
    try:
        number = int(value)
    except (TypeError, ValueError) as exc:
        raise argparse.ArgumentTypeError(
            f"expected a positive integer or 'auto', got {text!r}"
        ) from exc
    if number <= 0:
        raise argparse.ArgumentTypeError(
            f"--target-height must be positive, got {number}"
        )
    return number


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="sr6k",
        description=(
            "sr6k test-1: one generative x4 pass, linear-light area resolve, "
            "AAA model alpha (3-channel replicate, one pass, arithmetic-mean "
            "collapse), single final 8-bit dither."
        ),
    )
    parser.add_argument("--characters", default=None)
    parser.add_argument("--layers", default=None)
    parser.add_argument(
        "--models",
        default="",
        help=f"comma separated; empty -> {','.join(DEFAULT_MODELS)}",
    )
    parser.add_argument(
        "--target-height",
        type=_target_height_value,
        default=DEFAULT_TARGET_HEIGHT,
        help="output height in px, or 'auto' for the native model output size",
    )
    parser.add_argument(
        "--tree",
        action="store_true",
        help=(
            "walk --source-root recursively and keep every PNG's relative "
            "folder/file name in the output root"
        ),
    )
    parser.add_argument("--output", default=DEFAULT_OUTPUT)
    parser.add_argument(
        "--label",
        default=None,
        help=(
            "output filename stem; defaults to the model name. Alpha is the "
            "AAA model path (replicated to 3 channels, one x4 pass, "
            "arithmetic-mean collapse, no binarisation); use labels to "
            "separate runs (e.g. different models) in <Character>/<cX>/."
        ),
    )
    parser.add_argument("--source-root", default="originalArt")
    parser.add_argument("--family", default=None)
    parser.add_argument("--shard-index", type=int, default=0)
    parser.add_argument("--shard-count", type=int, default=1)
    parser.add_argument(
        "--shard-ratio",
        default=None,
        help=(
            "contiguous proportional split, one weight per shard "
            "(e.g. 62,38 for --shard-count 2); default is round-robin"
        ),
    )
    parser.add_argument(
        "--skip-existing",
        action="store_true",
        help=(
            "record already-rendered outputs (exact target dimensions) in the "
            "manifest and skip rendering them; ignored with --force"
        ),
    )
    parser.add_argument("--manifest-name", default="manifest.json")
    parser.add_argument("--tile", type=int, default=512)
    parser.add_argument("--tile-pad", type=int, default=32)
    parser.add_argument("--tta", dest="tta", action="store_true")
    parser.add_argument("--no-tta", dest="tta", action="store_false")
    parser.set_defaults(tta=True)
    parser.add_argument("--limit", type=int, default=None)
    parser.add_argument("--force", action="store_true")
    parser.add_argument(
        "--sheets",
        action="store_true",
        help=(
            "also write a 480px downscaled index contact sheet "
            "(evidence: use 1:1 crops or _pack)"
        ),
    )
    parser.add_argument("--sheet-height", type=int, default=480)
    parser.add_argument("--crops", dest="crops", action="store_true")
    parser.add_argument("--no-crops", dest="crops", action="store_false")
    parser.set_defaults(crops=True)
    parser.add_argument("--crop-size", type=int, default=1024)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--sheets-only", action="store_true")
    modes.add_argument("--dry-run", action="store_true")
    modes.add_argument("--probe", action="store_true")
    modes.add_argument("--verify-only", action="store_true")
    modes.add_argument("--merge-shards", action="store_true")
    parser.add_argument("--metrics", choices=("none", "reference"), default="none")
    parser.add_argument(
        "--detail-protect",
        choices=("on", "off"),
        default="on",
        help="blend model output toward interpolation in intentionally soft areas",
    )
    parser.add_argument("--seed", type=int, default=0)
    parser.add_argument("--ncnn-exe", default=None)
    parser.add_argument("--device", default=None)
    parser.add_argument("--keep-tmp", action="store_true")
    parser.add_argument("--keep-going", action="store_true")
    parser.add_argument("--debug", action="store_true")
    return parser


def _split(value: str) -> list[str]:
    return [part.strip() for part in str(value).split(",") if part.strip()]


def _print_error(exc: Sr6kError) -> None:
    for line in exc.render().splitlines():
        print(f"error: {line}", file=sys.stderr)


def _models_dir() -> Path:
    return _MODELS_DIR


def _requested_models(args) -> tuple[list[str], list[str]]:
    """Default models plus any discovered anime x4 weight (comparison run)."""
    explicit = _split(args.models)
    notes: list[str] = []
    if explicit:
        return explicit, notes
    requested = list(DEFAULT_MODELS)
    try:
        from .upscaler import discover_models

        discovered = discover_models(_models_dir())
    except Exception:
        discovered = []
    for spec in discovered:
        name = spec.name
        if (
            "anime" in name.lower()
            and int(getattr(spec, "scale", 0) or 0) == 4
            and name not in requested
        ):
            requested.append(name)
            notes.append(f"added discovered anime x4 model {name}")
    if len(requested) == 1:
        notes.append(
            "only one x4 weight discovered; running a single model "
            f"({requested[0]})"
        )
    return requested, notes


def _assert_output_not_protected(output_root: Path, source_root: Path) -> None:
    resolved = output_root.resolve()
    root = Path.cwd().resolve()
    for rel in PROTECTED_DIRS:
        forbidden = (root / rel).resolve()
        if resolved == forbidden or resolved.is_relative_to(forbidden):
            raise Sr6kConfigError(
                f"refusing output inside protected directory: {resolved}",
                hints=[f"{rel}/ is read-only for sr6k"],
            )
    source = source_root.resolve()
    if resolved == source:
        raise Sr6kConfigError(
            "output directory must not equal the source root",
            hints=["pass a new --output folder, e.g. model-testing-6k-test1"],
        )
    if resolved.is_relative_to(source):
        raise Sr6kConfigError(
            f"output directory must not be inside the source root: {resolved}",
            hints=[
                f"source root: {source}",
                "pass a sibling --output folder, e.g. upscaled-trimmed-asset",
            ],
        )
    if source.is_relative_to(resolved):
        raise Sr6kConfigError(
            f"source root must not be inside the output directory: {source}",
            hints=[
                f"output root: {resolved}",
                "pass an --output folder outside the source tree",
            ],
        )


def _validate_args(args) -> None:
    """Validate mode-independent arguments before planning or creating paths."""
    args.shard_index, args.shard_count = validate_shard(
        args.shard_index, args.shard_count
    )
    args.shard_ratio = validate_shard_ratio(args.shard_ratio, args.shard_count)
    if args.tree:
        for attr, flag in _TREE_FORBIDDEN:
            if getattr(args, attr) is not None:
                raise Sr6kConfigError(
                    f"--tree does not accept {flag}: the source tree already "
                    "defines the character, layer, family and output names",
                    hints=[
                        "drop " + flag + " and let the relative paths decide",
                        "or drop --tree to use the originalArt/<family>/<Char> layout",
                    ],
                )
    _assert_output_not_protected(Path(args.output), Path(args.source_root))


def _manifest_name(args, shard_index: int | None = None) -> str:
    """Manifest filename for this run (shard-specific when split)."""
    count = int(args.shard_count)
    if count == 1:
        return str(args.manifest_name)
    index = int(args.shard_index if shard_index is None else shard_index)
    return shard_manifest_name(str(args.manifest_name), index)


def _job_key(job) -> tuple:
    """Manifest lookup key for a job (``rel_path`` for tree jobs)."""
    if job.rel_path:
        return ("rel_path", str(job.rel_path))
    return (job.character, job.layer, job.stem)


def _compare_group(job) -> tuple:
    """Compare group identity: one group per source image.

    Tree jobs group on ``rel_path`` (all models of one source), legacy jobs on
    ``(character, layer)``.
    """
    if job.rel_path:
        return ("rel_path", str(job.rel_path))
    return (job.character, job.layer)


def _compare_names(job) -> tuple[str, str]:
    """Collision-free ``(character, layer)`` sheet/crop names for one group.

    Tree jobs keep the whole relative parent folder in ``character`` so two
    factions holding a same-named character cannot overwrite each other's
    ``_compare`` sheets or crops.
    """
    if job.rel_path:
        parent, _, name = str(job.rel_path).rpartition("/")
        return (_slug(parent) if parent else "_root"), Path(name).stem
    return job.character, job.layer


def _source_identity(entry: dict) -> object:
    """Dedupe key for a ``sources[]`` entry (``rel_path`` for tree runs)."""
    rel = entry.get("rel_path")
    if rel:
        return str(rel)
    return (entry.get("character"), entry.get("layer"))


def _plan(args, cfg: PipelineConfig, specs, output_root: Path):
    """Plan jobs for the requested mode, then keep only this shard's slice."""
    if args.tree:
        jobs = plan_tree_jobs(
            models=specs,
            source_root=args.source_root,
            target_height=args.target_height,
            output_root=output_root,
            cfg=cfg,
            limit=args.limit,
        )
    else:
        jobs = plan_jobs(
            characters=_split(
                args.characters if args.characters is not None else _DEFAULT_CHARACTERS
            ),
            layers=_split(args.layers if args.layers is not None else _DEFAULT_LAYERS),
            models=specs,
            source_root=args.source_root,
            family=args.family if args.family is not None else SOURCE_FAMILY,
            target_height=args.target_height,
            output_root=output_root,
            cfg=cfg,
            limit=args.limit,
            label=args.label,
        )
    return shard_jobs(
        jobs,
        args.shard_index,
        args.shard_count,
        ratio=getattr(args, "shard_ratio", None),
    )


def _acquire_lock(output_root: Path, lock_name: str = ".sr6k.lock") -> Path:
    output_root.mkdir(parents=True, exist_ok=True)
    lock = output_root / lock_name
    payload = json.dumps(
        {
            "pid": os.getpid(),
            "pipeline": PIPELINE_ID,
            "started_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
        }
    )
    try:
        fd = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
    except FileExistsError:
        try:
            age = time.time() - lock.stat().st_mtime
        except OSError:
            age = 0.0
        if age > 24 * 3600:
            print(
                f"warning: stale lock {lock} ({age / 3600.0:.1f}h old); "
                "taking over",
                file=sys.stderr,
            )
            lock.write_text(payload, encoding="utf-8")
            return lock
        raise Sr6kConfigError(
            f"lock file exists: {lock}",
            hints=[
                "another sr6k run appears active",
                "delete the lock if no process is running (age < 24h still blocks)",
            ],
        )
    try:
        os.write(fd, payload.encode("utf-8"))
    finally:
        os.close(fd)
    return lock


def _release_lock(lock: Path | None) -> None:
    if lock is None:
        return
    try:
        lock.unlink()
    except OSError:
        pass


def _model_entry(spec) -> dict:
    return {
        "model": spec.name,
        "status": "pending",
        "installed": bool(spec.weights),
        "note": spec.note,
        "scale": int(spec.scale),
        "kind": spec.kind,
        "weights": spec.weights,
        "backend": None,
        "total_seconds": 0.0,
        "layer_count": 0,
    }


def _refresh_models(manifest: dict) -> None:
    layers = manifest.get("layers", [])
    for model in manifest.get("models", []):
        name = model.get("model")
        entries = [e for e in layers if e.get("model") == name]
        ok_entries = [e for e in entries if not e.get("error")]
        if not entries:
            model["status"] = "pending"
        elif len(ok_entries) == len(entries):
            model["status"] = "ok"
        elif ok_entries:
            model["status"] = "partial"
        else:
            model["status"] = "failed"
        model["layer_count"] = len(entries)
        model["total_seconds"] = round(
            sum(float(e.get("seconds") or 0.0) for e in entries), 3
        )


def _source_entry(
    output_root: Path,
    character: str,
    layer: str,
    src: Path,
    rel_path: str | None = None,
) -> dict:
    size = read_png_size(src)
    if rel_path:
        copy_path = output_root / "source"
        for part in str(rel_path).split("/"):
            copy_path = copy_path / part
    else:
        copy_path = output_root / "source" / character / f"image-{layer}.png"
    entry = {
        "character": character,
        "layer": layer,
        "path": os.path.relpath(copy_path, output_root).replace(os.sep, "/"),
        "size": [int(size[0]), int(size[1])],
        "bytes": int(src.stat().st_size),
        "sha256": sha256_file(src),
    }
    if rel_path:
        entry["rel_path"] = str(rel_path)
    return entry


def _plan_lines(jobs, cfg: PipelineConfig, output_root: Path | None = None) -> None:
    print(
        "alpha: model-aaa (3-channel replicate, 1 forward, "
        "arithmetic-mean collapse, no binarisation)"
    )
    for job in jobs:
        tw, th = job.target_size
        sw, sh = job.source_size
        out_text = job.out_path
        if output_root is not None:
            out_text = os.path.relpath(job.out_path, str(output_root)).replace(
                os.sep, "/"
            )
        print(
            f"{job.character:<10} {job.layer:<4} "
            f"label={job.stem:<24} model={job.model:<24} "
            f"src={sw}x{sh} tgt={tw}x{th} "
            f"ratio={job.ratio[0]:.3f}x{job.ratio[1]:.3f} "
            f"evals={job.est_evals} out={out_text}"
        )
    total_evals = sum(job.est_evals for job in jobs)
    print(
        f"total: {len(jobs)} jobs, {total_evals} evals "
        f"(tta={'on' if cfg.tta else 'off'}, target_height={cfg.target_height})"
    )


def _do_probe(args) -> int:
    from .envprobe import probe, require_backend
    from .upscaler import resolve_models

    report = probe(models_dir=str(_models_dir()), ncnn_exe=args.ncnn_exe)
    for line in report.summary_lines():
        print(line)
    try:
        requested, notes = _requested_models(args)
        for note in notes:
            print(f"note: {note}")
        if _split(args.models):
            resolve_models(requested, _models_dir())
        backend = require_backend(report)
        print(f"backend choice    : {backend}")
    except Sr6kEnvError as exc:
        print("backend choice    : unavailable")
        _print_error(exc)
        return 3
    return 0


def _do_dry_run(args, cfg: PipelineConfig) -> int:
    from .upscaler import resolve_models

    requested, notes = _requested_models(args)
    specs = resolve_models(requested, _models_dir())
    for note in notes:
        print(f"note: {note}")
    output_root = Path(args.output)
    jobs = _plan(args, cfg, specs, output_root)
    print(f"dry-run: pipeline={PIPELINE_ID} output={output_root}")
    if args.tree:
        print(
            f"dry-run: tree source={args.source_root} "
            f"target_height={cfg.target_height}"
        )
    if args.label:
        print(f"dry-run: label={args.label}")
    _plan_lines(jobs, cfg, output_root if args.tree else None)
    if args.tree or args.shard_count > 1:
        print(
            f"dry-run: shard {args.shard_index}/{args.shard_count} -> "
            f"{len(jobs)} job(s); "
            f"manifest={_manifest_name(args)} "
            f"lock={shard_lock_name(args.shard_index, args.shard_count)}"
        )
    print("dry-run: no directory, lock file or model was created")
    return 0


def _do_verify_only(args) -> int:
    output_root = Path(args.output)
    manifest_path = output_root / str(args.manifest_name)
    manifest = load_manifest(manifest_path)
    if manifest is None:
        raise Sr6kConfigError(
            f"no readable manifest at {manifest_path}",
            hints=["run the pipeline first, or point --output at an existing run"],
        )
    problems: list[str] = []
    layers = manifest.get("layers", [])
    refreshed = refresh_source_sizes(
        layers,
        manifest.get("source_root") or "",
        manifest.get("pipeline") or {},
    )
    print(f"refreshed source sizes for {refreshed} entries")
    if not layers:
        problems.append("manifest has no layer entries")
    for entry in layers:
        character = entry.get("character")
        layer_name = entry.get("layer")
        stem = entry.get("label") or entry.get("model")
        tag = f"{character}/{layer_name}/{stem}"
        if entry.get("error"):
            problems.append(
                f"{tag}: recorded error: {entry['error']}"
            )
            continue
        rel = entry_output_rel(entry)
        if not rel:
            problems.append(f"{tag}: layer entry has no output path")
            continue
        path = output_root / rel
        expected = tuple(entry.get("output_size") or entry.get("target_size") or (0, 0))
        ok, actual, problem = check_size(str(path), expected)
        if not ok:
            problems.append(str(problem))
            print(f"FAIL {rel}")
            continue
        digest = sha256_file(path)
        if digest != entry.get("sha256"):
            problems.append(
                f"sha256 mismatch for {path}: {digest} != {entry.get('sha256')}"
            )
            print(f"FAIL {rel} sha256")
            continue
        print(f"ok   {rel} {actual[0]}x{actual[1]} {digest[:16]}")
    print(
        f"verify-only: {len(layers)} entries, "
        f"{len(problems)} problem(s)"
    )
    for problem in problems:
        print(f"  problem: {problem}")
    return 0 if not problems else 1


def _do_merge_shards(args) -> int:
    """Merge ``manifest.shard<i>.json`` files into the base manifest."""
    output_root = Path(args.output)
    count = int(args.shard_count)
    manifests: list[dict] = []
    names: list[str] = []
    for index in range(count):
        name = _manifest_name(args, index)
        path = output_root / name
        manifest = load_manifest(path)
        if manifest is None:
            raise Sr6kConfigError(
                f"missing or unreadable shard manifest {index}/{count}: {path}",
                hints=[
                    f"run --shard-index {index} --shard-count {count} first",
                    "or pass --shard-count matching the number of shards",
                ],
            )
        manifests.append(manifest)
        names.append(name)

    merged = merge_shard_manifests(manifests, names)
    layers = merged.get("layers") or []
    refreshed = refresh_source_sizes(
        layers,
        merged.get("source_root") or "",
        merged.get("pipeline") or {},
    )
    print(f"refreshed source sizes for {refreshed} entries")
    problems, widths = check_layer_entries(output_root, layers)
    merged["verification"] = verification_block(layers, problems, widths)
    dest = output_root / str(args.manifest_name)
    write_manifest_atomic(dest, merged)

    for problem in problems:
        print(f"  problem: {problem}")
    print(
        f"merged {len(layers)} layers from {count} shards, "
        f"{len(problems)} problem(s)"
    )
    print(f"merged manifest: {dest}")
    return 0 if not problems else 1


def _rel_path(output_root: Path, path: str | Path | None) -> str | None:
    if path is None:
        return None
    text = str(path)
    if not text:
        return None
    return os.path.relpath(text, str(output_root)).replace(os.sep, "/")


def _scoring_planes(path: str | Path) -> tuple[np.ndarray, np.ndarray]:
    """Alpha + Rec.709 luma (8-bit) of a rendered output, for crop scoring."""
    from PIL import Image

    with Image.open(path) as im:
        rgba = np.asarray(im.convert("RGBA"), dtype=np.uint8)
    alpha_u8 = np.ascontiguousarray(rgba[:, :, 3])
    luma = rgba[:, :, 0].astype(np.float32) * np.float32(0.2126)
    luma += rgba[:, :, 1].astype(np.float32) * np.float32(0.7152)
    luma += rgba[:, :, 2].astype(np.float32) * np.float32(0.0722)
    luma_u8 = np.clip(np.rint(luma), 0, 255).astype(np.uint8)
    return alpha_u8, np.ascontiguousarray(luma_u8)


def _slug(text: str) -> str:
    return str(text).replace("/", "_").replace("\\", "_").replace(":", "_")


def _make_compare(
    output_root: Path,
    character: str,
    layer: str,
    source_path: Path,
    outputs: list[tuple[str, str]],
    *,
    sheet_height: int,
    crop_size: int,
    want_sheet: bool,
    want_crops: bool,
    label: str | None = None,
) -> tuple[dict, list[str]]:
    """Build the ``compare`` manifest block for one (character, layer).

    Failures are collected in ``problems`` and never raised.  Crop windows are
    scored against the first rendered output so they describe the actual final
    pixels (6K), then sliced at native resolution from every input; the source
    slice is clamped to its own bounds.

    ``label`` (a comparison variant such as ``smooth``) adds a ``__<label>``
    suffix to the sheet filename so variants sharing one output root do not
    overwrite each other.  ``None`` keeps the default filename.
    """
    from .sheets import make_contact_sheet, pick_regions, write_crops

    problems: list[str] = []
    compare: dict = {
        "index": None,
        "sheet_height": int(sheet_height),
        "crops": [],
        "crop_size": int(crop_size),
    }

    if want_sheet:
        sheet_path, sheet_problems = make_contact_sheet(
            output_root,
            character,
            layer,
            str(source_path),
            outputs,
            height=int(sheet_height),
            suffix=f"__{_slug(label)}" if label else "",
        )
        problems.extend(sheet_problems)
        compare["index"] = _rel_path(output_root, sheet_path)
        if sheet_path:
            print(f"sheet: {sheet_path}")
        for problem in sheet_problems:
            print(f"  warning: {problem}")

    if not want_crops:
        return compare, problems

    regions: list[dict] = []
    written: list[str] = []
    if not outputs:
        problems.append(
            f"no output files available for {character}/{layer}; crops skipped"
        )
    else:
        try:
            alpha_u8, luma_u8 = _scoring_planes(outputs[0][1])
            regions = pick_regions(alpha_u8, luma_u8, int(crop_size))
        except Exception as exc:
            problems.append(
                f"crop region selection failed for {character}/{layer}: {exc}"
            )
        if regions:
            try:
                written, crop_problems = write_crops(
                    output_root,
                    character,
                    layer,
                    str(source_path),
                    outputs,
                    regions,
                    int(crop_size),
                )
                problems.extend(crop_problems)
            except Exception as exc:
                problems.append(
                    f"crop generation failed for {character}/{layer}: {exc}"
                )

    if regions:
        crops_meta: list[dict] = []
        for region in regions:
            match = next(
                (
                    path
                    for path in written
                    if f"__{region['name']}__" in os.path.basename(path)
                ),
                None,
            )
            crops_meta.append(
                {
                    "name": region["name"],
                    "x": int(region["x"]),
                    "y": int(region["y"]),
                    "size": int(region["size"]),
                    "path": _rel_path(output_root, match),
                }
            )
        compare["crops"] = crops_meta

    region_text = (
        " ".join(f"{r['name']}@{r['x']},{r['y']}" for r in regions) or "none"
    )
    print(
        f"crops: {character}/{layer} -> {len(written)} files, "
        f"regions={region_text}"
    )
    return compare, problems


def _do_sheets_only(args) -> int:
    """Regenerate 1:1 crops (and index sheets with --sheets) from outputs."""
    output_root = Path(args.output)
    if not output_root.is_dir():
        raise Sr6kConfigError(
            f"output root does not exist: {output_root}",
            hints=["run the pipeline first, or point --output at an existing run"],
        )
    manifest_path = output_root / str(args.manifest_name)
    manifest = load_manifest(manifest_path)
    if manifest is None:
        raise Sr6kConfigError(
            f"no readable manifest at {manifest_path}",
            hints=["run the pipeline first, or point --output at an existing run"],
        )
    layers = manifest.get("layers") or []
    if not layers:
        raise Sr6kConfigError(
            f"manifest has no layer entries: {manifest_path}",
            hints=["run the pipeline first"],
        )

    source_paths = {
        _source_identity(entry): entry.get("path")
        for entry in manifest.get("sources", [])
    }
    grouped: dict[tuple[str, str, str], list[tuple[str, str]]] = {}
    entries_by_key: dict[tuple[str, str, str], list[dict]] = {}
    source_keys: dict[tuple[str, str, str], object] = {}
    problems: list[str] = []

    for entry in layers:
        if entry.get("error"):
            continue
        entry_rel = entry.get("rel_path")
        if entry_rel:
            # Tree entries: the full parent path is the collision-free label.
            character = _slug(str(entry_rel).rsplit("/", 1)[0])
            label = str(entry.get("model") or entry.get("label") or "")
        else:
            character = str(entry.get("character"))
            label = str(entry.get("label") or entry.get("model") or "")
        layer = str(entry.get("layer"))
        key = (character, layer, label)
        rel = entry.get("path")
        if not rel:
            problems.append(f"layer entry without an output path: {character}/{layer}")
            continue
        entries_by_key.setdefault(key, []).append(entry)
        source_keys.setdefault(key, _source_identity(entry))
        out_path = output_root / str(rel)
        if not out_path.is_file():
            problems.append(
                f"missing output for {character}/{layer}/{label}: {out_path}"
            )
            continue
        grouped.setdefault(key, []).append((label, str(out_path)))

    for (character, layer, label), outputs in grouped.items():
        candidates: list[Path] = []
        src_rel = source_paths.get(source_keys[(character, layer, label)])
        if src_rel:
            candidates.append(output_root / str(src_rel))
        recorded = entries_by_key[(character, layer, label)][0].get("source")
        if recorded:
            candidates.append(Path(str(recorded)))
        source_path = next((c for c in candidates if c.is_file()), None)
        if source_path is None:
            problems.append(
                f"missing source for {character}/{layer}/{label}; "
                "sheet/crops skipped"
            )
            compare = {
                "index": None,
                "sheet_height": int(args.sheet_height),
                "crops": [],
                "crop_size": int(args.crop_size),
            }
        else:
            compare, compare_problems = _make_compare(
                output_root,
                character,
                layer,
                source_path,
                outputs,
                sheet_height=int(args.sheet_height),
                crop_size=int(args.crop_size),
                want_sheet=bool(args.sheets),
                want_crops=bool(args.crops),
                label=label or None,
            )
            problems.extend(compare_problems)
        for layer_entry in entries_by_key[(character, layer, label)]:
            layer_entry["compare"] = compare

    verification = manifest.setdefault("verification", {})
    merged = list(verification.get("problems") or [])
    for problem in problems:
        if problem not in merged:
            merged.append(problem)
    verification["problems"] = merged
    verification["ok"] = bool(manifest.get("layers")) and not merged
    verification.setdefault("widths", {})
    write_manifest_atomic(manifest_path, manifest)

    for problem in problems:
        print(f"  problem: {problem}")
    if not args.sheets:
        crop_note = (
            "1:1 crops were regenerated"
            if args.crops
            else "1:1 crops skipped (--no-crops)"
        )
        print(
            "sheets-only: index sheets skipped by policy "
            f"(--sheets not given); {crop_note}"
        )
    print(
        f"sheets-only: {len(grouped)} layer group(s), {len(problems)} problem(s), "
        f"output={output_root}"
    )
    return 0


def _reference_metrics(entry: dict, output_root: Path, src_rgb) -> None:
    try:
        from PIL import Image

        path = output_root / str(entry.get("path", ""))
        with Image.open(path) as im:
            out_rgb = np.asarray(im.convert("RGB"), dtype=np.float32) / np.float32(
                255.0
            )
        entry.setdefault("metrics", {})["reference"] = compare_reference(
            src_rgb, out_rgb
        )
    except Exception as exc:
        entry.setdefault("metrics", {})["reference_error"] = str(exc)


def _verification(args, jobs, manifest: dict, output_root: Path) -> dict:
    problems: list[str] = []
    widths: dict[str, list[int]] = {}
    entries = manifest.get("layers", [])
    by_key = {layer_key(e): e for e in entries}
    for job in jobs:
        job_key = _job_key(job)
        entry = by_key.get(job_key)
        if entry is None or entry.get("error"):
            continue
        path = output_root / str(entry.get("path", ""))
        expected = tuple(entry.get("output_size") or (0, 0))
        ok, actual, problem = check_size(str(path), expected)
        if not ok:
            problems.append(str(problem))
            continue
        width_key = job.rel_path or f"{job.character}/{job.layer}/{job.stem}"
        widths[width_key] = [actual[0], actual[1]]
        digest = entry.get("sha256")
        if digest and sha256_file(path) != digest:
            problems.append(
                f"sha256 mismatch for {path} after write"
            )
        # Alpha deviations (exterior_max, interior_min, band_pixels, ramp
        # width) are soft-mask metrics recorded in alpha_meta/metrics.  They
        # are deliberately NOT verification problems: the mask is not forced
        # to binary, so extremes are reported rather than asserted.
    return verification_block(entries, problems, widths)


def _run_real(args, cfg: PipelineConfig) -> int:
    from .envprobe import probe, require_backend
    from .io_png import copy_source
    from .upscaler import make_backend, resolve_device, resolve_models

    requested, notes = _requested_models(args)
    output_root = Path(args.output)
    source_root = Path(args.source_root)
    _assert_output_not_protected(output_root, source_root)

    report = probe(models_dir=str(_models_dir()), ncnn_exe=args.ncnn_exe)
    for line in report.summary_lines():
        print(line)
    require_backend(report)

    for note in notes:
        print(f"note: {note}")

    specs = resolve_models(requested, _models_dir())
    missing = [s for s in specs if not s.weights or not Path(s.weights).is_file()]
    if missing:
        raise Sr6kEnvError(
            "model weights missing: "
            + ", ".join(f"{s.name} ({s.weights or 'unresolved'})" for s in missing),
            hints=[
                "place RealESRGAN_x4plus.pth in scripts/models/",
                "or pass a model file stem that exists in scripts/models/",
            ],
        )

    jobs = _plan(args, cfg, specs, output_root)
    device = resolve_device(args.device)
    if device:
        print(f"device: {device}")
    if not jobs:
        raise Sr6kConfigError("plan produced no jobs")

    lock = _acquire_lock(
        output_root, shard_lock_name(args.shard_index, args.shard_count)
    )
    manifest_path = output_root / _manifest_name(args)
    tmp_root: Path | None = None
    run_problems: list[str] = []
    job_errors = 0
    wall_start = time.perf_counter()
    try:
        if args.keep_tmp:
            tmp_root = output_root / "_tmp"
            tmp_root.mkdir(parents=True, exist_ok=True)
        else:
            tmp_root = Path(tempfile.mkdtemp(prefix="sr6k-tmp-"))

        manifest = load_manifest(manifest_path) or empty_manifest(
            pipeline=cfg.to_manifest_pipeline(),
            source_root=str(source_root).replace(os.sep, "/"),
            gpu=report.gpu or report.device or "unknown",
            models=[_model_entry(s) for s in specs],
        )
        manifest["pipeline"] = cfg.to_manifest_pipeline()
        if args.shard_count > 1:
            manifest["pipeline"]["shard"] = {
                "index": int(args.shard_index),
                "count": int(args.shard_count),
            }
        manifest["gpu"] = report.gpu or report.device or "unknown"
        manifest["source_root"] = str(source_root).replace(os.sep, "/")
        manifest.setdefault("no_crop", True)
        manifest.setdefault("no_alignment", True)
        manifest.setdefault("no_feather", True)
        existing_models = {m.get("model") for m in manifest.get("models", [])}
        for spec in specs:
            if spec.name not in existing_models:
                manifest.setdefault("models", []).append(_model_entry(spec))
        manifest.setdefault("layers", [])
        manifest.setdefault("sources", [])

        # Copy inputs once per source (rel path in tree mode).
        family = args.family if args.family is not None else SOURCE_FAMILY
        seen_sources: set[object] = set()
        for job in jobs:
            key: object = job.rel_path or (job.character, job.layer)
            if key in seen_sources:
                continue
            seen_sources.add(key)
            if job.rel_path:
                src = Path(job.source_path)
                dest = output_root / "source"
                for part in str(job.rel_path).split("/"):
                    dest = dest / part
                source_entry = _source_entry(
                    output_root,
                    job.character,
                    job.layer,
                    src,
                    rel_path=job.rel_path,
                )
            else:
                src = Path(args.source_root) / family / job.character / (
                    f"image-{job.layer}.png"
                )
                dest = (
                    output_root
                    / "source"
                    / job.character
                    / f"image-{job.layer}.png"
                )
                source_entry = _source_entry(
                    output_root, job.character, job.layer, src
                )
            copy_source(src, dest)
            manifest["sources"] = [
                s
                for s in manifest.get("sources", [])
                if _source_identity(s) != key
            ]
            manifest["sources"].append(source_entry)

        backends: dict[str, object] = {}
        prior_entries = {
            layer_key(e): e for e in manifest["layers"]
        }
        total = len(jobs)
        job_error_messages: list[str] = []
        for index, job in enumerate(jobs, start=1):
            out_abs = Path(job.out_path)
            job_key = _job_key(job)
            prior = prior_entries.get(job_key)
            if not args.force and prior and not prior.get("error"):
                if existing_output_valid(
                    out_abs, prior.get("output_size") or job.target_size, prior.get("sha256")
                ):
                    print(
                        f"[{index}/{total}] skip {job.key} (valid output + sha256)"
                    )
                    continue
            if args.skip_existing and not args.force:
                spec = next((s for s in specs if s.name == job.model), None)
                scale_hint = int(getattr(spec, "scale", 0) or 0)
                if scale_hint <= 0:
                    scale_hint = max(1, int(round(float(job.ratio[0]))))
                existing = skipped_existing_entry(job, scale_hint)
                if existing is not None:
                    print(
                        f"[{index}/{total}] skip-existing {job.key} "
                        f"(existing {existing['output_size'][0]}x"
                        f"{existing['output_size'][1]})"
                    )
                    merge_layer_result(manifest, existing)
                    prior_entries[job_key] = existing
                    _refresh_models(manifest)
                    manifest["wall_seconds"] = round(
                        max(
                            float(manifest.get("wall_seconds") or 0.0),
                            time.perf_counter() - wall_start,
                        ),
                        3,
                    )
                    write_manifest_atomic(manifest_path, manifest)
                    append_run_log(
                        output_root / "run.log",
                        f"SKIP {job.key} existing {existing['sha256']}",
                    )
                    continue
            print(
                f"[{index}/{total}] {job.key} (model={job.model}) -> "
                f"{job.out_path} "
                f"({job.target_size[0]}x{job.target_size[1]})",
                flush=True,
            )
            try:
                backend = backends.get(job.model)
                if backend is None:
                    spec = next(s for s in specs if s.name == job.model)
                    backend = make_backend(
                        spec,
                        env=report,
                        tile=cfg.tile,
                        tile_pad=cfg.tile_pad,
                        device=device,
                    )
                    backends[job.model] = backend
                    for model in manifest["models"]:
                        if model.get("model") == spec.name:
                            info = getattr(backend, "info", None)
                            if info is not None:
                                model["backend"] = {
                                    "kind": info.kind,
                                    "scale": info.scale,
                                    "tile": info.tile,
                                    "tile_pad": info.tile_pad,
                                    "device": info.device,
                                    "quantized_io": info.quantized_io,
                                }
                entry = run_job(
                    job,
                    backend,
                    cfg,
                    tmp_dir=tmp_root,
                )
                if args.metrics == "reference":
                    src_loaded = read_source(job.source_path)
                    _reference_metrics(entry, output_root, src_loaded.rgb)
                merge_layer_result(manifest, entry)
                prior_entries[job_key] = entry
                _refresh_models(manifest)
                print(
                    f"    ok {entry['output_size'][0]}x{entry['output_size'][1]} "
                    f"evals={entry['evals']} {entry['seconds']:.1f}s "
                    f"sha256={entry['sha256'][:16]}"
                )
            except Sr6kConfigError:
                raise
            except Sr6kError as exc:
                job_errors += 1
                job_error_messages.append(exc.render())
                _print_error(exc)
                error_entry = {
                    "character": job.character,
                    "layer": job.layer,
                    "label": job.stem,
                    "model": job.model,
                    "source": job.source_path,
                    "source_size": list(job.source_size),
                    "path": job.rel_path
                    or "/".join(Path(job.out_path).parts[-3:]),
                    "output_size": list(job.target_size),
                    "evals": 0,
                    "seconds": 0.0,
                    "sha256": None,
                    "error": exc.message,
                }
                if job.rel_path:
                    error_entry["rel_path"] = job.rel_path
                merge_layer_result(manifest, error_entry)
                prior_entries[job_key] = error_entry
                _refresh_models(manifest)
                write_manifest_atomic(manifest_path, manifest)
                append_run_log(
                    output_root / "run.log", f"ERROR {job.key}: {exc.render()}"
                )
                if not args.keep_going:
                    raise
                continue

            _refresh_models(manifest)
            manifest["wall_seconds"] = round(
                max(
                    float(manifest.get("wall_seconds") or 0.0),
                    time.perf_counter() - wall_start,
                ),
                3,
            )
            write_manifest_atomic(manifest_path, manifest)
            append_run_log(
                output_root / "run.log",
                f"OK {job.key} {entry['output_size'][0]}x{entry['output_size'][1]} "
                f"{entry['seconds']:.1f}s {entry['sha256']}",
            )

        if args.sheets or args.crops:
            grouped: dict[tuple, list[tuple[str, str]]] = {}
            group_source: dict[tuple, str] = {}
            group_names: dict[tuple, tuple[str, str]] = {}
            group_keys: dict[tuple, set[tuple]] = {}
            for job in jobs:
                job_key = _job_key(job)
                entry = prior_entries.get(job_key)
                if not entry or entry.get("error"):
                    continue
                group = _compare_group(job)
                panel = job.model if job.rel_path else job.stem
                grouped.setdefault(group, []).append((panel, str(job.out_path)))
                group_source.setdefault(group, job.source_path)
                group_names.setdefault(group, _compare_names(job))
                group_keys.setdefault(group, set()).add(job_key)
            compare_label = None if args.tree else args.label
            for group, outputs in grouped.items():
                character, layer = group_names[group]
                compare, compare_problems = _make_compare(
                    output_root,
                    character,
                    layer,
                    Path(group_source[group]),
                    outputs,
                    sheet_height=int(args.sheet_height),
                    crop_size=int(args.crop_size),
                    want_sheet=bool(args.sheets),
                    want_crops=bool(args.crops),
                    label=compare_label,
                )
                run_problems.extend(compare_problems)
                for problem in compare_problems:
                    print(f"  warning: {problem}")
                keys = group_keys[group]
                for layer_entry in manifest.get("layers", []):
                    if not layer_entry.get("error") and layer_key(layer_entry) in keys:
                        layer_entry["compare"] = compare

        manifest["wall_seconds"] = round(
            max(
                float(manifest.get("wall_seconds") or 0.0),
                sum(
                    float(entry.get("seconds") or 0.0)
                    for entry in manifest.get("layers", [])
                    if not entry.get("error")
                ),
                time.perf_counter() - wall_start,
            ),
            3,
        )
        _refresh_models(manifest)
        manifest["verification"] = _verification(
            args, jobs, manifest, output_root
        )
        if run_problems:
            verification = manifest["verification"]
            problems = list(verification.get("problems") or [])
            for problem in run_problems:
                if problem not in problems:
                    problems.append(problem)
            verification["problems"] = problems
            verification["ok"] = False
        manifest["generated_at"] = (
            datetime.datetime.now(datetime.timezone.utc)
            .replace(microsecond=0)
            .isoformat()
        )
        write_manifest_atomic(manifest_path, manifest)

        verification = manifest["verification"]
        if verification["problems"]:
            print("verification problems:")
            for problem in verification["problems"]:
                print(f"  problem: {problem}")
        else:
            print("verification: ok")
        print(
            f"done: {len(jobs)} jobs planned, {job_errors} job error(s), "
            f"{manifest['wall_seconds']:.1f}s wall, output={output_root}"
        )
        return 0 if job_errors == 0 else 1
    finally:
        if not args.keep_tmp and tmp_root is not None:
            import shutil

            shutil.rmtree(tmp_root, ignore_errors=True)
        _release_lock(lock)


def _run(args) -> int:
    _validate_args(args)
    if args.merge_shards:
        return _do_merge_shards(args)
    if args.sheets_only:
        return _do_sheets_only(args)
    cfg = PipelineConfig(
        target_height=args.target_height,
        tile=int(args.tile),
        tile_pad=int(args.tile_pad),
        tta=bool(args.tta),
        dither=True,
        seed=int(args.seed),
        compress_level=1,
        polish=False,
        detail_protect=(str(args.detail_protect) == "on"),
    )
    if args.probe:
        return _do_probe(args)
    if args.dry_run:
        return _do_dry_run(args, cfg)
    if args.verify_only:
        return _do_verify_only(args)
    return _run_real(args, cfg)


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    try:
        return _run(args)
    except Sr6kConfigError as exc:
        _print_error(exc)
        return 2
    except Sr6kEnvError as exc:
        _print_error(exc)
        return 3
    except Sr6kJobError as exc:
        _print_error(exc)
        return 1
    except Sr6kError as exc:
        _print_error(exc)
        return 1
    except KeyboardInterrupt:
        print("interrupted", file=sys.stderr)
        return 1
    except Exception as exc:  # pragma: no cover - defensive
        if getattr(args, "debug", False):
            traceback.print_exc()
        else:
            print(
                f"error: unexpected {type(exc).__name__}: {exc} "
                "(re-run with --debug for a traceback)",
                file=sys.stderr,
            )
        return 1


if __name__ == "__main__":  # pragma: no cover
    sys.exit(main())
