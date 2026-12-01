"""sr6k: self-contained 6K upscaling pipeline (test 1).

This package is self-contained: it does not depend on the retired legacy
upscale package.  Importing it must stay cheap: no torch / realesrgan / cv2
import at package import time.
"""

from __future__ import annotations

__version__ = "0.2.0"
PIPELINE_ID = "sr6k-test1"
SOURCE_FAMILY = "Cunning Hares"
DEFAULT_TARGET_HEIGHT = 3456
DEFAULT_OUTPUT = "model-testing-6k-test1"
DEFAULT_MODELS = ("realesrgan-x4plus",)

__all__ = [
    "__version__",
    "PIPELINE_ID",
    "SOURCE_FAMILY",
    "DEFAULT_TARGET_HEIGHT",
    "DEFAULT_OUTPUT",
    "DEFAULT_MODELS",
]
