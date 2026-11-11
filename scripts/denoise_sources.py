#!/usr/bin/env python3
"""Denoise the RGB channels of the 1080p character art (alpha untouched).

The model is loaded through ``spandrel`` (the same loader used by
``model_ab_test.py``), so any 1x / 4x checkpoint spandrel understands works:

    python -u scripts/denoise_sources.py
    python -u scripts/denoise_sources.py --strength 0.5
    python -u scripts/denoise_sources.py --model path\\to\\other.pth --output other\\source

Default model: ``model-testing-6k-denoised/_models/1x-Archivist_Soft.pth``
(OpenModelDB "Archiver Soft", ESRGAN 48nf/16nb, scale 1, light-touch denoise).

Only the RGB channels are touched: the source alpha is copied through
bit-identically, so the denoise pass cannot move the silhouette.  Results are
written as RGBA PNG to ``<output>/<Character>/image-<layer>.png`` plus a
``_denoise.json`` report next to the output directory (model, weight hash,
per-image seconds, mean absolute RGB difference, alpha equality).
"""
from __future__ import annotations

import argparse
import hashlib
import json
import time
from datetime import datetime, timezone
from pathlib import Path

import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_SOURCE = "originalArt/Cunning Hares"
DEFAULT_OUTPUT = "model-testing-6k-denoised/source"
DEFAULT_MODEL = "model-testing-6k-denoised/_models/1x-Archivist_Soft.pth"
CHARACTERS = ("Anby", "Nicole")
LAYERS = ("c0", "c3", "c6")

# Report metadata for the checkpoints this repo uses.  Anything not listed falls
# back to the file stem, and ``--model-name/--model-page/--weights-url`` always
# win, so new spandrel-loadable checkpoints work without a code change.
MODEL_META = {
    "1x-Archivist_Soft.pth": {
        "name": "Archiver Soft (OpenModelDB 1x-Archiver-Soft)",
        "page": "https://openmodeldb.info/models/1x-Archiver-Soft",
        "weights_url": "https://github.com/Loganavter/Archivist-Project-Denoiser/"
                       "releases/download/v1.0/1x-Archivist_Soft.pth",
    },
    "1x-Archivist_Medium.pth": {
        "name": "Archiver Medium (OpenModelDB 1x-Archiver-Medium)",
        "page": "https://openmodeldb.info/models/1x-Archiver-Medium",
        "weights_url": "https://github.com/Loganavter/Archivist-Project-Denoiser/"
                       "releases/download/v1.0/1x-Archivist_Medium.pth",
    },
    "scunet_color_real_psnr.pth": {
        "name": "SCUNet color real PSNR (KAIR scunet_color_real_psnr)",
        "page": "https://github.com/cszn/SCUNet",
        "weights_url": "https://github.com/cszn/KAIR/releases/download/v1.0/"
                       "scunet_color_real_psnr.pth",
    },
}


def resolve(path_str: str) -> Path:
    p = Path(path_str)
    return p if p.is_absolute() else ROOT / p


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


class Denoiser:
    def __init__(self, weights: Path, tile: int = 512, pad: int = 16):
        import torch
        from spandrel import ModelLoader

        if not weights.is_file():
            raise FileNotFoundError(f"missing weights: {weights}")
        self.torch = torch
        self.device = torch.device("cuda:0" if torch.cuda.is_available() else "cpu")
        self.descriptor = ModelLoader().load_from_file(str(weights))
        self.descriptor.eval()
        self.descriptor.to(self.device)
        self.scale = int(self.descriptor.scale)
        self.half = bool(self.descriptor.supports_half) and self.device.type == "cuda"
        if self.half:
            self.descriptor.half()
        self.tile = tile
        self.pad = pad

    def describe(self) -> dict:
        return {
            "architecture": self.descriptor.architecture.name,
            "scale": self.scale,
            "input_channels": int(self.descriptor.input_channels),
            "output_channels": int(self.descriptor.output_channels),
            "half": self.half,
            "device": str(self.device),
            "tile": self.tile,
            "pad": self.pad,
        }

    def _run_tile(self, tile_rgb: np.ndarray) -> np.ndarray:
        torch = self.torch
        tensor = torch.from_numpy(np.ascontiguousarray(tile_rgb)).to(self.device)
        tensor = tensor.permute(2, 0, 1).unsqueeze(0).float().div_(255.0)
        if self.half:
            tensor = tensor.half()
        with torch.inference_mode():
            out = self.descriptor(tensor)
            out = out.clamp(0.0, 1.0).squeeze(0).permute(1, 2, 0).float().cpu().numpy()
        return (out * 255.0 + 0.5).astype(np.uint8)

    def run(self, rgb: np.ndarray) -> np.ndarray:
        """Tiled inference for a 1x (or Nx, then Lanczos back) model."""
        h, w = rgb.shape[:2]
        if self.scale == 1:
            out = np.empty_like(rgb, dtype=np.uint8)
            for y0 in range(0, h, self.tile):
                for x0 in range(0, w, self.tile):
                    y1, x1 = min(y0 + self.tile, h), min(x0 + self.tile, w)
                    py0, px0 = max(0, y0 - self.pad), max(0, x0 - self.pad)
                    py1, px1 = min(h, y1 + self.pad), min(w, x1 + self.pad)
                    res = self._run_tile(rgb[py0:py1, px0:px1])
                    top, left = y0 - py0, x0 - px0
                    out[y0:y1, x0:x1] = res[top:top + (y1 - y0), left:left + (x1 - x0)]
            return out
        # scale > 1: tile the upscaled result and Lanczos it back down.
        big = np.empty((h * self.scale, w * self.scale, rgb.shape[2]), dtype=np.uint8)
        for y0 in range(0, h, self.tile):
            for x0 in range(0, w, self.tile):
                y1, x1 = min(y0 + self.tile, h), min(x0 + self.tile, w)
                py0, px0 = max(0, y0 - self.pad), max(0, x0 - self.pad)
                py1, px1 = min(h, y1 + self.pad), min(w, x1 + self.pad)
                res = self._run_tile(rgb[py0:py1, px0:px1])
                top, left = (y0 - py0) * self.scale, (x0 - px0) * self.scale
                big[y0 * self.scale:y1 * self.scale, x0 * self.scale:x1 * self.scale] = \
                    res[top:top + (y1 - y0) * self.scale, left:left + (x1 - x0) * self.scale]
        return np.asarray(Image.fromarray(big).resize((w, h), Image.Resampling.LANCZOS))

    def close(self) -> None:
        self.descriptor = None
        if self.device.type == "cuda":
            self.torch.cuda.empty_cache()


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--source-root", default=DEFAULT_SOURCE,
                        help=f"directory holding <Character>/image-cN.png "
                             f"(default: {DEFAULT_SOURCE})")
    parser.add_argument("--output", default=DEFAULT_OUTPUT,
                        help=f"output directory (default: {DEFAULT_OUTPUT})")
    parser.add_argument("--model", default=DEFAULT_MODEL,
                        help=f"spandrel checkpoint (default: {DEFAULT_MODEL})")
    parser.add_argument("--strength", type=float, default=1.0,
                        help="blend of denoised RGB over the original, 0..1 (default: 1.0)")
    parser.add_argument("--tile", type=int, default=512, help="tile size (default: 512)")
    parser.add_argument("--pad", type=int, default=16, help="tile pad (default: 16)")
    parser.add_argument("--characters", default=",".join(CHARACTERS))
    parser.add_argument("--layers", default=",".join(LAYERS))
    parser.add_argument("--report", default=None,
                        help="JSON report path (default: <output>/../_denoise.json)")
    parser.add_argument("--model-name", default=None,
                        help="human readable model name for the report "
                             "(default: derived from the checkpoint file)")
    parser.add_argument("--model-page", default=None,
                        help="model page / source URL for the report")
    parser.add_argument("--weights-url", default=None,
                        help="download URL of the checkpoint for the report")
    args = parser.parse_args(argv)

    if not 0.0 <= args.strength <= 1.0:
        parser.error("--strength must be within 0..1")

    src_root = resolve(args.source_root)
    out_root = resolve(args.output)
    weights = resolve(args.model)
    report_path = resolve(args.report) if args.report else out_root.parent / "_denoise.json"
    characters = [c.strip() for c in args.characters.split(",") if c.strip()]
    layers = [l.strip() for l in args.layers.split(",") if l.strip()]

    for character in characters:
        for layer in layers:
            if not (src_root / character / f"image-{layer}.png").is_file():
                parser.error(f"missing source: {src_root / character / f'image-{layer}.png'}")

    weights_sha = sha256_file(weights)
    model_meta = dict(MODEL_META.get(weights.name, {"name": weights.stem}))
    if args.model_name:
        model_meta["name"] = args.model_name
    if args.model_page:
        model_meta["page"] = args.model_page
    if args.weights_url:
        model_meta["weights_url"] = args.weights_url
    print(f"model: {weights} (sha256 {weights_sha})")
    print(f"strength: {args.strength:g}; tile={args.tile} pad={args.pad}")

    started_all = time.perf_counter()
    denoiser = Denoiser(weights, tile=args.tile, pad=args.pad)
    info = denoiser.describe()
    print(f"spandrel: {info['architecture']} scale={info['scale']} "
          f"fp16={info['half']} device={info['device']}")

    records = []
    try:
        for character in characters:
            for layer in layers:
                src_path = src_root / character / f"image-{layer}.png"
                dst_path = out_root / character / f"image-{layer}.png"
                with Image.open(src_path) as opened:
                    opened.load()
                    icc = opened.info.get("icc_profile")
                    rgba = np.asarray(opened.convert("RGBA"))
                    size = opened.size
                rgb = rgba[:, :, :3]
                alpha = rgba[:, :, 3].copy()

                started = time.perf_counter()
                denoised = denoiser.run(rgb)
                if args.strength < 1.0:
                    blended = (rgb.astype(np.float32) * (1.0 - args.strength)
                               + denoised.astype(np.float32) * args.strength)
                    denoised = np.clip(np.rint(blended), 0, 255).astype(np.uint8)
                elapsed = time.perf_counter() - started

                delta = denoised.astype(np.int16) - rgb.astype(np.int16)
                mad = float(np.abs(delta).mean(dtype=np.float64))
                mad_opaque = float(np.abs(delta[alpha > 0]).mean(dtype=np.float64)) \
                    if np.any(alpha > 0) else 0.0

                dst_path.parent.mkdir(parents=True, exist_ok=True)
                out = Image.merge("RGBA", (
                    Image.fromarray(np.ascontiguousarray(denoised[:, :, 0]), "L"),
                    Image.fromarray(np.ascontiguousarray(denoised[:, :, 1]), "L"),
                    Image.fromarray(np.ascontiguousarray(denoised[:, :, 2]), "L"),
                    Image.fromarray(np.ascontiguousarray(alpha), "L"),
                ))
                kwargs = {"format": "PNG", "compress_level": 6}
                if icc:
                    kwargs["icc_profile"] = icc
                out.save(dst_path, **kwargs)

                with Image.open(dst_path) as check:
                    check_rgba = np.asarray(check.convert("RGBA"))
                alpha_ok = bool(np.array_equal(check_rgba[:, :, 3], alpha))

                records.append({
                    "character": character,
                    "layer": layer,
                    "source": str(src_path.relative_to(ROOT)).replace("\\", "/")
                    if src_path.is_relative_to(ROOT) else str(src_path),
                    "path": str(dst_path.relative_to(ROOT)).replace("\\", "/")
                    if dst_path.is_relative_to(ROOT) else str(dst_path),
                    "size": list(size),
                    "seconds": round(elapsed, 3),
                    "mad_rgb": round(mad, 4),
                    "mad_rgb_opaque": round(mad_opaque, 4),
                    "alpha_identical": alpha_ok,
                    "sha256": sha256_file(dst_path),
                })
                print(f"{character}/image-{layer}: {size[0]}x{size[1]} in {elapsed:.2f}s "
                      f"mean|dRGB|={mad:.3f} (opaque {mad_opaque:.3f}) alpha_ok={alpha_ok}")
    finally:
        denoiser.close()

    total = time.perf_counter() - started_all
    print(f"\n{len(records)} image(s) in {total:.2f}s "
          f"(mean {np.mean([r['mad_rgb'] for r in records]):.3f} |dRGB|)")

    report = {
        "generated_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "model": {
            **model_meta,
            "weights": str(weights.relative_to(ROOT)).replace("\\", "/")
            if weights.is_relative_to(ROOT) else str(weights),
            "sha256": weights_sha,
            **info,
        },
        "pipeline": {
            "source_root": str(src_root),
            "output_root": str(out_root),
            "rgb": "model (tiled 1x) over RGB only",
            "strength": args.strength,
            "alpha": "copied bit-identically from the source",
            "png": {"compress_level": 6, "icc": "preserved when present"},
        },
        "images": records,
        "total_seconds": round(total, 3),
        "mean_mad_rgb": round(float(np.mean([r["mad_rgb"] for r in records])), 4),
    }
    report_path.parent.mkdir(parents=True, exist_ok=True)
    report_path.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"report: {report_path}")
    return 0 if all(r["alpha_identical"] for r in records) else 1


if __name__ == "__main__":
    raise SystemExit(main())
