#!/usr/bin/env python3
"""Downscale the rendered 6K assets to an exact target height (default 2280).

The resampler is the pipeline's tested exact-area (box) filter from
:mod:`sr6k.resample`, not a PIL filter:

* RGB is converted sRGB -> linear light (IEC 61966-2-1 piecewise formula),
  area-resampled to ``(out_w, target_h)`` and encoded back to sRGB.
* Alpha is a coverage plane and is **never** linearised: the float coverage is
  area-resampled directly with the same area weights, first along axis 0 then
  axis 1.
* One 8-bit quantisation at the very end, RGB and alpha separately.

Two evaluations of the same area filter are provided:

``--resampler area`` (default)
    The pipeline's cumulative-sum implementation (O(n), no per-row Python
    loop; it loops only over column chunks).
``--resampler matmul``
    A dense ``W @ x`` evaluation using the same ``area_axis_weights`` values,
    so numpy/BLAS can thread it.  It is kept for the equivalence proof and
    benchmarking; the cumulative-sum path is faster for these sparse weights.

The optional (default on) dither is the same construction as the pipeline's
:func:`sr6k.stages.quantize_dither`: two uniform draws per RGB triplet, their
difference rounded to the nearest integer (a discrete triangular +/-1 LSB
distribution), added before the single quantisation, seeded with ``--seed``
(default 0).  Unlike the renderer -- where only the alpha band is dithered --
it is applied to every RGB pixel here, because the destination alpha is a
continuous coverage plane.  Alpha is never dithered.

The source tree is read-only: this script only opens source PNGs for header
reads, decoding and SHA-256 hashing; it never writes, renames, moves, deletes
or re-saves anything beneath ``--source-root``.  All generated files (including
``_source_hashes_before.json`` and ``_source_hashes_after.json``) live under
``--output-root``.  Existing outputs with the expected size are resumed.  Every
output is written atomically (temp file + ``os.replace``) and the run ends by
re-opening every output (size + full PNG decode) and proving the source tree
is byte-for-byte unchanged (SHA-256 + byte size + mtime before/after).

Usage::

    python scripts/downscale_assets.py \
        --source-root upscaled-trimmed-asset \
        --output-root upscaled-trimmed-asset-2280 \
        --target-height 2280 --dither --jobs 8
"""

from __future__ import annotations

import argparse
import ctypes
import datetime as _dt
import os
import sys
import time
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path
from typing import Any

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))

from sr6k.io_png import read_png_size, read_source, sha256_file, write_png_atomic
from sr6k.manifest import write_manifest_atomic
from sr6k.resample import (
    area_axis_weights,
    area_resample_1d,
    linear_to_srgb,
    srgb_to_linear,
    target_size,
)

METHOD = (
    "exact-area (box) resample; RGB linearised with the IEC 61966-2-1 "
    "piecewise sRGB transfer, resolved in linear light, encoded back to sRGB; "
    "alpha resampled as an unlinearised coverage plane with the same area "
    "weights (axis 0 then axis 1); one 8-bit quantisation at the end. "
    "Optional triangular +/-1 LSB RGB-only dither (two uniform draws per "
    "triplet, rounded difference), same construction as "
    "sr6k.stages.quantize_dither, seed 0."
)

GiB = 1024**3


def _utc_now() -> str:
    return _dt.datetime.now(_dt.timezone.utc).replace(microsecond=0).isoformat()


def _posix(path: Path | str) -> str:
    return str(path).replace(os.sep, "/")


def find_pngs(root: Path) -> list[Path]:
    """Recursively find PNGs, sorted by their POSIX relative path."""
    files = [
        p for p in root.rglob("*") if p.is_file() and p.suffix.lower() == ".png"
    ]
    return sorted(files, key=lambda p: p.relative_to(root).as_posix())


# ---------------------------------------------------------------------------
# Source-tree read-only guard and integrity hashes
# ---------------------------------------------------------------------------


def source_output_conflict(source_root: Path, output_root: Path) -> bool:
    """True when the output would be, contain, or live inside the source."""
    src = os.path.normcase(str(source_root))
    out = os.path.normcase(str(output_root))
    sep = os.sep
    return (
        out == src
        or out.startswith(src + sep)
        or src.startswith(out + sep)
    )


def hash_tree(root: Path) -> dict[str, Any]:
    """SHA-256, byte size and mtime of every file under ``root`` (read only)."""
    started = time.perf_counter()
    files: list[dict[str, Any]] = []
    for p in sorted(root.rglob("*"), key=lambda q: q.relative_to(root).as_posix()):
        if not p.is_file():
            continue
        stat = p.stat()
        files.append(
            {
                "rel_path": p.relative_to(root).as_posix(),
                "bytes": int(stat.st_size),
                "mtime_ns": int(stat.st_mtime_ns),
                "sha256": sha256_file(p),
            }
        )
    return {
        "generated_at": _utc_now(),
        "source_root": _posix(root),
        "file_count": len(files),
        "png_count": sum(
            1 for item in files if item["rel_path"].lower().endswith(".png")
        ),
        "total_bytes": sum(item["bytes"] for item in files),
        "seconds": round(time.perf_counter() - started, 3),
        "files": files,
    }


def compare_source_trees(before: dict, after: dict) -> dict[str, Any]:
    """Compare every file: presence, sha256, byte size and mtime."""
    b = {item["rel_path"]: item for item in before["files"]}
    a = {item["rel_path"]: item for item in after["files"]}
    mismatches: list[dict[str, Any]] = []
    for rel in sorted(set(b) | set(a)):
        if rel not in b:
            mismatches.append({"rel_path": rel, "reason": "added after start"})
            continue
        if rel not in a:
            mismatches.append({"rel_path": rel, "reason": "removed after start"})
            continue
        old, new = b[rel], a[rel]
        if old["sha256"] != new["sha256"]:
            mismatches.append(
                {
                    "rel_path": rel,
                    "reason": "sha256 changed",
                    "before": old["sha256"],
                    "after": new["sha256"],
                }
            )
        if old["bytes"] != new["bytes"]:
            mismatches.append(
                {
                    "rel_path": rel,
                    "reason": "byte size changed",
                    "before": old["bytes"],
                    "after": new["bytes"],
                }
            )
        if old["mtime_ns"] != new["mtime_ns"]:
            mismatches.append(
                {
                    "rel_path": rel,
                    "reason": "mtime changed",
                    "before": old["mtime_ns"],
                    "after": new["mtime_ns"],
                }
            )
    return {
        "identical": not mismatches,
        "files_compared": len(b),
        "before_file_count": int(before["file_count"]),
        "after_file_count": int(after["file_count"]),
        "before_png_count": int(before["png_count"]),
        "after_png_count": int(after["png_count"]),
        "before_total_bytes": int(before["total_bytes"]),
        "after_total_bytes": int(after["total_bytes"]),
        "mismatches": mismatches,
        "before_hashes": {rel: item["sha256"] for rel, item in b.items()},
        "before_hashes_path": "_source_hashes_before.json",
        "after_hashes_path": "_source_hashes_after.json",
    }


# ---------------------------------------------------------------------------
# Resampling
# ---------------------------------------------------------------------------


def build_area_weights(
    in_h: int, in_w: int, out_h: int, out_w: int
) -> dict[str, np.ndarray]:
    """Dense overlap matrices with the pipeline's exact normalisation."""
    return {
        "v": area_axis_weights(out_h, in_h),
        "h": area_axis_weights(out_w, in_w),
    }


def resample_plane(
    plane: np.ndarray,
    out_w: int,
    out_h: int,
    resampler: str,
    weights: dict[str, np.ndarray] | None,
) -> np.ndarray:
    """Resample one 2-D plane with the chosen evaluation of the area filter."""
    if resampler == "area":
        # Cumulative-sum exact area, as used by the pipeline.  float32 matches
        # resolve_to_target's internal working precision.
        a = np.asarray(plane, dtype=np.float32)
        a = area_resample_1d(a, 0, out_h)
        return area_resample_1d(a, 1, out_w)

    if resampler == "matmul":
        if weights is None:
            raise ValueError("matmul resampler needs weight matrices")
        # Match the loop path's working precision: float32 input, float64
        # accumulation, float32 result after each axis.
        x = np.asarray(plane, dtype=np.float32)
        vertical = (weights["v"] @ x.astype(np.float64)).astype(np.float32)
        return (
            weights["h"] @ vertical.astype(np.float64).T
        ).T.astype(np.float32)

    raise ValueError(f"unknown resampler {resampler!r}")


def quantize(
    rgb: np.ndarray, alpha: np.ndarray, dither: bool, seed: int
) -> np.ndarray:
    """Single 8-bit quantisation; optional RGB-only triangular dither."""
    rgb32 = np.asarray(rgb, dtype=np.float32)
    if rgb32.ndim != 3 or rgb32.shape[2] != 3:
        raise ValueError(f"quantize expects HxWx3 RGB, got {rgb32.shape}")
    h, w = rgb32.shape[:2]
    alpha_u8 = np.clip(
        np.rint(np.asarray(alpha, dtype=np.float64) * 255.0), 0, 255
    ).astype(np.uint8)

    scaled = rgb32 * np.float32(255.0)
    if dither:
        # Same construction as sr6k.stages.quantize_dither: two uniform draws,
        # difference rounded to the nearest integer -> {-1, 0, 1} triangular.
        rng = np.random.default_rng(int(seed))
        noise = rng.random((h, w, 3), dtype=np.float32)
        noise -= rng.random((h, w, 3), dtype=np.float32)
        np.rint(noise, out=noise)
        scaled += noise

    rgb_u8 = np.clip(np.rint(scaled), 0, 255).astype(np.uint8)
    return np.dstack([rgb_u8, alpha_u8])


def downscale_one(
    src_path: Path,
    dst_path: Path,
    src_rel: str,
    target_h: int,
    dither: bool,
    seed: int,
    compress_level: int,
    resampler: str = "area",
) -> dict[str, Any]:
    """Decode, resolve, quantise and atomically write one asset."""
    started = time.perf_counter()
    # READ ONLY: read_source opens the source; it never writes or re-saves it.
    src = read_source(src_path)
    in_w, in_h = (int(src.size[0]), int(src.size[1]))
    if in_h <= target_h:
        raise ValueError(
            f"downscale-only guard: source {in_w}x{in_h} is not taller than {target_h}"
        )
    out_w, out_h = target_size(in_w, in_h, target_h)

    weights = (
        build_area_weights(in_h, in_w, out_h, out_w)
        if resampler == "matmul"
        else None
    )

    # RGB per channel to keep peak memory bounded; sRGB -> linear -> area
    # -> sRGB -> clip.  The area weights are shared by every plane.
    rgb_out = np.empty((out_h, out_w, 3), dtype=np.float32)
    for channel in range(3):
        linear = srgb_to_linear(np.clip(src.rgb[:, :, channel], 0.0, 1.0))
        resolved = resample_plane(linear, out_w, out_h, resampler, weights)
        del linear
        encoded = linear_to_srgb(resolved)
        del resolved
        rgb_out[:, :, channel] = np.clip(encoded, 0.0, 1.0)
        del encoded

    # Alpha: coverage plane, NEVER linearised; same area weights.
    alpha_out = resample_plane(src.alpha, out_w, out_h, resampler, weights)

    pixels = quantize(rgb_out, alpha_out, dither=dither, seed=seed)
    del rgb_out, alpha_out, weights

    digest = write_png_atomic(
        dst_path,
        pixels,
        icc=src.icc,
        compress_level=compress_level,
    )
    seconds = time.perf_counter() - started
    return {
        "source": _posix(src_path),
        "rel_path": src_rel,
        "src_size": [in_w, in_h],
        "out_size": [out_w, out_h],
        "ratio": [round(out_w / in_w, 6), round(out_h / in_h, 6)],
        "sha256": digest,
        "seconds": round(seconds, 3),
        "resampler": resampler,
    }


def existing_entry(
    src_path: Path,
    dst_path: Path,
    src_rel: str,
    target_h: int,
) -> dict[str, Any] | None:
    """Resume entry when the destination already has the expected size."""
    try:
        in_w, in_h = read_png_size(src_path)
        out_w, out_h = target_size(in_w, in_h, target_h)
        if read_png_size(dst_path) != (out_w, out_h):
            return None
        digest = sha256_file(dst_path)
    except Exception:
        return None
    return {
        "source": _posix(src_path),
        "rel_path": src_rel,
        "src_size": [in_w, in_h],
        "out_size": [out_w, out_h],
        "ratio": [round(out_w / in_w, 6), round(out_h / in_h, 6)],
        "sha256": digest,
        "seconds": 0.0,
    }


# ---------------------------------------------------------------------------
# Verification
# ---------------------------------------------------------------------------


def verify_outputs(
    output_root: Path,
    target_h: int,
    pairs: list[tuple[str, tuple[int, int], tuple[int, int]]],
    skipped_rels: set[str],
) -> dict[str, Any]:
    """Re-open every output: size, dimensions, aspect, RGBA and PNG decode."""
    problems: list[str] = []
    expected = {rel for rel, _, _ in pairs}
    actual = (
        {p.relative_to(output_root).as_posix() for p in find_pngs(output_root)}
        if output_root.is_dir()
        else set()
    )

    missing = sorted(expected - actual)
    extra = sorted(actual - expected)
    for rel in missing:
        problems.append(f"missing output: {rel}")
    for rel in extra:
        problems.append(f"unexpected output: {rel}")

    counts: dict[str, Any] = {
        "expected": len(expected),
        "found": len(expected & actual),
        "missing": len(missing),
        "extra": len(extra),
        "decoded": 0,
        "height_ok": 0,
        "width_ok": 0,
        "aspect_ok": 0,
        "rgba": 0,
        "alpha_nonconstant_character": 0,
        "alpha_constant": [],
    }
    for rel, src_size, dst_size in pairs:
        if rel not in actual:
            continue
        dst = output_root / rel
        src_w, src_h = int(src_size[0]), int(src_size[1])
        out_w, out_h = int(dst_size[0]), int(dst_size[1])
        try:
            with Image.open(dst) as im:
                im.load()  # full PNG decode
                counts["decoded"] += 1
                size = (int(im.size[0]), int(im.size[1]))
                if size != (out_w, out_h):
                    problems.append(
                        f"size mismatch: {rel} is {size[0]}x{size[1]}, "
                        f"expected {out_w}x{out_h}"
                    )
                if size[1] == target_h:
                    counts["height_ok"] += 1
                else:
                    problems.append(f"height {size[1]} != {target_h}: {rel}")
                if size[0] == out_w:
                    counts["width_ok"] += 1
                else:
                    problems.append(
                        f"width {size[0]} != round-half-up {out_w}: {rel}"
                    )
                # exact integer form of |out_w/target_h - src_w/src_h| <= 1/target_h
                if abs(size[0] * src_h - src_w * target_h) <= src_h:
                    counts["aspect_ok"] += 1
                else:
                    problems.append(
                        f"aspect ratio drift > 1/{target_h}: {rel} "
                        f"({src_w}x{src_h} -> {size[0]}x{size[1]})"
                    )
                if im.mode != "RGBA":
                    problems.append(f"mode {im.mode!r} != 'RGBA': {rel}")
                else:
                    counts["rgba"] += 1
                extrema = im.getchannel("A").getextrema()
                if extrema[0] == extrema[1]:
                    counts["alpha_constant"].append(rel)
                elif not rel.startswith("_backgrounds/"):
                    counts["alpha_nonconstant_character"] += 1
        except Exception as exc:  # noqa: BLE001 - report, never abort the check
            problems.append(f"cannot decode {rel}: {exc}")

    character_rels = [
        rel for rel, _, _ in pairs if not rel.startswith("_backgrounds/")
    ]
    counts["character_images"] = len(character_rels)
    constant_chars = sorted(set(counts["alpha_constant"]) & set(character_rels))
    if constant_chars:
        problems.append(
            "character image(s) with constant alpha: " + ", ".join(constant_chars)
        )
    if skipped_rels:
        counts["skipped_source_files"] = sorted(skipped_rels)
    return {"ok": not problems, "problems": problems, "counts": counts}


# ---------------------------------------------------------------------------
# Parallelism / memory
# ---------------------------------------------------------------------------


def available_ram_bytes() -> int | None:
    """Available physical RAM, via psutil, GlobalMemoryStatusEx or sysconf."""
    try:
        import psutil  # type: ignore

        return int(psutil.virtual_memory().available)
    except Exception:
        pass

    if os.name == "nt":
        class _MemoryStatusEx(ctypes.Structure):
            _fields_ = [
                ("dwLength", ctypes.c_ulong),
                ("dwMemoryLoad", ctypes.c_ulong),
                ("ullTotalPhys", ctypes.c_ulonglong),
                ("ullAvailPhys", ctypes.c_ulonglong),
                ("ullTotalPageFile", ctypes.c_ulonglong),
                ("ullAvailPageFile", ctypes.c_ulonglong),
                ("ullTotalVirtual", ctypes.c_ulonglong),
                ("ullAvailVirtual", ctypes.c_ulonglong),
                ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
            ]

        status = _MemoryStatusEx()
        status.dwLength = ctypes.sizeof(status)
        try:
            if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
                return int(status.ullAvailPhys)
        except (AttributeError, OSError):
            pass
    else:
        try:
            pages = os.sysconf("SC_AVPHYS_PAGES")
            page_size = os.sysconf("SC_PAGE_SIZE")
            return int(pages) * int(page_size)
        except (AttributeError, ValueError, OSError):
            pass
    return None


def choose_jobs(requested: int | None) -> tuple[int, dict[str, Any]]:
    """Default min(cpu, 8), capped so jobs * 1.2 GiB <= 70% available RAM."""
    cpu = os.cpu_count() or 1
    wanted = min(cpu, 8) if requested is None else max(1, int(requested))
    wanted = min(wanted, cpu)
    ram = available_ram_bytes()
    ram_cap = wanted
    budget_gib = 0.0
    if ram:
        budget_gib = 0.70 * ram / GiB
        ram_cap = max(1, int(budget_gib // 1.2))
    jobs = max(1, min(wanted, ram_cap))
    return jobs, {
        "cpu_count": cpu,
        "requested": wanted,
        "ram_available_bytes": ram,
        "ram_budget_gib": round(budget_gib, 2),
        "ram_cap_jobs": ram_cap,
        "jobs": jobs,
        "per_worker_gib": 1.2,
    }


def _worker(job: dict[str, Any]) -> dict[str, Any]:
    """Process one whole image in a worker process (no shared state)."""
    src_path = Path(job["src_path"])
    dst_path = Path(job["dst_path"])
    existing = existing_entry(src_path, dst_path, job["rel_path"], job["target_h"])
    if existing is not None:
        existing["_resumed"] = True
        return existing
    entry = downscale_one(
        src_path=src_path,
        dst_path=dst_path,
        src_rel=job["rel_path"],
        target_h=job["target_h"],
        dither=job["dither"],
        seed=job["seed"],
        compress_level=job["compress_level"],
        resampler=job["resampler"],
    )
    entry["_resumed"] = False
    return entry


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Downscale rendered assets to an exact target height with "
        "the pipeline's exact-area resampler.",
    )
    parser.add_argument("--source-root", default="upscaled-trimmed-asset")
    parser.add_argument("--output-root", default="upscaled-trimmed-asset-2280")
    parser.add_argument("--target-height", type=int, default=2280)
    parser.add_argument(
        "--dither",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="triangular +/-1 LSB RGB dither before quantisation (default: on)",
    )
    parser.add_argument("--seed", type=int, default=0)
    parser.add_argument(
        "--jobs",
        type=int,
        default=None,
        help="worker processes (default min(cpu_count, 8), RAM-capped)",
    )
    parser.add_argument(
        "--resampler",
        choices=("area", "matmul"),
        default="area",
        help="area-filter evaluation (default: area; matmul is the proof path)",
    )
    parser.add_argument(
        "--compress-level", type=int, default=1, help="PNG zlib level (default 1)"
    )
    parser.add_argument(
        "--sample",
        type=int,
        default=None,
        help="benchmark aid: evenly spaced subset of N source files",
    )
    parser.add_argument(
        "--verify-only",
        action="store_true",
        help="re-check existing outputs without resampling anything",
    )
    parser.add_argument(
        "--skip-integrity",
        action="store_true",
        help="benchmark aid: skip the source before/after hash proof",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    source_root = Path(args.source_root).resolve()
    output_root = Path(args.output_root).resolve()
    target_h = int(args.target_height)

    if target_h <= 0:
        print("error: --target-height must be positive", file=sys.stderr)
        return 1
    if not source_root.is_dir():
        print(f"error: source root is not a directory: {source_root}", file=sys.stderr)
        return 1

    # HARD GUARD: the source tree is READ-ONLY.  Noise/skip if the output would
    # be the source, inside it, or a parent of it.  Only Image.open/header
    # reads and SHA-256 hashing ever touch --source-root.
    if source_output_conflict(source_root, output_root):
        print(
            "error: refusing to run: output root would touch the read-only source "
            f"tree\n  source: {source_root}\n  output: {output_root}\n"
            "  output must be a sibling/separate directory (not equal, inside, "
            "or a parent of the source).",
            file=sys.stderr,
        )
        return 2

    sources = find_pngs(source_root)
    if not sources:
        print(f"error: no PNG files under {source_root}", file=sys.stderr)
        return 1
    if args.sample is not None:
        count = max(1, min(int(args.sample), len(sources)))
        if count < len(sources):
            indices = [
                round(i * (len(sources) - 1) / (count - 1)) if count > 1 else 0
                for i in range(count)
            ]
            sources = sorted({sources[int(i)] for i in indices})

    pairs: list[tuple[str, tuple[int, int], tuple[int, int]]] = []
    skipped: list[dict[str, Any]] = []
    for src_path in sources:
        rel = src_path.relative_to(source_root).as_posix()
        try:
            in_w, in_h = read_png_size(src_path)
        except Exception as exc:  # noqa: BLE001
            skipped.append(
                {
                    "source": _posix(src_path),
                    "rel_path": rel,
                    "reason": f"cannot read PNG header: {exc}",
                }
            )
            print(f"skip {rel}: cannot read PNG header: {exc}", file=sys.stderr)
            continue
        if in_h <= target_h:
            skipped.append(
                {
                    "source": _posix(src_path),
                    "rel_path": rel,
                    "src_size": [in_w, in_h],
                    "reason": f"downscale-only guard: height {in_h} <= {target_h}",
                }
            )
            print(
                f"skip {rel}: downscale-only guard ({in_w}x{in_h} <= height {target_h})",
                file=sys.stderr,
            )
            continue
        out_w, out_h = target_size(in_w, in_h, target_h)
        pairs.append((rel, (in_w, in_h), (out_w, out_h)))

    pairs.sort(key=lambda item: item[0])
    skipped_rels = {item["rel_path"] for item in skipped}

    if args.verify_only:
        result = verify_outputs(output_root, target_h, pairs, skipped_rels)
        counts = result["counts"]
        print("verify-only")
        print(f"  expected       : {counts['expected']}")
        print(f"  found          : {counts['found']}")
        print(f"  decoded        : {counts['decoded']}")
        print(f"  height == {target_h}  : {counts['height_ok']}")
        print(f"  width formula  : {counts['width_ok']}")
        print(f"  aspect ok      : {counts['aspect_ok']}")
        print(f"  RGBA           : {counts['rgba']}")
        print(
            "  char alpha     : "
            f"{counts['alpha_nonconstant_character']}/{counts['character_images']} "
            "non-constant"
        )
        if result["problems"]:
            print("  problems:")
            for problem in result["problems"]:
                print(f"    {problem}")
            return 1
        print("  verification: ok")
        return 0

    jobs, job_info = choose_jobs(args.jobs)
    print(
        f"cpu_count={job_info['cpu_count']} requested={job_info['requested']} "
        f"ram_cap={job_info['ram_cap_jobs']} chosen_jobs={jobs} "
        f"(available RAM {job_info['ram_available_bytes'] / GiB:.1f} GiB, "
        f"budget {job_info['ram_budget_gib']:.1f} GiB, "
        f"1.2 GiB/worker cap)"
    )
    if args.jobs is not None and jobs != job_info["requested"]:
        print(
            f"note: --jobs requested {job_info['requested']}, using {jobs} "
            f"(RAM cap {job_info['ram_cap_jobs']}, cpu {job_info['cpu_count']})",
            file=sys.stderr,
        )

    # Give each process a fair share of the BLAS threads when matmul is used;
    # with 8 processes on 32 cores that is 4 threads per worker.
    blas_threads = max(1, (os.cpu_count() or 1) // jobs)
    for var in (
        "OMP_NUM_THREADS",
        "OPENBLAS_NUM_THREADS",
        "MKL_NUM_THREADS",
        "NUMEXPR_NUM_THREADS",
    ):
        os.environ[var] = str(blas_threads)

    total_started = time.perf_counter()
    before_tree: dict[str, Any] | None = None
    if not args.skip_integrity:
        print("hashing source tree before downscale ...", flush=True)
        before_tree = hash_tree(source_root)
        output_root.mkdir(parents=True, exist_ok=True)
        write_manifest_atomic(output_root / "_source_hashes_before.json", before_tree)
        print(
            f"  {before_tree['file_count']} files "
            f"({before_tree['png_count']} PNGs), "
            f"{before_tree['total_bytes'] / GiB:.2f} GiB, "
            f"{before_tree['seconds']:.1f}s",
            flush=True,
        )

    entries: list[dict[str, Any]] = []
    failed: list[dict[str, Any]] = []
    written = 0
    resumed = 0
    total_bytes = 0
    processing_started = time.perf_counter()

    print(
        f"downscaling {len(pairs)} PNGs from {source_root} to {output_root} "
        f"(height {target_h}, dither={bool(args.dither)}, "
        f"resampler={args.resampler}, jobs={jobs})",
        flush=True,
    )
    jobs_payload = [
        {
            "src_path": str(source_root / rel),
            "dst_path": str(output_root / rel),
            "rel_path": rel,
            "target_h": target_h,
            "dither": bool(args.dither),
            "seed": int(args.seed),
            "compress_level": int(args.compress_level),
            "resampler": str(args.resampler),
        }
        for rel, _, _ in pairs
    ]
    with ProcessPoolExecutor(max_workers=jobs) as pool:
        futures = [pool.submit(_worker, job) for job in jobs_payload]
        for (rel, _, dst_size), future in zip(pairs, futures):
            try:
                entry = future.result()
            except Exception as exc:  # noqa: BLE001 - keep going, report at end
                failed.append(
                    {"rel_path": rel, "error": f"{type(exc).__name__}: {exc}"}
                )
                print(f"FAIL {rel}: {type(exc).__name__}: {exc}", file=sys.stderr)
                continue
            was_resumed = bool(entry.pop("_resumed", False))
            entries.append(entry)
            dst_path = output_root / rel
            total_bytes += dst_path.stat().st_size
            if was_resumed:
                resumed += 1
                print(f"{rel} -> {dst_size[0]}x{dst_size[1]} (exists)")
            else:
                written += 1
                print(f"{rel} -> {dst_size[0]}x{dst_size[1]}")

    entries.sort(key=lambda item: item["rel_path"])
    verification = verify_outputs(output_root, target_h, pairs, skipped_rels)
    verification["counts"]["written"] = written
    verification["counts"]["resumed"] = resumed
    verification["counts"]["failed"] = len(failed)
    processing_seconds = time.perf_counter() - processing_started

    after_tree: dict[str, Any] | None = None
    source_integrity: dict[str, Any] | None = None
    if not args.skip_integrity and before_tree is not None:
        print("hashing source tree after downscale ...", flush=True)
        after_tree = hash_tree(source_root)
        write_manifest_atomic(output_root / "_source_hashes_after.json", after_tree)
        source_integrity = compare_source_trees(before_tree, after_tree)
        print(
            f"  source identical: {source_integrity['identical']} "
            f"({source_integrity['files_compared']} files, "
            f"{source_integrity['after_total_bytes']} bytes)",
            flush=True,
        )
        if not source_integrity["identical"]:
            for mismatch in source_integrity["mismatches"]:
                print(f"  source mismatch: {mismatch}", file=sys.stderr)

    wall_seconds = time.perf_counter() - total_started
    manifest: dict[str, Any] = {
        "method": METHOD,
        "target_height": target_h,
        "dither": bool(args.dither),
        "dither_seed": int(args.seed),
        "resampler": str(args.resampler),
        "jobs": jobs,
        "cpu_count": job_info["cpu_count"],
        "ram_cap_jobs": job_info["ram_cap_jobs"],
        "ram_available_bytes": job_info["ram_available_bytes"],
        "source_root": _posix(source_root),
        "output_root": _posix(output_root),
        "generated_at": _utc_now(),
        "wall_seconds": round(wall_seconds, 3),
        "processing_seconds": round(processing_seconds, 3),
        "total_bytes": int(total_bytes),
        "files": entries,
        "skipped": skipped,
        "failed": failed,
        "source_integrity": source_integrity,
        "verification": verification,
    }
    write_manifest_atomic(output_root / "manifest.json", manifest)

    print()
    print("summary")
    print(f"  written         : {written}")
    print(f"  resumed         : {resumed}")
    print(f"  skipped/guarded : {len(skipped)}")
    print(f"  failed          : {len(failed)}")
    print(f"  outputs         : {written + resumed}")
    print(f"  processing      : {processing_seconds:.2f}s")
    print(f"  wall (incl.hash): {wall_seconds:.2f}s")
    if written + resumed:
        print(f"  per image       : {processing_seconds / (written + resumed):.2f}s")
    print(f"  total bytes     : {total_bytes} ({total_bytes / GiB:.2f} GiB)")
    if verification["ok"]:
        print("verification: ok")
    else:
        print("verification: FAILED")
        for problem in verification["problems"]:
            print(f"  problem: {problem}")
    if source_integrity is not None:
        print(
            f"source integrity: {'identical' if source_integrity['identical'] else 'CHANGED'}"
        )
    if failed:
        for item in failed:
            print(f"  failed: {item['rel_path']}: {item['error']}")
        return 1
    if not verification["ok"]:
        return 1
    if source_integrity is not None and not source_integrity["identical"]:
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
