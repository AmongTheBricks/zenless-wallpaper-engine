"""Environment probing.  Never raises; every import is guarded."""

from __future__ import annotations

import shutil
import sys
from dataclasses import dataclass, field
from pathlib import Path

from .errors import Sr6kEnvError


@dataclass(frozen=True)
class EnvReport:
    python: str = ""
    numpy: str | None = None
    torch: str | None = None
    torch_available: bool = False
    cuda: bool = False
    device: str | None = None
    gpu: str | None = None
    realesrgan: str | None = None
    basicsr: str | None = None
    realesrgan_available: bool = False
    ncnn_exe: str | None = None
    ncnn_available: bool = False
    models_dir: str = ""
    models: tuple[str, ...] = ()

    def summary_lines(self) -> list[str]:
        return [
            f"python            : {self.python}",
            f"numpy             : {self.numpy or 'MISSING'}",
            f"torch             : {self.torch or 'MISSING'}",
            f"torch available   : {self.torch_available}",
            f"cuda              : {self.cuda}",
            f"device            : {self.device or 'n/a'}",
            f"gpu               : {self.gpu or 'n/a'}",
            f"realesrgan        : {self.realesrgan or 'MISSING'}",
            f"basicsr           : {self.basicsr or 'MISSING'}",
            f"realesrgan usable : {self.realesrgan_available}",
            f"ncnn exe          : {self.ncnn_exe or 'not found'}",
            f"models dir        : {self.models_dir}",
            f"models discovered : {', '.join(self.models) if self.models else '(none)'}",
        ]


def _find_ncnn(explicit: str | None) -> str | None:
    if explicit:
        p = Path(explicit)
        if p.is_file():
            return str(p.resolve())
        return None
    found = shutil.which("realesrgan-ncnn-vulkan")
    if found:
        return found
    here = Path(__file__).resolve().parent
    candidates = [
        Path("realesrgan-ncnn-vulkan.exe"),
        Path("realesrgan-ncnn-vulkan"),
        here.parent / "realesrgan-ncnn-vulkan.exe",
        here.parent / "realesrgan-ncnn-vulkan" / "realesrgan-ncnn-vulkan.exe",
        Path("tools") / "realesrgan-ncnn-vulkan.exe",
    ]
    for candidate in candidates:
        if candidate.is_file():
            return str(candidate.resolve())
    return None


def probe(
    models_dir: str | None = None,
    ncnn_exe: str | None = None,
) -> EnvReport:
    """Collect environment facts.  Swallows *all* exceptions."""
    python = sys.version.split()[0] if sys.version else ""
    numpy_version = None
    torch_version = None
    cuda = False
    device = None
    gpu = None
    realesrgan_version = None
    basicsr_version = None
    realesrgan_available = False
    models: tuple[str, ...] = ()
    resolved_models_dir = Path(models_dir) if models_dir else (
        Path(__file__).resolve().parent.parent / "models"
    )

    try:
        import numpy as _np

        numpy_version = getattr(_np, "__version__", "?")
    except Exception:
        numpy_version = None

    try:
        import torch as _torch

        torch_version = getattr(_torch, "__version__", "?")
        cuda = bool(_torch.cuda.is_available())
        if cuda:
            try:
                gpu = str(_torch.cuda.get_device_name(0))
            except Exception:
                gpu = "unknown-cuda-device"
            device = f"cuda:0 ({gpu})"
        else:
            device = "cpu"
    except Exception:
        torch_version = None

    try:
        import realesrgan as _realesrgan

        realesrgan_version = getattr(_realesrgan, "__version__", "installed")
    except Exception:
        realesrgan_version = None

    try:
        import basicsr as _basicsr

        basicsr_version = getattr(_basicsr, "__version__", "installed")
    except Exception:
        basicsr_version = None

    realesrgan_available = bool(
        torch_version and realesrgan_version and basicsr_version
    )

    try:
        found_exe = _find_ncnn(ncnn_exe)
    except Exception:
        found_exe = None

    try:
        from .upscaler import discover_models

        models = tuple(m.name for m in discover_models(resolved_models_dir))
    except Exception:
        models = ()

    return EnvReport(
        python=python,
        numpy=numpy_version,
        torch=torch_version,
        torch_available=bool(torch_version),
        cuda=cuda,
        device=device,
        gpu=gpu,
        realesrgan=realesrgan_version,
        basicsr=basicsr_version,
        realesrgan_available=realesrgan_available,
        ncnn_exe=found_exe,
        ncnn_available=bool(found_exe),
        models_dir=str(resolved_models_dir),
        models=models,
    )


def require_backend(report: EnvReport, want: str = "auto") -> str:
    """Return ``"torch"`` or ``"ncnn"`` or raise with BOTH remediation paths."""
    want = str(want or "auto").lower()
    if want in ("auto", "torch") and report.realesrgan_available:
        return "torch"
    if want in ("auto", "ncnn") and report.ncnn_available:
        return "ncnn"
    raise Sr6kEnvError(
        "no usable upscaling backend",
        hints=[
            "install the torch path: pip install torch torchvision realesrgan basicsr",
            "or download realesrgan-ncnn-vulkan and pass --ncnn-exe <path to exe>",
        ],
    )
