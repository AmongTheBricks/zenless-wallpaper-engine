"""Upscaler backends: torch RealESRGANer (preferred) and ncnn-vulkan fallback.

No import of ``torch`` / ``realesrgan`` happens at module import time; only
inside the backend constructors.  ``realesrgan-ncnn-vulkan`` is used purely as
an external process with a temp PNG round trip.
"""

from __future__ import annotations

import os
import shutil
import subprocess
import tempfile
from pathlib import Path

import numpy as np
from PIL import Image

from .errors import Sr6kConfigError, Sr6kEnvError, Sr6kJobError
from .types import BackendInfo, ModelSpec

KNOWN_SCALES: dict[str, int] = {
    "realesrgan-x4plus": 4,
    "realesrgan-x4plus-anime": 4,
    "realesr-general-x4v3": 4,
    "4x-UltraSharp": 4,
    "4x-AnimeSharp": 4,
    "RealESRGAN_x4plus": 4,
    "RealESRGAN_x4plus_anime_6B": 4,
    "realesr-general-x4v3": 4,
}

_MODEL_FILES: dict[str, str] = {
    "realesrgan-x4plus": "RealESRGAN_x4plus.pth",
    "realesrgan-x4plus-anime": "RealESRGAN_x4plus_anime_6B.pth",
    "realesr-general-x4v3": "realesr-general-x4v3.pth",
    "4x-UltraSharp": "4x-UltraSharp.pth",
    "4x-AnimeSharp": "4x-AnimeSharp.pth",
}

_TTA_MIN_TILE = 64
_MIN_TILE_PAD = 32


def is_explicit_device(value: str) -> bool:
    """``True`` for ``cpu`` or ``cuda`` / ``cuda:N`` (indexed syntax)."""
    text = str(value).strip().lower()
    if text == "cpu" or text == "cuda":
        return True
    if text.startswith("cuda:"):
        return text[5:].isdigit()
    return False


def resolve_device_name(names: list[str], query: str) -> int:
    """Resolve a device-name substring to its torch CUDA index.

    Matching is case-insensitive and substring based.  Zero or multiple matches
    raise :class:`Sr6kConfigError` listing the available device names.  This is
    a pure function so it can be tested without a GPU or a torch import.

    Note that torch and ``nvidia-smi`` index GPUs differently: torch orders by
    CUDA enumeration (0 = RTX 5080, 1 = RTX 3060 on the reference machine)
    while ``nvidia-smi`` reports PCI order (0 = RTX 3060).  Prefer
    ``--device 5080`` over a numeric index when the order is unclear.
    """
    text = str(query).strip().lower()
    available = (
        "; ".join(f"{index}={name}" for index, name in enumerate(names))
        or "(no CUDA devices)"
    )
    if not text:
        raise Sr6kConfigError(
            "--device requires a name, 'cuda' or 'cuda:N'",
            hints=[f"available CUDA device names: {available}"],
        )
    matches = [
        index
        for index, name in enumerate(names)
        if text in str(name).strip().lower()
    ]
    if not matches:
        raise Sr6kConfigError(
            f"no CUDA device name matches {query!r}",
            hints=[
                f"available CUDA device names: {available}",
                "names come from torch.cuda.get_device_name(i)",
            ],
        )
    if len(matches) > 1:
        raise Sr6kConfigError(
            f"device name {query!r} is ambiguous: "
            + ", ".join(f"cuda:{index} ({names[index]})" for index in matches),
            hints=[
                f"available CUDA device names: {available}",
                "pass a longer, unique substring or an explicit cuda:N",
            ],
        )
    return int(matches[0])


def resolve_device(
    device: str | None, names: list[str] | None = None
) -> str | None:
    """Normalise ``--device``; unknown values resolve by CUDA device name.

    ``None``/``cpu``/``cuda``/``cuda:N`` pass through unchanged.  Any other
    value is matched against the supplied device names, or (lazily) against
    ``torch.cuda.get_device_name(i)``.
    """
    if device is None:
        return None
    text = str(device).strip()
    if not text:
        return None
    if is_explicit_device(text):
        return text
    if names is None:
        try:
            import torch

            if torch.cuda.is_available():
                names = [
                    str(torch.cuda.get_device_name(index))
                    for index in range(int(torch.cuda.device_count()))
                ]
            else:
                names = []
        except Exception:  # pragma: no cover - torch missing/broken
            names = []
    index = resolve_device_name(list(names), text)
    return f"cuda:{index}"


def _scale_for(name: str) -> int:
    return int(KNOWN_SCALES.get(name, 4))


def _lookup_case_insensitive(directory: Path, filename: str) -> Path | None:
    direct = directory / filename
    if direct.is_file():
        return direct
    wanted = filename.lower()
    try:
        for child in directory.iterdir():
            if child.is_file() and child.name.lower() == wanted:
                return child
    except OSError:
        return None
    return None


def discover_models(models_dir: str | os.PathLike[str] | None) -> list[ModelSpec]:
    """Discover ``*.pth`` (torch) and ``*.param`` + ``*.bin`` (ncnn) models."""
    found: dict[str, ModelSpec] = {}
    if not models_dir:
        return []
    directory = Path(models_dir)
    if not directory.is_dir():
        return []
    try:
        entries = sorted(directory.iterdir(), key=lambda p: p.name.lower())
    except OSError:
        return []

    param_stems = {
        p.stem.lower() for p in entries if p.is_file() and p.suffix.lower() == ".param"
    }
    bin_stems = {
        p.stem.lower() for p in entries if p.is_file() and p.suffix.lower() == ".bin"
    }
    ncnn_stems = param_stems & bin_stems

    for p in entries:
        if not p.is_file():
            continue
        suffix = p.suffix.lower()
        if suffix == ".pth":
            name = p.stem
            found[name.lower()] = ModelSpec(
                name=name,
                scale=_scale_for(name),
                kind="torch",
                weights=str(p),
                note="discovered .pth",
            )

    for p in entries:
        if not p.is_file() or p.suffix.lower() != ".param":
            continue
        stem = p.stem
        if stem.lower() not in ncnn_stems:
            continue
        name = stem
        found.setdefault(
            name.lower(),
            ModelSpec(
                name=name,
                scale=_scale_for(name),
                kind="ncnn",
                weights=str(p),
                note="discovered .param + .bin",
            ),
        )
    return sorted(found.values(), key=lambda s: s.name.lower())


def resolve_models(
    requested: list[str] | tuple[str, ...],
    models_dir: str | os.PathLike[str] | None,
) -> list[ModelSpec]:
    """Turn CLI model names (or paths) into :class:`ModelSpec` objects."""
    if isinstance(requested, str):
        requested = [requested]
    if not requested:
        raise Sr6kConfigError("no models requested")
    directory = Path(models_dir) if models_dir else Path(".")
    available = discover_models(directory)
    by_name = {m.name.lower(): m for m in available}

    resolved: list[ModelSpec] = []
    for item in requested:
        name = str(item).strip()
        if not name:
            continue
        as_path = Path(name)
        if as_path.is_file() and as_path.suffix.lower() == ".pth":
            resolved.append(
                ModelSpec(
                    name=as_path.stem,
                    scale=_scale_for(as_path.stem),
                    kind="torch",
                    weights=str(as_path),
                    note="explicit path",
                )
            )
            continue
        if as_path.is_file() and as_path.suffix.lower() == ".param":
            resolved.append(
                ModelSpec(
                    name=as_path.stem,
                    scale=_scale_for(as_path.stem),
                    kind="ncnn",
                    weights=str(as_path),
                    note="explicit path",
                )
            )
            continue

        expected = _MODEL_FILES.get(name)
        if expected:
            path = _lookup_case_insensitive(directory, expected)
            if path is not None:
                resolved.append(
                    ModelSpec(
                        name=name,
                        scale=_scale_for(name),
                        kind="torch",
                        weights=str(path),
                        note=f"weights: {path.name}",
                    )
                )
                continue
            # Requested known model but no weights file: still record the spec
            # (dry-run can plan it) with an empty weights path.
            resolved.append(
                ModelSpec(
                    name=name,
                    scale=_scale_for(name),
                    kind="torch",
                    weights="",
                    note=f"missing weights: expected {expected}",
                )
            )
            continue

        if name.lower() in by_name:
            resolved.append(by_name[name.lower()])
            continue

        # Try a raw file name in models_dir.
        path = _lookup_case_insensitive(directory, name)
        if path is not None:
            kind = "ncnn" if path.suffix.lower() == ".param" else "torch"
            resolved.append(
                ModelSpec(
                    name=path.stem,
                    scale=_scale_for(path.stem),
                    kind=kind,
                    weights=str(path),
                    note="discovered by file name",
                )
            )
            continue

        discovered = ", ".join(m.name for m in available) or "(none)"
        raise Sr6kEnvError(
            f"model {name!r} not found in {directory}",
            hints=[
                f"discovered models: {discovered}",
                "place the weights under scripts/models/ and pass the file stem",
            ],
        )
    return resolved


def _ncnn_exe_from_env(env) -> str | None:
    if env is not None:
        exe = getattr(env, "ncnn_exe", None)
        if exe and Path(exe).is_file():
            return str(exe)
    found = shutil.which("realesrgan-ncnn-vulkan")
    if found:
        return found
    candidates = [
        Path("realesrgan-ncnn-vulkan.exe"),
        Path("scripts") / "realesrgan-ncnn-vulkan.exe",
        Path("scripts") / "realesrgan-ncnn-vulkan" / "realesrgan-ncnn-vulkan.exe",
        Path("tools") / "realesrgan-ncnn-vulkan.exe",
    ]
    for candidate in candidates:
        if candidate.is_file():
            return str(candidate.resolve())
    return None


def _check_tile_guards(tile: int, tile_pad: int) -> None:
    tile = int(tile)
    tile_pad = int(tile_pad)
    if tile < _TTA_MIN_TILE:
        raise Sr6kConfigError(
            f"tile must be >= {_TTA_MIN_TILE}, got {tile}",
            hints=["use --tile 512 (or at least 64)"],
        )
    if tile_pad < _MIN_TILE_PAD:
        raise Sr6kConfigError(
            f"tile_pad must be >= {_MIN_TILE_PAD}, got {tile_pad}",
            hints=["use --tile-pad 32; smaller pads leak seams into stitches"],
        )


def _to_uint8_bgr(rgb: np.ndarray) -> np.ndarray:
    a = np.asarray(rgb, dtype=np.float32)
    if a.ndim != 3 or a.shape[2] != 3:
        raise Sr6kJobError(f"backend expects HxWx3 RGB, got {a.shape}")
    if not np.all(np.isfinite(a)):
        raise Sr6kJobError("backend received non-finite RGB")
    u8 = np.clip(np.rint(a * 255.0), 0, 255).astype(np.uint8)
    return np.ascontiguousarray(u8[:, :, ::-1])


class TorchRealesrganBackend:
    """RealESRGANer with float32 I/O, tiling and crop-before-stitch."""

    def __init__(
        self,
        spec: ModelSpec,
        tile: int,
        tile_pad: int,
        device: str | None = None,
    ) -> None:
        _check_tile_guards(tile, tile_pad)
        try:
            import torch
            from realesrgan import RealESRGANer
        except Exception as exc:  # pragma: no cover - environment dependent
            raise Sr6kEnvError(
                f"torch/realesrgan unavailable: {type(exc).__name__}: {exc}",
                hints=[
                    "pip install torch torchvision realesrgan basicsr",
                    "or download realesrgan-ncnn-vulkan and pass --ncnn-exe",
                ],
            ) from exc

        if not spec.weights or not Path(spec.weights).is_file():
            raise Sr6kEnvError(
                f"weights for {spec.name!r} not found: {spec.weights!r}",
                hints=[
                    "place RealESRGAN_x4plus.pth in scripts/models/",
                    "or pass an absolute --models path / .pth name",
                ],
            )

        try:
            if "general-x4v3" in spec.name:
                from basicsr.archs.srvgg_arch import SRVGGNetCompact

                model = SRVGGNetCompact(
                    num_in_ch=3,
                    num_out_ch=3,
                    num_feat=64,
                    num_conv=32,
                    upscale=4,
                    act_type="prelu",
                )
            else:
                from basicsr.archs.rrdbnet_arch import RRDBNet

                num_block = 6 if "anime" in spec.name.lower() and "6b" in spec.weights.lower() else 23
                if "anime" in spec.name.lower() and "anime_6b" in spec.weights.lower():
                    num_block = 6
                model = RRDBNet(
                    num_in_ch=3,
                    num_out_ch=3,
                    num_feat=64,
                    num_block=num_block,
                    num_grow_ch=32,
                    scale=4,
                )
        except Exception as exc:  # pragma: no cover - environment dependent
            raise Sr6kEnvError(
                f"cannot build model architecture for {spec.name!r}: {exc}",
                hints=["pip install basicsr==1.4.2"],
            ) from exc

        if device is None:
            device_obj = torch.device("cuda" if torch.cuda.is_available() else "cpu")
        else:
            device = resolve_device(str(device))
            device_obj = torch.device(str(device))
        self.device = str(device_obj)
        self._torch = torch
        self.scale = 4
        try:
            self.upsampler = RealESRGANer(
                scale=4,
                model_path=str(spec.weights),
                model=model,
                tile=int(tile),
                tile_pad=int(tile_pad),
                pre_pad=0,
                half=False,
                device=device_obj,
            )
        except Exception as exc:
            raise Sr6kEnvError(
                f"cannot initialise RealESRGANer for {spec.name!r}: {exc}",
                hints=[
                    "verify the .pth matches the architecture (RRDB 23 blocks)",
                    "try the ncnn fallback with --ncnn-exe",
                ],
            ) from exc
        self.info = BackendInfo(
            kind="torch-realesrgan",
            scale=4,
            tile=int(tile),
            tile_pad=int(tile_pad),
            device=self.device,
            quantized_io=False,
        )

    def upscale(self, rgb: np.ndarray) -> np.ndarray:
        bgr = _to_uint8_bgr(rgb)
        h, w = bgr.shape[:2]
        with self._torch.no_grad():
            output, _mode = self.upsampler.enhance(bgr, outscale=4)
        out = np.asarray(output)
        expected = (h * 4, w * 4)
        if out.shape[0] != expected[0] or out.shape[1] != expected[1]:
            raise Sr6kJobError(
                f"{self.info.kind} returned {out.shape[1]}x{out.shape[0]}, "
                f"expected {w * 4}x{h * 4} (native x4)"
            )
        return np.ascontiguousarray(out[:, :, ::-1]).astype(np.float32) / np.float32(
            255.0
        )


class NcnnVulkanBackend:
    """External ``realesrgan-ncnn-vulkan`` process with a PNG round trip."""

    def __init__(
        self,
        spec: ModelSpec,
        exe: str,
        tile: int,
        tile_pad: int = 32,
        gpu_id: int = 0,
    ) -> None:
        _check_tile_guards(tile, tile_pad)
        if not exe or not Path(exe).is_file():
            raise Sr6kEnvError(
                f"realesrgan-ncnn-vulkan executable not found: {exe!r}",
                hints=[
                    "download realesrgan-ncnn-vulkan and pass --ncnn-exe <path>",
                    "or pip install torch torchvision realesrgan basicsr",
                ],
            )
        self.exe = str(exe)
        self.tile = int(tile)
        self.tile_pad = int(tile_pad)
        self.gpu_id = int(gpu_id)
        self.weights = spec.weights
        self.scale = int(spec.scale) if spec.scale else 4
        if self.scale != 4:
            raise Sr6kConfigError(
                f"ncnn backend only supports x4 models, got {spec.name} x{self.scale}"
            )
        self.info = BackendInfo(
            kind="ncnn-vulkan",
            scale=4,
            tile=int(tile),
            tile_pad=int(tile_pad),
            device=f"vulkan:{self.gpu_id}",
            quantized_io=True,
        )

    def upscale(self, rgb: np.ndarray) -> np.ndarray:
        bgr = _to_uint8_bgr(rgb)
        rgb_u8 = np.ascontiguousarray(bgr[:, :, ::-1])
        h, w = rgb_u8.shape[:2]
        tmp = tempfile.mkdtemp(prefix="sr6k-ncnn-")
        try:
            in_path = Path(tmp) / "in.png"
            out_path = Path(tmp) / "out.png"
            Image.fromarray(rgb_u8, mode="RGB").save(in_path, format="PNG")
            cmd = [
                self.exe,
                "-i",
                str(in_path),
                "-o",
                str(out_path),
                "-s",
                "4",
                "-t",
                str(self.tile),
                "-g",
                str(self.gpu_id),
            ]
            weights = Path(self.weights) if self.weights else None
            if weights is not None and weights.is_file() and weights.suffix.lower() == ".param":
                cmd += ["-m", str(weights.parent), "-n", weights.stem]
            proc = subprocess.run(
                cmd,
                capture_output=True,
                text=True,
                check=False,
            )
            if proc.returncode != 0:
                stderr_lines = (proc.stderr or "").splitlines()[-20:]
                raise Sr6kJobError(
                    f"realesrgan-ncnn-vulkan failed with exit code {proc.returncode}",
                    hints=[f"stderr: {line}" for line in stderr_lines]
                    or ["no stderr captured"],
                )
            if not out_path.is_file():
                raise Sr6kJobError(
                    "realesrgan-ncnn-vulkan produced no output file",
                    hints=[f"command: {' '.join(cmd)}"],
                )
            with Image.open(out_path) as im:
                out = np.asarray(im.convert("RGB"), dtype=np.uint8)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

        if out.shape[0] != h * 4 or out.shape[1] != w * 4:
            raise Sr6kJobError(
                f"ncnn returned {out.shape[1]}x{out.shape[0]}, expected "
                f"{w * 4}x{h * 4} (native x4)"
            )
        return out.astype(np.float32) / np.float32(255.0)


def make_backend(
    spec: ModelSpec,
    env=None,
    tile: int = 512,
    tile_pad: int = 32,
    device: str | None = None,
):
    """Create a backend for ``spec``, preferring torch when importable."""
    _check_tile_guards(tile, tile_pad)
    if spec.kind == "torch":
        try:
            import torch  # noqa: F401
            import realesrgan  # noqa: F401
            import basicsr  # noqa: F401
        except Exception:
            exe = _ncnn_exe_from_env(env)
            if exe:
                return NcnnVulkanBackend(spec, exe, tile, tile_pad)
            raise Sr6kEnvError(
                "no usable backend: torch/realesrgan/basicsr not importable and "
                "realesrgan-ncnn-vulkan not found",
                hints=[
                    "pip install torch torchvision realesrgan basicsr",
                    "or download realesrgan-ncnn-vulkan and pass --ncnn-exe <path>",
                ],
            )
        return TorchRealesrganBackend(spec, tile, tile_pad, device=device)

    if spec.kind == "ncnn":
        exe = _ncnn_exe_from_env(env)
        if not exe:
            raise Sr6kEnvError(
                "ncnn model requested but realesrgan-ncnn-vulkan was not found",
                hints=[
                    "download realesrgan-ncnn-vulkan and pass --ncnn-exe <path>",
                    "or pip install torch torchvision realesrgan basicsr",
                ],
            )
        return NcnnVulkanBackend(spec, exe, tile, tile_pad)

    raise Sr6kConfigError(f"unknown model kind {spec.kind!r}")
