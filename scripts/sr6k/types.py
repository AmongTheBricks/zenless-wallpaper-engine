"""Pure data types for sr6k (frozen dataclasses only, no heavy imports)."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any

import numpy as np


@dataclass(frozen=True)
class LoadedImage:
    """Decoded source image.

    ``rgb`` is float32 HxWx3 in 0..1 sRGB (display referred, NOT linear).
    ``alpha`` is float32 HxW in 0..1 (never linearised).
    """

    rgb: np.ndarray
    alpha: np.ndarray
    had_alpha: bool
    fully_opaque: bool
    icc: bytes | None
    size: tuple[int, int]
    nbytes: int
    src_mode: str


@dataclass(frozen=True)
class ModelSpec:
    name: str
    scale: int
    kind: str  # "torch" | "ncnn"
    weights: str
    note: str = ""


@dataclass(frozen=True)
class JobPlan:
    key: str
    source_path: str
    source_size: tuple[int, int]
    target_size: tuple[int, int]
    ratio: tuple[float, float]
    est_evals: int
    out_path: str
    preview_path: str
    # ``label`` is the output filename stem (defaults to the model name);
    # ``model_name`` keeps the weight name even when the two differ.
    label: str = ""
    model_name: str = ""
    # ``--tree`` jobs keep the source-relative path as the job key and record
    # the derived character/layer explicitly (the key is no longer ``a|b|c``).
    rel_path: str = ""
    character_name: str = ""
    layer_name: str = ""

    @property
    def character(self) -> str:
        if self.character_name:
            return self.character_name
        return self.key.split("|", 2)[0]

    @property
    def layer(self) -> str:
        if self.layer_name:
            return self.layer_name
        return self.key.split("|", 2)[1]

    @property
    def model(self) -> str:
        if self.model_name:
            return self.model_name
        return self.key.split("|", 2)[2]

    @property
    def stem(self) -> str:
        """Output filename stem: explicit label, else the model name."""
        return self.label or self.model


@dataclass(frozen=True)
class BackendInfo:
    kind: str
    scale: int
    tile: int
    tile_pad: int
    device: str
    quantized_io: bool


JSONValue = Any
