#!/usr/bin/env python3
"""Simple A/B upscaler comparison for a handful of characters.

Pipeline (deliberately dumb):
  * take the source RGBA art (1080p),
  * upscale the RGB channels with each model,
  * Lanczos-resize the result to ``--target-height`` (default 2160; width keeps
    the source aspect),
  * Lanczos-resize the *source* alpha to the same size and recombine,
  * write PNG (compress_level=6, ICC preserved when present).

No crop, no common band, no alignment, no feathering.  Results land in
``<output>/<Character>/<c0|c3|c6>/<model>.png`` and a manifest with sizes,
timings, SHA256s and errors is kept at ``<output>/manifest.json``.

Usage:
    python scripts/model_ab_test.py
    python scripts/model_ab_test.py --target-height 3456 --output model-testing-6k
    python scripts/model_ab_test.py --source-root model-testing-6k-denoised/source \\
        --target-height 3456 --output model-testing-6k-denoised
    python scripts/model_ab_test.py --models realesrgan-x4plus,4x-UltraSharp
    python scripts/model_ab_test.py --no-sheets
"""

from __future__ import annotations

import argparse
import hashlib
import json
import logging
import shutil
import sys
import time
import traceback
from datetime import datetime, timezone
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_OUTPUT = "model-testing"
DEFAULT_TARGET_HEIGHT = 2160
OUT_ROOT = ROOT / DEFAULT_OUTPUT
# Model weights are shared inputs, so they stay next to the default tree even
# when --output points somewhere else.
MODELS_DIR = ROOT / DEFAULT_OUTPUT / "_models"
DEFAULT_SOURCE_ROOT = "originalArt"
SOURCE_ROOT = ROOT / DEFAULT_SOURCE_ROOT
ART_ROOT = SOURCE_ROOT / "Cunning Hares"
CHARACTERS = ("Anby", "Nicole")
LAYERS = ("c0", "c3", "c6")
TARGET_HEIGHT = DEFAULT_TARGET_HEIGHT
ROW_HEIGHT = 480
LABEL_WIDTH = 190
CHECKER_SQUARE = 16
CHECKER_COLORS = ((255, 255, 255), (180, 180, 180))

MODEL_ORDER = [
    "realesrgan-x4plus",
    "realesrgan-x4plus-anime",
    "4x-AnimeSharp",
    "4x-UltraSharp",
    "SeedVR2",
]

log = logging.getLogger("model_ab_test")


# --------------------------------------------------------------------------
# helpers
# --------------------------------------------------------------------------

def target_size(src_w: int, src_h: int) -> tuple[int, int]:
    """Exact output size: height TARGET_HEIGHT, width rounded from the source aspect."""
    return int(round(src_w * TARGET_HEIGHT / src_h)), TARGET_HEIGHT


def checkerboard(size: tuple[int, int]) -> Image.Image:
    """16 px white/#B4B4B4 checkerboard used behind transparent rows."""
    w, h = size
    yy = (np.arange(h) // CHECKER_SQUARE)[:, None]
    xx = (np.arange(w) // CHECKER_SQUARE)[None, :]
    tiles = np.where(((yy + xx) & 1)[..., None], CHECKER_COLORS[0], CHECKER_COLORS[1])
    return Image.fromarray(tiles.astype(np.uint8), "RGB")


def load_source(character: str, layer: str) -> tuple[np.ndarray, bytes | None, tuple[int, int]]:
    path = ART_ROOT / character / f"image-{layer}.png"
    with Image.open(path) as im:
        im.load()
        icc = im.info.get("icc_profile")
        rgba = np.asarray(im.convert("RGBA"))
        size = im.size
    return rgba, icc, size


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def resize_lanczos(arr: np.ndarray, size: tuple[int, int]) -> np.ndarray:
    """Resize a uint8 HxW or HxWxC array with PIL Lanczos."""
    arr = np.ascontiguousarray(arr, dtype=np.uint8)
    im = Image.fromarray(arr)
    im = im.resize(size, Image.Resampling.LANCZOS)
    return np.asarray(im)


def write_rgba_png(rgb: np.ndarray, alpha: np.ndarray, src_size: tuple[int, int],
                   out_path: Path, icc: bytes | None) -> tuple[int, int]:
    """Resize RGB + alpha to the shared target and save the RGBA PNG."""
    tw, th = target_size(*src_size)
    rgb_im = Image.fromarray(np.ascontiguousarray(rgb, dtype=np.uint8)).resize(
        (tw, th), Image.Resampling.LANCZOS
    )
    alpha_im = Image.fromarray(np.ascontiguousarray(alpha, dtype=np.uint8)).resize(
        (tw, th), Image.Resampling.LANCZOS
    )
    out = Image.merge("RGBA", [*rgb_im.split(), alpha_im])
    out_path.parent.mkdir(parents=True, exist_ok=True)
    save_kwargs = {"format": "PNG", "compress_level": 6}
    if icc:
        save_kwargs["icc_profile"] = icc
    out.save(out_path, **save_kwargs)
    return tw, th


def torch_guard() -> str:
    """Select CUDA device 0 and make sure it is the RTX 5080."""
    import torch

    if not torch.cuda.is_available():
        raise RuntimeError("CUDA is not available to torch")
    torch.cuda.set_device(0)
    name = torch.cuda.get_device_name(0)
    if "5080" not in name:
        raise RuntimeError(f"expected RTX 5080 on cuda:0, found {name!r}")
    return name


# --------------------------------------------------------------------------
# model runners
# --------------------------------------------------------------------------

class Runner:
    name = "runner"
    scale = 4
    supports_alpha = False
    tile = 0

    def setup(self) -> str:
        """Prepare the backend.  Returns a short human readable note."""
        raise NotImplementedError

    def upscale(self, rgb: np.ndarray) -> np.ndarray:
        raise NotImplementedError

    def reduce_tile(self) -> bool:
        """Shrink the tile after an OOM.  Returns False when not possible."""
        return False

    def close(self) -> None:
        pass

    def info(self) -> dict:
        return {"tile": self.tile, "scale": self.scale}


class RealESRGANRunner(Runner):
    """Real-ESRGAN through the `realesrgan` package (tiled, fp16, GPU 0)."""

    def __init__(self, weights: Path, num_block: int, tile: int, label: str):
        self.weights = weights
        self.num_block = num_block
        self.tile = tile
        self.label = label
        self.name = label
        self.enhancer = None

    def setup(self) -> str:
        from basicsr.archs.rrdbnet_arch import RRDBNet
        from realesrgan import RealESRGANer

        gpu = torch_guard()
        model = RRDBNet(num_in_ch=3, num_out_ch=3, num_feat=64,
                        num_block=self.num_block, num_grow_ch=32, scale=4)
        if not self.weights.is_file():
            raise FileNotFoundError(f"missing weights: {self.weights}")
        self.enhancer = RealESRGANer(
            scale=4, model_path=str(self.weights), model=model,
            tile=self.tile, tile_pad=10, pre_pad=0, half=True, gpu_id=0,
        )
        return f"{gpu}; torch RealESRGANer tile={self.tile} fp16"

    def upscale(self, rgb: np.ndarray) -> np.ndarray:
        bgr = np.ascontiguousarray(rgb[:, :, ::-1])
        out, _ = self.enhancer.enhance(bgr, outscale=None)
        return np.ascontiguousarray(out[:, :, ::-1])

    def reduce_tile(self) -> bool:
        if self.tile <= 128:
            return False
        import torch
        from realesrgan import RealESRGANer

        self.tile //= 2
        self.enhancer = RealESRGANer(
            scale=4, model_path=str(self.weights), model=self.enhancer.model,
            tile=self.tile, tile_pad=10, pre_pad=0, half=True, gpu_id=0,
        )
        torch.cuda.empty_cache()
        return True

    def close(self) -> None:
        self.enhancer = None


class SpandrelRunner(Runner):
    """ESRGAN checkpoints loaded through spandrel, tiled by hand."""

    def __init__(self, weights: Path, tile: int = 512, pad: int = 16, label: str = ""):
        self.weights = weights
        self.tile = tile
        self.pad = pad
        self.label = label
        self.name = label
        self.descriptor = None
        self.device = None
        self.half = False

    def setup(self) -> str:
        import torch
        from spandrel import ModelLoader

        gpu = torch_guard()
        if not self.weights.is_file():
            raise FileNotFoundError(f"missing weights: {self.weights}")
        self.descriptor = ModelLoader().load_from_file(str(self.weights))
        self.scale = int(self.descriptor.scale)
        self.descriptor.eval()
        self.device = torch.device("cuda:0")
        self.descriptor.to(self.device)
        self.half = bool(self.descriptor.supports_half)
        if self.half:
            self.descriptor.half()
        return (f"{gpu}; spandrel {self.descriptor.architecture.name} "
                f"scale={self.scale} fp16={self.half} tile={self.tile} pad={self.pad}")

    def _run_tile(self, tile_rgb: np.ndarray):
        import torch

        tensor = torch.from_numpy(np.ascontiguousarray(tile_rgb)).to(self.device)
        tensor = tensor.permute(2, 0, 1).unsqueeze(0).float().div_(255.0)
        if self.half:
            tensor = tensor.half()
        with torch.inference_mode():
            out = self.descriptor(tensor)
            out = out.clamp(0.0, 1.0).squeeze(0).permute(1, 2, 0).float().cpu().numpy()
        return (out * 255.0 + 0.5).astype(np.uint8)

    def upscale(self, rgb: np.ndarray) -> np.ndarray:
        return tiled_upscale(rgb, self.scale, self.tile, self.pad, self._run_tile)

    def reduce_tile(self) -> bool:
        if self.tile <= 128:
            return False
        self.tile //= 2
        return True

    def close(self) -> None:
        import torch

        self.descriptor = None
        torch.cuda.empty_cache()


def tiled_upscale(rgb: np.ndarray, scale: int, tile: int, pad: int, fn,
                  multiple: int = 1) -> np.ndarray:
    """Run ``fn`` on padded tiles and stitch the scaled result back together."""
    h, w = rgb.shape[:2]
    out = np.empty((h * scale, w * scale, 3), dtype=np.uint8)
    for y0 in range(0, h, tile):
        for x0 in range(0, w, tile):
            y1 = min(y0 + tile, h)
            x1 = min(x0 + tile, w)
            py0, px0 = max(0, y0 - pad), max(0, x0 - pad)
            py1, px1 = min(h, y1 + pad), min(w, x1 + pad)
            sub = rgb[py0:py1, px0:px1]
            if multiple > 1:
                sh, sw = sub.shape[:2]
                ph = (-sh) % multiple
                pw = (-sw) % multiple
                if ph or pw:
                    sub = np.pad(sub, ((0, ph), (0, pw), (0, 0)), mode="edge")
            res = fn(sub)
            top = (y0 - py0) * scale
            left = (x0 - px0) * scale
            out[y0 * scale:y1 * scale, x0 * scale:x1 * scale] = \
                res[top:top + (y1 - y0) * scale, left:left + (x1 - x0) * scale]
    return out


# --------------------------------------------------------------------------
# model registry
# --------------------------------------------------------------------------

def build_runner(name: str, tile_override: int | None = None) -> Runner:
    if name == "realesrgan-x4plus":
        runner = RealESRGANRunner(
            weights=ROOT / "scripts" / "models" / "RealESRGAN_x4plus.pth",
            num_block=23, tile=512, label=name,
        )
    elif name == "realesrgan-x4plus-anime":
        runner = RealESRGANRunner(
            weights=MODELS_DIR / "RealESRGAN_x4plus_anime_6B.pth",
            num_block=6, tile=512, label=name,
        )
    elif name == "4x-AnimeSharp":
        runner = SpandrelRunner(MODELS_DIR / "4x-AnimeSharp.pth", tile=512, pad=16, label=name)
    elif name == "4x-UltraSharp":
        runner = SpandrelRunner(MODELS_DIR / "4x-UltraSharp.pth", tile=512, pad=16, label=name)
    else:
        raise KeyError(name)
    if tile_override:
        runner.tile = int(tile_override)
    return runner


# --------------------------------------------------------------------------
# main driver
# --------------------------------------------------------------------------

def now_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def resolve_source_root(value: str) -> Path:
    """Resolve ``--source-root``.

    The path may point either straight at the directory holding the character
    folders (``.../source``) or at a tree that nests them under
    ``Cunning Hares`` (``originalArt``).  The nested variant is chosen when it
    exists, which keeps the default ``originalArt`` behaviour identical.
    """
    path = Path(value)
    if not path.is_absolute():
        path = ROOT / path
    path = path.resolve()
    nested = path / "Cunning Hares"
    return nested if nested.is_dir() else path


def write_manifest(state: dict) -> None:
    path = OUT_ROOT / "manifest.json"
    tmp = path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(state, indent=2, ensure_ascii=False), encoding="utf-8")
    tmp.replace(path)


def copy_sources() -> list[dict]:
    records = []
    for character in CHARACTERS:
        dst_dir = OUT_ROOT / "source" / character
        dst_dir.mkdir(parents=True, exist_ok=True)
        for layer in LAYERS:
            src = ART_ROOT / character / f"image-{layer}.png"
            dst = dst_dir / f"image-{layer}.png"
            if not dst.exists() or dst.stat().st_size != src.stat().st_size:
                shutil.copy2(src, dst)
            with Image.open(dst) as im:
                records.append({
                    "character": character,
                    "layer": layer,
                    "path": str(dst.relative_to(OUT_ROOT)).replace("\\", "/"),
                    "size": list(im.size),
                    "bytes": dst.stat().st_size,
                })
    return records


def run_one_layer(runner: Runner, character: str, layer: str) -> dict:
    src_path = ART_ROOT / character / f"image-{layer}.png"
    rgba, icc, src_size = load_source(character, layer)
    out_path = OUT_ROOT / character / layer / f"{runner.name}.png"

    started = time.perf_counter()
    rgb = rgba[:, :, :3]
    alpha = rgba[:, :, 3]
    upscaled = runner.upscale(rgb)
    if upscaled.ndim == 3 and upscaled.shape[2] == 4:
        rgb4 = upscaled[:, :, :3]
        alpha4 = upscaled[:, :, 3]
        tw, th = target_size(*src_size)
        rgb_im = Image.fromarray(np.ascontiguousarray(rgb4)).resize(
            (tw, th), Image.Resampling.LANCZOS)
        alpha_im = Image.fromarray(np.ascontiguousarray(alpha4)).resize(
            (tw, th), Image.Resampling.LANCZOS)
        out = Image.merge("RGBA", [*rgb_im.split(), alpha_im])
        out_path.parent.mkdir(parents=True, exist_ok=True)
        kwargs = {"format": "PNG", "compress_level": 6}
        if icc:
            kwargs["icc_profile"] = icc
        out.save(out_path, **kwargs)
    else:
        tw, th = write_rgba_png(upscaled, alpha, src_size, out_path, icc)
    elapsed = time.perf_counter() - started

    with Image.open(out_path) as im:
        out_size = list(im.size)
    return {
        "character": character,
        "layer": layer,
        "model": runner.name,
        "source": str(src_path.relative_to(ROOT)).replace("\\", "/"),
        "source_size": list(src_size),
        "path": str(out_path.relative_to(OUT_ROOT)).replace("\\", "/"),
        "output_size": out_size,
        "seconds": round(elapsed, 3),
        "sha256": sha256_file(out_path),
        "error": None,
    }


def run_model(name: str, tile_override: int | None = None) -> dict:
    entry = {
        "model": name,
        "status": "running",
        "installed": False,
        "note": "",
        "backend": {},
        "total_seconds": 0.0,
        "layers": [],
    }

    if name == "SeedVR2":
        entry.update({
            "status": "skipped",
            "installed": False,
            "note": ("skipped: SeedVR2 needs a multi-GB diffusers/transformers stack plus "
                     "several-GB 3B/7B weights (and often flash-attn); over the ~10 minute "
                     "budget for a quick attempt, so it was not installed, per task rules"),
        })
        log.info("SeedVR2: skipped (heavy install/weights, over time budget)")
        return entry

    started = time.perf_counter()
    runner = None
    try:
        runner = build_runner(name, tile_override)
        note = runner.setup()
        entry["installed"] = True
        entry["note"] = note
        entry["backend"] = runner.info()
        log.info("%s: ready (%s)", name, note)

        for character in CHARACTERS:
            for layer in LAYERS:
                attempts = 0
                while True:
                    attempts += 1
                    try:
                        record = run_one_layer(runner, character, layer)
                        entry["layers"].append(record)
                        log.info("%s: %s image-%s -> %sx%s in %.1fs", name, character,
                                 layer, record["output_size"][0], record["output_size"][1],
                                 record["seconds"])
                        break
                    except Exception as exc:  # noqa: BLE001 - record and continue
                        oom = "out of memory" in str(exc).lower()
                        if oom and attempts == 1 and runner.reduce_tile():
                            log.warning("%s: OOM on %s %s, retrying with tile=%s",
                                        name, character, layer, runner.tile)
                            entry["note"] += f"; OOM retry at tile={runner.tile}"
                            continue
                        log.error("%s: %s image-%s failed: %s", name, character, layer, exc)
                        entry["layers"].append({
                            "character": character,
                            "layer": layer,
                            "model": name,
                            "path": f"{character}/{layer}/{name}.png",
                            "source_size": list(Image.open(
                                ART_ROOT / character / f"image-{layer}.png").size),
                            "output_size": None,
                            "seconds": None,
                            "sha256": None,
                            "error": f"{type(exc).__name__}: {exc}",
                        })
                        break

        failures = [r for r in entry["layers"] if r.get("error")]
        entry["status"] = "partial" if failures else "ok"
        if failures:
            entry["note"] += f"; {len(failures)} layer(s) failed"
    except Exception as exc:  # noqa: BLE001 - model-level failure, keep going
        log.error("%s: setup failed: %s", name, exc)
        log.debug("%s", traceback.format_exc())
        entry["status"] = "failed"
        entry["note"] = f"{type(exc).__name__}: {exc}"
    finally:
        if runner is not None:
            try:
                runner.close()
            except Exception:
                pass
        entry["total_seconds"] = round(time.perf_counter() - started, 3)
    return entry


def contact_sheet(character: str, layer: str, entries: list[tuple[str, Path]]) -> Path | None:
    """One row per model, scaled to ROW_HEIGHT px tall, label on the left."""
    rows = []
    for label, path in entries:
        if not path.is_file():
            continue
        with Image.open(path) as im:
            im.load()
            im = im.convert("RGBA")
            w, h = im.size
            new_w = max(1, round(w * ROW_HEIGHT / h))
            im = im.resize((new_w, ROW_HEIGHT), Image.Resampling.LANCZOS)
            bg = checkerboard(im.size).convert("RGBA")
            bg.alpha_composite(im)
            rows.append((label, bg.convert("RGB")))
    if not rows:
        return None

    width = LABEL_WIDTH + max(im.width for _, im in rows)
    gap = 4
    sheet = Image.new("RGB", (width, ROW_HEIGHT * len(rows) + gap * (len(rows) - 1)),
                      (20, 20, 20))
    draw = ImageDraw.Draw(sheet)
    try:
        font = ImageFont.truetype("C:/Windows/Fonts/arial.ttf", 22)
        small = ImageFont.truetype("C:/Windows/Fonts/arial.ttf", 16)
    except Exception:
        font = ImageFont.load_default()
        small = font
    y = 0
    for label, im in rows:
        sheet.paste(im, (LABEL_WIDTH, y))
        draw.text((12, y + 18), label, fill=(240, 240, 240), font=font)
        draw.text((12, y + 46), f"{im.width}x{im.height}", fill=(160, 160, 160), font=small)
        y += ROW_HEIGHT + gap
    dst = OUT_ROOT / "_compare" / f"{character}_image-{layer}.png"
    dst.parent.mkdir(parents=True, exist_ok=True)
    sheet.save(dst, format="PNG", compress_level=6)
    return dst


def build_sheets(state: dict) -> None:
    ok_models = [m["model"] for m in state["models"] if m["status"] == "ok"]
    for character in CHARACTERS:
        for layer in LAYERS:
            entries = [("source", OUT_ROOT / "source" / character / f"image-{layer}.png")]
            entries += [(m, OUT_ROOT / character / layer / f"{m}.png") for m in ok_models]
            dst = contact_sheet(character, layer, entries)
            if dst:
                log.info("contact sheet: %s", dst.relative_to(ROOT))


def verify(state: dict) -> dict:
    """Check existence, height TARGET_HEIGHT and width equality across models."""
    problems = []
    widths: dict[tuple[str, str], dict[str, int]] = {}
    for entry in state["models"]:
        if entry["status"] not in ("ok", "partial"):
            continue
        for rec in entry["layers"]:
            if rec.get("error"):
                problems.append(f"{entry['model']} {rec['character']} {rec['layer']}: {rec['error']}")
                continue
            rel = rec.get("path") or f"{rec['character']}/{rec['layer']}/{entry['model']}.png"
            path = OUT_ROOT / rel
            if not path.is_file():
                problems.append(f"missing {path}")
                continue
            with Image.open(path) as im:
                w, h = im.size
            if h != TARGET_HEIGHT:
                problems.append(f"{path}: height {h} != {TARGET_HEIGHT}")
            if (w, h) != tuple(rec["output_size"]):
                problems.append(f"{path}: size {w}x{h} != manifest {rec['output_size']}")
            widths.setdefault((rec["character"], rec["layer"]), {})[entry["model"]] = w
    for (character, layer), per_model in widths.items():
        if len(set(per_model.values())) > 1:
            problems.append(f"width mismatch for {character} {layer}: {per_model}")
    return {"ok": not problems, "problems": problems,
            "widths": {f"{c}/{l}": v for (c, l), v in sorted(widths.items())}}


def main(argv=None) -> int:
    global OUT_ROOT, TARGET_HEIGHT, ART_ROOT, SOURCE_ROOT

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--models", default=",".join(MODEL_ORDER),
                        help="comma separated model names (default: all)")
    parser.add_argument("--tile", type=int, default=None,
                        help="override the initial tile size")
    parser.add_argument("--target-height", type=int, default=DEFAULT_TARGET_HEIGHT,
                        help=f"output height in px (default: {DEFAULT_TARGET_HEIGHT})")
    parser.add_argument("--output", default=DEFAULT_OUTPUT,
                        help=f"output directory, relative to the repo root "
                             f"(default: {DEFAULT_OUTPUT})")
    parser.add_argument("--source-root", default=DEFAULT_SOURCE_ROOT,
                        help=f"source tree; either the directory holding "
                             f"<Character>/image-cN.png or one nesting it under "
                             f"'Cunning Hares' (default: {DEFAULT_SOURCE_ROOT})")
    parser.add_argument("--no-sheets", action="store_true", help="skip contact sheets")
    parser.add_argument("--keep-going", action="store_true",
                        help="do not abort when a model hard-fails (default behaviour)")
    args = parser.parse_args(argv)

    if args.target_height <= 0:
        parser.error("--target-height must be > 0")
    output = Path(args.output)
    OUT_ROOT = output if output.is_absolute() else ROOT / output
    TARGET_HEIGHT = args.target_height
    SOURCE_ROOT = resolve_source_root(args.source_root)
    ART_ROOT = SOURCE_ROOT
    if not ART_ROOT.is_dir():
        parser.error(f"--source-root is not a directory: {ART_ROOT}")
    missing = [f"{c}/image-{l}.png" for c in CHARACTERS for l in LAYERS
               if not (ART_ROOT / c / f"image-{l}.png").is_file()]
    if missing:
        parser.error(f"--source-root {ART_ROOT} is missing: {', '.join(missing)}")

    OUT_ROOT.mkdir(parents=True, exist_ok=True)
    MODELS_DIR.mkdir(parents=True, exist_ok=True)

    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)-7s %(message)s",
        handlers=[
            logging.StreamHandler(sys.stdout),
            logging.FileHandler(OUT_ROOT / "run.log", encoding="utf-8"),
        ],
    )

    started = time.perf_counter()
    selected = [m.strip() for m in args.models.split(",") if m.strip()]
    unknown = [m for m in selected if m not in MODEL_ORDER]
    if unknown:
        parser.error(f"unknown model(s): {', '.join(unknown)}")

    try:
        gpu = torch_guard()
    except Exception as exc:  # noqa: BLE001
        gpu = f"unavailable ({exc})"

    state = {
        "generated_at": now_iso(),
        "gpu": gpu,
        "pipeline": {
            "source_root": str(SOURCE_ROOT.relative_to(ROOT)).replace("\\", "/")
            if SOURCE_ROOT.is_relative_to(ROOT) else str(SOURCE_ROOT),
            "target_height": TARGET_HEIGHT,
            "width_rule": f"round(src_w * {TARGET_HEIGHT} / src_h)",
            "rgb_upscale": "model native 4x",
            "final_resize": "Pillow LANCZOS",
            "alpha": "Pillow LANCZOS of the source alpha (all listed models are RGB-only)",
            "png": {"compress_level": 6, "icc": "preserved when present"},
            "no_crop": True, "no_alignment": True, "no_feather": True,
        },
        "sources": copy_sources(),
        "models": [],
        "wall_seconds": 0.0,
        "verification": {},
    }
    log.info("GPU: %s", gpu)
    log.info("selected models: %s", ", ".join(selected))

    for name in selected:
        entry = run_model(name, tile_override=args.tile)
        state["models"].append(entry)
        state["wall_seconds"] = round(time.perf_counter() - started, 1)
        write_manifest(state)
        log.info("%s: %s in %.1fs", name, entry["status"], entry["total_seconds"])

    if not args.no_sheets:
        try:
            build_sheets(state)
        except Exception as exc:  # noqa: BLE001
            log.warning("contact sheets failed: %s", exc)
            state["sheet_error"] = str(exc)

    state["verification"] = verify(state)
    state["wall_seconds"] = round(time.perf_counter() - started, 1)
    write_manifest(state)

    print()
    print("=" * 78)
    for entry in state["models"]:
        layers = entry["layers"]
        secs = [r["seconds"] for r in layers if r["seconds"] is not None]
        sizes = {f"{r['character']}/image-{r['layer']}": r["output_size"] for r in layers
                 if r["output_size"]}
        print(f"{entry['model']:<28} {entry['status']:<8} total={entry['total_seconds']:>8.1f}s "
              f"layers={len(layers)}")
        if entry.get("note"):
            print(f"  note: {entry['note']}")
        if secs:
            print(f"  per-layer: {', '.join(f'{s:.1f}s' for s in secs)}")
        if sizes:
            print(f"  sizes: {json.dumps(sizes)}")
    print(f"wall: {state['wall_seconds']}s")
    print(f"manifest: {OUT_ROOT / 'manifest.json'}")
    print(f"verification: {'OK' if state['verification']['ok'] else 'PROBLEMS'}")
    for problem in state["verification"].get("problems", []):
        print(f"  - {problem}")
    print("=" * 78)
    return 0 if state["verification"]["ok"] else 2


if __name__ == "__main__":
    raise SystemExit(main())
