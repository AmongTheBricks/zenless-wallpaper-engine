"""Reusable wallpaper-upscaling package for the ZZZ Mindscape Cinema library.

The CLI is a thin wrapper around these modules; import them directly to drive
the same pipeline from Python without torch installed (until a native backend is
actually constructed).
"""

from .backends import check_env, resolve_backend
from .cli import main
from .config import (
    DEFAULT_TARGET_HEIGHT,
    BackendUnavailable,
    Settings,
    TileOOM,
    UpscaleResult,
)
from .paths import find_pngs, target_size
from .pipeline import process_image

__version__ = "2.0.0"

__all__ = [
    "Settings",
    "UpscaleResult",
    "BackendUnavailable",
    "TileOOM",
    "DEFAULT_TARGET_HEIGHT",
    "find_pngs",
    "target_size",
    "resolve_backend",
    "check_env",
    "process_image",
    "main",
]
