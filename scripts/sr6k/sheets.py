"""Contact-sheet generation (source vs outputs over a checkerboard)."""

from __future__ import annotations

from pathlib import Path

import numpy as np
from PIL import Image

_PANEL_H = 480
_LABEL_W = 300
_GAP = 10
_CHECK = 16
_DARK = (58, 58, 58)
_LIGHT = (86, 86, 86)


def _checkerboard(width: int, height: int) -> Image.Image:
    yy = (np.arange(height) // _CHECK)[:, None]
    xx = (np.arange(width) // _CHECK)[None, :]
    mask = ((yy + xx) % 2).astype(bool)
    arr = np.where(mask[:, :, None], np.array(_LIGHT), np.array(_DARK)).astype(
        np.uint8
    )
    return Image.fromarray(arr, mode="RGB")


def _panel(path: str, height: int) -> Image.Image:
    with Image.open(path) as im:
        rgba = im.convert("RGBA")
    width = max(1, int(round(rgba.width * (height / rgba.height))))
    resized = rgba.resize((width, height), Image.Resampling.LANCZOS)
    bg = _checkerboard(width, height).convert("RGBA")
    bg.alpha_composite(resized)
    return bg.convert("RGB")


def make_contact_sheet(
    output_root: str | Path,
    character: str,
    layer: str,
    source_path: str,
    outputs: list[tuple[str, str]],
    height: int = _PANEL_H,
) -> tuple[str | None, list[str]]:
    """Render one sheet to ``<output>/_compare/<Char>_image-<cN>.png``.

    Returns ``(sheet_path_or_None, problems)``.  Individual panel failures are
    collected, never raised.
    """
    problems: list[str] = []
    height = int(height)
    panels: list[Image.Image] = []
    labels: list[str] = [f"{character} {layer}", "source"]

    try:
        panels.append(_panel(source_path, height))
    except Exception as exc:
        problems.append(f"source panel failed for {source_path}: {exc}")

    for model, out_path in outputs:
        try:
            panels.append(_panel(out_path, height))
            labels.append(model)
        except Exception as exc:
            problems.append(f"output panel failed for {out_path}: {exc}")

    if not panels:
        return None, problems

    width = _LABEL_W + sum(p.width for p in panels) + _GAP * (len(panels) + 1)
    canvas = Image.new("RGB", (width, height), _DARK)
    x = _LABEL_W
    for panel in panels:
        canvas.paste(panel, (x, 0))
        x += panel.width + _GAP

    from PIL import ImageDraw

    draw = ImageDraw.Draw(canvas)
    y = max(8, height // 2 - 9 * len(labels))
    for line in labels:
        text = line if len(line) <= 38 else line[:35] + "..."
        draw.text((12, y), text, fill=(235, 235, 235))
        y += 18

    out_dir = Path(output_root) / "_compare"
    out_path = out_dir / f"{character}_image-{layer}.png"
    try:
        out_dir.mkdir(parents=True, exist_ok=True)
        canvas.save(out_path, format="PNG", compress_level=6)
        return str(out_path), problems
    except Exception as exc:
        problems.append(f"contact sheet write failed for {out_path}: {exc}")
        return None, problems
