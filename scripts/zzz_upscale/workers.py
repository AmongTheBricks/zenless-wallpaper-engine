"""Spawn-safe worker pool and the serial fallback."""

from __future__ import annotations

import logging
import os
import sys
import time
import traceback
from pathlib import Path

from .backends import resolve_backend
from .config import Settings, build_cfg, format_gpu_label as _format_gpu_label, namespace_from_cfg, parse_gpus, resolve_gpus
from .pipeline import process_image
from .reporting import ProgressReporter, print_summary
from .upscalers import _torch_empty_cache

__all__ = ["parse_gpus", "resolve_gpus", "build_cfg", "worker_main", "run_pool", "run_serial"]

logger = logging.getLogger("upscale_wallpapers")


def worker_main(worker_index, physical_gpu, task_q, result_q, stop_event, cfg):
    """Spawn-safe worker entry point.  The CUDA environment is pinned first."""
    os.environ["CUDA_VISIBLE_DEVICES"] = str(physical_gpu)
    os.environ.setdefault("CUDA_DEVICE_ORDER", "PCI_BUS_ID")
    os.environ.setdefault("PYTORCH_CUDA_ALLOC_CONF", "expandable_segments:True")

    # Workers never write to stdout/stderr: the parent owns all output.
    logging.disable(logging.CRITICAL)

    args = namespace_from_cfg(cfg)
    args.gpu_id = 0
    settings = Settings.from_args(args)
    try:
        upscaler = resolve_backend(args)
    except BaseException:  # SystemExit included: report, never sys.exit()
        try:
            result_q.put(("__fatal__", traceback.format_exc()))
        except Exception:
            pass
        return

    root = Path(settings.root)
    while True:
        if stop_event.is_set():
            break
        task = task_q.get()
        if task is None:
            break

        rel = str(task)
        started = time.monotonic()
        try:
            result = process_image(root / rel, upscaler, settings)
            status = result.status
            moved = result.moved
            warnings_list = result.warnings
            alt_written = result.alt_written
            error_text = None
        except BaseException as exc:  # noqa: BLE001 - never kill the pool
            status, moved, warnings_list, alt_written = "failed", False, [], False
            error_text = traceback.format_exc(limit=6)
            if not error_text.strip():
                error_text = f"{type(exc).__name__}: {exc}"
        seconds = time.monotonic() - started
        try:
            result_q.put((rel, status, bool(moved), float(seconds), list(warnings_list), error_text, bool(alt_written), worker_index))
        except Exception:
            pass
        _torch_empty_cache()


def run_pool(files, cfg, gpus, workers):
    """Run the batch in a spawn-based worker pool.  Returns an exit code."""
    import multiprocessing
    import queue as queue_module

    root = Path(cfg["root"])
    rels = [p.relative_to(root).as_posix() for p in sorted(
        files,
        key=lambda p: (-p.stat().st_size, p.relative_to(root).as_posix().casefold()),
    )]
    total = len(rels)
    compare_dir = cfg.get("compare_dir")
    assignments = [gpus[index % len(gpus)] for index in range(workers)]
    labels = {
        index: f"{_format_gpu_label([physical])}#{index}"
        for index, physical in enumerate(assignments)
    }
    for index, physical in enumerate(assignments):
        logger.info("worker %d -> physical GPU %d (%s)", index, physical, labels[index])
    duplicated = sorted({gpu for gpu in assignments if assignments.count(gpu) > 1})
    if duplicated:
        logger.warning(
            "more than one worker maps to GPU(s) %s; watch VRAM (the OOM "
            "fallback halves the tile).",
            ", ".join(str(gpu) for gpu in duplicated),
        )
    ctx = multiprocessing.get_context("spawn")
    # Unbounded on purpose: a bounded queue could deadlock if one worker dies
    # while the others are blocked on put().
    task_q, result_q, stop_event = ctx.Queue(), ctx.Queue(), ctx.Event()

    procs = []
    for index in range(workers):
        proc = ctx.Process(
            target=worker_main,
            args=(index, gpus[index % len(gpus)], task_q, result_q, stop_event, cfg),
            name=f"upscale-worker-{index}",
        )
        proc.daemon = False
        proc.start()
        procs.append(proc)

    for rel in rels:
        task_q.put(rel)
    for _proc in procs:
        task_q.put(None)

    counts = {"processed": 0, "skipped": 0, "failed": 0}
    state = {"completed": 0, "moved": 0, "alternates": 0, "fatal": 0}
    fatal_names = set()
    started = time.monotonic()
    reporter = ProgressReporter(total, _format_gpu_label(gpus))

    def handle(item):
        if not item:
            return
        if len(item) == 2 and item[0] == "__fatal__":
            state["fatal"] += 1
            print(f"[worker fatal]\n{item[1]}", file=sys.stderr)
            return
        rel, status, moved_now, _seconds, file_warnings, error_text, alt, index = item
        state["completed"] += 1
        counts[status] = counts.get(status, 0) + 1
        state["moved"] += bool(moved_now)
        state["alternates"] += bool(alt)
        for warning in file_warnings or []:
            print(f"  warning {rel}: {warning}")
        if error_text:
            print(f"  FAILED {rel}: {error_text}", file=sys.stderr)
        reporter.record(rel, labels.get(index))

    def note_dead():
        for proc in procs:
            if proc.is_alive() or proc.name in fatal_names:
                continue
            fatal_names.add(proc.name)
            if proc.exitcode not in (0, None):
                state["fatal"] += 1
                print(
                    f"[worker fatal] {proc.name} exited with code {proc.exitcode}",
                    file=sys.stderr,
                )

    def drain():
        while True:
            try:
                item = result_q.get_nowait()
            except queue_module.Empty:
                return
            handle(item)

    try:
        while state["completed"] < total:
            try:
                item = result_q.get(timeout=1.0)
            except queue_module.Empty:
                item = None
            if item is not None:
                handle(item)
                continue
            note_dead()
            if not any(proc.is_alive() for proc in procs):
                drain()
                break
    except KeyboardInterrupt:
        stop_event.set()
        for proc in procs:
            proc.join(60)
        for proc in procs:
            if proc.is_alive():
                proc.terminate()
        for proc in procs:
            proc.join(timeout=5)
        drain()
        print(
            f"Interrupted: completed={state['completed']}/{total} "
            f"remaining={max(0, total - state['completed'])}"
        )
        return 130

    for proc in procs:
        proc.join(timeout=60)
    for proc in procs:
        if proc.is_alive():
            proc.terminate()
            proc.join(timeout=5)
    note_dead()

    remaining = max(0, total - state["completed"])
    if remaining:
        counts["failed"] += remaining
        print(
            f"WARNING: {remaining} file(s) were not processed because the "
            "worker(s) exited early.",
            file=sys.stderr,
        )
    print_summary(counts, state["moved"], state["alternates"], time.monotonic() - started, compare_dir)
    if state["fatal"] >= workers and state["completed"] == 0:
        return 2
    return 1 if counts["failed"] else 0


def run_serial(files, upscaler, settings: Settings, verbose=False):
    """Original serial loop, used by --single-process, one GPU, or fake."""
    processed = skipped = failed = moved = alternates = 0
    started = time.monotonic()
    for index, path in enumerate(files, start=1):
        rel = path.relative_to(settings.root).as_posix()
        logger.debug("[%d/%d] %s", index, len(files), rel)
        try:
            result = process_image(path, upscaler, settings)
        except Exception as exc:
            failed += 1
            logger.error("FAILED %s: %s", rel, exc, exc_info=verbose)
            _torch_empty_cache()
            continue

        for warning in result.warnings:
            logger.warning("%s: %s", rel, warning)
        if result.alt_written:
            alternates += 1
        if result.status == "skipped":
            skipped += 1
        elif result.status == "failed":
            failed += 1
        else:
            processed += 1
            if result.moved:
                moved += 1
        # Drop the result so the previous image is released before the next.
        del result

    counts = {"processed": processed, "skipped": skipped, "failed": failed}
    print_summary(
        counts, moved, alternates, time.monotonic() - started, settings.compare_dir
    )
    return 1 if failed else 0
