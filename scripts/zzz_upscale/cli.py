"""Command-line interface for the wallpaper upscaler."""

from __future__ import annotations

import argparse
import logging
from pathlib import Path

from .backends import BackendUnavailable, check_env, resolve_backend
from .config import (
    DEFAULT_BLUR_THRESHOLDS,
    DEFAULT_MODEL,
    DEFAULT_NCNN_EXE,
    DEFAULT_ORIGINALS_ROOT,
    DEFAULT_ROOT,
    DEFAULT_TARGET_HEIGHT,
    DEFAULT_WEIGHTS_DIR,
    MODEL_WEIGHTS,
    Settings,
    build_cfg,
)
from .paths import _is_within, find_pngs
from .reporting import run_dry_run
from .workers import resolve_gpus, run_pool, run_serial

logger = logging.getLogger("upscale_wallpapers")


def _parse_blur_thresholds(text):
    parts = [part.strip() for part in str(text).replace(";", ",").split(",")]
    if len(parts) != 2 or not parts[0] or not parts[1]:
        raise argparse.ArgumentTypeError(
            f"expected LO,HI (two comma-separated floats), got {text!r}"
        )
    try:
        lo, hi = float(parts[0]), float(parts[1])
    except ValueError as exc:
        raise argparse.ArgumentTypeError(
            f"expected LO,HI as floats, got {text!r}"
        ) from exc
    if not (0.0 < lo < hi):
        raise argparse.ArgumentTypeError(
            f"must satisfy 0 < LO < HI, got LO={lo}, HI={hi}"
        )
    return lo, hi


def build_arg_parser():
    parser = argparse.ArgumentParser(
        prog="upscale_wallpapers.py",
        description=(
            "Batch-upscale the Mindscape Cinema wallpaper PNGs with Real-ESRGAN x4 "
            "and Lanczos-resize them to an exact target height, preserving aspect "
            "ratio and alpha.  Originals are moved to a mirrored tree."
        ),
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog=(
            "examples:\n"
            "  python scripts/upscale_wallpapers.py --dry-run --limit 5\n"
            "  python scripts/upscale_wallpapers.py --only Phaethon --verbose\n"
            "  python scripts/upscale_wallpapers.py --backend ncnn "
            "--realesrgan-exe C:\\tools\\realesrgan-ncnn-vulkan.exe\n"
            "  python scripts/upscale_wallpapers.py --gpus auto --workers 2\n"
            "  python scripts/upscale_wallpapers.py --blur-protect on "
            "--compare-dir .ab\n"
            "\nThis script never downloads models, packages, or binaries.\n"
        ),
    )
    parser.add_argument("--root", default=str(DEFAULT_ROOT), help="library root to scan (default: <repo>/ZZZ Mindscape Cinema Wallpapers)")
    parser.add_argument("--originals-root", default=str(DEFAULT_ORIGINALS_ROOT), help="where originals are moved, mirroring the library layout (default: <repo>/originalArt)")
    parser.add_argument("--output-root", default=None, metavar="DIR", help="write upscaled PNGs below DIR (mirrors the library layout); originals are never moved when this differs from --root")
    parser.add_argument("--crop-transparent", action="store_true", help="crop fully transparent rows above/below the artwork before upscaling, so the art fills the target height")
    parser.add_argument("--crop-alpha-threshold", type=int, default=8, metavar="N", help="alpha values <= N count as transparent when cropping (default: 8)")
    parser.add_argument("--alpha-upscale", choices=("smooth", "model"), default="smooth", help="alpha upscaling strategy: smooth = Lanczos the source alpha directly (preserves soft halos/glows, default); model = legacy Real-ESRGAN alpha pass")
    parser.add_argument("--halo-protect", choices=("on", "off"), default="on", help="on = replace Real-ESRGAN RGB detail with Lanczos source RGB inside semi-transparent halos/glows (feathered at the opaque boundary, default); off = legacy model RGB everywhere")
    parser.add_argument("--halo-dither", choices=("on", "off"), default="on", help="add a deterministic ±1 LSB dither inside semi-transparent halos to break 8-bit gradient banding (default: on)")
    parser.add_argument("--halo-blur", type=float, default=1.2, metavar="SIGMA", help="Gaussian sigma (px) for a masked post-halo blur applied only inside the semi-transparent band; 0 disables (default: 1.2)")
    parser.add_argument("--png-compress-level", type=int, default=1, metavar="0-9", help="zlib compression level for written PNGs; 1 = fast (default: 1)")
    parser.add_argument("--workers-per-gpu", type=int, default=1, metavar="N", help="worker processes per selected GPU when --workers is 0 (default: 1)")
    parser.add_argument("--target-height", type=int, default=DEFAULT_TARGET_HEIGHT, help="exact output height in pixels (default: 2160)")
    parser.add_argument("--model", choices=sorted(MODEL_WEIGHTS), default=DEFAULT_MODEL, help="Real-ESRGAN model to use (default: realesrgan-x4plus)")
    parser.add_argument("--tile", type=int, default=0, help="tile size; 0 = auto per GPU (512/640/768 by VRAM for native; executable default for ncnn)")
    parser.add_argument("--gpu-id", type=int, default=0, help="GPU index for the serial/debug path (default: 0; ignored by workers)")
    parser.add_argument("--gpus", default="auto", metavar="auto|ID[,ID...]", help="physical GPU indices for the worker pool, or 'auto' (default: auto: all CUDA devices for native, [0] otherwise)")
    parser.add_argument("--workers", type=int, default=0, help="number of worker processes; 0 = one per selected GPU (minimum 1)")
    parser.add_argument("--single-process", action="store_true", help="force the original serial loop (debugging, no worker pool)")
    parser.add_argument("--fake-upscaler", action="store_true", help="use a deterministic bicubic x4 instead of a model (no torch; tests)")
    parser.add_argument("--blur-protect", choices=("off", "on"), default="off", help="off = let Real-ESRGAN decide (default); on = protect detected out-of-focus areas via a Lanczos-guided blend")
    parser.add_argument("--blur-thresholds", type=_parse_blur_thresholds, default=DEFAULT_BLUR_THRESHOLDS, metavar="LO,HI", help="fine/coarse blur-mask thresholds, 0 < LO < HI (default: 0.25,0.60)")
    parser.add_argument("--blur-debug", default=None, metavar="DIR", help="dump the computed blur mask as 8-bit PNGs below DIR")
    parser.add_argument("--compare-dir", default=None, metavar="DIR", help="A/B mode: mirror the alternate variant (the mode not written in place) below DIR")
    parser.add_argument("--check-env", action="store_true", help="print Python/torch/CUDA information and exit (no image work)")
    parser.add_argument("--backend", choices=("auto", "native", "ncnn"), default="auto", help="backend to use (default: auto: native if available, else ncnn)")
    parser.add_argument("--weights-dir", default=str(DEFAULT_WEIGHTS_DIR), help="directory containing RealESRGAN_x4plus.pth (default: <script dir>/models)")
    parser.add_argument("--realesrgan-exe", default=DEFAULT_NCNN_EXE, help="realesrgan-ncnn-vulkan executable name or path (default: realesrgan-ncnn-vulkan)")
    parser.add_argument("--dry-run", action="store_true", help="list the work that would be done; mutate nothing")
    parser.add_argument("--limit", type=int, default=None, help="process at most this many files after filtering")
    parser.add_argument("--only", default=None, metavar="SUBSTRING", help="only files whose library-relative path contains this substring (case-insensitive)")
    parser.add_argument("--force", action="store_true", help="process files that are already at or above the target height")
    parser.add_argument("--no-move-originals", action="store_true", help="keep the original files in place instead of moving them")
    parser.add_argument("--verbose", action="store_true", help="enable debug logging")
    return parser


def main(argv=None):
    parser = build_arg_parser()
    args = parser.parse_args(argv)
    logging.basicConfig(
        level=logging.DEBUG if args.verbose else logging.INFO,
        format="%(levelname)-7s %(message)s",
    )

    if args.target_height < 1:
        parser.error("--target-height must be >= 1")
    if args.tile < 0:
        parser.error("--tile must be >= 0 (0 = auto)")
    if args.limit is not None and args.limit < 0:
        parser.error("--limit must be >= 0")
    if args.workers < 0:
        parser.error("--workers must be >= 0 (0 = one per GPU)")
    if not 0 <= args.png_compress_level <= 9:
        parser.error("--png-compress-level must be between 0 and 9")
    if args.crop_alpha_threshold < 0:
        parser.error("--crop-alpha-threshold must be >= 0")
    if args.workers_per_gpu < 1:
        parser.error("--workers-per-gpu must be >= 1")
    if args.halo_blur < 0:
        parser.error("--halo-blur must be >= 0")

    # Environment diagnostics run before any scan, and need no library root.
    if args.check_env:
        return check_env()

    root = Path(args.root).expanduser().resolve()
    originals_root = Path(args.originals_root).expanduser().resolve()
    args.root = root
    args.originals_root = originals_root
    args.weights_dir = Path(args.weights_dir).expanduser().resolve()
    args.output_root = (
        Path(args.output_root).expanduser().resolve() if args.output_root else None
    )

    if not root.is_dir():
        logger.error("library root does not exist or is not a directory: %s", root)
        return 1

    if originals_root == root:
        logger.warning(
            "originals root is the library root itself; source PNGs are scanned "
            "in place and originals will not be excluded from the scan."
        )
    elif _is_within(originals_root, root):
        logger.warning(
            "originals root %s is inside the library root; it is excluded from "
            "the scan, so your layout preference is still honoured.",
            originals_root,
        )

    # A/B output directory: never inside the originals tree, never the library
    # root or one of its ancestors, and excluded from the scan when nested.
    compare_dir = None
    if args.compare_dir:
        compare_dir = Path(args.compare_dir).expanduser().resolve()
        if compare_dir == root or compare_dir == originals_root:
            logger.error("--compare-dir must differ from --root and --originals-root: %s", compare_dir)
            return 2
        if compare_dir != root and _is_within(root, compare_dir):
            logger.error("--compare-dir must not be an ancestor of --root: %s", compare_dir)
            return 2
        if _is_within(compare_dir, originals_root):
            logger.error("--compare-dir must not be inside or equal to --originals-root: %s", compare_dir)
            return 2
        if compare_dir.exists() and not compare_dir.is_dir():
            logger.error("--compare-dir exists and is not a directory: %s", compare_dir)
            return 2
        if _is_within(compare_dir, root):
            logger.warning(
                "compare dir %s is inside the library root; it is excluded from "
                "the scan.", compare_dir,
            )
    args.compare_dir = compare_dir
    args.blur_debug = (
        Path(args.blur_debug).expanduser().resolve() if args.blur_debug else None
    )
    settings = Settings.from_args(args)

    scan_exclude = None
    if compare_dir is not None and _is_within(compare_dir, root):
        scan_exclude = compare_dir
    files = find_pngs(root, originals_root, only=args.only, limit=args.limit, exclude=scan_exclude)
    logger.info("Found %d PNG file(s) to consider under %s", len(files), root)
    if not files:
        logger.warning("No PNG files matched; nothing to do.")
        return 0
    if args.dry_run:
        return run_dry_run(files, settings)

    try:
        gpus = resolve_gpus(args)
    except ValueError as exc:
        logger.error("invalid --gpus: %s", exc)
        return 2
    workers = args.workers if args.workers > 0 else len(gpus) * max(1, args.workers_per_gpu)
    args.gpus = gpus
    use_pool = (not args.single_process) and (workers > 1 or len(gpus) > 1)

    if use_pool:
        if args.fake_upscaler:
            print(
                f"Backend: fake (bicubic x4, no ML); {workers} worker(s) on "
                f"GPU(s) {', '.join(str(gpu) for gpu in gpus)}"
            )
        else:
            print(
                f"Backend: worker pool ({workers} worker(s)) on GPU(s) "
                f"{', '.join(str(gpu) for gpu in gpus)}"
            )
        return run_pool(files, build_cfg(args), gpus, workers)

    try:
        upscaler = resolve_backend(args)
    except BackendUnavailable as exc:
        logger.error("%s", exc)
        return 2
    except SystemExit as exc:
        if isinstance(exc.code, str):
            logger.error("%s", exc.code)
        return 2

    print(f"Backend: {upscaler.name}")
    return run_serial(files, upscaler, settings, verbose=args.verbose)
