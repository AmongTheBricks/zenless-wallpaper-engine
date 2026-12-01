#!/usr/bin/env python3
"""View the three layers of each complete character stacked on one canvas.

Every character under ``--input`` that holds all of ``image-c0.png``,
``image-c3.png`` and ``image-c6.png`` is shown with the three layers pasted at
``(0, 0)`` (top-left aligned) and downscaled in memory — never upscaled — so all
three share one height.  Keys ``1``/``2``/``3`` toggle c0/c3/c6; each visible
layer is drawn at ``1/n`` alpha of the visible count.  Left click moves to the
next character, right click to the previous one, wrapping at both ends.  Source
images are only read, never written.

Each layer can also be nudged by sub-pixel amounts.  ``Ctrl+1`` / ``Ctrl+2`` /
``Ctrl+3`` pick c0 / c3 / c6 for editing (the selection starts on c3, the
reveal layer); the arrow keys move the selected layer by ``0.1`` px (``Shift``
for ``1.0`` px, ``Ctrl+Shift`` for ``10.0`` px), the mouse wheel scales it by a
factor of ``1.000001`` per notch (``1.00001`` with ``Shift``), ``R`` resets the
selected layer and ``Ctrl+R`` resets all three.
Every edit is one affine resample of that single layer, so only the edited
layer changes on a keypress.  The frame keeps a fixed ``32`` px margin around
the untransformed stack, so shifting and scaling never resize the view.

``C`` toggles an ``8x`` virtual zoom about the canvas point under the pointer
(the canvas centre when the pointer is outside the frame); at ``1x`` the view
is the exact fitted frame again, so the toggle never resizes or shifts it.

Transforms are kept in memory per character folder for the whole session, so
flipping between characters preserves the edits.  ``Ctrl+S`` writes every
non-identity transform to ``_layer_alignment.toml`` in the repository root
(``--alignment PATH`` overrides it) as path-sorted ``[[layer]]`` tables;
``Ctrl+Shift+S`` also writes the identity layers.  That file is loaded on
startup so a session resumes, and it is written atomically (temporary file +
``os.replace``).  Apart from that report, nothing touches disk.

Frames are rendered on the GPU by ``gpu_layer_renderer.py`` (moderngl + glfw)
when those packages import; ``--gpu auto`` (the default) otherwise keeps the
PIL path below, and ``--gpu off`` forces it.  The GPU window reuses one texture
per layer (two characters cached) and shows the caption in the window title.
Key and wheel semantics live in the pure :func:`apply_key` and
:func:`wheel_zoom` functions, so ``--selftest`` proves the dispatch without a
window.  The GPU loop polls the key state every few milliseconds and dispatches
on each press edge instead of trusting the key callback, so no press is lost;
held arrows auto-repeat after ``0.35`` s every ``0.05`` s.  ``--gpu-debug``
prints one line per dispatched key and its resulting transform.
``--gpu on`` also renders ``--render-frame`` and the ``--selftest`` frame
through a hidden context, so neither needs a window.

The window title is prefixed ``[FOCUSED]`` or ``[CLICK TO FOCUS]`` because the
terminal often keeps the keyboard focus, which makes the arrow keys look dead.
``--probe-input SECONDS`` (GPU only) polls the same key state for a few seconds
and prints every focus change, every key transition and the ``dx``/``dy`` each
arrow press produces, then closes the window.

For headless use ``--check`` prints the first frame's size and mode without
opening a window, ``--render-frame PATH`` writes that frame as a PNG, and
``--selftest`` exercises the transform plumbing and prints PASS/FAIL lines.
``--zoom FLOAT`` applies the same virtual view as ``C`` to those one-shot
renders, anchored at ``--zoom-at X,Y`` (default: the canvas centre).

    python scripts/layer_viewer.py --input upscaled-trimmed-asset
    python scripts/layer_viewer.py --check
    python scripts/layer_viewer.py --render-frame frame.png --start Anby
    python scripts/layer_viewer.py --render-frame frame.png --gpu on
    python scripts/layer_viewer.py --gpu on --zoom 8 --zoom-at 3000,1700
        --render-frame frame.png
    python scripts/layer_viewer.py --selftest
    python scripts/layer_viewer.py --selftest --gpu on
    python scripts/layer_viewer.py --gpu on --probe-input 10
"""
import argparse
import os
import sys
import tempfile
import time
import tkinter as tk
import tomllib
from collections import OrderedDict
from dataclasses import dataclass
from pathlib import Path
from types import ModuleType
from typing import Any, Callable

from PIL import Image, ImageChops, ImageTk

from check_aspect_ratio import (
    DEFAULT_INPUT, LABELS, LAYERS, ROOT, discover, fmt_ratio, label, size_of,
    toml_str,
)

BASE_RGBA = (32, 32, 32, 255)
CACHE_LIMIT = 4
TRANSFORM_CACHE_LIMIT = 32
MARGIN = 32
GPU_CHARACTER_CACHE = 2
GPU_WINDOW_SIZE = (1280, 720)
TOGGLE_KEYS = {str(i + 1): i for i in range(len(LAYERS))}
ALL_VISIBLE = (True,) * len(LAYERS)
SCALE_MIN = 0.5
SCALE_MAX = 2.0
OFFSET_LIMIT = 20000.0  # beyond any canvas: only stops runaway values
NUDGE_FINE = 0.1
NUDGE_COARSE = 1.0
NUDGE_EXTRA = 10.0      # Ctrl+Shift, for offsets too large to reach in steps
ZOOM_FINE = 1.000001    # one millionth per wheel notch
ZOOM_COARSE = 1.00001   # one hundred-thousandth (Shift = 10x the fine step)
VIEW_FIT = 1.0
VIEW_ZOOM = 8.0
DEFAULT_ALIGNMENT = ROOT / "_layer_alignment.toml"
ARROWS = {
    "Left": (-1.0, 0.0),
    "Right": (1.0, 0.0),
    "Up": (0.0, -1.0),
    "Down": (0.0, 1.0),
}

# GLFW key codes are stable public ABI, so mirroring the handful this module
# dispatches keeps ``apply_key`` (and its selftest) usable without glfw.
KEY_ESCAPE = 256
KEY_RIGHT = 262
KEY_LEFT = 263
KEY_DOWN = 264
KEY_UP = 265
KEY_9 = 57
KEY_C = 67
KEY_R = 82
KEY_S = 83
KEY_DIGITS = {49 + index: index for index in range(len(LAYERS))}
KEY_ARROWS = {
    KEY_LEFT: (-1.0, 0.0),
    KEY_RIGHT: (1.0, 0.0),
    KEY_UP: (0.0, -1.0),
    KEY_DOWN: (0.0, 1.0),
}
INPUT_POLL_SECONDS = 0.008
ARROW_REPEAT_DELAY = 0.35
ARROW_REPEAT_INTERVAL = 0.05
INPUT_HINT = ("arrows: 0.1 px (Shift 1 px, Ctrl+Shift 10 px) | Ctrl+1/2/3 select"
              " | wheel 1e-6 (Shift 1e-5) | C view 8x | Ctrl+S save")
FOCUS_TITLES = {True: "[FOCUSED]", False: "[CLICK TO FOCUS]"}
# ``--probe-input`` reports these keys by name, in this order.
PROBE_KEYS = (
    ("LEFT", KEY_LEFT),
    ("RIGHT", KEY_RIGHT),
    ("UP", KEY_UP),
    ("DOWN", KEY_DOWN),
    ("1", 49),
    ("2", 50),
    ("3", 51),
    ("R", KEY_R),
    ("S", KEY_S),
    ("C", KEY_C),
    ("ESC", KEY_ESCAPE),
)
PROBE_ARROWS = {KEY_LEFT, KEY_RIGHT, KEY_UP, KEY_DOWN}


@dataclass
class LayerTransform:
    """One layer's sub-pixel offset and uniform scale about its top-left origin."""

    dx: float = 0.0
    dy: float = 0.0
    scale: float = 1.0

    @property
    def is_identity(self) -> bool:
        return self.dx == 0.0 and self.dy == 0.0 and self.scale == 1.0


def default_transforms() -> list[LayerTransform]:
    """Return a fresh identity transform for each layer."""
    return [LayerTransform() for _ in LAYERS]


def alpha_scale(im: Image.Image, alpha: float) -> Image.Image:
    """Return a copy of ``im`` with its alpha band multiplied by ``alpha``.

    ``convert("RGBA")`` synthesises alpha=255 for images without an alpha
    channel; the argument itself is never mutated.
    """
    out = im.convert("RGBA")
    out.putalpha(out.getchannel("A").point(lambda v: round(v * alpha)))
    return out


def load_scaled(folder: Path) -> tuple[Image.Image, ...]:
    """Read the three layers and downscale them to their common minimum height.

    Only the PNG header is read first, so a broken file fails before any pixel
    data is decoded.  The target height is the smallest source height, so no
    layer is ever upscaled.
    """
    paths = [folder / layer for layer in LAYERS]
    sizes = [size_of(path) for path in paths]
    height = min(h for _, h in sizes)
    scaled: list[Image.Image] = []
    for path, (width, h) in zip(paths, sizes):
        with Image.open(path) as im:
            scaled.append(im.convert("RGBA").resize(
                (max(1, round(width * height / h)), height),
                Image.Resampling.LANCZOS,
            ))
    return tuple(scaled)


def canvas_size(scaled: tuple[Image.Image, ...]) -> tuple[int, int]:
    """Fixed frame size: widest untransformed layer plus the margin on all sides."""
    return (max(im.width for im in scaled) + 2 * MARGIN,
            scaled[0].height + 2 * MARGIN)


def view_origin(width: int, height: int, canvas_w: int, canvas_h: int,
                cx: float, cy: float,
                zoom: float) -> tuple[float, float, float]:
    """Return ``(left, top, scale)`` mapping canvas pixels into a viewport.

    ``scale`` is the fit scale ``min(width / canvas_w, height / canvas_h)``
    times ``zoom``, ``(cx, cy)`` is the canvas point pinned to the centre of
    the viewport and ``top`` is the canvas top edge measured upwards from the
    bottom (GL's framebuffer direction).  ``zoom == 1.0`` is the fit view, so
    the anchor cannot move it: toggling the zoom back therefore restores the
    exact same frame, whatever the pointer did meanwhile.

    ``gpu_layer_renderer.view_origin`` mirrors this function so the backend can
    stay free of imports from here; ``--selftest --gpu on`` checks that both
    return identical numbers.
    """
    base = min(width / canvas_w, height / canvas_h)
    scale = base * zoom
    if zoom == 1.0:
        cx, cy = canvas_w / 2.0, canvas_h / 2.0
    left = width / 2.0 - cx * scale
    top = height / 2.0 + cy * scale
    return left, top, scale


def canvas_at(width: int, height: int, canvas_w: int, canvas_h: int,
              cx: float, cy: float, zoom: float,
              x: float, y: float) -> tuple[float, float]:
    """Invert :func:`view_origin`: map a viewport point (y down) to the canvas."""
    base = min(width / canvas_w, height / canvas_h)
    scale = base * zoom
    if zoom == 1.0:  # the fit view ignores the anchor, exactly as in view_origin
        cx, cy = canvas_w / 2.0, canvas_h / 2.0
    return (cx + (x - width / 2.0) / scale,
            cy + (y - height / 2.0) / scale)


def view_frame(im: Image.Image, zoom: float,
               anchor: tuple[float, float] | None = None) -> Image.Image:
    """Crop ``im`` to ``1/zoom`` around ``anchor`` and resize it back (Tk path).

    The crop is the visible part of the virtual view and the resize maps it
    onto the same frame, so the window never changes size.  ``zoom == 1.0``
    returns ``im`` itself, which makes the toggle back pixel-identical.
    """
    if zoom == 1.0:
        return im
    width, height = im.size
    ax, ay = anchor if anchor is not None else (width / 2.0, height / 2.0)
    crop_w = max(1, min(width, round(width / zoom)))
    crop_h = max(1, min(height, round(height / zoom)))
    left = max(0, min(width - crop_w, round(ax - crop_w / 2.0)))
    top = max(0, min(height - crop_h, round(ay - crop_h / 2.0)))
    box = (left, top, left + crop_w, top + crop_h)
    return im.crop(box).resize((width, height), Image.Resampling.LANCZOS)


def transformed(im: Image.Image, transform: LayerTransform,
                size: tuple[int, int]) -> Image.Image:
    """Resample one layer with its sub-pixel affine transform.

    Output pixel ``(x, y)`` samples input ``((x - dx') / s, (y - dy') / s)``
    where ``dx' = MARGIN + dx`` and ``dy' = MARGIN + dy``.  A positive ``dx``
    therefore moves the layer right, a positive ``dy`` moves it down, and the
    margin keeps every layer on the same canvas whatever its transform.
    """
    scale = transform.scale
    dx = MARGIN + transform.dx
    dy = MARGIN + transform.dy
    matrix = (1.0 / scale, 0.0, -dx / scale, 0.0, 1.0 / scale, -dy / scale)
    return im.transform(size, Image.Transform.AFFINE, matrix,
                        resample=Image.Resampling.BICUBIC)


def transformed_for(folder: Path, index: int, im: Image.Image,
                    transform: LayerTransform, size: tuple[int, int],
                    cache: dict[tuple[object, ...], Image.Image]) -> Image.Image:
    """Return the cached transform of one layer, capped like ``CACHE_LIMIT``."""
    key = (folder, index, round(transform.dx, 6), round(transform.dy, 6),
           round(transform.scale, 9))
    if key not in cache:
        cache[key] = transformed(im, transform, size)
        while len(cache) > TRANSFORM_CACHE_LIMIT:
            del cache[next(iter(cache))]
    return cache[key]


def compose(scaled: tuple[Image.Image, ...], visible: tuple[bool, ...],
            transforms: list[LayerTransform] | None = None,
            folder: Path | None = None,
            cache: dict[tuple[object, ...], Image.Image] | None = None) -> Image.Image:
    """Stack the visible layers bottom-to-top on a flat base layer.

    With ``n`` visible layers each contributes ``1/n`` alpha, so the result
    looks the same whether one, two or three are on.  Every layer is first
    resampled on the fixed ``canvas_size`` within a 32 px margin, then
    composited at the origin; the transform cache holds only the edited layer.
    """
    width, height = canvas_size(scaled)
    canvas = Image.new("RGBA", (width, height), BASE_RGBA)
    count = sum(visible)
    if count == 0:
        return canvas
    alpha = 1.0 / count
    for index, (im, on) in enumerate(zip(scaled, visible)):
        if not on:
            continue
        transform = (transforms[index] if transforms is not None
                     else LayerTransform())
        if cache is not None and folder is not None:
            layer = transformed_for(folder, index, im, transform,
                                    (width, height), cache)
        else:
            layer = transformed(im, transform, (width, height))
        canvas.alpha_composite(alpha_scale(layer, alpha), (0, 0))
    return canvas


def caption(index: int, total: int, faction: str, name: str,
            visible: tuple[bool, ...], selected: int = 0,
            transform: LayerTransform | None = None,
            zoom: float = VIEW_FIT) -> str:
    """Format the status caption, e.g. ``... c0+*c3*+c6 @ 33%  edit=c3 ...``.

    ``zoom`` is the virtual view zoom; it only appears while zoomed in.
    """
    labels = "+".join(
        f"*{layer}*" if i == selected else layer
        for i, (layer, on) in enumerate(zip(LABELS, visible)) if on
    ) or "none"
    if transform is None:
        transform = LayerTransform()
    count = sum(visible)
    percent = fmt_ratio(100 / count if count else 0)
    where = f"{faction} / {name}" if faction else name
    text = (f"{index + 1}/{total}  {where}  {labels} @ {percent}%"
            f"  edit={LABELS[selected]} dx={transform.dx:+.1f}"
            f" dy={transform.dy:+.1f} s={transform.scale:.7f}")
    if zoom != VIEW_FIT:
        text += f"  zoom={zoom:g}x"
    return text


def frame_for(folder: Path, visible: tuple[bool, ...],
              cache: dict[Path, tuple[Image.Image, ...]],
              transforms: list[LayerTransform] | None = None,
              transform_cache: dict[tuple[object, ...], Image.Image] | None = None
              ) -> Image.Image:
    """Compose one character, keeping its scaled layers in a small LRU-ish cache."""
    if folder not in cache:
        cache[folder] = load_scaled(folder)
        while len(cache) > CACHE_LIMIT:
            del cache[next(iter(cache))]
    return compose(cache[folder], visible, transforms, folder, transform_cache)


def load_gpu_backend(required: bool = False) -> ModuleType | None:
    """Import the GPU backend, or warn and return ``None`` when unavailable."""
    try:
        import gpu_layer_renderer
    except (ImportError, OSError) as exc:
        stream = sys.stderr
        level = "error" if required else "note"
        print(f"{level}: GPU backend unavailable ({exc})", file=stream)
        if not required:
            print("note: using the PIL renderer", file=stream)
        return None
    return gpu_layer_renderer


def module_version(name: str) -> str:
    """Return an already imported module's ``__version__``, or ``"unknown"``."""
    module = sys.modules.get(name)
    version = getattr(module, "__version__", None) if module else None
    return str(version) if version else "unknown"


def renderer_line(gpu: ModuleType | None, gpu_mode: str,
                  active: bool) -> str:
    """Describe the renderer actually in use, with the backend versions."""
    if gpu is not None and active:
        return (f"renderer: GPU (moderngl {module_version('moderngl')},"
                f" glfw {module_version('glfw')})")
    reason = "--gpu off" if gpu_mode == "off" else "fallback"
    return f"renderer: PIL ({reason})"


def probe_line(seconds: float, state: dict[str, int],
               changed: set[str]) -> str:
    """Format one ``--probe-input`` line, listing only the changed keys."""
    tokens = [f"{name}={state[name]}" for name, _key in PROBE_KEYS
              if name in changed]
    tokens += [f"ctrl={state['ctrl']}", f"shift={state['shift']}",
               f"focus={state['focus']}"]
    return f"t={seconds:.2f} " + " ".join(tokens)


def gpu_draws(gpu: ModuleType, textures: tuple[Any, ...],
              transforms: list[LayerTransform],
              visible: tuple[bool, ...]) -> list[Any]:
    """Build the per-layer draw list at ``1/count`` alpha, skipping hidden layers."""
    count = sum(visible)
    alpha = 1.0 / count if count else 0.0
    return [
        gpu.LayerDraw(texture=texture,
                      pos=(MARGIN + transform.dx, MARGIN + transform.dy),
                      scale=transform.scale, alpha=alpha)
        for texture, transform, on in zip(textures, transforms, visible) if on
    ]


def gpu_frame_for(gpu: ModuleType, folder: Path,
                  visible: tuple[bool, ...],
                  transforms: list[LayerTransform] | None = None,
                  zoom: float = VIEW_FIT,
                  anchor: tuple[float, float] | None = None
                  ) -> Image.Image:
    """Render one character's frame offscreen and return a top-down RGBA image.

    ``zoom``/``anchor`` apply the same virtual view as ``C`` in the viewer;
    at ``VIEW_FIT`` the anchor is ignored and the frame is the plain fit.
    """
    scaled = load_scaled(folder)
    size = canvas_size(scaled)
    view = None
    if zoom != VIEW_FIT:
        cx, cy = anchor or (size[0] / 2.0, size[1] / 2.0)
        view = (cx, cy, zoom)
    renderer = gpu.GpuRenderer.offscreen(*size)
    try:
        textures = tuple(renderer.upload((folder, index), layer)
                         for index, layer in enumerate(scaled))
        renderer.draw(gpu_draws(gpu, textures,
                                transforms or default_transforms(), visible),
                      canvas=size, view=view)
        return renderer.read()
    finally:
        renderer.close()


def mean_abs_difference(a: Image.Image, b: Image.Image) -> float:
    """Mean absolute RGB difference between two images, in ``0..1`` units."""
    diff = ImageChops.difference(a.convert("RGB"), b.convert("RGB"))
    total = 0
    for index in range(3):
        histogram = diff.getchannel(index).histogram()
        total += sum(value * count for value, count in enumerate(histogram))
    return total / (a.width * a.height * 3 * 255)


def fit_layer(im: Image.Image, size: tuple[int, int],
              border: int) -> Image.Image:
    """Scale ``im`` into ``size``, leaving a transparent ``border`` around it."""
    width, height = size
    inner = (width - 2 * border, height - 2 * border)
    ratio = min(inner[0] / im.width, inner[1] / im.height)
    target = (max(1, round(im.width * ratio)), max(1, round(im.height * ratio)))
    canvas = Image.new("RGBA", size, (0, 0, 0, 0))
    canvas.paste(im.convert("RGBA").resize(target, Image.Resampling.LANCZOS),
                 (border + (inner[0] - target[0]) // 2,
                  border + (inner[1] - target[1]) // 2))
    return canvas


def resolve(characters: list[tuple[tuple[str, str], Path]],
            start: str | None) -> int:
    """Find the first character matching ``start`` by name or ``faction/name``."""
    if start is None:
        return 0
    wanted = start.casefold()
    for index, ((faction, name), _folder) in enumerate(characters):
        if wanted in (f"{faction}/{name}".casefold(), name.casefold()):
            return index
    print(f"warning: no character matches {start!r}; starting at the first one",
          file=sys.stderr)
    return 0


def relative_layer_path(input_dir: Path | None, folder: Path,
                        index: int) -> str:
    """Return ``<faction>/<character>/image-cN.png`` relative to ``--input``."""
    path = folder / LAYERS[index]
    if input_dir is not None:
        try:
            return path.relative_to(input_dir).as_posix()
        except ValueError:
            pass
    return path.as_posix()


def fmt_float(value: float) -> str:
    """Format a float for TOML with enough precision to round-trip (``%.9g``)."""
    if value == 0.0:
        value = 0.0  # fold -0.0 so identical transforms always print the same
    text = f"{value:.9g}"
    if not any(char in text for char in ".eE"):
        text += ".0"  # keep TOML type float even for whole numbers such as 2
    return text


def transform_entries(transforms: dict[Path, list[LayerTransform]],
                      input_dir: Path | None,
                      include_identity: bool = False
                      ) -> list[tuple[str, LayerTransform]]:
    """Flatten the per-folder transforms into path-sorted ``(path, transform)``."""
    entries: list[tuple[str, LayerTransform]] = []
    for folder, layer_transforms in transforms.items():
        for index, transform in enumerate(layer_transforms):
            if not include_identity and transform.is_identity:
                continue
            entries.append(
                (relative_layer_path(input_dir, folder, index), transform))
    entries.sort(key=lambda entry: entry[0])
    return entries


def alignment_text(entries: list[tuple[str, LayerTransform]]) -> str:
    """Render the path-sorted ``[[layer]]`` TOML document."""
    lines = [
        "# Sub-pixel layer alignment saved by scripts/layer_viewer.py.",
        "# Offsets are in output pixels; scale is a multiplier.",
    ]
    for path, transform in entries:
        lines += [
            "",
            "[[layer]]",
            f"path = {toml_str(path)}",
            f"dx = {fmt_float(transform.dx)}",
            f"dy = {fmt_float(transform.dy)}",
            f"scale = {fmt_float(transform.scale)}",
        ]
    return "\n".join(lines) + "\n"


def write_alignment(path: Path,
                    entries: list[tuple[str, LayerTransform]]) -> None:
    """Write the alignment TOML atomically via a sibling ``.tmp`` and replace."""
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_text(alignment_text(entries), encoding="utf-8")
    os.replace(temporary, path)


def load_alignment(path: Path,
                   characters: list[tuple[tuple[str, str], Path]],
                   input_dir: Path | None
                   ) -> dict[Path, list[LayerTransform]]:
    """Load saved transforms keyed by folder, warning about unknown layer paths."""
    transforms: dict[Path, list[LayerTransform]] = {}
    if not path.exists():
        return transforms
    lookup: dict[str, tuple[Path, int]] = {}
    for _label, folder in characters:
        for index in range(len(LAYERS)):
            lookup[relative_layer_path(input_dir, folder, index)] = (folder, index)
    try:
        data = tomllib.loads(path.read_text(encoding="utf-8"))
    except (OSError, tomllib.TOMLDecodeError) as exc:
        print(f"warning: cannot read {path}: {exc}", file=sys.stderr)
        return transforms
    layer_entries = data.get("layer", [])
    if not isinstance(layer_entries, list):
        print(f"warning: ignoring malformed layer table in {path}",
              file=sys.stderr)
        layer_entries = []
    loaded = 0
    for entry in layer_entries:
        relative = entry.get("path") if isinstance(entry, dict) else None
        target = lookup.get(relative) if isinstance(relative, str) else None
        if target is None:
            print(f"warning: unknown layer path in {path}: {relative!r}",
                  file=sys.stderr)
            continue
        try:
            transform = LayerTransform(dx=float(entry.get("dx", 0.0)),
                                       dy=float(entry.get("dy", 0.0)),
                                       scale=float(entry.get("scale", 1.0)))
        except (TypeError, ValueError):
            print(f"warning: bad numbers for {relative} in {path}",
                  file=sys.stderr)
            continue
        folder, index = target
        transforms.setdefault(folder, default_transforms())[index] = transform
        loaded += 1
    print(f"loaded {loaded} layer transform(s) from {path}")
    return transforms


def differing_pixels(a: Image.Image, b: Image.Image) -> int:
    """Count pixels whose RGB channels differ between two RGBA images."""
    diff = ImageChops.difference(a.convert("RGB"), b.convert("RGB")).convert("L")
    return sum(count for value, count in enumerate(diff.histogram()) if value)


def parse_point(text: str) -> tuple[float, float]:
    """Parse ``X,Y`` into a float pair, for ``--zoom-at``."""
    parts = text.split(",")
    if len(parts) != 2:
        raise argparse.ArgumentTypeError(f"expected X,Y: {text!r}")
    try:
        return float(parts[0]), float(parts[1])
    except ValueError:
        raise argparse.ArgumentTypeError(f"expected X,Y: {text!r}") from None


def view_state(viewer: Any) -> tuple[Any, ...]:
    """Snapshot the state :func:`apply_key` may change, to detect a real edit."""
    try:
        transforms: Any = viewer.current()
    except (AttributeError, TypeError):
        transforms = getattr(viewer, "transforms", ())
    return (
        getattr(viewer, "selected", None),
        tuple(getattr(viewer, "visible", ())),
        tuple((transform.dx, transform.dy, transform.scale)
              for transform in transforms),
    )


def apply_key(viewer: Any, key: int, control: bool, shift: bool,
              anchor: tuple[float, float] | None = None) -> bool:
    """Apply one key press edge; return ``True`` when the view changed.

    ``viewer`` only needs the edit API shared by :class:`Viewer` and
    :class:`GpuViewer` (``current``, ``select``, ``toggle``, ``nudge``,
    ``zoom``, ``reset_selected``, ``reset_all``, ``save``, ``quit``), so the
    dispatch can be exercised without a window or a GL context.

    ``C`` toggles the virtual view zoom between ``VIEW_FIT`` and ``VIEW_ZOOM``
    without touching any transform: ``anchor`` is the canvas point to keep
    under the pointer, and when it is omitted ``viewer.cursor_canvas()``
    supplies it (both viewers fall back to the canvas centre).
    """
    before = view_state(viewer)
    if key in KEY_DIGITS:
        if control:
            viewer.select(KEY_DIGITS[key])
        else:
            viewer.toggle(KEY_DIGITS[key])
            return True
    elif key in KEY_ARROWS:
        if control and shift:
            step = NUDGE_EXTRA
        elif shift:
            step = NUDGE_COARSE
        else:
            step = NUDGE_FINE
        sx, sy = KEY_ARROWS[key]
        viewer.nudge(sx * step, sy * step)
    elif key == KEY_C:
        if anchor is None:
            cursor_canvas = getattr(viewer, "cursor_canvas", None)
            anchor = cursor_canvas() if cursor_canvas is not None else None
        if anchor is not None:
            viewer.view_anchor = (float(anchor[0]), float(anchor[1]))
        viewer.view_zoom = (VIEW_FIT if getattr(viewer, "view_zoom", VIEW_FIT)
                            != VIEW_FIT else VIEW_ZOOM)
        redraw = getattr(viewer, "redraw", None)
        if redraw is not None:
            redraw()
        return True
    elif key == KEY_R:
        if control:
            viewer.reset_all()
        else:
            viewer.reset_selected()
    elif key == KEY_S and control:
        viewer.save(include_identity=shift)
        return False
    elif key in (KEY_9, KEY_ESCAPE):
        viewer.quit()
        return True
    return view_state(viewer) != before


def wheel_zoom(viewer: Any, yoffset: float, shift: bool) -> bool:
    """Fold wheel motion into whole notches and zoom; ``True`` when scaled.

    One notch is ``ZOOM_FINE`` (``ZOOM_COARSE`` with Shift), as in the Tk
    viewer; fractional trackpad deltas accumulate in ``viewer.wheel``.
    """
    if not yoffset:
        return False
    step = ZOOM_COARSE if shift else ZOOM_FINE
    total = getattr(viewer, "wheel", 0.0) + yoffset
    notches = 0
    while total >= 1.0:
        total -= 1.0
        notches += 1
    while total <= -1.0:
        total += 1.0
        notches -= 1
    viewer.wheel = total
    if not notches:
        return False
    viewer.zoom(step ** notches)
    return True


class Viewer:
    """Thin Tk shell; all imaging happens in the module-level functions."""

    def __init__(self, characters: list[tuple[tuple[str, str], Path]],
                 start: str | None = None, input_dir: Path | None = None,
                 alignment: Path = DEFAULT_ALIGNMENT) -> None:
        self.characters = characters
        self.index = resolve(characters, start)
        self.input_dir = input_dir
        self.alignment = alignment
        self.visible = list(ALL_VISIBLE)
        self.selected = 1  # c3, the reveal layer, is edited first
        self.view_zoom = VIEW_FIT
        self.view_anchor: tuple[float, float] | None = None
        self.frame_size = (1, 1)
        self.transforms = load_alignment(alignment, characters, input_dir)
        self.cache: dict[Path, tuple[Image.Image, ...]] = {}
        self.transform_cache: dict[tuple[object, ...], Image.Image] = {}
        self.photo: ImageTk.PhotoImage | None = None

        self.root = tk.Tk()
        self.root.title("layer viewer")
        self.label = tk.Label(self.root, bd=0, compound="bottom")
        self.label.pack()
        self.root.protocol("WM_DELETE_WINDOW", self.root.destroy)
        for key, i in TOGGLE_KEYS.items():
            self.root.bind(f"<Key-{key}>", lambda _event, i=i: self.toggle(i))
        for i in range(len(LAYERS)):
            digit = str(i + 1)
            for pattern in (f"<Control-Key-{digit}>", f"<Control-{digit}>"):
                self.root.bind(pattern, lambda _event, i=i: self.select(i))
        for name, (sx, sy) in ARROWS.items():
            self.root.bind(f"<{name}>",
                           lambda _event, sx=sx, sy=sy:
                           self.nudge(sx * NUDGE_FINE, sy * NUDGE_FINE))
            self.root.bind(f"<Shift-{name}>",
                           lambda _event, sx=sx, sy=sy:
                           self.nudge(sx * NUDGE_COARSE, sy * NUDGE_COARSE))
            self.root.bind(f"<Control-Shift-{name}>",
                           lambda _event, sx=sx, sy=sy:
                           self.nudge(sx * NUDGE_EXTRA, sy * NUDGE_EXTRA))
        for pattern, coarse in (
                ("<MouseWheel>", False), ("<Shift-MouseWheel>", True),
                ("<Button-4>", False), ("<Shift-Button-4>", True),
                ("<Button-5>", False), ("<Shift-Button-5>", True)):
            self.root.bind(pattern,
                           lambda event, coarse=coarse:
                           self.on_wheel(event, coarse))
        self.root.bind("<Key-r>", lambda _event: self.reset_selected())
        self.root.bind("<Key-R>", lambda _event: self.reset_selected())
        for pattern in ("<Key-c>", "<Key-C>"):
            self.root.bind(pattern,
                           lambda _event: apply_key(self, KEY_C, False, False))
        self.root.bind("<Control-Key-r>", lambda _event: self.reset_all())
        self.root.bind("<Control-r>", lambda _event: self.reset_all())
        for pattern, include_identity in (
                ("<Control-Key-s>", False), ("<Control-s>", False),
                ("<Control-Shift-Key-s>", True), ("<Control-Shift-s>", True),
                ("<Control-Shift-Key-S>", True), ("<Control-Shift-S>", True)):
            self.root.bind(pattern,
                           lambda _event, all_layers=include_identity:
                           self.save(all_layers))
        self.root.bind("<Button-1>", lambda _event: self.advance(+1))
        self.root.bind("<Button-3>", lambda _event: self.advance(-1))
        self.root.focus_force()
        self.redraw()
        self.root.mainloop()

    def current(self) -> list[LayerTransform]:
        """Return this character's transforms, creating identities on first use."""
        _label, folder = self.characters[self.index]
        return self.transforms.setdefault(folder, default_transforms())

    def redraw(self) -> None:
        (faction, name), folder = self.characters[self.index]
        visible = tuple(self.visible)
        transforms = self.current()
        frame = frame_for(folder, visible, self.cache, transforms,
                          self.transform_cache)
        self.frame_size = frame.size
        im = view_frame(frame, self.view_zoom, self.view_anchor)
        self.photo = ImageTk.PhotoImage(im)
        self.label.configure(
            image=self.photo,
            text=caption(self.index, len(self.characters), faction, name,
                         visible, self.selected, transforms[self.selected],
                         self.view_zoom),
        )
        title = f"{faction} / {name}" if faction else name
        if self.view_zoom != VIEW_FIT:
            title += f"  zoom={self.view_zoom:g}x"
        self.root.title(title)

    def cursor_canvas(self) -> tuple[float, float]:
        """Return the canvas point under the pointer, or the canvas centre."""
        width, height = self.frame_size
        centre = (width / 2.0, height / 2.0)
        try:
            pointer_x, pointer_y = self.root.winfo_pointerxy()
            x = pointer_x - self.label.winfo_rootx()
            y = pointer_y - self.label.winfo_rooty()
        except tk.TclError:
            return centre
        if not (0 <= x < width and 0 <= y < height):
            return centre
        anchor = self.view_anchor or centre
        return canvas_at(width, height, width, height, anchor[0], anchor[1],
                         self.view_zoom, float(x), float(y))

    def toggle(self, i: int) -> None:
        self.visible[i] = not self.visible[i]
        self.redraw()

    def select(self, i: int) -> None:
        if i != self.selected:
            self.selected = i
            self.redraw()

    def nudge(self, ddx: float, ddy: float) -> None:
        transform = self.current()[self.selected]
        transform.dx = max(-OFFSET_LIMIT, min(OFFSET_LIMIT,
                                              transform.dx + ddx))
        transform.dy = max(-OFFSET_LIMIT, min(OFFSET_LIMIT,
                                              transform.dy + ddy))
        self.redraw()

    def on_wheel(self, event: tk.Event, coarse: bool = False) -> None:
        up = getattr(event, "delta", 0) > 0 or getattr(event, "num", 0) == 4
        step = ZOOM_COARSE if coarse else ZOOM_FINE
        self.zoom(step if up else 1.0 / step)

    def zoom(self, factor: float) -> None:
        transform = self.current()[self.selected]
        transform.scale = max(SCALE_MIN, min(SCALE_MAX,
                                             transform.scale * factor))
        self.redraw()

    def reset_selected(self) -> None:
        self.current()[self.selected] = LayerTransform()
        self.redraw()

    def reset_all(self) -> None:
        _label, folder = self.characters[self.index]
        self.transforms[folder] = default_transforms()
        self.redraw()

    def save(self, include_identity: bool = False) -> None:
        entries = transform_entries(self.transforms, self.input_dir,
                                    include_identity)
        try:
            write_alignment(self.alignment, entries)
        except OSError as exc:
            print(f"error: cannot write {self.alignment}: {exc}",
                  file=sys.stderr)
            return
        noun = "entry" if len(entries) == 1 else "entries"
        print(f"wrote {self.alignment} ({len(entries)} {noun})")

    def advance(self, delta: int) -> None:
        for _ in range(len(self.characters)):
            self.index = (self.index + delta) % len(self.characters)
            try:
                self.redraw()
                return
            except (OSError, ValueError) as exc:
                _label, folder = self.characters[self.index]
                print(f"warning: cannot read {folder}: {exc}", file=sys.stderr)
        print("error: no character could be shown", file=sys.stderr)
        self.root.destroy()


class GpuViewer:
    """glfw window shell; every frame is one GPU draw over cached textures."""

    def __init__(self, gpu: ModuleType,
                 characters: list[tuple[tuple[str, str], Path]],
                 start: str | None = None, input_dir: Path | None = None,
                 alignment: Path = DEFAULT_ALIGNMENT,
                 debug: bool = False,
                 probe_seconds: float | None = None) -> None:
        import glfw  # only needed when the GPU backend is importable

        self.glfw = glfw
        self.gpu = gpu
        self.characters = characters
        self.index = resolve(characters, start)
        self.input_dir = input_dir
        self.alignment = alignment
        self.debug = debug
        self.visible = list(ALL_VISIBLE)
        self.selected = 1  # c3, the reveal layer, is edited first
        self.transforms = load_alignment(alignment, characters, input_dir)
        self.scaled: OrderedDict[Path, tuple[Image.Image, ...]] = OrderedDict()
        self.textures: OrderedDict[Path, tuple[Any, ...]] = OrderedDict()
        self.digits = dict(KEY_DIGITS)
        self.arrows = dict(KEY_ARROWS)
        self.wheel = 0.0
        self.view_zoom = VIEW_FIT
        self.view_anchor: tuple[float, float] | None = None
        self.running = True
        # The viewer owns character-cache eviction (GPU_CHARACTER_CACHE folders).
        # The renderer's own limit must be a backstop only: switching characters
        # transiently holds one extra folder's textures, and letting the renderer
        # evict there would release a texture the viewer still hands to draw().
        self.renderer = gpu.GpuRenderer(
            *GPU_WINDOW_SIZE, title="layer viewer",
            cache_limit=len(LAYERS) * (GPU_CHARACTER_CACHE + 1),
        )
        window = self.renderer.window
        self.focused = bool(glfw.get_window_attrib(window, glfw.FOCUSED))
        # Keys are polled in ``run`` (press edges plus arrow auto-repeat), so no
        # key callback is registered; only the pointer and focus callbacks are.
        glfw.set_mouse_button_callback(window, self.on_mouse_button)
        glfw.set_scroll_callback(window, self.on_scroll)
        glfw.set_framebuffer_size_callback(window, self.on_resize)
        glfw.set_window_focus_callback(window, self.on_focus)
        print(INPUT_HINT)
        if not self.focused:
            print("note: window not focused — click it, or keys go to the "
                  "terminal")
        self.redraw()
        if probe_seconds is not None:
            self.run_probe(probe_seconds)
        else:
            self.run()

    def current(self) -> list[LayerTransform]:
        """Return this character's transforms, creating identities on first use."""
        _label, folder = self.characters[self.index]
        return self.transforms.setdefault(folder, default_transforms())

    def layers_for(self, folder: Path) -> tuple[Image.Image, ...]:
        """Return the scaled layers, keeping the last two characters cached."""
        cached = self.scaled.get(folder)
        if cached is not None:
            self.scaled.move_to_end(folder)
            return cached
        layers = load_scaled(folder)
        self.scaled[folder] = layers
        while len(self.scaled) > GPU_CHARACTER_CACHE:
            self.scaled.popitem(last=False)
        return layers

    def textures_for(self, folder: Path) -> tuple[Any, ...]:
        """Upload each layer once per character, keeping two characters cached."""
        cached = self.textures.get(folder)
        if cached is not None:
            self.textures.move_to_end(folder)
            return cached
        textures = tuple(
            self.renderer.upload((folder, index), layer)
            for index, layer in enumerate(self.layers_for(folder))
        )
        self.textures[folder] = textures
        while len(self.textures) > GPU_CHARACTER_CACHE:
            dropped, old = self.textures.popitem(last=False)
            for index in range(len(old)):
                self.renderer.release((dropped, index))
        return textures

    def redraw(self) -> None:
        _label, folder = self.characters[self.index]
        visible = tuple(self.visible)
        transforms = self.current()
        textures = self.textures_for(folder)
        size = canvas_size(self.layers_for(folder))
        view = None
        if self.view_zoom != VIEW_FIT:
            cx, cy = self.view_anchor or (size[0] / 2.0, size[1] / 2.0)
            view = (cx, cy, self.view_zoom)
        self.renderer.draw(gpu_draws(self.gpu, textures, transforms, visible),
                           canvas=size, view=view)
        self.apply_title()

    def cursor_canvas(self) -> tuple[float, float]:
        """Return the canvas point under the pointer, or the canvas centre.

        The pointer is mapped through the *current* view, so pressing ``C``
        again while zoomed anchors on whatever the pointer shows right now.
        """
        glfw = self.glfw
        window = self.renderer.window
        _label, folder = self.characters[self.index]
        width, height = canvas_size(self.layers_for(folder))
        centre = (width / 2.0, height / 2.0)
        window_w, window_h = glfw.get_window_size(window)
        if window_w <= 0 or window_h <= 0:
            return centre
        x, y = glfw.get_cursor_pos(window)
        if not (0.0 <= x < window_w and 0.0 <= y < window_h):
            return centre  # pointer outside the window: zoom about the centre
        frame_w, frame_h = self.renderer.width, self.renderer.height
        frame_x = x * frame_w / window_w
        frame_y = y * frame_h / window_h
        anchor = self.view_anchor or centre
        return canvas_at(frame_w, frame_h, width, height, anchor[0], anchor[1],
                         self.view_zoom, frame_x, frame_y)

    def apply_title(self) -> None:
        """Re-apply the caption title, prefixed with the current focus state."""
        (faction, name), _folder = self.characters[self.index]
        transforms = self.current()
        self.glfw.set_window_title(
            self.renderer.window,
            f"{FOCUS_TITLES[self.focused]} "
            + caption(self.index, len(self.characters), faction, name,
                      tuple(self.visible), self.selected,
                      transforms[self.selected], self.view_zoom))

    def toggle(self, i: int) -> None:
        self.visible[i] = not self.visible[i]
        self.redraw()

    def select(self, i: int) -> None:
        if i != self.selected:
            self.selected = i
            self.redraw()

    def nudge(self, ddx: float, ddy: float) -> None:
        transform = self.current()[self.selected]
        transform.dx = max(-OFFSET_LIMIT, min(OFFSET_LIMIT,
                                              transform.dx + ddx))
        transform.dy = max(-OFFSET_LIMIT, min(OFFSET_LIMIT,
                                              transform.dy + ddy))
        self.redraw()

    def zoom(self, factor: float) -> None:
        transform = self.current()[self.selected]
        transform.scale = max(SCALE_MIN, min(SCALE_MAX,
                                             transform.scale * factor))
        self.redraw()

    def reset_selected(self) -> None:
        self.current()[self.selected] = LayerTransform()
        self.redraw()

    def reset_all(self) -> None:
        _label, folder = self.characters[self.index]
        self.transforms[folder] = default_transforms()
        self.redraw()

    def save(self, include_identity: bool = False) -> None:
        entries = transform_entries(self.transforms, self.input_dir,
                                    include_identity)
        try:
            write_alignment(self.alignment, entries)
        except OSError as exc:
            print(f"error: cannot write {self.alignment}: {exc}",
                  file=sys.stderr)
            return
        noun = "entry" if len(entries) == 1 else "entries"
        print(f"wrote {self.alignment} ({len(entries)} {noun})")

    def advance(self, delta: int) -> None:
        for _ in range(len(self.characters)):
            self.index = (self.index + delta) % len(self.characters)
            try:
                self.redraw()
                return
            except (OSError, ValueError) as exc:
                _label, folder = self.characters[self.index]
                print(f"warning: cannot read {folder}: {exc}", file=sys.stderr)
        print("error: no character could be shown", file=sys.stderr)
        self.quit()

    def handle_edge(self, key: int, control: bool, shift: bool) -> bool:
        """Dispatch exactly one key press edge, echoing it under ``--gpu-debug``."""
        selected = self.current()[self.selected]
        origin = (selected.dx, selected.dy, selected.scale)
        changed = apply_key(self, key, control, shift)
        if self.debug:
            transform = self.current()[self.selected]
            visible = "+".join(layer for layer, on in zip(LABELS, self.visible)
                               if on) or "none"
            print(f"key={key} ctrl={int(control)} shift={int(shift)}"
                  f" -> dx={transform.dx - origin[0]:+.1f}"
                  f" dy={transform.dy - origin[1]:+.1f}"
                  f" dscale={transform.scale - origin[2]:+.7f}"
                  f" | edit={LABELS[self.selected]}"
                  f" dx={transform.dx:+.1f} dy={transform.dy:+.1f}"
                  f" s={transform.scale:.7f} visible={visible}"
                  f" changed={int(changed)}", flush=True)
        return changed

    def on_key(self, _window: Any, key: int, _scancode: int, action: int,
               mods: int) -> None:
        """glfw-style key callback; ``run`` polls instead, so this is unused.

        Kept because it is the thin adapter :func:`apply_key` needs, and it is
        never registered on the window, so a key can never apply twice.
        """
        glfw = self.glfw
        if action not in (glfw.PRESS, glfw.REPEAT):
            return
        self.handle_edge(key, bool(mods & glfw.MOD_CONTROL),
                         bool(mods & glfw.MOD_SHIFT))

    def modifier_down(self, *keys: int) -> bool:
        """True when any of the given modifier keys is physically held."""
        glfw = self.glfw
        window = self.renderer.window
        return any(glfw.get_key(window, key) == glfw.PRESS for key in keys)

    def on_mouse_button(self, _window: Any, button: int, action: int,
                        _mods: int) -> None:
        glfw = self.glfw
        if action != glfw.PRESS:
            return
        if button == glfw.MOUSE_BUTTON_LEFT:
            self.advance(+1)
        elif button == glfw.MOUSE_BUTTON_RIGHT:
            self.advance(-1)

    def on_scroll(self, window: Any, _xoffset: float,
                  yoffset: float) -> None:
        """One notch is ``1.000001`` (``1.00001`` with Shift), as in Tk."""
        glfw = self.glfw
        shift = (glfw.get_key(window, glfw.KEY_LEFT_SHIFT) == glfw.PRESS
                 or glfw.get_key(window, glfw.KEY_RIGHT_SHIFT) == glfw.PRESS)
        wheel_zoom(self, yoffset, shift)

    def on_resize(self, _window: Any, width: int, height: int) -> None:
        if width <= 0 or height <= 0:
            return
        self.renderer.resize(width, height)
        self.redraw()

    def on_focus(self, _window: Any, focused: int) -> None:
        """Track keyboard focus so the title and the probe stay accurate."""
        self.focused = bool(focused)
        self.apply_title()

    def quit(self) -> None:
        self.running = False
        self.glfw.set_window_should_close(self.renderer.window, True)

    def run(self) -> None:
        """Poll input press edges until the window closes, then free GL.

        Blocking ``wait_events`` only delivered whatever the OS had queued
        between two draws, which lost arrow presses.  Polling the key state
        every ``INPUT_POLL_SECONDS`` and dispatching on the released -> pressed
        edge keeps every press, and the arrows auto-repeat from a held key:
        ``ARROW_REPEAT_DELAY`` before the first repeat, then
        ``ARROW_REPEAT_INTERVAL``.
        """
        glfw = self.glfw
        window = self.renderer.window
        keys = tuple(self.digits) + tuple(self.arrows) + (
            KEY_R, KEY_S, KEY_C, KEY_9, KEY_ESCAPE)
        pressed = dict.fromkeys(keys, False)
        repeat_at: dict[int, float] = {}
        glfw.focus_window(window)
        try:
            while self.running and not glfw.window_should_close(window):
                glfw.wait_events_timeout(INPUT_POLL_SECONDS)
                now = time.perf_counter()
                control = self.modifier_down(glfw.KEY_LEFT_CONTROL,
                                             glfw.KEY_RIGHT_CONTROL)
                shift = self.modifier_down(glfw.KEY_LEFT_SHIFT,
                                           glfw.KEY_RIGHT_SHIFT)
                for key in keys:
                    if glfw.get_key(window, key) != glfw.PRESS:
                        pressed[key] = False
                        repeat_at.pop(key, None)
                        continue
                    if not pressed[key]:
                        pressed[key] = True
                        self.handle_edge(key, control, shift)
                        if key in self.arrows:
                            repeat_at[key] = now + ARROW_REPEAT_DELAY
                        if not self.running:
                            break
                        continue
                    due = repeat_at.get(key)
                    if due is not None and now >= due:
                        self.handle_edge(key, control, shift)
                        repeat_at[key] = now + ARROW_REPEAT_INTERVAL
                        if not self.running:
                            break
        finally:
            self.renderer.close()

    def probe_state(self) -> dict[str, int]:
        """Snapshot the probe keys, the modifiers and the focus flag."""
        glfw = self.glfw
        window = self.renderer.window
        state = {name: int(glfw.get_key(window, key) == glfw.PRESS)
                 for name, key in PROBE_KEYS}
        state["ctrl"] = int(self.modifier_down(glfw.KEY_LEFT_CONTROL,
                                               glfw.KEY_RIGHT_CONTROL))
        state["shift"] = int(self.modifier_down(glfw.KEY_LEFT_SHIFT,
                                                glfw.KEY_RIGHT_SHIFT))
        state["focus"] = int(self.focused)
        return state

    def run_probe(self, seconds: float) -> None:
        """Print key/focus transitions for ``seconds``, then close the window.

        Same poll cadence as :meth:`run`, but releases are reported too and an
        arrow press also prints the transform it produced, which makes a focus
        problem visible without changing any binding.
        """
        glfw = self.glfw
        window = self.renderer.window
        glfw.focus_window(window)
        started = time.perf_counter()
        previous = self.probe_state()
        print(probe_line(0.0, previous, set(previous)), flush=True)
        last_focus = previous["focus"]
        try:
            while (time.perf_counter() - started < seconds
                   and not glfw.window_should_close(window)):
                glfw.wait_events_timeout(INPUT_POLL_SECONDS)
                elapsed = time.perf_counter() - started
                current = self.probe_state()
                if current["focus"] != last_focus:
                    last_focus = current["focus"]
                    print(f"t={elapsed:.2f} focus={last_focus}", flush=True)
                changed = {name for name, _key in PROBE_KEYS
                           if current[name] != previous[name]}
                if changed:
                    print(probe_line(elapsed, current, changed), flush=True)
                control = bool(current["ctrl"])
                shift = bool(current["shift"])
                for name, key in PROBE_KEYS:
                    if not current[name] or previous[name]:
                        continue
                    transform = self.current()[self.selected]
                    origin = (transform.dx, transform.dy)
                    self.handle_edge(key, control, shift)
                    if key in PROBE_ARROWS:
                        after = self.current()[self.selected]
                        print(f"    arrow {name}"
                              f" dx={after.dx:.1f} dy={after.dy:.1f}"
                              f" delta=({after.dx - origin[0]:+.1f},"
                              f" {after.dy - origin[1]:+.1f})"
                              f" edit={LABELS[self.selected]}", flush=True)
                    if not self.running:
                        break
                previous = current
                if not self.running:
                    break
        finally:
            self.renderer.close()


class StubViewer:
    """Window-free viewer exposing the :func:`apply_key` edit API for tests."""

    def __init__(self) -> None:
        self.selected = 1
        self.visible = list(ALL_VISIBLE)
        self.wheel = 0.0
        self.view_zoom = VIEW_FIT
        self.view_anchor: tuple[float, float] | None = None
        self.transforms = default_transforms()
        self.quit_called = False
        self.saved: list[bool] = []

    def current(self) -> list[LayerTransform]:
        return self.transforms

    def toggle(self, i: int) -> None:
        self.visible[i] = not self.visible[i]

    def select(self, i: int) -> None:
        self.selected = i

    def nudge(self, ddx: float, ddy: float) -> None:
        transform = self.transforms[self.selected]
        transform.dx = max(-OFFSET_LIMIT, min(OFFSET_LIMIT,
                                              transform.dx + ddx))
        transform.dy = max(-OFFSET_LIMIT, min(OFFSET_LIMIT,
                                              transform.dy + ddy))

    def zoom(self, factor: float) -> None:
        transform = self.transforms[self.selected]
        transform.scale = max(SCALE_MIN, min(SCALE_MAX,
                                             transform.scale * factor))

    def reset_selected(self) -> None:
        self.transforms[self.selected] = LayerTransform()

    def reset_all(self) -> None:
        self.transforms = default_transforms()

    def save(self, include_identity: bool = False) -> None:
        self.saved.append(include_identity)

    def quit(self) -> None:
        self.quit_called = True


def input_selftest(check: Callable[[str, bool, str], None]) -> None:
    """Prove the key/wheel dispatch on :class:`StubViewer`, with no GL context."""
    def fresh() -> StubViewer:
        return StubViewer()

    def selected(viewer: StubViewer) -> LayerTransform:
        return viewer.transforms[viewer.selected]

    viewer = fresh()
    changed = apply_key(viewer, KEY_LEFT, False, False)
    check("Left nudges selected layer by exactly -0.1 px",
          changed and selected(viewer).dx == -0.1,
          f"dx={selected(viewer).dx!r}")

    viewer = fresh()
    apply_key(viewer, KEY_LEFT, False, True)
    check("Shift+Left nudges by exactly -1.0 px",
          selected(viewer).dx == -1.0, f"dx={selected(viewer).dx!r}")

    viewer = fresh()
    apply_key(viewer, KEY_RIGHT, False, False)
    check("Right nudges by +0.1 px", selected(viewer).dx == 0.1,
          f"dx={selected(viewer).dx!r}")

    viewer = fresh()
    apply_key(viewer, KEY_UP, False, False)
    check("Up nudges by -0.1 px", selected(viewer).dy == -0.1,
          f"dy={selected(viewer).dy!r}")

    viewer = fresh()
    apply_key(viewer, KEY_DOWN, False, True)
    check("Shift+Down nudges by +1.0 px", selected(viewer).dy == 1.0,
          f"dy={selected(viewer).dy!r}")

    viewer = fresh()
    apply_key(viewer, KEY_LEFT, True, True)
    check("Ctrl+Shift+Left nudges by exactly -10.0 px",
          selected(viewer).dx == -10.0, f"dx={selected(viewer).dx!r}")

    viewer = fresh()
    apply_key(viewer, KEY_DOWN, True, True)
    check("Ctrl+Shift+Down nudges by exactly +10.0 px",
          selected(viewer).dy == 10.0, f"dy={selected(viewer).dy!r}")

    steps: dict[str, float] = {}
    combos = ((True, True, "Ctrl+Shift"), (False, True, "Shift"),
              (True, False, "Ctrl"), (False, False, "plain"))
    for control, shift, name in combos:
        case = fresh()
        apply_key(case, KEY_LEFT, control, shift)
        steps[name] = selected(case).dx
    check("arrow step precedence: Ctrl+Shift 10 > Shift 1 > plain 0.1",
          steps["Ctrl+Shift"] == -10.0 and steps["Shift"] == -1.0
          and steps["Ctrl"] == -0.1 and steps["plain"] == -0.1,
          f"{steps}")

    viewer = fresh()
    for _ in range(2500):  # 25 000 px of intended travel
        apply_key(viewer, KEY_RIGHT, True, True)
    check("nudges clamp at exactly +20000 px",
          selected(viewer).dx == 20000.0, f"dx={selected(viewer).dx!r}")

    viewer = fresh()
    for _ in range(2500):
        apply_key(viewer, KEY_LEFT, True, True)
    check("nudges clamp at exactly -20000 px",
          selected(viewer).dx == -20000.0, f"dx={selected(viewer).dx!r}")

    viewer = fresh()
    viewer.nudge(250.0, 0.0)
    check("a 250 px nudge is not capped at the old 200 px limit",
          selected(viewer).dx == 250.0, f"dx={selected(viewer).dx!r}")

    viewer = fresh()
    apply_key(viewer, 50, True, False)  # Ctrl+2
    check("Ctrl+2 selects index 1", viewer.selected == 1,
          f"selected={viewer.selected}")
    apply_key(viewer, 51, True, False)  # Ctrl+3
    check("Ctrl+3 selects index 2", viewer.selected == 2,
          f"selected={viewer.selected}")

    viewer = fresh()
    viewer.transforms[0] = LayerTransform(dx=1.5, dy=0.5, scale=1.25)
    viewer.transforms[2] = LayerTransform(dx=3.0, dy=-2.0, scale=1.5)
    viewer.selected = 2
    changed = apply_key(viewer, KEY_R, False, False)
    check("R resets the selected layer to identity",
          changed and viewer.transforms[2].is_identity
          and not viewer.transforms[0].is_identity,
          f"dx={viewer.transforms[2].dx!r} s={viewer.transforms[2].scale!r}")

    viewer = fresh()
    viewer.transforms = [LayerTransform(dx=1.0, dy=1.0, scale=1.5)
                         for _ in LAYERS]
    apply_key(viewer, KEY_R, True, False)
    check("Ctrl+R resets all three layers",
          all(transform.is_identity for transform in viewer.transforms),
          f"{len(viewer.transforms)} layers")

    viewer = fresh()
    changed = apply_key(viewer, KEY_S, True, False)
    check("Ctrl+S saves without the identity layers",
          viewer.saved == [False] and changed is False, f"saved={viewer.saved}")
    apply_key(viewer, KEY_S, True, True)
    check("Ctrl+Shift+S saves the identity layers too",
          viewer.saved == [False, True], f"saved={viewer.saved}")

    viewer = fresh()
    apply_key(viewer, KEY_ESCAPE, False, False)
    check("Esc quits", viewer.quit_called)

    viewer = fresh()
    changed = wheel_zoom(viewer, 1.0, False)
    check("wheel +1 notch scales by 1.000001",
          changed and abs(selected(viewer).scale - 1.000001) <= 1e-12,
          f"s={selected(viewer).scale!r}")

    viewer = fresh()
    wheel_zoom(viewer, 1.0, True)
    check("Shift+wheel +1 notch scales by 1.00001",
          abs(selected(viewer).scale - 1.00001) <= 1e-12,
          f"s={selected(viewer).scale!r}")

    viewer = fresh()
    for _ in range(3):
        wheel_zoom(viewer, 1.0, False)
    check("wheel +3 notches scales by 1.000001**3",
          abs(selected(viewer).scale - 1.000001 ** 3) <= 1e-12,
          f"s={selected(viewer).scale!r}")

    viewer = fresh()
    wheel_zoom(viewer, 1.0, False)
    text = caption(0, 3, "Stub", "Layer", tuple(viewer.visible),
                   viewer.selected, selected(viewer))
    check("caption shows a single fine wheel notch as s=1.000001",
          "s=1.000001" in text, text)

    viewer = fresh()
    wheel_zoom(viewer, 0.4, False)
    unchanged = selected(viewer).scale == 1.0 and viewer.wheel == 0.4
    wheel_zoom(viewer, 0.6, False)
    check("fractional wheel deltas accumulate into one notch",
          unchanged and abs(selected(viewer).scale - 1.000001) <= 1e-12,
          f"s={selected(viewer).scale!r} wheel={viewer.wheel!r}")

    viewer = fresh()
    apply_key(viewer, KEY_LEFT, False, False)
    text = caption(0, 3, "Stub", "Layer", tuple(viewer.visible),
                   viewer.selected, selected(viewer))
    check("caption shows edit= and the nudged dx=",
          "edit=" in text and "dx=-0.1" in text, text)

    viewer = fresh()
    anchor = (120.0, 64.0)
    changed = apply_key(viewer, KEY_C, False, False, anchor=anchor)
    check("C zooms the view 1x -> 8x and anchors on the pointer",
          changed and viewer.view_zoom == VIEW_ZOOM
          and viewer.view_anchor == anchor,
          f"zoom={viewer.view_zoom!r} anchor={viewer.view_anchor!r}")
    changed = apply_key(viewer, KEY_C, False, False, anchor=anchor)
    check("C again restores the exact 1x fit view",
          changed and viewer.view_zoom == VIEW_FIT,
          f"zoom={viewer.view_zoom!r}")

    zoomed_text = caption(0, 3, "Stub", "Layer", ALL_VISIBLE, 1,
                          LayerTransform(), VIEW_ZOOM)
    fitted_text = caption(0, 3, "Stub", "Layer", ALL_VISIBLE, 1,
                          LayerTransform(), VIEW_FIT)
    check("caption shows zoom=8x only while zoomed",
          "zoom=8x" in zoomed_text and "zoom=" not in fitted_text,
          zoomed_text)


def view_origin_selftest(check: Callable[[str, bool, str], None],
                         backend: ModuleType | None = None) -> None:
    """Prove the viewport mapping, and that the backend mirrors it exactly."""
    left, top, scale = view_origin(500, 500, 1000, 500, 250, 100, 2.0)
    check("view_origin scale is fit * zoom (0.5 * 2 = 1.0)",
          abs(scale - 1.0) <= 1e-6, f"scale={scale!r}")
    check("view_origin puts the anchor at the viewport centre",
          abs(left - 0.0) <= 1e-6 and abs(top - 350.0) <= 1e-6,
          f"left={left!r} top={top!r}")
    if backend is None:
        try:
            import gpu_layer_renderer as backend_module
        except (ImportError, OSError) as exc:
            print(f"skip: cannot compare view_origin ({exc})")
            return
        backend = backend_module
    copied = backend.view_origin(500, 500, 1000, 500, 250, 100, 2.0)
    check("gpu_layer_renderer.view_origin matches layer_viewer.view_origin",
          all(abs(a - b) <= 1e-6 for a, b in zip(copied, (left, top, scale))),
          f"{copied!r}")


def gpu_selftest(gpu: ModuleType, scaled: tuple[Image.Image, ...], folder: Path,
                 check: Callable[[str, bool, str], None]) -> None:
    """Compare a 512x256 offscreen GPU frame against the PIL compose output."""
    size = (448, 192)  # + 2 * MARGIN -> 512 x 256
    border = 16
    layers = tuple(fit_layer(im, size, border) for im in scaled)
    canvas = canvas_size(layers)
    identity = default_transforms()
    pil_frame = compose(layers, ALL_VISIBLE, identity)
    renderer = gpu.GpuRenderer.offscreen(*canvas)
    try:
        textures = tuple(renderer.upload((folder, index), layer)
                         for index, layer in enumerate(layers))

        def frame(transforms: list[LayerTransform],
                  view: tuple[float, float, float] | None = None
                  ) -> Image.Image:
            renderer.draw(gpu_draws(gpu, textures, transforms, ALL_VISIBLE),
                          canvas=canvas, view=view)
            return renderer.read()

        rendered = frame(identity)
        check("GPU frame size",
              rendered.size == canvas and rendered.mode == "RGBA",
              f"{rendered.width}x{rendered.height} {rendered.mode}")
        difference = mean_abs_difference(pil_frame, rendered)
        check("GPU frame matches PIL (mean abs diff < 2/255)",
              difference < 2 / 255, f"{difference * 255:.4f}/255")
        check("GPU frame alpha is opaque",
              rendered.getchannel("A").getextrema() == (255, 255),
              "alpha=255")
        check("GPU identity frame repeats byte-identically",
              frame(identity).tobytes() == rendered.tobytes())
        centre = (canvas[0] / 2.0, canvas[1] / 2.0)
        zoomed_pixels = differing_pixels(rendered,
                                         frame(identity, (*centre, VIEW_ZOOM)))
        check("8x view changes the GPU frame", zoomed_pixels > 0,
              f"{zoomed_pixels} px")
        check("1x view is byte-identical to the fitted frame",
              frame(identity, (*centre, VIEW_FIT)).tobytes()
              == rendered.tobytes())
        nudged = default_transforms()
        nudged[1] = LayerTransform(dx=0.5)
        moved = differing_pixels(rendered, frame(nudged))
        check("0.5 px offset changes the GPU frame", moved > 0, f"{moved} px")
        unmoved = default_transforms()
        unmoved[1] = LayerTransform(dx=0.0, dy=0.0, scale=1.0)
        check("0 px offset leaves the GPU frame unchanged",
              frame(unmoved).tobytes() == rendered.tobytes())
    finally:
        renderer.close()


def selftest(characters: list[tuple[tuple[str, str], Path]],
             input_dir: Path | None, gpu: ModuleType | None = None,
             gpu_required: bool = False) -> int:
    """Exercise the transform and TOML plumbing headlessly; return an exit code."""
    passed = 0
    failed = 0

    def check(name: str, ok: bool, detail: str = "") -> None:
        nonlocal passed, failed
        if ok:
            passed += 1
        else:
            failed += 1
        suffix = f" ({detail})" if detail else ""
        print(f"{'PASS' if ok else 'FAIL'} {name}{suffix}")

    (_faction, _name), folder = characters[0]
    try:
        scaled = load_scaled(folder)
    except (OSError, ValueError) as exc:
        print(f"error: cannot read {folder}: {exc}", file=sys.stderr)
        return 1

    size = canvas_size(scaled)
    transform_cache: dict[tuple[object, ...], Image.Image] = {}

    def frame(transforms: list[LayerTransform]) -> Image.Image:
        return compose(scaled, ALL_VISIBLE, transforms, folder, transform_cache)

    base = frame(default_transforms())
    check("identity frame size",
          size == (max(im.width for im in scaled) + 2 * MARGIN,
                   scaled[0].height + 2 * MARGIN),
          f"{size[0]}x{size[1]}")

    small = default_transforms()
    small[1] = LayerTransform(dx=0.5, dy=-0.25, scale=1.001)
    nudged = frame(small)
    small_diff = differing_pixels(base, nudged)
    check("small transform changes pixels", small_diff > 0, f"{small_diff} px")

    bigger = default_transforms()
    bigger[1] = LayerTransform(dx=1.0, dy=-0.25, scale=1.001)
    nudged_more = frame(bigger)
    big_diff = differing_pixels(base, nudged_more)
    check("larger shift differs from smaller",
          differing_pixels(nudged, nudged_more) > 0,
          f"{small_diff} -> {big_diff} px vs identity")

    reset = frame(default_transforms())
    check("reset is pixel-identical", base.tobytes() == reset.tobytes(),
          f"{base.width}x{base.height}")

    only_zero = default_transforms()
    only_zero[0] = LayerTransform(dx=0.75, dy=0.5, scale=1.002)
    frame(only_zero)
    untouched = True
    for i in (1, 2):
        cached = transformed_for(folder, i, scaled[i], LayerTransform(),
                                 size, transform_cache)
        plain = transformed(scaled[i], LayerTransform(), size)
        untouched = untouched and cached.tobytes() == plain.tobytes()
    check("untouched layers keep identity", untouched)

    input_selftest(check)
    view_origin_selftest(check, gpu)

    if gpu is None:
        if gpu_required:
            check("GPU backend importable", False, "moderngl/glfw missing")
    else:
        try:
            gpu_selftest(gpu, scaled, folder, check)
        except Exception as exc:  # driver/context errors are backend specific
            detail = f"{type(exc).__name__}: {exc}"
            if gpu_required:
                check("GPU renderer available", False, detail)
            else:
                print(f"skip: GPU checks unavailable ({detail})")

    text = caption(0, len(characters), _faction, _name, ALL_VISIBLE, 1,
                   small[1])
    check("caption has edit fields",
          all(token in text for token in ("edit=", "dx=", "dy=", "s=")), text)
    check("caption marks selection", "*c3*" in text)
    check("default alignment in repo root", DEFAULT_ALIGNMENT.parent == ROOT,
          DEFAULT_ALIGNMENT.as_posix())

    saved = {folder: default_transforms()}
    saved[folder][1] = LayerTransform(dx=0.5, dy=-0.25, scale=1.001)
    entries = transform_entries(saved, input_dir)
    with tempfile.TemporaryDirectory() as temporary_dir:
        target = Path(temporary_dir) / "_layer_alignment.toml"
        write_alignment(target, entries)
        first = target.read_bytes()
        data = tomllib.loads(first.decode("utf-8"))
        layers = data.get("layer", [])
        layer = layers[0] if layers else {}
        check("alignment path",
              layer.get("path") == relative_layer_path(input_dir, folder, 1),
              str(layer.get("path")))
        check("alignment round-trips dx", abs(layer.get("dx", 0.0) - 0.5) <= 1e-9,
              repr(layer.get("dx")))
        check("alignment round-trips dy",
              abs(layer.get("dy", 0.0) + 0.25) <= 1e-9, repr(layer.get("dy")))
        check("alignment round-trips scale",
              abs(layer.get("scale", 0.0) - 1.001) <= 1e-9,
              repr(layer.get("scale")))
        write_alignment(target, entries)
        check("second write is byte-identical", target.read_bytes() == first)

    print(f"selftest: {passed} passed, {failed} failed")
    return 0 if failed == 0 else 1


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--input", default=DEFAULT_INPUT,
                        help="root to scan recursively")
    parser.add_argument("--start", default=None,
                        help="character to open first (name or \"faction/name\")")
    parser.add_argument("--alignment", default=str(DEFAULT_ALIGNMENT),
                        help="TOML file for saved layer transforms")
    parser.add_argument("--check", action="store_true",
                        help="print the first frame's size and mode, no window")
    parser.add_argument("--render-frame", default=None, metavar="PATH",
                        help="write the first frame as a PNG and exit")
    parser.add_argument("--selftest", action="store_true",
                        help="run headless transform/TOML checks and exit")
    parser.add_argument("--gpu", choices=("auto", "on", "off"), default="auto",
                        help="render with moderngl+glfw (auto: use it when both "
                             "import; off: PIL only)")
    parser.add_argument("--gpu-debug", action="store_true",
                        help="print every dispatched key and the resulting "
                             "transform to stdout")
    parser.add_argument("--probe-input", nargs="?", const=10.0, type=float,
                        default=None, metavar="SECONDS",
                        help="poll the GPU window's key state for SECONDS "
                             "(default 10) and print every transition, then "
                             "exit; requires the GPU backend")
    parser.add_argument("--zoom", type=float, default=VIEW_FIT, metavar="FLOAT",
                        help="virtual view zoom for --check/--render-frame "
                             "(1.0 is the fitted view, as C toggles to 8)")
    parser.add_argument("--zoom-at", type=parse_point, default=None,
                        metavar="X,Y",
                        help="canvas point pinned to the centre by --zoom "
                             "(default: the canvas centre)")
    args = parser.parse_args(argv)

    input_dir = Path(args.input)
    if not input_dir.is_absolute():
        input_dir = (Path.cwd() / input_dir).resolve()
    if not input_dir.is_dir():
        print(f"error: input directory not found: {input_dir}", file=sys.stderr)
        return 1

    complete, _incomplete = discover(input_dir)
    if not complete:
        print(f"error: no complete character under {input_dir}", file=sys.stderr)
        return 1

    characters = sorted(((label(input_dir, f), f) for f in complete),
                        key=lambda p: p[0])
    index = resolve(characters, args.start)

    alignment = Path(args.alignment)
    if not alignment.is_absolute():
        alignment = Path.cwd() / alignment

    gpu: ModuleType | None = None
    if args.gpu != "off":
        gpu = load_gpu_backend(required=args.gpu == "on")
        if gpu is None and args.gpu == "on":
            return 1

    if args.probe_input is not None and gpu is None:
        print("error: --probe-input needs the GPU backend"
              f" (--gpu {args.gpu})", file=sys.stderr)
        return 1

    # One-shot renders and the terser Tk viewer only use the GPU when it was
    # asked for explicitly; everything else takes the imported backend.
    headless_pil = bool(args.check or args.render_frame)
    gpu_active = gpu is not None and (args.gpu == "on" or not headless_pil)
    print(renderer_line(gpu, args.gpu, gpu_active))

    if args.selftest:
        return selftest(characters, input_dir, gpu, args.gpu == "on")

    if args.check or args.render_frame:
        cache: dict[Path, tuple[Image.Image, ...]] = {}
        transforms = load_alignment(alignment, characters, input_dir)
        (faction, name), folder = characters[index]
        use_gpu = gpu is not None and args.gpu == "on"
        started = time.perf_counter()
        try:
            if use_gpu:
                im = gpu_frame_for(gpu, folder, tuple(ALL_VISIBLE),
                                   transforms.get(folder), zoom=args.zoom,
                                   anchor=args.zoom_at)
            else:
                im = frame_for(folder, tuple(ALL_VISIBLE), cache,
                               transforms.get(folder), {})
                im = view_frame(im, args.zoom, args.zoom_at)
        except (OSError, ValueError, RuntimeError) as exc:
            print(f"error: cannot read {folder}: {exc}", file=sys.stderr)
            return 1
        elapsed = time.perf_counter() - started
        # The anchor default is only known once the canvas has been measured.
        anchor_x, anchor_y = args.zoom_at or (im.width / 2.0, im.height / 2.0)
        view = f"view={anchor_x:g},{anchor_y:g} zoom={args.zoom:g}x"
        if args.check:
            print(f"ok {index + 1}/{len(characters)} {faction}/{name} "
                  f"{im.width}x{im.height} mode={im.mode} {view}")
            return 0
        path = Path(args.render_frame)
        if not path.is_absolute():
            path = Path.cwd() / path
        im.save(path)
        if use_gpu:
            print(f"wrote {path} {im.width}x{im.height} {view} "
                  f"in {elapsed:.2f}s (gpu)")
        else:
            print(f"wrote {path} {im.width}x{im.height} {view}")
        return 0

    if gpu is not None:
        try:
            GpuViewer(gpu, characters, args.start, input_dir, alignment,
                      debug=args.gpu_debug, probe_seconds=args.probe_input)
            return 0
        except (RuntimeError, OSError) as exc:
            print(f"error: cannot open the GPU window: {exc}", file=sys.stderr)
            if args.gpu == "on":
                return 1
            print("note: falling back to the PIL viewer", file=sys.stderr)

    Viewer(characters, args.start, input_dir, alignment)
    return 0


if __name__ == "__main__":
    sys.exit(main())
