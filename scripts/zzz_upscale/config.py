"""Configuration, defaults and small value objects for the upscale package.

Everything is derived from this file's location so the package works no matter
which directory it is launched from.
"""

from __future__ import annotations

import importlib.util
import sys
from dataclasses import dataclass, field
from pathlib import Path

# ``zzz_upscale/config.py`` -> ``scripts/zzz_upscale`` -> ``scripts`` -> repo.
PACKAGE_DIR = Path(__file__).resolve().parent
SCRIPT_DIR = PACKAGE_DIR.parent
REPO_ROOT = PACKAGE_DIR.parents[1]

DEFAULT_ROOT = REPO_ROOT / "ZZZ Mindscape Cinema Wallpapers"
DEFAULT_ORIGINALS_ROOT = REPO_ROOT / "originalArt"
DEFAULT_WEIGHTS_DIR = SCRIPT_DIR / "models"
DEFAULT_NCNN_EXE = "realesrgan-ncnn-vulkan"

DEFAULT_TARGET_HEIGHT = 2160
DEFAULT_MODEL = "realesrgan-x4plus"
MAX_PASSES = 2  # hard cap on the number of chained x4 model passes
NCNN_RELEASE_ASSET = "realesrgan-ncnn-vulkan-20220424-windows.zip"

DEFAULT_BLUR_PROTECT = "off"
DEFAULT_ALPHA_UPSCALE = "smooth"
DEFAULT_HALO_PROTECT = "on"
DEFAULT_HALO_DITHER = "on"
DEFAULT_HALO_BLUR = 1.2
DEFAULT_BLUR_THRESHOLDS = (0.25, 0.60)
BLUR_EPS = 1e-3
BLUR_GATE = (0.25, 1.5)
FEATHER_DIVISOR = 200.0

MIN_TILE = 128
MAX_OOM_RETRIES = 2
# (max total VRAM in GiB, tile); the first matching row wins.
AUTO_TILE_BY_VRAM_GB = ((12.0, 512), (20.0, 640), (float("inf"), 768))

POOL_GRACE_SECONDS = 60

# CLI model key -> native PyTorch weights filename.  The same keys are accepted
# by realesrgan-ncnn-vulkan's ``-n`` option.
MODEL_WEIGHTS = {
    "realesrgan-x4plus": "RealESRGAN_x4plus.pth",
    "realesrgan-x4plus-anime": "RealESRGAN_x4plus_anime_6B.pth",
}


class BackendUnavailable(RuntimeError):
    """Raised when an explicitly requested (or auto-selected) backend cannot run."""


class TileOOM(RuntimeError):
    """Raised by a backend when CUDA runs out of memory for the current tile."""


def _as_path(value):
    if value is None or isinstance(value, Path):
        return value
    return Path(value)


@dataclass(frozen=True)
class Settings:
    """Immutable per-run settings shared by the CLI, pipeline and workers."""

    root: Path
    originals_root: Path
    target_height: int = DEFAULT_TARGET_HEIGHT
    force: bool = False
    no_move_originals: bool = False
    dry_run: bool = False
    blur_protect: str = DEFAULT_BLUR_PROTECT
    blur_thresholds: tuple[float, float] = DEFAULT_BLUR_THRESHOLDS
    blur_debug: Path | None = None
    compare_dir: Path | None = None
    crop_transparent: bool = False
    crop_alpha_threshold: int = 8
    alpha_upscale: str = DEFAULT_ALPHA_UPSCALE
    halo_protect: str = DEFAULT_HALO_PROTECT
    halo_dither: str = DEFAULT_HALO_DITHER
    halo_blur: float = DEFAULT_HALO_BLUR
    output_root: Path | None = None
    png_compress_level: int = 1
    workers_per_gpu: int = 1
    tile: int = 0
    gpu_id: int = 0
    model: str = DEFAULT_MODEL
    weights_dir: Path = DEFAULT_WEIGHTS_DIR
    realesrgan_exe: str = DEFAULT_NCNN_EXE

    @classmethod
    def from_args(cls, ns) -> "Settings":
        """Build settings from an argparse namespace (or a rehydrated dict)."""
        thresholds = getattr(ns, "blur_thresholds", DEFAULT_BLUR_THRESHOLDS)
        if not (isinstance(thresholds, (tuple, list)) and len(thresholds) == 2):
            thresholds = DEFAULT_BLUR_THRESHOLDS
        return cls(
            root=_as_path(getattr(ns, "root", None)),
            originals_root=_as_path(getattr(ns, "originals_root", None)),
            target_height=int(getattr(ns, "target_height", DEFAULT_TARGET_HEIGHT)),
            force=bool(getattr(ns, "force", False)),
            no_move_originals=bool(getattr(ns, "no_move_originals", False)),
            dry_run=bool(getattr(ns, "dry_run", False)),
            blur_protect=str(getattr(ns, "blur_protect", DEFAULT_BLUR_PROTECT)),
            blur_thresholds=(float(thresholds[0]), float(thresholds[1])),
            blur_debug=_as_path(getattr(ns, "blur_debug", None)),
            compare_dir=_as_path(getattr(ns, "compare_dir", None)),
            crop_transparent=bool(getattr(ns, "crop_transparent", False)),
            crop_alpha_threshold=int(getattr(ns, "crop_alpha_threshold", 8)),
            alpha_upscale=str(getattr(ns, "alpha_upscale", DEFAULT_ALPHA_UPSCALE)),
            halo_protect=str(getattr(ns, "halo_protect", DEFAULT_HALO_PROTECT)),
            halo_dither=str(getattr(ns, "halo_dither", DEFAULT_HALO_DITHER)),
            halo_blur=float(getattr(ns, "halo_blur", DEFAULT_HALO_BLUR)),
            output_root=_as_path(getattr(ns, "output_root", None)),
            png_compress_level=int(getattr(ns, "png_compress_level", 1)),
            workers_per_gpu=int(getattr(ns, "workers_per_gpu", 1)),
            tile=int(getattr(ns, "tile", 0) or 0),
            gpu_id=int(getattr(ns, "gpu_id", 0) or 0),
            model=str(getattr(ns, "model", DEFAULT_MODEL)),
            weights_dir=_as_path(getattr(ns, "weights_dir", DEFAULT_WEIGHTS_DIR)),
            realesrgan_exe=str(
                getattr(ns, "realesrgan_exe", DEFAULT_NCNN_EXE)
            ),
        )


@dataclass(frozen=True)
class UpscaleResult:
    """Outcome of one image, mirroring the worker result tuple."""

    status: str
    moved: bool
    warnings: list[str] = field(default_factory=list)
    alt_written: bool = False
    seconds: float = 0.0


def build_cfg(args):
    """Picklable, primitives-only copy of parsed arguments for spawn workers."""
    cfg = {}
    for key, value in vars(args).items():
        if isinstance(value, Path):
            cfg[key] = str(value)
        elif key == "blur_thresholds":
            cfg[key] = (float(value[0]), float(value[1]))
        elif key == "gpus":
            cfg[key] = [int(item) for item in value] if value is not None else None
        elif value is None or isinstance(value, (str, int, float, bool)):
            cfg[key] = value
        else:
            cfg[key] = str(value)
    return cfg


def namespace_from_cfg(cfg):
    """Rebuild an argparse namespace (with Path fields) from a worker cfg."""
    import argparse

    args = argparse.Namespace(**cfg)
    for name in (
        "root",
        "originals_root",
        "weights_dir",
        "compare_dir",
        "blur_debug",
        "output_root",
    ):
        value = getattr(args, name, None)
        setattr(args, name, Path(value) if value else None)
    thresholds = getattr(args, "blur_thresholds", DEFAULT_BLUR_THRESHOLDS)
    if isinstance(thresholds, (list, tuple)) and len(thresholds) == 2:
        args.blur_thresholds = (float(thresholds[0]), float(thresholds[1]))
    else:
        args.blur_thresholds = DEFAULT_BLUR_THRESHOLDS
    return args


def parse_gpus(text):
    """Parse ``auto`` or a comma-separated list of unique GPU indices."""
    if text is None:
        return None
    raw = str(text).strip()
    if not raw or raw.lower() == "auto":
        return None
    parsed = []
    for part in raw.replace(";", ",").split(","):
        part = part.strip()
        if not part:
            continue
        try:
            index = int(part)
        except ValueError as exc:
            raise ValueError(f"{part!r} is not an integer") from exc
        if index < 0:
            raise ValueError(f"GPU index must be >= 0: {index}")
        if index not in parsed:
            parsed.append(index)
    if not parsed:
        raise ValueError("no GPU indices were supplied")
    return parsed


def resolve_gpus(args, allow_torch=True):
    """Resolve ``--gpus`` to a concrete list of physical GPU indices."""
    explicit = parse_gpus(getattr(args, "gpus", "auto"))
    if explicit is not None:
        return explicit
    if getattr(args, "fake_upscaler", False):
        return [0]
    if getattr(args, "backend", "auto") == "ncnn":
        return [0]
    if not allow_torch:
        return [0]
    try:
        if importlib.util.find_spec("torch") is None:
            return [0]
    except Exception:
        return [0]
    try:
        import torch

        if torch.cuda.is_available():
            count = int(torch.cuda.device_count())
            if count > 0:
                return list(range(count))
    except Exception:
        pass
    return [0]


def format_gpu_label(gpus):
    """Human-readable GPU names, falling back to ``GPU<index>``."""
    names = []
    torch = sys.modules.get("torch")
    if torch is not None:
        try:
            for index in gpus:
                if index < torch.cuda.device_count():
                    names.append(str(torch.cuda.get_device_name(index)))
        except Exception:
            names = []
    if len(names) != len(gpus):
        names = [f"GPU{index}" for index in gpus]
    return ",".join(names)
