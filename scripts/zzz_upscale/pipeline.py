"""Per-image upscale pipeline (model passes, blur blend, atomic output)."""

from __future__ import annotations

import logging
import shutil
from pathlib import Path

import numpy as np
from PIL import Image, ImageFilter

from .blend import (
    blend_soft_sharp,
    box_blur_gray,
    compute_blur_mask,
    guided_filter_gray,
    halo_dither_rgba,
    resize_and_feather_mask,
    smoothstep,
)
from .config import MAX_OOM_RETRIES, MIN_TILE, TileOOM, UpscaleResult
from .imaging import atomic_replace, crop_transparent_rows, load_source, run_model_pipeline, write_temp_png
from .paths import passes_needed, target_size
from .upscalers import _torch_empty_cache

logger = logging.getLogger("upscale_wallpapers")


def _dump_mask(mask_t, blur_debug, rel, warnings_list):
    """Write an 8-bit debug PNG; debug output must never fail the batch."""
    try:
        dump_path = Path(blur_debug) / (rel.as_posix() + ".mask.png")
        dump_path.parent.mkdir(parents=True, exist_ok=True)
        pixels = (np.clip(mask_t, 0.0, 1.0) * np.float32(255.0) + np.float32(0.5)).astype(np.uint8)
        Image.fromarray(pixels).save(dump_path, format="PNG")
        logger.debug("wrote blur mask -> %s", dump_path)
    except Exception as exc:  # debug output must never fail the batch
        warnings_list.append(f"could not write blur mask: {exc}")
        logger.warning("could not write blur mask for %s: %s", rel.as_posix(), exc)


def _move_original(path, original_dest):
    """Move the original aside before the upscaled file replaces it."""
    original_dest.parent.mkdir(parents=True, exist_ok=True)
    shutil.move(str(path), str(original_dest))
    logger.info("moved original -> %s", original_dest)


def _write_compare_alt(alt_img, compare_dir, rel, icc_profile, expected_size, compress):
    """Atomically mirror the opposite variant into the compare tree."""
    if alt_img is None:
        return False, None
    if not compare_dir:
        alt_img.close()
        return False, None

    alt_dest = Path(compare_dir) / rel
    try:
        alt_dest.parent.mkdir(parents=True, exist_ok=True)
        tmp_path = write_temp_png(
            alt_img, alt_dest, icc_profile, expected_size, compress
        )
        atomic_replace(tmp_path, alt_dest)
        logger.info("wrote alternate -> %s", alt_dest)
        return True, None
    except Exception as exc:
        alt_img.close()
        message = f"could not write compare alternate {alt_dest}: {exc}"
        logger.warning("%s", message)
        return False, message


def process_image(path, upscaler, settings):
    """Upscale one image to its output path and move the original if allowed.

    Returns an ``UpscaleResult`` whose status is ``"processed"``, ``"skipped"``
    or ``"failed"`` (destination conflict for the original).  Any exception is
    deliberately left to the caller so one bad file cannot abort the batch.
    """
    path = Path(path)
    rel = path.relative_to(settings.root)
    warnings_list = []
    need_soft = settings.blur_protect == "on" or bool(settings.compare_dir)

    source = load_source(path, rel)
    if settings.crop_transparent:
        source, top, bottom = crop_transparent_rows(source, settings.crop_alpha_threshold)
        if top or bottom:
            logger.info(
                "%s: cropped %dpx top / %dpx bottom (content %dpx tall)",
                rel.as_posix(), top, bottom, source.height,
            )

    # b. already large enough?  (--force overrides).  The cropped height is
    #    what matters, because the art must fill the target height.
    if source.height >= settings.target_height and not settings.force:
        logger.info("skipping %s: already %dpx tall (target %dpx)", rel.as_posix(), source.height, settings.target_height)
        return UpscaleResult("skipped", False, warnings_list, False)

    rgb, alpha = source.rgb, source.alpha
    fully_opaque = alpha is not None and int(alpha.min()) == 255 and int(alpha.max()) == 255
    need_halo = settings.halo_protect == "on" and source.had_alpha and alpha is not None and not fully_opaque
    target_w, target_h = target_size(source.width, source.height, settings.target_height)

    # Resolve the output now (and create its parent early so a bad path fails
    # before model work).  Originals can only move when output is in place.
    out_root = Path(settings.output_root or settings.root)
    out_path = out_root / rel
    out_path.parent.mkdir(parents=True, exist_ok=True)
    same_root = out_root.resolve() == Path(settings.root).resolve()
    movable = same_root and not settings.no_move_originals and not settings.dry_run and Path(settings.originals_root).resolve() != Path(settings.root).resolve()

    original_dest = None
    if movable:
        original_dest = Path(settings.originals_root) / rel
        if original_dest.exists():
            logger.error("original destination already exists; not moving: %s (file left untouched)", original_dest)
            return UpscaleResult("failed", False, warnings_list, False)

    # d-pre. Soft variant + sharpness mask come from the ORIGINAL source, before
    #        any model work.  This keeps the two A/B variants on one model pass.
    soft_img = None
    mask_t = None
    if need_soft or need_halo:
        soft_img = Image.fromarray(rgb).resize((target_w, target_h), Image.LANCZOS)
        if need_soft:
            source_mask = compute_blur_mask(
                rgb, window=0,
                lo=float(settings.blur_thresholds[0]), hi=float(settings.blur_thresholds[1]),
            )
            mask_t = resize_and_feather_mask(source_mask, target_w, target_h)
            del source_mask
            if settings.blur_debug:
                _dump_mask(mask_t, settings.blur_debug, rel, warnings_list)

    # d. one or two chained x4 model passes
    passes = passes_needed(source.height, target_h)
    if source.height * (4**passes) < target_h:
        logger.warning(
            "%s: only %dpx tall after %d x4 pass(es), still below %dpx; "
            "Lanczos will enlarge the remaining distance.",
            rel.as_posix(), source.height * (4**passes), passes, target_h,
        )
    logger.info(
        "upscaling %s: %dx%d -> %dx%d (%d x4 pass%s)", rel.as_posix(), source.width,
        source.height, target_w, target_h, passes, "" if passes == 1 else "es",
    )

    # e. Model work, with an OOM retry that halves the tile.  The whole
    #    RGB+alpha block is retried so a half-written pair is never reused.
    oom_retries = 0
    while True:
        try:
            sharp_img, alpha_img = run_model_pipeline(
                rgb, alpha, upscaler, passes, target_w, target_h, source.had_alpha,
                alpha_upscale=settings.alpha_upscale,
            )
            break
        except TileOOM as exc:
            _torch_empty_cache()
            current_tile = int(getattr(upscaler, "tile", 0) or 0)
            if oom_retries >= MAX_OOM_RETRIES:
                raise RuntimeError(
                    f"VRAM exhausted at tile {current_tile}: {exc}"
                ) from exc
            new_tile = max(MIN_TILE, current_tile // 2) if current_tile else MIN_TILE
            if current_tile and new_tile >= current_tile:
                raise RuntimeError(
                    f"VRAM exhausted at tile {current_tile}: {exc}"
                ) from exc
            upscaler.set_tile(new_tile)
            oom_retries += 1
            message = (
                f"CUDA out of memory; retry {oom_retries}/{MAX_OOM_RETRIES} "
                f"with tile={new_tile}"
            )
            warnings_list.append(message)
            logger.warning("%s: %s", rel.as_posix(), message)

    # Halo RGB: transfer the guided model's luminance detail onto the source
    # halo RGB with a clamped luminance ratio.  This preserves the source
    # hue/saturation while removing flat-area grain and source-upscale
    # staircasing.  Computed while both sharp_img and soft_img are still alive.
    halo_guided_img = None
    if need_halo:
        soft_rgb = np.asarray(soft_img, dtype=np.float32)
        model_rgb = np.asarray(sharp_img, dtype=np.float32)
        soft_y = (np.float32(0.299) * soft_rgb[:, :, 0]
                  + np.float32(0.587) * soft_rgb[:, :, 1]
                  + np.float32(0.114) * soft_rgb[:, :, 2])
        model_y = (np.float32(0.299) * model_rgb[:, :, 0]
                   + np.float32(0.587) * model_rgb[:, :, 1]
                   + np.float32(0.114) * model_rgb[:, :, 2])
        guided_y = guided_filter_gray(model_y, soft_y / np.float32(255.0), radius=3, eps=0.005)
        # Hue/saturation preserving: scale the source RGB uniformly by the
        # guided model luminance ratio. Clamped so dark areas cannot blow up.
        scale = np.clip(guided_y / np.maximum(soft_y, np.float32(1.0)),
                        np.float32(0.75), np.float32(1.33))
        ratio_rgb = np.clip(soft_rgb * scale[:, :, None], 0.0, 255.0)
        halo_guided_img = Image.fromarray(
            np.rint(ratio_rgb).astype(np.uint8)
        )
        del soft_rgb, model_rgb, soft_y, model_y, guided_y, scale, ratio_rgb

    rgb = None
    alpha = None

    # f. Blur protection blend.  The compare directory always receives the
    #    *opposite* mode's output, so an A/B pair proves both variants came
    #    from the same single model pass.
    alt_img = None
    if need_soft:
        if settings.blur_protect == "on":
            final_img = blend_soft_sharp(soft_img, sharp_img, mask_t)
            alt_img = sharp_img
        else:
            final_img = sharp_img
            alt_img = blend_soft_sharp(soft_img, sharp_img, mask_t)
    else:
        final_img = sharp_img
    sharp_img = None

    if need_halo:
        # alpha_img is mode L at target size
        a = np.asarray(alpha_img, dtype=np.float32) / np.float32(255.0)
        # soft where semi-transparent; sharp where opaque. Full soft from a>=8/255,
        # fade back to sharp over 232..254 to protect opaque content.
        soft_w = smoothstep(a, 0.0, 8.0 / 255.0) * (np.float32(1.0) - smoothstep(a, 232.0 / 255.0, 254.0 / 255.0))
        sharp_w = np.float32(1.0) - soft_w
        radius = max(1, int(round(min(target_w, target_h) * 0.0015)))
        sharp_w = box_blur_gray(sharp_w, radius)
        # hard invariant: opaque pixels stay byte-identical to the model output
        sharp_w[a >= (254.0 / 255.0)] = np.float32(1.0)
        sharp_w = np.ascontiguousarray(np.clip(sharp_w, 0.0, 1.0), dtype=np.float32)
        try:
            new_final = blend_soft_sharp(halo_guided_img, final_img, sharp_w)
            final_img.close()
            final_img = new_final
            if alt_img is not None:
                new_alt = blend_soft_sharp(halo_guided_img, alt_img, sharp_w)
                alt_img.close()
                alt_img = new_alt
        finally:
            if halo_guided_img is not None:
                halo_guided_img.close()
                halo_guided_img = None
        del a, soft_w, sharp_w

    # Teardown exactly once, after the halo step, on every path.
    if soft_img is not None:
        soft_img.close()
        soft_img = None
    mask_t = None

    # f2. Masked post-halo blur: smooth residual alpha/RGB blocking only in
    #     the semi-transparent band. Opaque (a=255) and clear (a=0) pixels are
    #     excluded by the weight, so they stay bit-identical.
    if need_halo and settings.halo_blur > 0:
        sigma = float(settings.halo_blur)
        a01 = np.asarray(alpha_img, dtype=np.float32) / np.float32(255.0)
        blur_w = smoothstep(a01, 0.0, np.float32(16.0 / 255.0)) * (
            np.float32(1.0) - smoothstep(a01, np.float32(232.0 / 255.0), np.float32(1.0))
        )
        blur_w = np.ascontiguousarray(np.clip(blur_w, 0.0, 1.0), dtype=np.float32)
        keep_w = np.ascontiguousarray(np.float32(1.0) - blur_w, dtype=np.float32)

        blurred = final_img.filter(ImageFilter.GaussianBlur(sigma))
        new_final = blend_soft_sharp(blurred, final_img, keep_w)
        blurred.close()
        final_img.close()
        final_img = new_final
        if alt_img is not None:
            blurred_alt = alt_img.filter(ImageFilter.GaussianBlur(sigma))
            new_alt = blend_soft_sharp(blurred_alt, alt_img, keep_w)
            blurred_alt.close()
            alt_img.close()
            alt_img = new_alt

        alpha_before = np.asarray(alpha_img, dtype=np.float32)
        alpha_blurred = np.asarray(alpha_img.filter(ImageFilter.GaussianBlur(sigma)), dtype=np.float32)
        alpha_out = np.clip(
            np.rint(alpha_before * keep_w + alpha_blurred * blur_w), 0.0, 255.0
        ).astype(np.uint8)
        alpha_img.close()
        alpha_img = Image.fromarray(alpha_out)
        del a01, blur_w, keep_w, blurred, alpha_before, alpha_blurred, alpha_out

    # g. Straight recombine - no premultiply.  Alpha is never blended, so both
    #    A/B variants receive the exact same alpha band.
    if source.had_alpha:
        out_img = Image.merge("RGBA", (*final_img.split(), alpha_img))
        final_img.close()
        if alt_img is not None:
            alt_rgba = Image.merge("RGBA", (*alt_img.split(), alpha_img))
            alt_img.close()
            alt_img = alt_rgba
        alpha_img.close()
    else:
        out_img = final_img

    # Break 8-bit contour banding inside semi-transparent halos with a
    # deterministic +/-1 LSB triangular dither (main and compare alternate get
    # the identical pattern).
    if need_halo and settings.halo_dither == "on":
        dithered = halo_dither_rgba(out_img)
        out_img.close()
        out_img = dithered
        if alt_img is not None:
            alt_dithered = halo_dither_rgba(alt_img)
            alt_img.close()
            alt_img = alt_dithered

    # h/i. write beside the output, validate, then atomically replace it.
    tmp_path = write_temp_png(
        out_img, out_path, source.icc_profile, (target_w, target_h),
        settings.png_compress_level,
    )

    # j. The original is moved aside *before* the final os.replace(): the
    #    destination path is about to receive the upscaled image, so the
    #    original bytes must already be safe in the originals tree.  The temp
    #    output was fully validated above; if the move or the replace fails the
    #    original is rolled back and never lost.
    moved = False
    if original_dest is not None:
        try:
            _move_original(path, original_dest)
            moved = True
        except Exception:
            tmp_path.unlink(missing_ok=True)
            raise

    try:
        atomic_replace(tmp_path, out_path)
    except Exception:
        # Put the original back if the atomic replace could not be completed.
        if moved and original_dest is not None and not path.exists() and original_dest.exists():
            try:
                shutil.move(str(original_dest), str(path))
            except Exception:
                logger.exception("could not roll the original back to %s", path)
        tmp_path.unlink(missing_ok=True)
        raise

    logger.info("wrote %s (%dx%d)", out_path, target_w, target_h)
    if settings.no_move_originals:
        logger.debug("kept original (--no-move-originals): %s", rel.as_posix())

    # k. Only after the successful replace: mirror the alternate into the
    #    compare tree, keyed on the output-relative path.
    out_rel = out_path.relative_to(out_root)
    alt_written, alt_warning = _write_compare_alt(
        alt_img, settings.compare_dir, out_rel, source.icc_profile,
        (target_w, target_h), settings.png_compress_level,
    )
    if alt_warning:
        warnings_list.append(alt_warning)

    return UpscaleResult("processed", moved, warnings_list, alt_written)
