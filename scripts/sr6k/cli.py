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
    existing_output_valid,
    load_manifest,
    merge_layer_result,
    verification_block,
    write_manifest_atomic,
)
from .stages import PipelineConfig, plan_jobs, run_job
from .verify import check_size, compare_reference

_MODELS_DIR = Path(__file__).resolve().parent.parent / "models"


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="sr6k_test",
        description=(
            "sr6k test-1: one generative x4 pass, linear-light area resolve, "
            "guided alpha reconstruction, single final 8-bit dither."
        ),
    )
    parser.add_argument("--characters", default="Anby,Nicole")
    parser.add_argument("--layers", default="c0,c3,c6")
    parser.add_argument(
        "--models",
        default="",
        help=f"comma separated; empty -> {','.join(DEFAULT_MODELS)}",
    )
    parser.add_argument("--target-height", type=int, default=DEFAULT_TARGET_HEIGHT)
    parser.add_argument("--output", default=DEFAULT_OUTPUT)
    parser.add_argument("--source-root", default="originalArt")
    parser.add_argument("--family", default=SOURCE_FAMILY)
    parser.add_argument("--tile", type=int, default=512)
    parser.add_argument("--tile-pad", type=int, default=32)
    parser.add_argument("--tta", dest="tta", action="store_true")
    parser.add_argument("--no-tta", dest="tta", action="store_false")
    parser.set_defaults(tta=True)
    parser.add_argument("--limit", type=int, default=None)
    parser.add_argument("--force", action="store_true")
    parser.add_argument("--no-sheets", action="store_true")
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
    parser.add_argument("--metrics", choices=("none", "reference"), default="none")
    parser.add_argument(
        "--coarse-filter", choices=("HAMMING", "LANCZOS"), default="HAMMING"
    )
    parser.add_argument("--alpha-radius", type=int, default=6)
    parser.add_argument("--alpha-eps", type=float, default=4e-3)
    parser.add_argument("--band-px", type=int, default=3)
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
    for rel in ("originalArt", "scripts/zzz_upscale", "model-testing-6k"):
        forbidden = (root / rel).resolve()
        if resolved == forbidden or resolved.is_relative_to(forbidden):
            raise Sr6kConfigError(
                f"refusing output inside protected directory: {resolved}",
                hints=[f"{rel}/ is read-only for sr6k"],
            )
    if resolved == source_root.resolve():
        raise Sr6kConfigError(
            "output directory must not equal the source root",
            hints=["pass a new --output folder, e.g. model-testing-6k-test1"],
        )


def _acquire_lock(output_root: Path) -> Path:
    output_root.mkdir(parents=True, exist_ok=True)
    lock = output_root / ".sr6k.lock"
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


def _source_entry(output_root: Path, character: str, layer: str, src: Path) -> dict:
    size = read_png_size(src)
    copy_path = output_root / "source" / character / f"image-{layer}.png"
    return {
        "character": character,
        "layer": layer,
        "path": os.path.relpath(copy_path, output_root).replace(os.sep, "/"),
        "size": [int(size[0]), int(size[1])],
        "bytes": int(src.stat().st_size),
        "sha256": sha256_file(src),
    }


def _plan_lines(jobs, cfg: PipelineConfig) -> None:
    for job in jobs:
        tw, th = job.target_size
        sw, sh = job.source_size
        print(
            f"{job.character:<10} {job.layer:<4} {job.model:<24} "
            f"src={sw}x{sh} tgt={tw}x{th} "
            f"ratio={job.ratio[0]:.3f}x{job.ratio[1]:.3f} "
            f"evals={job.est_evals}"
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

    characters = _split(args.characters)
    layers = _split(args.layers)
    requested, notes = _requested_models(args)
    specs = resolve_models(requested, _models_dir())
    for note in notes:
        print(f"note: {note}")
    output_root = Path(args.output)
    jobs = plan_jobs(
        characters=characters,
        layers=layers,
        models=specs,
        source_root=args.source_root,
        family=args.family,
        target_height=args.target_height,
        output_root=output_root,
        cfg=cfg,
        limit=args.limit,
    )
    print(f"dry-run: pipeline={PIPELINE_ID} output={output_root}")
    _plan_lines(jobs, cfg)
    print("dry-run: no directory, lock file or model was created")
    return 0


def _do_verify_only(args) -> int:
    output_root = Path(args.output)
    manifest_path = output_root / "manifest.json"
    manifest = load_manifest(manifest_path)
    if manifest is None:
        raise Sr6kConfigError(
            f"no readable manifest at {manifest_path}",
            hints=["run the pipeline first, or point --output at an existing run"],
        )
    problems: list[str] = []
    layers = manifest.get("layers", [])
    if not layers:
        problems.append("manifest has no layer entries")
    for entry in layers:
        if entry.get("error"):
            problems.append(
                f"{entry.get('character')}/{entry.get('layer')}/"
                f"{entry.get('model')}: recorded error: {entry['error']}"
            )
            continue
        path = output_root / str(entry.get("path", ""))
        expected = tuple(entry.get("output_size") or (0, 0))
        ok, actual, problem = check_size(str(path), expected)
        if not ok:
            problems.append(str(problem))
            print(f"FAIL {entry.get('path')}")
            continue
        digest = sha256_file(path)
        if digest != entry.get("sha256"):
            problems.append(
                f"sha256 mismatch for {path}: {digest} != {entry.get('sha256')}"
            )
            print(f"FAIL {entry.get('path')} sha256")
            continue
        print(f"ok   {entry.get('path')} {actual[0]}x{actual[1]} {digest[:16]}")
    print(
        f"verify-only: {len(layers)} entries, "
        f"{len(problems)} problem(s)"
    )
    for problem in problems:
        print(f"  problem: {problem}")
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
) -> tuple[dict, list[str]]:
    """Build the ``compare`` manifest block for one (character, layer).

    Failures are collected in ``problems`` and never raised.  Crop windows are
    scored against the first rendered output so they describe the actual final
    pixels (6K), then sliced at native resolution from every input; the source
    slice is clamped to its own bounds.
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
    """Regenerate index sheets + crops from existing outputs (no backend)."""
    output_root = Path(args.output)
    if not output_root.is_dir():
        raise Sr6kConfigError(
            f"output root does not exist: {output_root}",
            hints=["run the pipeline first, or point --output at an existing run"],
        )
    manifest_path = output_root / "manifest.json"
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
        (entry.get("character"), entry.get("layer")): entry.get("path")
        for entry in manifest.get("sources", [])
    }
    grouped: dict[tuple[str, str], list[tuple[str, str]]] = {}
    entries_by_key: dict[tuple[str, str], list[dict]] = {}
    problems: list[str] = []

    for entry in layers:
        if entry.get("error"):
            continue
        key = (str(entry.get("character")), str(entry.get("layer")))
        rel = entry.get("path")
        if not rel:
            problems.append(f"layer entry without an output path: {key[0]}/{key[1]}")
            continue
        entries_by_key.setdefault(key, []).append(entry)
        out_path = output_root / str(rel)
        if not out_path.is_file():
            problems.append(
                f"missing output for {key[0]}/{key[1]}/{entry.get('model')}: "
                f"{out_path}"
            )
            continue
        grouped.setdefault(key, []).append((str(entry.get("model")), str(out_path)))

    for (character, layer), outputs in grouped.items():
        candidates: list[Path] = []
        src_rel = source_paths.get((character, layer))
        if src_rel:
            candidates.append(output_root / str(src_rel))
        recorded = entries_by_key[(character, layer)][0].get("source")
        if recorded:
            candidates.append(Path(str(recorded)))
        source_path = next((c for c in candidates if c.is_file()), None)
        if source_path is None:
            problems.append(
                f"missing source for {character}/{layer}; sheet/crops skipped"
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
                want_sheet=True,
                want_crops=bool(args.crops),
            )
            problems.extend(compare_problems)
        for layer_entry in entries_by_key[(character, layer)]:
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
    by_key = {
        (e.get("character"), e.get("layer"), e.get("model")): e for e in entries
    }
    for job in jobs:
        entry = by_key.get((job.character, job.layer, job.model))
        if entry is None or entry.get("error"):
            continue
        path = output_root / str(entry.get("path", ""))
        expected = tuple(entry.get("output_size") or (0, 0))
        ok, actual, problem = check_size(str(path), expected)
        if not ok:
            problems.append(str(problem))
            continue
        widths[f"{job.character}/{job.layer}/{job.model}"] = [actual[0], actual[1]]
        digest = entry.get("sha256")
        if digest and sha256_file(path) != digest:
            problems.append(
                f"sha256 mismatch for {path} after write"
            )
        alpha_meta = entry.get("alpha_meta") or {}
        if float(alpha_meta.get("exterior_max", 0.0)) > 0.0:
            problems.append(
                f"{job.key}: alpha exterior not transparent "
                f"(max={alpha_meta.get('exterior_max')})"
            )
        if float(alpha_meta.get("interior_min", 1.0)) < 1.0:
            problems.append(
                f"{job.key}: alpha interior not opaque "
                f"(min={alpha_meta.get('interior_min')})"
            )
        band_pixels = int(alpha_meta.get("band_pixels") or 0)
        total_pixels = max(1, job.target_size[0] * job.target_size[1])
        if band_pixels / total_pixels > 0.2:
            problems.append(
                f"{job.key}: alpha band covers "
                f"{100.0 * band_pixels / total_pixels:.1f}% of pixels"
            )
        metrics = entry.get("metrics") or {}
        if float(metrics.get("ramp_width_p90_px") or 0.0) > 128.0:
            problems.append(
                f"{job.key}: alpha ramp p90 "
                f"{metrics.get('ramp_width_p90_px')} px is suspiciously wide"
            )
    return verification_block(entries, problems, widths)


def _run_real(args, cfg: PipelineConfig) -> int:
    from .envprobe import probe, require_backend
    from .io_png import copy_source
    from .upscaler import make_backend, resolve_models

    characters = _split(args.characters)
    layers = _split(args.layers)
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

    jobs = plan_jobs(
        characters=characters,
        layers=layers,
        models=specs,
        source_root=args.source_root,
        family=args.family,
        target_height=args.target_height,
        output_root=output_root,
        cfg=cfg,
        limit=args.limit,
    )
    if not jobs:
        raise Sr6kConfigError("plan produced no jobs")

    lock = _acquire_lock(output_root)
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

        manifest = load_manifest(output_root / "manifest.json") or empty_manifest(
            pipeline=cfg.to_manifest_pipeline(),
            source_root=str(source_root).replace(os.sep, "/"),
            gpu=report.gpu or report.device or "unknown",
            models=[_model_entry(s) for s in specs],
        )
        manifest["pipeline"] = cfg.to_manifest_pipeline()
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

        # Copy inputs once per (character, layer).
        seen_sources: set[tuple[str, str]] = set()
        for job in jobs:
            key = (job.character, job.layer)
            if key in seen_sources:
                continue
            seen_sources.add(key)
            src = Path(args.source_root) / args.family / job.character / (
                f"image-{job.layer}.png"
            )
            copy_source(src, output_root / "source" / job.character / f"image-{job.layer}.png")
            source_entry = _source_entry(
                output_root, job.character, job.layer, src
            )
            manifest["sources"] = [
                s
                for s in manifest.get("sources", [])
                if (s.get("character"), s.get("layer")) != key
            ]
            manifest["sources"].append(source_entry)

        backends: dict[str, object] = {}
        prior_entries = {
            (e.get("character"), e.get("layer"), e.get("model")): e
            for e in manifest["layers"]
        }
        total = len(jobs)
        job_error_messages: list[str] = []
        for index, job in enumerate(jobs, start=1):
            out_abs = Path(job.out_path)
            prior = prior_entries.get((job.character, job.layer, job.model))
            if not args.force and prior and not prior.get("error"):
                if existing_output_valid(
                    out_abs, prior.get("output_size") or job.target_size, prior.get("sha256")
                ):
                    print(
                        f"[{index}/{total}] skip {job.key} (valid output + sha256)"
                    )
                    continue
            print(
                f"[{index}/{total}] {job.key} -> {job.out_path} "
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
                        device=args.device,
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
                    guide_flag=True,
                )
                if args.metrics == "reference":
                    src_loaded = read_source(job.source_path)
                    _reference_metrics(entry, output_root, src_loaded.rgb)
                merge_layer_result(manifest, entry)
                prior_entries[(job.character, job.layer, job.model)] = entry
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
                    "model": job.model,
                    "source": job.source_path,
                    "source_size": list(job.source_size),
                    "path": "/".join(Path(job.out_path).parts[-3:]),
                    "output_size": list(job.target_size),
                    "evals": 0,
                    "seconds": 0.0,
                    "sha256": None,
                    "error": exc.message,
                }
                merge_layer_result(manifest, error_entry)
                prior_entries[(job.character, job.layer, job.model)] = error_entry
                _refresh_models(manifest)
                write_manifest_atomic(output_root / "manifest.json", manifest)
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
            write_manifest_atomic(output_root / "manifest.json", manifest)
            append_run_log(
                output_root / "run.log",
                f"OK {job.key} {entry['output_size'][0]}x{entry['output_size'][1]} "
                f"{entry['seconds']:.1f}s {entry['sha256']}",
            )

        if not args.no_sheets or args.crops:
            grouped: dict[tuple[str, str], list[tuple[str, str]]] = {}
            for job in jobs:
                entry = prior_entries.get((job.character, job.layer, job.model))
                if not entry or entry.get("error"):
                    continue
                grouped.setdefault((job.character, job.layer), []).append(
                    (job.model, job.out_path)
                )
            for (character, layer), outputs in grouped.items():
                src = Path(args.source_root) / args.family / character / (
                    f"image-{layer}.png"
                )
                compare, compare_problems = _make_compare(
                    output_root,
                    character,
                    layer,
                    src,
                    outputs,
                    sheet_height=int(args.sheet_height),
                    crop_size=int(args.crop_size),
                    want_sheet=not args.no_sheets,
                    want_crops=bool(args.crops),
                )
                run_problems.extend(compare_problems)
                for problem in compare_problems:
                    print(f"  warning: {problem}")
                for layer_entry in manifest.get("layers", []):
                    if (
                        layer_entry.get("character") == character
                        and layer_entry.get("layer") == layer
                        and not layer_entry.get("error")
                    ):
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
        write_manifest_atomic(output_root / "manifest.json", manifest)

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
    if args.sheets_only:
        return _do_sheets_only(args)
    cfg = PipelineConfig(
        target_height=int(args.target_height),
        tile=int(args.tile),
        tile_pad=int(args.tile_pad),
        tta=bool(args.tta),
        coarse_filter=str(args.coarse_filter),
        alpha_radius=int(args.alpha_radius),
        alpha_eps=float(args.alpha_eps),
        band_px=int(args.band_px),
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
