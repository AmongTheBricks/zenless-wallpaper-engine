"""RGB upscaler interface and the three backends (native, ncnn, fake)."""

from __future__ import annotations

import importlib.util
import logging
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np
from PIL import Image

from .config import AUTO_TILE_BY_VRAM_GB, BackendUnavailable, TileOOM

logger = logging.getLogger("upscale_wallpapers")


def auto_tile(device_index=0):
    """Pick a native-backend tile size from the GPU's total VRAM."""
    try:
        if importlib.util.find_spec("torch") is None:
            return 512
        import torch
        if not torch.cuda.is_available():
            return 512
        count = torch.cuda.device_count()
        if count < 1:
            return 512
        index = int(device_index)
        if index < 0 or index >= count:
            index = 0
        total_gib = torch.cuda.get_device_properties(index).total_memory / (1024 ** 3)
    except Exception:
        return 512
    for limit_gib, tile in AUTO_TILE_BY_VRAM_GB:
        if total_gib <= limit_gib:
            return tile
    return 768


def _torch_empty_cache():
    """Free cached CUDA blocks if torch was imported by the native backend."""
    torch = sys.modules.get("torch")
    if torch is None:
        return
    try:
        if torch.cuda.is_available():
            torch.cuda.empty_cache()
    except Exception:
        pass


class RgbUpscaler:
    """Interface: turn an uint8 RGB ``H x W x 3`` array into a 4x RGB array."""

    tile = 0

    @property
    def name(self):
        return self.__class__.__name__

    def set_tile(self, tile):
        """Change the tile size (no-op for backends that do not tile)."""
        self.tile = int(tile or 0)

    def upscale_rgb(self, rgb):
        raise NotImplementedError


def _as_rgb_array(rgb):
    arr = np.ascontiguousarray(rgb, dtype=np.uint8)
    if arr.ndim != 3 or arr.shape[2] != 3:
        raise ValueError(f"expected an HxWx3 RGB array, got shape {arr.shape}")
    return arr


def _is_cuda_oom(exc):
    torch = sys.modules.get("torch")
    oom_type = RuntimeError
    if torch is not None:
        try:
            oom_type = getattr(torch.cuda, "OutOfMemoryError", RuntimeError)
        except Exception:
            oom_type = RuntimeError
    return isinstance(exc, oom_type) or "out of memory" in str(exc).lower()


class NativeUpscaler(RgbUpscaler):
    """Real-ESRGAN through the PyTorch ``realesrgan`` package."""

    def __init__(self, enhancer, model_name, tile=0, init_kwargs=None):
        # ``enhancer`` is a realesrgan.RealESRGANer built by backends.create_native.
        self.enhancer = enhancer
        self.model_name = model_name
        self.tile = int(tile or 0)
        self._init_kwargs = dict(init_kwargs or {})

    @property
    def name(self):
        return f"native Real-ESRGAN ({self.model_name})"

    def set_tile(self, tile):
        """Rebuild the enhancer with a different tile size."""
        import torch
        from realesrgan import RealESRGANer

        self.tile = int(tile)
        kwargs = dict(self._init_kwargs)
        kwargs["tile"] = self.tile
        self.enhancer = RealESRGANer(**kwargs)
        _torch_empty_cache()

    def upscale_rgb(self, rgb):
        arr = _as_rgb_array(rgb)
        height, width = arr.shape[:2]

        # RealESRGANer.enhance() follows OpenCV conventions: it expects BGR and
        # returns BGR.  Flip in and out so the caller always deals with RGB and
        # colours are never swapped.
        bgr = np.ascontiguousarray(arr[:, :, ::-1])
        try:
            output, _mode = self.enhancer.enhance(bgr, outscale=4)
        except BaseException as exc:  # noqa: BLE001 - re-raised below
            if _is_cuda_oom(exc):
                raise TileOOM(str(exc)) from exc
            raise
        output = np.ascontiguousarray(output)

        if output.ndim != 3 or output.shape[2] != 3:
            raise RuntimeError(
                f"native backend returned an unexpected shape {output.shape}"
            )
        if output.shape[0] != height * 4 or output.shape[1] != width * 4:
            raise RuntimeError(
                "native backend did not produce a 4x image: "
                f"got {output.shape[1]}x{output.shape[0]}, "
                f"expected {width * 4}x{height * 4}"
            )
        return np.ascontiguousarray(output[:, :, ::-1])


class NcnnUpscaler(RgbUpscaler):
    """Real-ESRGAN through the portable ``realesrgan-ncnn-vulkan`` executable."""

    def __init__(self, exe, model_name, tile=0, gpu_id=0):
        self.exe = str(exe)
        self.model_name = model_name
        self.tile = int(tile or 0)
        self.gpu_id = int(gpu_id)

    @property
    def name(self):
        return f"realesrgan-ncnn-vulkan ({self.model_name})"

    def set_tile(self, tile):
        # The executable takes the tile size on every invocation (-t).
        self.tile = int(tile or 0)

    def upscale_rgb(self, rgb):
        arr = _as_rgb_array(rgb)
        height, width = arr.shape[:2]

        # The executable only speaks files, so round-trip through a private
        # temp directory.  It is always removed, even on failure.
        tmp_dir = tempfile.mkdtemp(prefix="realesrgan-ncnn-")
        input_path = Path(tmp_dir) / "input.png"
        output_path = Path(tmp_dir) / "output.png"
        try:
            Image.fromarray(arr).save(input_path, format="PNG")

            cmd = [
                self.exe,
                "-i", str(input_path),
                "-o", str(output_path),
                "-n", self.model_name,
                "-s", "4",
                "-t", str(self.tile),
                "-g", str(self.gpu_id),
            ]
            logger.debug("running: %s", " ".join(cmd))

            try:
                subprocess.run(
                    cmd,
                    check=True,
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                )
            except FileNotFoundError as exc:
                raise BackendUnavailable(
                    f"realesrgan-ncnn-vulkan executable not found: {self.exe}"
                ) from exc
            except subprocess.CalledProcessError as exc:
                detail = (exc.stderr or exc.stdout or "").strip()
                if len(detail) > 2000:
                    detail = detail[-2000:]
                raise RuntimeError(
                    f"realesrgan-ncnn-vulkan failed with exit code {exc.returncode}: {detail}"
                ) from exc

            if not output_path.is_file():
                raise RuntimeError("realesrgan-ncnn-vulkan produced no output file")

            with Image.open(output_path) as result:
                output = np.array(result.convert("RGB"), dtype=np.uint8)

            if output.shape[0] != height * 4 or output.shape[1] != width * 4:
                raise RuntimeError(
                    "realesrgan-ncnn-vulkan did not produce a 4x image: "
                    f"got {output.shape[1]}x{output.shape[0]}, "
                    f"expected {width * 4}x{height * 4}"
                )
            return np.ascontiguousarray(output)
        finally:
            shutil.rmtree(tmp_dir, ignore_errors=True)


class FakeUpscaler(RgbUpscaler):
    """Deterministic 4x bicubic resize used for pipeline tests (no torch)."""

    def __init__(self, model_name="fake", tile=0):
        self.model_name = model_name
        self.tile = int(tile or 0)

    @property
    def name(self):
        return "fake (bicubic x4, no ML)"

    def set_tile(self, tile):
        self.tile = int(tile or 0)

    def upscale_rgb(self, rgb):
        arr = _as_rgb_array(rgb)
        height, width = arr.shape[:2]
        image = Image.fromarray(arr)
        try:
            resized = image.resize((width * 4, height * 4), Image.BICUBIC)
        finally:
            image.close()
        try:
            return np.ascontiguousarray(np.asarray(resized, dtype=np.uint8))
        finally:
            resized.close()
