"""Self-test for sr6k: no torch, GPU or model weights required.

Run with::

    $env:PYTHONPATH="$PWD\\scripts"; python -m sr6k.selftest

Writes only under ``%TEMP%\\sr6k_selftest`` (removed unless ``--keep``).
"""

from __future__ import annotations

import ast
import json
import shutil
import sys
import tempfile
import time
from pathlib import Path

import numpy as np

from .alpha import ALPHA_COLLAPSE, alpha_via_model, opaque_alpha
from .detail import detail_map, protect_detail
from .errors import Sr6kConfigError, Sr6kJobError
from .guided import box_mean
from .io_png import read_png_size, read_source, sha256_file, write_png_atomic
from .manifest import (
    empty_manifest,
    existing_output_valid,
    load_manifest,
    merge_layer_result,
    verification_block,
    write_manifest_atomic,
)
from .resample import (
    area_axis_weights,
    area_resample_1d,
    linear_to_srgb,
    resolve_rgb,
    resolve_to_target,
    srgb_to_linear,
    target_size,
)
from .shards import (
    merge_shard_manifests,
    ratio_shard_bounds,
    shard_jobs,
    shard_lock_name,
    shard_manifest_name,
    validate_shard_ratio,
)
from .stages import (
    PipelineConfig,
    discover_tree_pngs,
    JobPlan,
    plan_jobs,
    plan_tree_jobs,
    quantize_dither,
    run_job,
    skipped_existing_entry,
)
from .tta import TTA_ORIENTATIONS, apply_orientation, invert_orientation, tta_upscale
from .types import BackendInfo, JobPlan as JobPlanType, ModelSpec
from .verify import check_layer_entries, ramp_widths

TMP_ROOT = Path(tempfile.gettempdir()) / "sr6k_selftest"
REPO_ROOT = Path(__file__).resolve().parents[2]


class Checker:
    def __init__(self) -> None:
        self.passed = 0
        self.failed = 0
        self.failures: list[str] = []

    def check(self, name: str, fn) -> None:
        try:
            fn()
        except Exception as exc:  # noqa: BLE001 - selftest reports everything
            self.failed += 1
            self.failures.append(f"{name}: {type(exc).__name__}: {exc}")
            print(f"FAIL {name}: {type(exc).__name__}: {exc}")
        else:
            self.passed += 1
            print(f"PASS {name}")


def synthetic_card(width: int = 200, height: int = 120) -> np.ndarray:
    """RGBA uint8 card: soft-edged disc, transparent corner, opaque square."""
    yy, xx = np.mgrid[0:height, 0:width].astype(np.float64)
    cx = width * 0.46
    cy = height * 0.50
    radius = min(width, height) * 0.34
    dist = np.sqrt((xx - cx) ** 2 + (yy - cy) ** 2)
    alpha = np.clip((radius + 2.0 - dist) / 4.0, 0.0, 1.0)

    # transparent corner (top-right)
    alpha[:20, width - 20 :] = 0.0
    # opaque square (bottom-left)
    alpha[height - 30 :, :30] = 1.0

    r = np.clip(0.20 + 0.70 * (xx / max(width - 1, 1)), 0.0, 1.0)
    g = np.clip(0.10 + 0.75 * (yy / max(height - 1, 1)), 0.0, 1.0)
    b = np.clip(0.35 + 0.45 * ((xx + yy) / max(width + height - 2, 1)), 0.0, 1.0)
    rgb = np.stack([r, g, b], axis=2)
    # keep RGB defined (premultiplied-looking) where alpha is 0
    rgb = np.where(alpha[:, :, None] > 0.0, rgb, 0.15)

    rgba = np.dstack(
        [np.round(rgb * 255.0).astype(np.uint8), np.round(alpha * 255.0).astype(np.uint8)]
    )
    return rgba


class FakeX4Backend:
    """Deterministic nearest-replicate x4 + 3x3 box blur (dihedral-equivariant)."""

    def __init__(self) -> None:
        self.calls = 0
        self.info = BackendInfo(
            kind="fake-x4",
            scale=4,
            tile=64,
            tile_pad=32,
            device="cpu",
            quantized_io=False,
        )

    def upscale(self, rgb: np.ndarray) -> np.ndarray:
        self.calls += 1
        a = np.asarray(rgb, dtype=np.float64)
        up = np.repeat(np.repeat(a, 4, axis=0), 4, axis=1)
        padded = np.pad(up, ((1, 1), (1, 1), (0, 0)), mode="edge")
        h, w = up.shape[0], up.shape[1]
        acc = np.zeros_like(up)
        for dy in range(3):
            for dx in range(3):
                acc += padded[dy : dy + h, dx : dx + w]
        return (acc / 9.0).astype(np.float32)


def _approx(a: float, b: float, tol: float = 1e-9) -> None:
    if abs(float(a) - float(b)) > tol:
        raise AssertionError(f"{a!r} != {b!r} (tol {tol})")


def _run_checks(checker: Checker, keep: bool) -> int:
    # ---------------------------------------------------------------- geometry
    def test_target_size() -> None:
        if target_size(2552, 1080, 3456) != (8166, 3456):
            raise AssertionError(target_size(2552, 1080, 3456))
        if target_size(1920, 1080, 3456) != (6144, 3456):
            raise AssertionError(target_size(1920, 1080, 3456))

    checker.check("target_size 2552/1920 -> 8166/6144", test_target_size)

    rng = np.random.default_rng(7)

    def test_resample_identity() -> None:
        x = rng.random((7, 5, 3), dtype=np.float32)
        y = resolve_to_target(x, 5, 7)
        if not np.array_equal(x, y):
            raise AssertionError("resolve_to_target identity is not bit-exact")
        z = area_resample_1d(x, 0, 7)
        if not np.array_equal(x, z):
            raise AssertionError("area_resample_1d identity is not bit-exact")

    checker.check("resample identity is bit-exact", test_resample_identity)

    def test_integer_ratio() -> None:
        x = np.arange(64, dtype=np.float64).reshape(8, 8)
        y = area_resample_1d(x, 0, 4)
        expected = x.reshape(4, 2, 8).mean(axis=1)
        if not np.allclose(y, expected, atol=1e-9):
            raise AssertionError("2:1 vertical area mean mismatch")

    checker.check("resample integer ratio = block mean", test_integer_ratio)

    def test_1_25_reference() -> None:
        x = rng.random((2, 5, 3), dtype=np.float32)
        weights = area_axis_weights(4, 5)
        expected = np.einsum("ij,ajc->aic", weights, x.astype(np.float64))
        actual = area_resample_1d(x, 1, 4)
        if not np.allclose(actual, expected, atol=2e-7):
            raise AssertionError(
                f"1.25 area mismatch max={np.max(np.abs(actual - expected))}"
            )
        x0 = rng.random((5, 2, 3), dtype=np.float32)
        expected0 = np.einsum("ij,jac->iac", area_axis_weights(4, 5), x0.astype(np.float64))
        actual0 = area_resample_1d(x0, 0, 4)
        if not np.allclose(actual0, expected0, atol=2e-7):
            raise AssertionError("1.25 vertical area mismatch")

    checker.check("1.25 ratio matches dense float64 weights", test_1_25_reference)

    def test_monotone() -> None:
        x = np.linspace(0.0, 1.0, 100, dtype=np.float32)
        y = area_resample_1d(x, 0, 80)
        if not np.all(np.diff(y) >= -1e-7):
            raise AssertionError("resampled ramp is not monotone")
        if float(y.min()) < 0.0 or float(y.max()) > 1.0:
            raise AssertionError("resampled ramp left [0,1]")

    checker.check("resample monotone and bounded", test_monotone)

    def test_linear_midpoint() -> None:
        x = np.zeros((1, 2, 3), dtype=np.float32)
        x[0, 1, :] = 1.0
        y = resolve_rgb(x, 1, 1)
        value = int(round(float(y[0, 0, 0]) * 255.0))
        if value not in (187, 188):
            raise AssertionError(
                f"linear-light midpoint is {value}, expected ~188 (not 128)"
            )
        _approx(float(srgb_to_linear(np.float64(0.5))), 0.21404114048223255, 1e-12)
        _approx(float(linear_to_srgb(np.float64(0.21404114048223255))), 0.5, 1e-12)

    checker.check("linear-light midpoint ~188 (not 128)", test_linear_midpoint)

    def test_srgb_exact_reference() -> None:
        # Exact float64 IEC 61966-2-1 reference (the pre-optimisation form).
        def ref_to_linear(x):
            x = np.asarray(x, dtype=np.float64)
            return np.where(
                x <= 0.04045,
                x / 12.92,
                ((x + 0.055) / 1.055) ** 2.4,
            )

        def ref_to_srgb(x):
            x = np.asarray(x, dtype=np.float64)
            return np.where(
                x <= 0.0031308,
                x * 12.92,
                1.055 * np.power(np.maximum(x, 0.0), 1.0 / 2.4) - 0.055,
            )

        samples = np.concatenate(
            [
                np.array(
                    [
                        -0.1,
                        0.0,
                        0.0404499999,
                        0.04045,
                        0.0404500001,
                        0.5,
                        1.0,
                    ]
                ),
                np.arange(256, dtype=np.float64) / 255.0,
                rng.random(200_000),
            ]
        )
        if not np.array_equal(srgb_to_linear(samples), ref_to_linear(samples)):
            raise AssertionError("sRGB -> linear deviates from the exact reference")
        linear_samples = np.concatenate(
            [
                np.array(
                    [
                        -0.1,
                        0.0,
                        0.0031307999,
                        0.0031308,
                        0.0031308001,
                        0.5,
                        1.0,
                    ]
                ),
                np.arange(256, dtype=np.float64) / 255.0,
                rng.random(200_000),
            ]
        )
        if not np.array_equal(
            linear_to_srgb(linear_samples), ref_to_srgb(linear_samples)
        ):
            raise AssertionError("linear -> sRGB deviates from the exact reference")
        # 0-d scalar calls keep working (used by the midpoint check).
        _approx(float(srgb_to_linear(np.float64(0.5))), 0.21404114048223255, 1e-15)
        _approx(
            float(linear_to_srgb(np.float64(0.5))),
            float(ref_to_srgb(np.float64(0.5))),
            0.0,
        )

    checker.check("sRGB transfers match the exact float64 reference", test_srgb_exact_reference)

    def test_resolve_rgb_identity() -> None:
        x = rng.random((37, 23, 3), dtype=np.float32)
        y = resolve_rgb(x, 23, 37)
        if y.shape != x.shape or not np.array_equal(x, y):
            raise AssertionError("identity resolve_rgb is not bit-exact")
        z = x.copy()
        z[0, 0, 0] = 1.5
        z[0, 1, 0] = -0.25
        w = resolve_rgb(z, 23, 37)
        if float(w[0, 0, 0]) != 1.0 or float(w[0, 1, 0]) != 0.0:
            raise AssertionError("identity resolve_rgb does not clamp to [0,1]")

    checker.check("resolve_rgb identity is bit-exact (no transfer round trip)", test_resolve_rgb_identity)

    def test_guard_downscale_only() -> None:
        x = np.zeros((4, 4, 3), dtype=np.float32)
        try:
            resolve_to_target(x, 5, 4)
        except Sr6kConfigError as exc:
            if "horizontal" not in exc.message:
                raise AssertionError(f"axis name missing: {exc.message}")
        else:
            raise AssertionError("upscale was not rejected")

    checker.check("downscale-only guard names the axis", test_guard_downscale_only)

    # --------------------------------------------------------------------- TTA
    def test_orientations() -> None:
        x = rng.random((13, 9, 3), dtype=np.float32)
        for orientation in TTA_ORIENTATIONS:
            y = apply_orientation(x, orientation)
            z = invert_orientation(y, orientation)
            if z.shape != x.shape or not np.array_equal(z, x):
                raise AssertionError(f"round trip failed for {orientation}")

    checker.check("8 orientation round trips", test_orientations)

    def test_tta_equivariance() -> None:
        rgb = rng.random((24, 32, 3), dtype=np.float32)
        backend = FakeX4Backend()
        single = backend.upscale(rgb)
        averaged, count = tta_upscale(backend.upscale, rgb, TTA_ORIENTATIONS)
        if count != 8:
            raise AssertionError(f"eval_count {count} != 8")
        if averaged.shape != single.shape:
            raise AssertionError("TTA shape mismatch")
        if not np.allclose(averaged, single, atol=2e-5, rtol=0):
            raise AssertionError(
                f"TTA != single pass (max diff {np.max(np.abs(averaged - single))})"
            )

    checker.check("TTA == single pass for equivariant fake", test_tta_equivariance)

    def test_forward_counts() -> None:
        rgb = rng.random((8, 6, 3), dtype=np.float32)
        backend = FakeX4Backend()
        _, count = tta_upscale(backend.upscale, rgb, ("id",))
        if count != 1 or backend.calls != 1:
            raise AssertionError(f"single eval count {count}/{backend.calls}")
        backend.calls = 0
        _, count = tta_upscale(backend.upscale, rgb, TTA_ORIENTATIONS)
        if count != 8 or backend.calls != 8:
            raise AssertionError(f"tta eval count {count}/{backend.calls}")

    checker.check("forward counts 1 and 8", test_forward_counts)

    # ------------------------------------------------------------------- alpha
    card = synthetic_card()

    def test_alpha_collapse_arithmetic_mean() -> None:
        src = np.full((4, 5), 0.5, dtype=np.float32)
        r = np.float32(0.2)
        g = np.float32(0.5)
        b = np.float32(0.8)

        class SplitBackend:
            def upscale(self, patch: np.ndarray) -> np.ndarray:
                h, w = patch.shape[:2]
                out = np.empty((h * 4, w * 4, 3), dtype=np.float32)
                out[:, :, 0] = r
                out[:, :, 1] = g
                out[:, :, 2] = b
                return out

        alpha, meta = alpha_via_model(
            src, SplitBackend(), passes=1, out_w=5 * 4, out_h=4 * 4
        )
        expected = (float(r) + float(g) + float(b)) / 3.0
        if not np.allclose(alpha, expected, atol=1e-6, rtol=0):
            raise AssertionError(
                f"AAA collapse {float(alpha[0, 0])} != mean {expected}"
            )
        floor_mean = (
            (
                int(np.floor(float(r) * 255.0))
                + int(np.floor(float(g) * 255.0))
                + int(np.floor(float(b) * 255.0))
            )
            // 3
        ) / 255.0
        if abs(expected - floor_mean) < 1e-4:
            raise AssertionError("fixture cannot distinguish mean from floor-mean")
        if np.allclose(alpha, floor_mean, atol=1e-6, rtol=0):
            raise AssertionError("AAA collapse used integer floor division")
        luma = 0.2126 * float(r) + 0.7152 * float(g) + 0.0722 * float(b)
        if np.allclose(alpha, luma, atol=1e-6, rtol=0):
            raise AssertionError("AAA collapse used luminance weighting")
        if meta.get("collapse") != ALPHA_COLLAPSE or meta.get("passes") != 1:
            raise AssertionError(
                f"alpha meta collapse/passes {meta.get('collapse')!r}/"
                f"{meta.get('passes')!r}"
            )

    checker.check(
        "AAA collapse = arithmetic mean of R/G/B (not floor/luma)",
        test_alpha_collapse_arithmetic_mean,
    )

    def test_soft_alpha_not_binary() -> None:
        h = w = 64
        ramp = np.tile(np.linspace(0.0, 1.0, w, dtype=np.float32), (h, 1))
        rgb = np.full((h, w, 3), 0.4, dtype=np.float32)
        rgba = np.dstack(
            [
                np.round(rgb * 255.0).astype(np.uint8),
                np.round(ramp * 255.0).astype(np.uint8),
            ]
        )
        path = TMP_ROOT / "soft_alpha" / "soft.png"
        write_png_atomic(path, rgba, None, compress_level=1)
        out = TMP_ROOT / "soft_alpha" / "out" / "soft.png"
        job = JobPlanType(
            key="Soft|a0|fake-x4",
            source_path=str(path),
            source_size=(w, h),
            target_size=(w * 4, h * 4),
            ratio=(4.0, 4.0),
            est_evals=2,
            out_path=str(out),
            preview_path=str(out),
        )
        backend = FakeX4Backend()
        run_job(
            job,
            backend,
            PipelineConfig(
                target_height=h * 4, tta=False, seed=5, compress_level=1
            ),
            tmp_dir=TMP_ROOT / "tmp",
        )
        if backend.calls != 2:
            raise AssertionError(
                f"backend calls {backend.calls} != 2 (1 rgb + 1 alpha)"
            )
        from PIL import Image

        with Image.open(out) as im:
            alpha = np.asarray(im.getchannel("A"), dtype=np.uint8)
        low = int(0.02 * 255.0)
        high = int(0.98 * 255.0)
        soft = (alpha > low) & (alpha < high)
        if not soft.any():
            raise AssertionError(
                f"output alpha is binary; no value in ({low}, {high})"
            )
        if float(soft.mean()) < 0.01:
            raise AssertionError("output alpha has too few soft pixels")

    checker.check(
        "soft alpha is not binary (values inside 0.02..0.98)",
        test_soft_alpha_not_binary,
    )

    def test_fully_opaque_no_alpha_forward() -> None:
        h, w = 24, 32
        rgba = np.full((h, w, 4), 255, dtype=np.uint8)
        path = TMP_ROOT / "opaque" / "opaque.png"
        write_png_atomic(path, rgba, None, compress_level=1)
        out = TMP_ROOT / "opaque" / "out" / "opaque.png"
        job = JobPlanType(
            key="Opaque|a0|fake-x4",
            source_path=str(path),
            source_size=(w, h),
            target_size=(w * 4, h * 4),
            ratio=(4.0, 4.0),
            est_evals=1,
            out_path=str(out),
            preview_path=str(out),
        )
        backend = FakeX4Backend()
        entry = run_job(
            job,
            backend,
            PipelineConfig(
                target_height=h * 4, tta=False, seed=5, compress_level=1
            ),
            tmp_dir=TMP_ROOT / "tmp",
        )
        if backend.calls != 1:
            raise AssertionError(
                f"opaque backend calls {backend.calls} != 1 "
                "(alpha forward must be skipped)"
            )
        meta = entry["alpha_meta"]
        if meta.get("guide") != "skipped" or meta.get("passes") != 0:
            raise AssertionError(
                f"opaque alpha meta guide/passes "
                f"{meta.get('guide')!r}/{meta.get('passes')!r}"
            )
        if meta.get("collapse") != ALPHA_COLLAPSE:
            raise AssertionError(
                f"opaque alpha meta collapse {meta.get('collapse')!r} != "
                f"{ALPHA_COLLAPSE!r}"
            )
        from PIL import Image

        with Image.open(out) as im:
            alpha = np.asarray(im.getchannel("A"), dtype=np.uint8)
        if int(alpha.min()) != 255 or int(alpha.max()) != 255:
            raise AssertionError("opaque alpha is not exactly 1.0")

    checker.check(
        "fully opaque source -> alpha 1.0, no alpha forward",
        test_fully_opaque_no_alpha_forward,
    )

    def test_alpha_collapse_label_consistent() -> None:
        # The manifest ``pipeline.alpha`` block and every per-layer
        # ``alpha_meta`` must carry the identical collapse label; both are
        # built from ALPHA_COLLAPSE, and this check keeps them from drifting.
        pipeline_collapse = PipelineConfig().to_manifest_pipeline()["alpha"][
            "collapse"
        ]
        if pipeline_collapse != ALPHA_COLLAPSE:
            raise AssertionError(
                f"pipeline alpha collapse {pipeline_collapse!r} != "
                f"ALPHA_COLLAPSE {ALPHA_COLLAPSE!r}"
            )
        src = np.full((4, 4), 0.5, dtype=np.float32)

        class FlatBackend:
            def upscale(self, patch: np.ndarray) -> np.ndarray:
                return np.repeat(np.repeat(patch, 4, axis=0), 4, axis=1)

        _, meta = alpha_via_model(
            src, FlatBackend(), passes=1, out_w=16, out_h=16
        )
        if meta.get("collapse") != pipeline_collapse:
            raise AssertionError(
                f"alpha_meta collapse {meta.get('collapse')!r} != pipeline "
                f"collapse {pipeline_collapse!r}"
            )

    checker.check(
        "manifest pipeline collapse == per-layer alpha_meta collapse",
        test_alpha_collapse_label_consistent,
    )

    def test_trns_rgb_and_l() -> None:
        from PIL import Image

        rgb_path = TMP_ROOT / "trns_rgb.png"
        img = Image.new("RGB", (2, 2), (255, 0, 0))
        img.putpixel((0, 0), (0, 0, 0))
        img.save(rgb_path, transparency=(0, 0, 0))
        loaded = read_source(rgb_path)
        if not loaded.had_alpha or float(loaded.alpha.min()) != 0.0:
            raise AssertionError("RGB tRNS was discarded")

        l_path = TMP_ROOT / "trns_l.png"
        lum = Image.new("L", (2, 2), 255)
        lum.putpixel((0, 0), 0)
        lum.save(l_path, transparency=0)
        loaded_l = read_source(l_path)
        if not loaded_l.had_alpha or float(loaded_l.alpha.min()) != 0.0:
            raise AssertionError("L tRNS was discarded")

    checker.check("tRNS on RGB and L sources", test_trns_rgb_and_l)

    def test_16bit_rejected() -> None:
        from PIL import Image

        path = TMP_ROOT / "sixteen.png"
        arr = (np.arange(4, dtype=np.uint16) * 1000).reshape(2, 2)
        Image.fromarray(arr).save(path)
        try:
            read_source(path)
        except Sr6kJobError as exc:
            if str(path) not in exc.message:
                raise AssertionError("16-bit error does not name the path")
            if "non-8-bit" not in exc.message:
                raise AssertionError("16-bit error does not name the problem")
            if not any("8-bit" in hint for hint in exc.hints):
                raise AssertionError("16-bit error lacks remediation hint")
        else:
            raise AssertionError("16-bit source was silently accepted")

    checker.check("16-bit source rejected cleanly", test_16bit_rejected)

    def test_plan_rejects_oversized_target() -> None:
        from .types import ModelSpec

        spec = ModelSpec(name="fake-x4", scale=4, kind="torch", weights="")
        try:
            plan_jobs(
                characters=["Anby"],
                layers=["c0"],
                models=[spec],
                source_root=REPO_ROOT / "originalArt",
                family="Cunning Hares",
                target_height=9000,
                output_root=TMP_ROOT / "never-created",
                cfg=PipelineConfig(target_height=9000),
            )
        except Sr6kConfigError:
            return
        raise AssertionError("plan_jobs accepted a target above native x4")

    checker.check("plan_jobs rejects target above native x4", test_plan_rejects_oversized_target)

    def test_opaque_alpha() -> None:
        a = opaque_alpha(17, 11)
        if a.shape != (11, 17) or float(a.min()) != 1.0 or float(a.max()) != 1.0:
            raise AssertionError("opaque_alpha is not constant 1.0")

    checker.check("opaque alpha constant", test_opaque_alpha)

    def test_box_mean() -> None:
        x = rng.random((9, 7), dtype=np.float64)
        m = box_mean(x, 2)
        if m.shape != x.shape:
            raise AssertionError("box_mean shape")
        constant = box_mean(np.ones((5, 5)), 3)
        if not np.allclose(constant, 1.0):
            raise AssertionError("box_mean border counts are biased")
        # 3x3 corner window of a ramp must equal the analytic mean.
        ramp = np.arange(25, dtype=np.float64).reshape(5, 5)
        corner = box_mean(ramp, 1)[0, 0]
        _approx(corner, float(ramp[:2, :2].mean()), 1e-12)

    checker.check("box_mean true border counts", test_box_mean)

    # ----------------------------------------------------------- detail protect
    def test_detail_protect() -> None:
        flat = np.full((24, 24, 3), 0.2, dtype=np.float32)
        hallucinated = np.full((96, 96, 3), 0.5, dtype=np.float32)
        blended, stats = protect_detail(hallucinated, flat, window=7)
        if not np.allclose(blended, 0.2, atol=1e-4):
            raise AssertionError(
                f"flat region kept model output (mean {blended.mean():.4f})"
            )
        if stats["detail_mask_fraction"] < 0.99:
            raise AssertionError("flat region was not mapped to the soft fallback")
        if not (0.0 <= stats["blur_ratio"] <= 1.0):
            raise AssertionError("blur_ratio out of range")

        grid = (np.indices((32, 32)).sum(axis=0) % 2).astype(np.float32)
        detailed = np.repeat(grid[:, :, None], 3, axis=2)
        _, detail_stats = protect_detail(
            np.full((128, 128, 3), 0.5, dtype=np.float32), detailed, window=7
        )
        if detail_stats["mask_mean"] > 0.2:
            raise AssertionError(
                f"detailed region fell back too much ({detail_stats['mask_mean']:.3f})"
            )
        high, _ = detail_map(detailed, window=7)
        if float(high.min()) < 0.0 or float(high.max()) > 1.0:
            raise AssertionError("detail map left [0,1]")

    checker.check("detail protect: flat -> fallback, detail -> model", test_detail_protect)

    # ------------------------------------------------------------------ dither
    def test_dither() -> None:
        h, w = 48, 64
        rgb = rng.random((h, w, 3), dtype=np.float32)
        alpha = np.full((h, w), 0.5, dtype=np.float32)
        band = np.zeros((h, w), dtype=bool)
        band[16:32, 20:44] = True
        q1 = quantize_dither(rgb, alpha, band, seed=3, alpha_present=True)
        q2 = quantize_dither(rgb, alpha, band, seed=3, alpha_present=True)
        q3 = quantize_dither(rgb, alpha, band, seed=4, alpha_present=True)
        if not np.array_equal(q1, q2):
            raise AssertionError("dither is not deterministic for the same seed")
        base = np.clip(np.rint(rgb * 255.0), 0, 255).astype(np.uint8)
        outside = ~band
        if np.any(q1[:, :, :3][outside] != base[outside]):
            raise AssertionError("dither modified pixels outside the band")
        diff = np.abs(q1[:, :, :3].astype(np.int16) - base.astype(np.int16))
        if int(diff[band].max()) > 2:
            raise AssertionError(f"dither exceeds 2 LSB ({diff[band].max()})")
        if np.array_equal(q1[:, :, :3], q3[:, :, :3]):
            raise AssertionError("different seeds produced identical band dither")
        if not np.array_equal(q1[:, :, 3], np.full((h, w), 128, np.uint8)):
            raise AssertionError("alpha 0.5 did not quantise to 128")
        # Dither is band-limited to 8 <= alpha_u8 <= 247: fully transparent
        # pixels with a True band mask must stay untouched.
        transparent = np.zeros((h, w), dtype=np.float32)
        q_clear = quantize_dither(
            rgb, transparent, np.ones((h, w), dtype=bool), seed=3, alpha_present=True
        )
        if np.any(q_clear[:, :, :3] != base):
            raise AssertionError("dither leaked into alpha_u8 < 8 pixels")

    checker.check("dither determinism / 0 LSB outside / <=2 inside", test_dither)

    # --------------------------------------------------------------- e2e + IO
    e2e_dir = TMP_ROOT / "e2e"
    source_png = TMP_ROOT / "card.png"
    write_png_atomic(source_png, card, None, compress_level=1)
    job = JobPlanType(
        key="Card|c0|fake-x4",
        source_path=str(source_png),
        source_size=(200, 120),
        target_size=(533, 320),
        ratio=(533 / 200, 320 / 120),
        est_evals=9,
        out_path=str(e2e_dir / "run1" / "Card" / "c0" / "fake-x4.png"),
        preview_path=str(e2e_dir / "run1" / "_preview" / "Card" / "c0" / "fake-x4.png"),
    )
    cfg = PipelineConfig(
        target_height=320,
        tile=64,
        tile_pad=32,
        tta=True,
        seed=11,
        compress_level=1,
    )
    e2e_state: dict = {}

    def test_end_to_end() -> None:
        backend = FakeX4Backend()
        entry1 = run_job(job, backend, cfg, tmp_dir=TMP_ROOT / "tmp")
        # TTA = 8 RGB forwards + exactly 1 alpha forward.
        if backend.calls != 9:
            raise AssertionError(
                f"backend calls {backend.calls} != 9 (8 rgb + 1 alpha)"
            )
        if entry1["output_size"] != [533, 320]:
            raise AssertionError(f"entry size {entry1['output_size']}")
        if not entry1.get("detail_protect", {}).get("enabled"):
            raise AssertionError("detail_protect was not enabled")
        if not (0.0 <= entry1["detail_mask_fraction"] <= 1.0):
            raise AssertionError("detail_mask_fraction out of range")
        if entry1["blur_ratio"] is None or not (0.0 <= entry1["blur_ratio"] <= 1.0):
            raise AssertionError("blur_ratio missing/out of range")
        meta = entry1["alpha_meta"]
        if meta.get("upscale") != "model-aaa":
            raise AssertionError(f"alpha upscale is {meta.get('upscale')!r}")
        if meta.get("guide") != "aaa-model":
            raise AssertionError(f"alpha guide is {meta.get('guide')!r}")
        if meta.get("passes") != 1:
            raise AssertionError(f"alpha passes is {meta.get('passes')!r}")
        pipeline_collapse = cfg.to_manifest_pipeline()["alpha"]["collapse"]
        if meta.get("collapse") != pipeline_collapse:
            raise AssertionError(
                f"alpha collapse {meta.get('collapse')!r} != manifest pipeline "
                f"{pipeline_collapse!r}"
            )
        if meta.get("binary") is not False:
            raise AssertionError(f"alpha binary flag is {meta.get('binary')!r}")
        for key in ("exterior_max", "interior_min", "band_pixels"):
            if key not in meta:
                raise AssertionError(f"alpha meta misses {key!r}")
        from PIL import Image

        with Image.open(job.out_path) as im:
            if im.size != (533, 320) or im.mode != "RGBA":
                raise AssertionError(f"output {im.size} {im.mode}")
            if im.size != (533, 320):
                raise AssertionError("pixel size")
        job2 = JobPlanType(
            key=job.key,
            source_path=job.source_path,
            source_size=job.source_size,
            target_size=job.target_size,
            ratio=job.ratio,
            est_evals=job.est_evals,
            out_path=str(e2e_dir / "run2" / "Card" / "c0" / "fake-x4.png"),
            preview_path=str(e2e_dir / "run2" / "_preview" / "Card" / "c0" / "fake-x4.png"),
        )
        entry2 = run_job(
            job2, FakeX4Backend(), cfg, tmp_dir=TMP_ROOT / "tmp"
        )
        if entry1["sha256"] != entry2["sha256"]:
            raise AssertionError("two identical runs produced different sha256")
        e2e_state["entry"] = entry1
        e2e_state["path"] = job.out_path

    checker.check("end-to-end run_job (533x320 RGBA, stable sha)", test_end_to_end)

    def test_png_digest() -> None:
        path = TMP_ROOT / "digest" / "card.png"
        digest = write_png_atomic(path, card, None, compress_level=1)
        if not isinstance(digest, str) or len(digest) != 64:
            raise AssertionError(f"write_png_atomic returned {digest!r}")
        if digest != sha256_file(path):
            raise AssertionError("in-memory digest != sha256 of the final file")

    checker.check("write_png_atomic hashes the encoded bytes", test_png_digest)

    def test_manifest() -> None:
        entry = e2e_state["entry"]
        manifest = empty_manifest(
            pipeline=cfg.to_manifest_pipeline(),
            source_root="originalArt",
            gpu="cpu",
            models=[{"model": "fake-x4"}],
        )
        for key in (
            "generated_at",
            "gpu",
            "pipeline",
            "no_crop",
            "no_alignment",
            "no_feather",
            "source_root",
            "sources",
            "models",
            "layers",
            "verification",
        ):
            if key not in manifest:
                raise AssertionError(f"manifest missing key {key}")
        merge_layer_result(manifest, entry)
        manifest["verification"] = verification_block(
            manifest["layers"], [], {"k": [533, 320]}
        )
        path = TMP_ROOT / "manifest" / "manifest.json"
        write_manifest_atomic(path, manifest)
        loaded = load_manifest(path)
        if loaded is None or loaded["layers"][0]["sha256"] != entry["sha256"]:
            raise AssertionError("manifest round trip failed")
        if not existing_output_valid(
            TMP_ROOT / "e2e" / "run1" / "Card" / "c0" / "fake-x4.png",
            (533, 320),
            entry["sha256"],
        ):
            raise AssertionError("existing_output_valid rejected a good output")
        if existing_output_valid(
            TMP_ROOT / "e2e" / "run1" / "Card" / "c0" / "fake-x4.png",
            (533, 320),
            "0" * 64,
        ):
            raise AssertionError("existing_output_valid accepted a bad sha")
        corrupt = TMP_ROOT / "manifest" / "corrupt.json"
        corrupt.parent.mkdir(parents=True, exist_ok=True)
        corrupt.write_text("{not json", encoding="utf-8")
        if load_manifest(corrupt) is not None:
            raise AssertionError("load_manifest accepted corrupt json")

    checker.check("manifest keys / tamper detection / corrupt json", test_manifest)

    # ------------------------------------------------------------- dry-run
    def test_dry_run() -> None:
        non_existent = TMP_ROOT / "dry-run-output"
        if non_existent.exists():
            shutil.rmtree(non_existent)
        torch_before = "torch" in sys.modules
        from . import cli

        rc = cli.main(
            [
                "--dry-run",
                "--characters",
                "Anby",
                "--layers",
                "c0",
                "--models",
                "realesrgan-x4plus",
                "--output",
                str(non_existent),
                "--source-root",
                str(REPO_ROOT / "originalArt"),
            ]
        )
        if rc != 0:
            raise AssertionError(f"dry-run exit code {rc}")
        if non_existent.exists():
            raise AssertionError("dry-run created the output directory")
        if not torch_before and "torch" in sys.modules:
            raise AssertionError("dry-run imported torch")

    checker.check("dry-run creates nothing and avoids torch", test_dry_run)

    # ---------------------------------------------------------------- tree mode
    torch_before_tree = "torch" in sys.modules

    def assert_no_torch() -> None:
        if not torch_before_tree and "torch" in sys.modules:
            raise AssertionError("the check imported torch")

    def write_card(path: Path, width: int = 200, height: int = 120) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        write_png_atomic(path, synthetic_card(width, height), None, compress_level=1)

    def fake_spec() -> ModelSpec:
        return ModelSpec(name="fake-x4", scale=4, kind="torch", weights="")

    tree_root = TMP_ROOT / "tree_discovery"

    def test_tree_discovery() -> None:
        if tree_root.exists():
            shutil.rmtree(tree_root)
        for name in (
            "A/B/image-c0.png",
            "A/B/image-c3.PNG",
            "A/B/image-c6.png",
            "_backgrounds/bg.png",
            "_pack/junk.png",
            "__pycache__/x.png",
        ):
            write_card(tree_root / name)
        (tree_root / "_trim_report.json").write_text("{}", encoding="utf-8")
        discovered = discover_tree_pngs(tree_root)
        rels = [rel for rel, _ in discovered]
        expected = [
            "A/B/image-c0.png",
            "A/B/image-c3.PNG",
            "A/B/image-c6.png",
            "_backgrounds/bg.png",
        ]
        if rels != expected:
            raise AssertionError(f"discovered {rels}")
        for rel, path in discovered:
            if Path(path).name != rel.rsplit("/", 1)[-1]:
                raise AssertionError(f"relative path lost for {path}")
            if not Path(path).is_file():
                raise AssertionError(f"discovered file is missing: {path}")
        assert_no_torch()

    checker.check(
        "tree discovery: 4 PNGs, rel paths kept, _pack/__pycache__ pruned",
        test_tree_discovery,
    )

    mapping_root = TMP_ROOT / "tree_mapping"
    mapping_out = TMP_ROOT / "tree_mapping_out"

    def test_tree_output_mapping() -> None:
        for faction, name in (
            ("Airspace Patrol Department", "Sigrid de L'Azur"),
            ("Mockingbird", "Orphie Magnusson & Magus"),
        ):
            write_card(mapping_root / faction / name / "image-c0.png")
        jobs = plan_tree_jobs(
            models=[fake_spec()],
            source_root=mapping_root,
            target_height="auto",
            output_root=mapping_out,
            cfg=PipelineConfig(target_height="auto", tta=False),
        )
        if len(jobs) != 2:
            raise AssertionError(f"planned {len(jobs)} tree jobs, expected 2")
        text = "\n".join(str(job.out_path).replace("\\", "/") for job in jobs)
        for wanted in (
            "Airspace Patrol Department/Sigrid de L'Azur/image-c0.png",
            "Orphie Magnusson & Magus/image-c0.png",
        ):
            if wanted not in text:
                raise AssertionError(f"{wanted!r} missing from output mapping")
        for job in jobs:
            parts = Path(job.rel_path).parts
            if Path(job.out_path).parts[-len(parts) :] != parts:
                raise AssertionError(
                    f"output {job.out_path} does not preserve {job.rel_path}"
                )
            if job.model_name != "fake-x4":
                raise AssertionError(f"model name lost for {job.rel_path}")
        assert_no_torch()

    checker.check(
        "tree output mapping keeps spaces, apostrophes and '&'",
        test_tree_output_mapping,
    )

    auto_root = TMP_ROOT / "tree_auto"

    def test_auto_target_native() -> None:
        write_card(auto_root / "Card" / "image-c0.png", 200, 120)
        jobs = plan_tree_jobs(
            models=[fake_spec()],
            source_root=auto_root,
            target_height="auto",
            output_root=TMP_ROOT / "tree_auto_out",
            cfg=PipelineConfig(target_height="auto", tta=False),
        )
        if len(jobs) != 1:
            raise AssertionError(f"planned {len(jobs)} jobs, expected 1")
        job = jobs[0]
        if job.target_size != (800, 480):
            raise AssertionError(f"auto target {job.target_size} != (800, 480)")
        if job.ratio != (4.0, 4.0):
            raise AssertionError(f"auto ratio {job.ratio} != (4.0, 4.0)")
        native = np.full((480, 800, 3), 0.25, dtype=np.float32)
        resolved = resolve_to_target(native, 800, 480)
        if not np.array_equal(native, resolved):
            raise AssertionError("native-size resolve is not the identity path")
        encoded = resolve_rgb(native, 800, 480)
        if encoded.shape != (480, 800, 3):
            raise AssertionError(f"resolve_rgb shape {encoded.shape}")
        assert_no_torch()

    checker.check("auto target 200x120 -> 800x480 via identity resolve", test_auto_target_native)

    def test_shard_split_disjoint() -> None:
        jobs = [f"job-{index}" for index in range(7)]
        first = shard_jobs(jobs, 0, 2)
        second = shard_jobs(jobs, 1, 2)
        if len(first) != 4 or len(second) != 3:
            raise AssertionError(f"shard sizes {len(first)}/{len(second)} != 4/3")
        if set(first) & set(second):
            raise AssertionError("shards overlap")
        if set(first) | set(second) != set(jobs):
            raise AssertionError("shards do not cover the plan")
        if shard_lock_name(0, 2) == shard_lock_name(1, 2):
            raise AssertionError("shards share one lock file")
        if shard_manifest_name("manifest.json", 0) == shard_manifest_name(
            "manifest.json", 1
        ):
            raise AssertionError("shards share one manifest")
        assert_no_torch()

    checker.check("sharding 7 jobs M=2 is disjoint and complete", test_shard_split_disjoint)

    def test_shard_ratio_split() -> None:
        jobs = [f"job-{index}" for index in range(191)]
        first = shard_jobs(jobs, 0, 2, ratio=[66, 34])
        second = shard_jobs(jobs, 1, 2, ratio=[66, 34])
        # cumulative half-up rounding: round(191*0.66) = round(126.06) = 126
        if len(first) != 126 or len(second) != 65:
            raise AssertionError(f"ratio shard sizes {len(first)}/{len(second)} != 126/65")
        if set(first) & set(second):
            raise AssertionError("ratio shards overlap")
        if set(first) | set(second) != set(jobs):
            raise AssertionError("ratio shards do not cover the plan")
        if first != jobs[:126] or second != jobs[126:]:
            raise AssertionError("ratio shards are not contiguous sorted blocks")
        if ratio_shard_bounds(191, [66, 34]) != [(0, 126), (126, 191)]:
            raise AssertionError(ratio_shard_bounds(191, [66, 34]))
        if validate_shard_ratio("66,34", 2) != [66, 34]:
            raise AssertionError("CLI ratio string was not parsed")
        # A 3-way split covers every job exactly once.
        blocks = [shard_jobs(jobs, index, 3, ratio="50,25,25") for index in range(3)]
        flattened = [job for block in blocks for job in block]
        if flattened != jobs:
            raise AssertionError("3-way ratio split is not an exact partition")
        for bad in ([62], [62, 0], [62, -38], [], "62,x"):
            try:
                validate_shard_ratio(bad, 2)
            except Sr6kConfigError:
                pass
            else:
                raise AssertionError(f"invalid ratio {bad!r} was accepted")
        try:
            validate_shard_ratio([62, 38], 3)
        except Sr6kConfigError:
            pass
        else:
            raise AssertionError("ratio length != shard count was accepted")
        assert_no_torch()

    checker.check(
        "shard-ratio 66,34 on 191 jobs -> 126/65, exact partition",
        test_shard_ratio_split,
    )

    def test_skip_existing_entry() -> None:
        root = TMP_ROOT / "skip_existing"
        out = root / "Card" / "c0" / "fake-x4.png"
        write_png_atomic(
            out, np.full((480, 800, 3), 17, dtype=np.uint8), None, compress_level=1
        )
        job = JobPlanType(
            key="Card|c0|fake-x4",
            source_path="originalArt/x/Card/image-c0.png",
            source_size=(200, 120),
            target_size=(800, 480),
            ratio=(4.0, 4.0),
            est_evals=8,
            out_path=str(out),
            preview_path=str(root / "_preview" / "Card" / "c0" / "fake-x4.png"),
            label="fake-x4",
            model_name="fake-x4",
            rel_path="Card/c0/image-c0.png",
            character_name="Card",
            layer_name="c0",
        )
        backend = FakeX4Backend()
        entry = skipped_existing_entry(job, scale=4)
        if entry is None:
            raise AssertionError("existing output was not recognised")
        if backend.calls != 0:
            raise AssertionError("skip-existing rendered through the backend")
        if entry.get("skipped") != "existing":
            raise AssertionError("skipped marker missing")
        if float(entry.get("seconds")) != 0.0:
            raise AssertionError("skipped entry recorded render seconds")
        if entry.get("sha256") != sha256_file(out):
            raise AssertionError("skipped entry sha256 differs from the file")
        if entry.get("bytes") != out.stat().st_size:
            raise AssertionError("skipped entry byte count differs")
        if entry.get("output_size") != [800, 480]:
            raise AssertionError(f"output_size {entry.get('output_size')}")
        for key in ("character", "layer", "label", "model", "rel_path", "scale"):
            if key not in entry:
                raise AssertionError(f"skipped entry misses {key!r}")
        if entry.get("rel_path") != "Card/c0/image-c0.png":
            raise AssertionError("rel_path was not preserved")
        # Wrong-size and missing outputs are not eligible.
        wrong = JobPlanType(
            key=job.key,
            source_path=job.source_path,
            source_size=job.source_size,
            target_size=(900, 480),
            ratio=job.ratio,
            est_evals=job.est_evals,
            out_path=str(out),
            preview_path=job.preview_path,
        )
        if skipped_existing_entry(wrong, scale=4) is not None:
            raise AssertionError("wrong-size output was treated as existing")
        missing = JobPlanType(
            key=job.key,
            source_path=job.source_path,
            source_size=job.source_size,
            target_size=job.target_size,
            ratio=job.ratio,
            est_evals=job.est_evals,
            out_path=str(root / "missing.png"),
            preview_path=job.preview_path,
        )
        if skipped_existing_entry(missing, scale=4) is not None:
            raise AssertionError("missing output was treated as existing")
        assert_no_torch()

    checker.check(
        "skip-existing records an entry and does not render",
        test_skip_existing_entry,
    )

    def test_device_name_resolution() -> None:
        from .upscaler import resolve_device, resolve_device_name

        names = ["NVIDIA GeForce RTX 5080", "NVIDIA GeForce RTX 3060"]
        if resolve_device_name(names, "5080") != 0:
            raise AssertionError("'5080' did not resolve to cuda:0")
        if resolve_device_name(names, "3060") != 1:
            raise AssertionError("'3060' did not resolve to cuda:1")
        for query in ("rtx", "a100"):
            try:
                resolve_device_name(names, query)
            except Sr6kConfigError:
                continue
            raise AssertionError(f"device query {query!r} was accepted")
        if resolve_device("5080", names) != "cuda:0":
            raise AssertionError("resolve_device('5080') is not cuda:0")
        assert_no_torch()

    checker.check(
        "device names: 5080->0, 3060->1, ambiguous/missing raise",
        test_device_name_resolution,
    )

    merge_root = TMP_ROOT / "merge_shards"

    def test_merge_shard_manifests_union() -> None:
        merge_root.mkdir(parents=True, exist_ok=True)
        entries: dict[str, dict] = {}
        for label in ("m1", "m2", "m3"):
            rel = f"Card/c0/{label}.png"
            dest = merge_root / rel
            write_card(dest)
            entries[label] = {
                "character": "Card",
                "layer": "c0",
                "label": label,
                "model": label,
                "path": rel,
                "output_size": [200, 120],
                "sha256": sha256_file(dest),
                "error": None,
            }
        first = empty_manifest(
            pipeline={"id": "sr6k-test1"}, source_root="src", gpu="cpu"
        )
        first["layers"] = [entries["m1"], dict(entries["m2"])]
        second = empty_manifest(
            pipeline={"id": "sr6k-test1"}, source_root="src", gpu="cpu"
        )
        second["layers"] = [dict(entries["m2"]), entries["m3"]]
        merged = merge_shard_manifests(
            [first, second],
            [
                shard_manifest_name("manifest.json", 0),
                shard_manifest_name("manifest.json", 1),
            ],
        )
        if len(merged["layers"]) != 3:
            raise AssertionError(
                f"merged {len(merged['layers'])} layers, expected 3"
            )
        shards = merged["pipeline"].get("shards") or {}
        if shards.get("count") != 2 or not shards.get("merged"):
            raise AssertionError(f"merged shard metadata {shards}")
        problems, widths = check_layer_entries(merge_root, merged["layers"])
        merged["verification"] = verification_block(
            merged["layers"], problems, widths
        )
        if problems:
            raise AssertionError(f"merged verification problems: {problems}")
        if not merged["verification"]["ok"]:
            raise AssertionError("merged verification is not ok")
        if len(widths) != 3:
            raise AssertionError(f"merged widths {len(widths)} != 3")
        for label in ("m1", "m2", "m3"):
            if f"Card/c0/{label}" not in widths:
                raise AssertionError(f"{label} missing from merged widths")
        assert_no_torch()

    checker.check(
        "merge_shard_manifests unions layers and recomputes verification",
        test_merge_shard_manifests_union,
    )

    def test_probe_env_failure_exit3() -> None:
        import contextlib
        import io

        from . import cli

        buffer = io.StringIO()
        with contextlib.redirect_stdout(buffer), contextlib.redirect_stderr(buffer):
            rc = cli.main(["--probe", "--models", "nope"])
        text = buffer.getvalue()
        if rc != 3:
            raise AssertionError(f"--probe with a bad model exited {rc}, expected 3")
        if "Traceback" in text:
            raise AssertionError("--probe emitted a traceback")
        if "nope" not in text:
            raise AssertionError("--probe remediation does not name the bad model")

    checker.check("--probe exits 3 with remediation (no traceback)", test_probe_env_failure_exit3)

    def test_ramp_widths_empty() -> None:
        if ramp_widths(np.zeros((10, 10), dtype=np.uint8)) != []:
            raise AssertionError("ramp_widths should be empty with no crossing")

    checker.check("ramp_widths empty (no exception)", test_ramp_widths_empty)

    def test_entry_points_delegate_to_cli() -> None:
        """The shim and ``python -m sr6k`` both route through ``sr6k.cli``."""
        package_dir = Path(__file__).resolve().parent

        def parse(path: Path) -> ast.Module:
            if not path.is_file():
                raise AssertionError(f"missing entry point {path}")
            return ast.parse(path.read_text(encoding="utf-8"), filename=str(path))

        def imported_from(tree: ast.Module, module: str) -> list[set[str]]:
            return [
                {alias.name for alias in node.names}
                for node in ast.walk(tree)
                if isinstance(node, ast.ImportFrom) and node.module == module
            ]

        shim = REPO_ROOT / "scripts" / "upscale_wallpapers.py"
        shim_tree = parse(shim)
        if not any("main" in names for names in imported_from(shim_tree, "sr6k.cli")):
            raise AssertionError(
                f"{shim.name} has no 'from sr6k.cli import main' statement"
            )

        entry = package_dir / "__main__.py"
        entry_tree = parse(entry)

        def imports_cli_main(tree: ast.Module) -> bool:
            for node in ast.walk(tree):
                if not isinstance(node, ast.ImportFrom):
                    continue
                if node.level != 1 or node.module != "cli":
                    continue
                if any(alias.name == "main" for alias in node.names):
                    return True
            return False

        if not imports_cli_main(entry_tree):
            raise AssertionError(
                f"{entry.name} has no 'from .cli import main' statement"
            )

        def is_dunder_name(node: ast.AST) -> bool:
            return isinstance(node, ast.Name) and node.id == "__name__"

        def is_main_literal(node: ast.AST) -> bool:
            return isinstance(node, ast.Constant) and node.value == "__main__"

        def is_main_guard(node: ast.If) -> bool:
            test = node.test
            if not isinstance(test, ast.Compare) or len(test.ops) != 1:
                return False
            if not isinstance(test.ops[0], ast.Eq):
                return False
            left, right = test.left, test.comparators[0]
            return (is_dunder_name(left) and is_main_literal(right)) or (
                is_main_literal(left) and is_dunder_name(right)
            )

        def is_system_exit_main(node: ast.AST) -> bool:
            return (
                isinstance(node, ast.Call)
                and isinstance(node.func, ast.Name)
                and node.func.id == "SystemExit"
                and len(node.args) == 1
                and isinstance(node.args[0], ast.Call)
                and isinstance(node.args[0].func, ast.Name)
                and node.args[0].func.id == "main"
            )

        for node in ast.walk(entry_tree):
            if isinstance(node, ast.If) and is_main_guard(node):
                for statement in node.body:
                    if any(is_system_exit_main(inner) for inner in ast.walk(statement)):
                        return
        raise AssertionError(
            f"{entry.name} does not guard 'raise SystemExit(main())' with "
            "'if __name__ == \"__main__\":'"
        )

    checker.check("entry points delegate to sr6k.cli", test_entry_points_delegate_to_cli)

    return 0 if checker.failed == 0 else 1


def main(argv: list[str] | None = None) -> int:
    argv = list(argv if argv is not None else sys.argv[1:])
    keep = "--keep" in argv
    started = time.perf_counter()
    if TMP_ROOT.exists():
        shutil.rmtree(TMP_ROOT, ignore_errors=True)
    TMP_ROOT.mkdir(parents=True, exist_ok=True)
    checker = Checker()
    print(f"sr6k selftest: tmp={TMP_ROOT}")
    try:
        _run_checks(checker, keep)
    finally:
        elapsed = time.perf_counter() - started
        print(
            f"summary: {checker.passed} passed, {checker.failed} failed "
            f"in {elapsed:.1f}s"
        )
        for failure in checker.failures:
            print(f"  FAIL {failure}")
        if keep:
            print(f"kept: {TMP_ROOT}")
        else:
            shutil.rmtree(TMP_ROOT, ignore_errors=True)
    return 0 if checker.failed == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
