"""Backend discovery, construction and environment diagnostics."""

from __future__ import annotations

import importlib.util
import logging
import os
import shutil
import sys
from pathlib import Path

import numpy as np

from .config import MODEL_WEIGHTS, NCNN_RELEASE_ASSET, BackendUnavailable
from .upscalers import FakeUpscaler, NativeUpscaler, NcnnUpscaler, auto_tile

logger = logging.getLogger("upscale_wallpapers")


def weights_path(args):
    """Absolute path of the weights file for the selected model."""
    return Path(args.weights_dir).expanduser() / MODEL_WEIGHTS[args.model]

def missing_native_packages():
    """Names of the native-backend packages that cannot be found (no imports)."""
    missing = []
    for name in ("torch", "realesrgan", "basicsr"):
        try:
            if importlib.util.find_spec(name) is None:
                missing.append(name)
        except Exception:
            missing.append(name)
    return missing


def native_help(args):
    """Human-readable explanation of what the native backend is missing."""
    missing = missing_native_packages()
    weights = weights_path(args)
    lines = ["native (CUDA) backend:"]
    if missing:
        lines += [
            "  missing Python package(s): " + ", ".join(missing),
            "    python -m pip install torch torchvision "
            "--index-url https://download.pytorch.org/whl/cu121",
            "    python -m pip install realesrgan basicsr",
        ]
    if not weights.is_file():
        lines += [
            f"  missing weights file: {weights}",
            "    download the Real-ESRGAN weights manually from "
            "https://github.com/xinntao/Real-ESRGAN/releases",
            f"    and place {weights.name} at: {weights}",
        ]
    if not missing and weights.is_file():
        lines.append("  packages and weights are present but initialization failed")
    return "\n".join(lines)


def ncnn_help(args):
    """Human-readable explanation of how to get the ncnn backend."""
    return (
        "ncnn-vulkan backend:\n"
        f"  executable not found: {args.realesrgan_exe} "
        "(looked on PATH unless an explicit path was given)\n"
        f"  install: download the release asset '{NCNN_RELEASE_ASSET}' from\n"
        "  https://github.com/xinntao/Real-ESRGAN/releases, unzip it, then either\n"
        "  put realesrgan-ncnn-vulkan.exe on PATH or pass\n"
        "  --realesrgan-exe C:\\path\\to\\realesrgan-ncnn-vulkan.exe\n"
        "  (that release bundles the models the executable needs)."
    )


def resolve_ncnn_exe(args):
    """Return the executable path, or None if it cannot be found."""
    raw = (args.realesrgan_exe or "").strip()
    if not raw:
        return None
    candidate = Path(raw).expanduser()
    looks_like_name = (
        candidate.parent == Path(".")
        and not candidate.is_absolute()
        and os.sep not in raw
        and "/" not in raw
        and "\\" not in raw
    )
    if looks_like_name:
        return shutil.which(raw) or None
    return str(candidate.resolve()) if candidate.is_file() else None


def create_native(args):
    """Build a NativeUpscaler.  ML imports live only here, never at module load."""
    weights = weights_path(args)
    if not weights.is_file():
        raise BackendUnavailable(f"native Real-ESRGAN weights not found: {weights}")
    missing = missing_native_packages()
    if missing:
        raise BackendUnavailable(
            "missing Python package(s) for the native backend: " + ", ".join(missing)
        )
    try:
        import torch
        from basicsr.archs.rrdbnet_arch import RRDBNet
        from realesrgan import RealESRGANer
    except Exception as exc:  # pragma: no cover - depends on user's environment
        raise BackendUnavailable(
            f"could not import the native Real-ESRGAN dependencies: {exc}"
        ) from exc

    # RRDBNet with 23 blocks matches RealESRGAN_x4plus.pth.  The anime weights
    # are the 6-block ("6B") variant, so the architecture must match the file.
    num_block = 6 if args.model == "realesrgan-x4plus-anime" else 23
    model = RRDBNet(
        num_in_ch=3, num_out_ch=3, num_feat=64,
        num_block=num_block, num_grow_ch=32, scale=4,
    )
    tile = int(args.tile) if int(args.tile or 0) > 0 else auto_tile(args.gpu_id)
    init_kwargs = {
        "scale": 4, "model_path": str(weights), "model": model, "tile": tile,
        "tile_pad": 10, "pre_pad": 0, "half": torch.cuda.is_available(),
        "gpu_id": args.gpu_id,
    }
    enhancer = RealESRGANer(**init_kwargs)
    logger.info(
        "Using native Real-ESRGAN backend (%s), weights=%s, tile=%d",
        args.model, weights, tile,
    )
    return NativeUpscaler(enhancer, args.model, tile=tile, init_kwargs=init_kwargs)


def resolve_backend(args):
    """Create the requested backend, or fail with actionable instructions.

    ``--fake-upscaler`` wins over everything.  ``auto`` tries native first
    (packages + weights), then ncnn.  If neither is usable it raises
    ``SystemExit`` with the exact missing pieces and commands.
    """
    if getattr(args, "fake_upscaler", False):
        return FakeUpscaler(args.model, args.tile)
    backend = args.backend
    native_error = None

    if backend in ("auto", "native"):
        missing = missing_native_packages()
        has_weights = weights_path(args).is_file()
        if not missing and has_weights:
            try:
                return create_native(args)
            except BackendUnavailable as exc:
                if backend == "native":
                    raise
                native_error = exc
                logger.warning(
                    "Native backend unavailable (%s); falling back to ncnn.", exc
                )
            except Exception as exc:
                if backend == "native":
                    raise BackendUnavailable(
                        f"native backend failed to initialize: {exc}"
                    ) from exc
                native_error = exc
                logger.warning(
                    "Native backend failed to initialize (%s); falling back to ncnn.",
                    exc,
                )
        elif backend == "native":
            raise BackendUnavailable(
                "native Real-ESRGAN backend is not available.\n" + native_help(args)
            )

    exe = resolve_ncnn_exe(args)
    if exe:
        return NcnnUpscaler(exe, args.model, args.tile, args.gpu_id)
    if backend == "ncnn":
        raise BackendUnavailable(
            "ncnn-vulkan backend is not available.\n" + ncnn_help(args)
        )
    message = "No usable Real-ESRGAN backend was found.\n\n" + native_help(args)
    if native_error is not None:
        message += f"\n  last native error: {native_error}"
    message += "\n\n" + ncnn_help(args)
    message += (
        "\n\nThis script does not download models, Python packages, or binaries; "
        "install one of the backends above."
    )
    raise SystemExit(message)


def check_env():
    """Print the torch/CUDA environment.  Returns 0 on success, 2 otherwise."""
    import platform, PIL

    print(f"Python      : {sys.version.split()[0]} ({platform.platform()})")
    print(f"numpy       : {np.__version__}\n"
          f"Pillow      : {getattr(PIL, '__version__', 'unknown')}")
    try:
        import torch
    except Exception as exc:
        print(f"torch       : MISSING ({exc})")
        print(
            "Install a CUDA build of PyTorch, for example:\n"
            "  pip install --upgrade torch torchvision "
            "--index-url https://download.pytorch.org/whl/cu128"
        )
        return 2
    print(f"torch       : {torch.__version__}\nCUDA build  : {torch.version.cuda}")
    available = bool(torch.cuda.is_available())
    print(f"CUDA avail  : {available}")
    if not available:
        print("No CUDA device is available; the native backend cannot run.")
        return 2
    device_count = int(torch.cuda.device_count())
    print(f"Devices     : {device_count}")
    try:
        arch_list = list(torch.cuda.get_arch_list())
    except Exception:
        arch_list = []
    print("Arch list   : " + (", ".join(arch_list) if arch_list else "unknown"))
    blackwell_warning = False
    for index in range(device_count):
        try:
            props = torch.cuda.get_device_properties(index)
            name = props.name
            total_gib = props.total_memory / (1024 ** 3)
            major, minor = torch.cuda.get_device_capability(index)
        except Exception as exc:
            print(f"GPU {index}      : unavailable ({exc})")
            continue
        sm_name = f"sm_{major}{minor}"
        covered = sm_name in arch_list
        print(
            f"GPU {index}      : {name}\n"
            f"  VRAM              : {total_gib:.1f} GiB\n"
            f"  compute capability: {major}.{minor} ({sm_name})\n"
            f"  arch in torch     : {'yes' if covered else 'NO'}"
        )
        if (major, minor) >= (12, 0) and not covered:
            blackwell_warning = True
    if blackwell_warning:
        print(
            "\nWARNING: this looks like a Blackwell GPU, but the installed torch "
            "build has no matching sm_120 kernels.\n"
            "  Install the cu128 wheel:\n"
            "    pip install --upgrade torch --index-url "
            "https://download.pytorch.org/whl/cu128\n"
            "  If sm_120 is still missing afterwards, try the cu129/cu130 "
            "wheels as a follow-up."
        )
    return 0
