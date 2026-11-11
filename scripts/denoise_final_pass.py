#!/usr/bin/env python3
"""Second (final) denoiser pass over the raw 6K model outputs.

Replaces the old alpha feather+blur stage: for every raw render in one
denoiser tree the tree's own model is run over a two-item batch

    [RGB, AAA]     AAA = alpha replicated to three channels

with tiled inference (512 px tiles, 32 px pad, fp16 on ``cuda:0``).  The RGB
result is batch item 0 and the new alpha is the mean of the three channels of
batch item 1.  Nothing else is applied: no feather, no blur, no cutoff.

Outputs (the raw tree and ``_alpha-pass`` are only ever read):

    <tree>/_denoise-final/<Character>/<cN>/<model>.png          RGBA
    <tree>/_denoise-final/_preview/<Character>/<cN>/<model>.png RGB, 32 px checker

    python scripts/denoise_final_pass.py --tree Archiver-Soft
    python scripts/denoise_final_pass.py --tree model-testing-6k-denoised/SCUNet

On CUDA OOM the tile shrinks from 512 to 384 and the current image is retried;
the fallback is recorded in the report.
"""

from __future__ import annotations

import argparse
import io
import json
import os
import time
import traceback
from datetime import datetime, timezone
from pathlib import Path
from uuid import uuid4

import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
TREE_ROOT = "model-testing-6k-denoised"
MODELS_DIR = ROOT / TREE_ROOT / "_models"
CHARACTERS = ("Anby", "Nicole")
LAYERS = ("c0", "c3", "c6")
UPSCALE_MODELS = (
    "realesrgan-x4plus",
    "realesrgan-x4plus-anime",
    "4x-AnimeSharp",
    "4x-UltraSharp",
)
TREE_MODELS = {
    "Archiver-Soft": "1x-Archivist_Soft.pth",
    "Archiver-Medium": "1x-Archivist_Medium.pth",
    "SCUNet": "scunet_color_real_psnr.pth",
}

DEFAULT_TILE = 512
DEFAULT_FALLBACK_TILE = 384
DEFAULT_PAD = 32
OUT_NAME = "_denoise-final"
PREVIEW_NAME = "_preview"
CHECKER_SQUARE = 32
CHECKER_COLORS = ((255, 255, 255), (180, 180, 180))  # #FFFFFF / #B4B4B4
COMPRESS_LEVEL = 6

_CACHE: dict[tuple[int, int], Image.Image] = {}


def checkerboard(size: tuple[int, int]) -> Image.Image:
    """Cached 32 px white/#B4B4B4 checkerboard."""
    cached = _CACHE.get(size)
    if cached is not None:
        return cached
    w, h = size
    yy = (np.arange(h) // CHECKER_SQUARE)[:, None]
    xx = (np.arange(w) // CHECKER_SQUARE)[None, :]
    tiles = np.where(
        ((yy + xx) & 1)[..., None], CHECKER_COLORS[0], CHECKER_COLORS[1]
    ).astype(np.uint8)
    board = Image.fromarray(tiles, "RGB").convert("RGBA")
    _CACHE[size] = board
    return board


def png_bytes(image: Image.Image, **kwargs) -> bytes:
    buf = io.BytesIO()
    image.save(buf, format="PNG", compress_level=COMPRESS_LEVEL, **kwargs)
    return buf.getvalue()


def atomic_write_bytes(data: bytes, dst: Path) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    temp = dst.with_name(f".{dst.name}.{os.getpid()}.{uuid4().hex[:8]}.tmp")
    try:
        temp.write_bytes(data)
        os.replace(temp, dst)
    finally:
        temp.unlink(missing_ok=True)


def resolve_tree(value: str) -> Path:
    path = Path(value)
    if path.is_absolute():
        return path
    # Accept either a bare tree name or a repo-relative path.
    direct = ROOT / path
    if direct.is_dir():
        return direct
    nested = ROOT / TREE_ROOT / path
    return nested


class FinalDenoiser:
    """spandrel 1x / 3-channel denoiser working on an [RGB, AAA] batch."""

    def __init__(self, weights: Path, tile: int = DEFAULT_TILE,
                 fallback_tile: int = DEFAULT_FALLBACK_TILE,
                 pad: int = DEFAULT_PAD):
        import torch
        from spandrel import ModelLoader

        if not weights.is_file():
            raise FileNotFoundError(f"missing weights: {weights}")
        if not torch.cuda.is_available():
            raise RuntimeError("CUDA is not available to torch")
        torch.cuda.set_device(0)
        self.torch = torch
        self.device = torch.device("cuda:0")
        self.weights = weights
        self.tile = int(tile)
        self.fallback_tile = int(fallback_tile)
        self.pad = int(pad)
        self.oom_fallback = False
        self.initial_tile = int(tile)

        self.descriptor = ModelLoader().load_from_file(str(weights))
        self.descriptor.eval()
        self.descriptor.to(self.device)
        self.scale = int(self.descriptor.scale)
        self.input_channels = int(self.descriptor.input_channels)
        self.output_channels = int(self.descriptor.output_channels)
        if self.scale != 1:
            raise RuntimeError(f"{weights.name}: expected scale 1, got {self.scale}")
        if self.input_channels != 3 or self.output_channels != 3:
            raise RuntimeError(
                f"{weights.name}: expected 3 -> 3 channels, got "
                f"{self.input_channels} -> {self.output_channels}")
        self.half = bool(self.descriptor.supports_half)
        if self.half:
            self.descriptor.half()

    def describe(self) -> dict:
        return {
            "architecture": self.descriptor.architecture.name,
            "scale": self.scale,
            "input_channels": self.input_channels,
            "output_channels": self.output_channels,
            "half": self.half,
            "device": str(self.device),
            "gpu": self.torch.cuda.get_device_name(0),
            "tile": self.tile,
            "pad": self.pad,
        }

    def _is_oom(self, exc: BaseException) -> bool:
        if isinstance(exc, getattr(self.torch.cuda, "OutOfMemoryError", ())):
            return True
        return "out of memory" in str(exc).lower()

    def _run_tile(self, tile_batch: np.ndarray) -> np.ndarray:
        torch = self.torch
        tensor = torch.from_numpy(np.ascontiguousarray(tile_batch)).to(self.device)
        tensor = tensor.permute(0, 3, 1, 2).float().div_(255.0)
        if self.half:
            tensor = tensor.half()
        with torch.inference_mode():
            out = self.descriptor(tensor)
            out = out.clamp(0.0, 1.0).permute(0, 2, 3, 1).float().cpu().numpy()
        return (out * 255.0 + 0.5).astype(np.uint8)

    def _run_tiled(self, batch: np.ndarray) -> np.ndarray:
        """Stitch a (2, H, W, 3) uint8 batch through 1x tiled inference."""
        _, h, w, _ = batch.shape
        out = np.empty_like(batch, dtype=np.uint8)
        for y0 in range(0, h, self.tile):
            for x0 in range(0, w, self.tile):
                y1, x1 = min(y0 + self.tile, h), min(x0 + self.tile, w)
                py0, px0 = max(0, y0 - self.pad), max(0, x0 - self.pad)
                py1, px1 = min(h, y1 + self.pad), min(w, x1 + self.pad)
                res = self._run_tile(batch[:, py0:py1, px0:px1])
                top, left = y0 - py0, x0 - px0
                out[:, y0:y1, x0:x1] = res[
                    :, top:top + (y1 - y0), left:left + (x1 - x0)
                ]
        return out

    def run(self, rgb: np.ndarray, alpha: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        aaa = np.repeat(np.ascontiguousarray(alpha)[:, :, None], 3, axis=2)
        batch = np.stack([np.ascontiguousarray(rgb), aaa], axis=0)
        while True:
            try:
                res = self._run_tiled(batch)
                break
            except Exception as exc:  # noqa: BLE001 - only OOM is retried
                if self._is_oom(exc) and self.tile > self.fallback_tile:
                    self.tile = min(self.fallback_tile, self.tile)
                    self.oom_fallback = True
                    self.torch.cuda.empty_cache()
                    print(f"    OOM: retrying with tile={self.tile}", flush=True)
                    continue
                raise
        rgb_out = res[0]
        alpha_out = np.rint(res[1].astype(np.float32).mean(axis=2)).astype(np.uint8)
        return rgb_out, alpha_out

    def close(self) -> None:
        self.descriptor = None
        self.torch.cuda.empty_cache()


def repo_rel(path: Path) -> str:
    """Repo-relative POSIX path when possible, absolute path otherwise."""
    if path.is_relative_to(ROOT):
        return path.relative_to(ROOT).as_posix()
    return str(path).replace("\\", "/")


def build_report_path(out_root: Path, value: str | None) -> Path:
    if value:
        path = Path(value)
        return path if path.is_absolute() else ROOT / path
    return out_root / "_final.json"


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--tree", default="Archiver-Soft",
                        help="denoiser tree name or path (default: Archiver-Soft)")
    parser.add_argument("--models-dir", default=str(MODELS_DIR.relative_to(ROOT)),
                        help="directory holding the denoiser checkpoints")
    parser.add_argument("--output", default=None,
                        help="output root (default: <tree>/_denoise-final)")
    parser.add_argument("--report", default=None,
                        help="JSON report path (default: <output>/_final.json)")
    parser.add_argument("--tile", type=int, default=DEFAULT_TILE)
    parser.add_argument("--fallback-tile", type=int, default=DEFAULT_FALLBACK_TILE)
    parser.add_argument("--pad", type=int, default=DEFAULT_PAD)
    parser.add_argument("--characters", default=",".join(CHARACTERS))
    parser.add_argument("--layers", default=",".join(LAYERS))
    parser.add_argument("--models", default=",".join(UPSCALE_MODELS),
                        help="raw upscaler PNG stems to denoise")
    args = parser.parse_args(argv)

    tree = resolve_tree(args.tree)
    if not tree.is_dir():
        parser.error(f"missing tree: {tree}")
    tree_name = tree.name
    weight_name = TREE_MODELS.get(tree_name)
    if weight_name is None:
        parser.error(f"no denoiser mapped for tree {tree_name!r}; "
                     f"known: {', '.join(TREE_MODELS)}")
    models_dir = Path(args.models_dir)
    weights = models_dir / weight_name
    out_root = Path(args.output) if args.output else tree / OUT_NAME
    if not out_root.is_absolute():
        out_root = ROOT / out_root
    preview_root = out_root / PREVIEW_NAME
    report_path = build_report_path(out_root, args.report)

    characters = [c.strip() for c in args.characters.split(",") if c.strip()]
    layers = [l.strip() for l in args.layers.split(",") if l.strip()]
    models = [m.strip() for m in args.models.split(",") if m.strip()]

    jobs: list[tuple[str, str, str, Path]] = []
    missing: list[str] = []
    for character in characters:
        for layer in layers:
            for model in models:
                src = tree / character / layer / f"{model}.png"
                if src.is_file():
                    jobs.append((character, layer, model, src))
                else:
                    missing.append(str(src))
    if missing:
        parser.error("missing raw input(s):\n  " + "\n  ".join(missing))
    if not jobs:
        parser.error("no jobs matched")

    print(f"tree: {repo_rel(tree)}")
    print(f"weights: {weights} ({weight_name})")
    print(f"jobs: {len(jobs)} ({len(characters)} characters x {len(layers)} layers "
          f"x {len(models)} models)")
    print(f"output: {repo_rel(out_root)}")
    print(f"tile={args.tile} pad={args.pad} fallback={args.fallback_tile} fp16/cuda:0",
          flush=True)

    started_all = time.perf_counter()
    denoiser = FinalDenoiser(weights, tile=args.tile,
                             fallback_tile=args.fallback_tile, pad=args.pad)
    info = denoiser.describe()
    print(f"spandrel: {info['architecture']} scale={info['scale']} "
          f"channels={info['input_channels']}->{info['output_channels']} "
          f"fp16={info['half']} gpu={info['gpu']}", flush=True)

    records = []
    try:
        for idx, (character, layer, model, src) in enumerate(jobs, 1):
            with Image.open(src) as opened:
                opened.load()
                icc = opened.info.get("icc_profile")
                rgba = np.asarray(opened.convert("RGBA"))
                size = opened.size
            rgb = rgba[:, :, :3]
            alpha = rgba[:, :, 3].copy()

            started = time.perf_counter()
            rgb_out, alpha_out = denoiser.run(rgb, alpha)
            elapsed = time.perf_counter() - started

            delta_rgb = rgb_out.astype(np.int16) - rgb.astype(np.int16)
            delta_alpha = alpha_out.astype(np.int16) - alpha.astype(np.int16)
            mad_rgb = float(np.abs(delta_rgb).mean(dtype=np.float64))
            mad_alpha = float(np.abs(delta_alpha).mean(dtype=np.float64))
            max_alpha = int(np.abs(delta_alpha).max())

            out_rgba = Image.fromarray(
                np.dstack([rgb_out, alpha_out]).astype(np.uint8), "RGBA")
            kwargs = {"icc_profile": icc} if icc else {}
            out_path = out_root / character / layer / f"{model}.png"
            atomic_write_bytes(png_bytes(out_rgba, **kwargs), out_path)

            preview = Image.alpha_composite(checkerboard(size), out_rgba).convert("RGB")
            preview_path = preview_root / character / layer / f"{model}.png"
            atomic_write_bytes(png_bytes(preview), preview_path)

            record = {
                "character": character,
                "layer": layer,
                "model": model,
                "source": src.relative_to(ROOT).as_posix()
                if src.is_relative_to(ROOT) else str(src),
                "path": out_path.relative_to(ROOT).as_posix()
                if out_path.is_relative_to(ROOT) else str(out_path),
                "preview": preview_path.relative_to(ROOT).as_posix()
                if preview_path.is_relative_to(ROOT) else str(preview_path),
                "size": list(size),
                "seconds": round(elapsed, 3),
                "mad_rgb": round(mad_rgb, 4),
                "mad_alpha": round(mad_alpha, 4),
                "max_alpha_delta": max_alpha,
                "tile": denoiser.tile,
            }
            records.append(record)
            print(f"  [{idx:2d}/{len(jobs)}] {character}/{layer}/{model}.png "
                  f"{size[0]}x{size[1]} {elapsed:.2f}s "
                  f"|dRGB|={mad_rgb:.3f} |dA|={mad_alpha:.3f} maxA={max_alpha} "
                  f"tile={denoiser.tile}", flush=True)
    finally:
        denoiser.close()

    total = time.perf_counter() - started_all
    mean_rgb = float(np.mean([r["mad_rgb"] for r in records]))
    mean_alpha = float(np.mean([r["mad_alpha"] for r in records]))
    sample = records[0]
    fallback_note = ("tile 384 fallback used" if denoiser.oom_fallback else "none")
    print(f"\n{tree_name}: {len(records)} files in {total:.1f}s; "
          f"mean |dRGB|={mean_rgb:.3f}, mean |dA|={mean_alpha:.3f}; "
          f"sample {sample['character']}/{sample['layer']}/{sample['model']}: "
          f"|dRGB|={sample['mad_rgb']:.3f} |dA|={sample['mad_alpha']:.3f}; "
          f"OOM fallback: {fallback_note}")

    report = {
        "generated_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "tree": tree.relative_to(ROOT).as_posix()
        if tree.is_relative_to(ROOT) else str(tree),
        "model": {
            "weights": weights.relative_to(ROOT).as_posix()
            if weights.is_relative_to(ROOT) else str(weights),
            "name": weight_name,
            **info,
            "initial_tile": denoiser.initial_tile,
            "final_tile": denoiser.tile,
            "oom_fallback": denoiser.oom_fallback,
        },
        "pipeline": {
            "batch": "[RGB, AAA]; AAA = alpha replicated to three channels",
            "rgb": "output batch item 0",
            "alpha": "mean of the three channels of output batch item 1",
            "post": "no feather, no blur, no cutoff",
            "tile": args.tile,
            "tile_fallback": args.fallback_tile,
            "pad": args.pad,
            "dtype": "fp16",
            "device": "cuda:0",
            "output": f"<tree>/{OUT_NAME}/",
            "preview": f"<tree>/{OUT_NAME}/{PREVIEW_NAME}/ (32 px checkerboard, RGB)",
        },
        "files": len(records),
        "total_seconds": round(total, 3),
        "mean_mad_rgb": round(mean_rgb, 4),
        "mean_mad_alpha": round(mean_alpha, 4),
        "sample": sample,
        "images": records,
    }
    report_path.parent.mkdir(parents=True, exist_ok=True)
    tmp = report_path.with_suffix(report_path.suffix + ".tmp")
    tmp.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    tmp.replace(report_path)
    print(f"report: {report_path}")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception:  # noqa: BLE001 - make the detached log actionable
        traceback.print_exc()
        raise SystemExit(1)
