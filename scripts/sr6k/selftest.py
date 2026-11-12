"""Self-test for sr6k: no torch, GPU or model weights required.

Run with::

    $env:PYTHONPATH="$PWD\\scripts"; python -m sr6k.selftest

Writes only under ``%TEMP%\\sr6k_selftest`` (removed unless ``--keep``).
"""

from __future__ import annotations

import json
import shutil
import sys
import tempfile
import time
from pathlib import Path

import numpy as np

from .alpha import opaque_alpha, reconstruct_alpha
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
    luma_srgb,
    resolve_rgb,
    resolve_to_target,
    srgb_to_linear,
    target_size,
)
from .stages import PipelineConfig, JobPlan, plan_jobs, quantize_dither, run_job
from .tta import TTA_ORIENTATIONS, apply_orientation, invert_orientation, tta_upscale
from .types import BackendInfo, JobPlan as JobPlanType
from .verify import ramp_widths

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
    src_alpha = card[:, :, 3].astype(np.float32) / np.float32(255.0)
    out_w, out_h = 800, 480

    def test_alpha_invariants() -> None:
        alpha, band, meta = reconstruct_alpha(
            src_alpha, out_w, out_h, coarse_filter="HAMMING", radius=6, eps=1e-3
        )
        if alpha.shape != (out_h, out_w):
            raise AssertionError(f"alpha shape {alpha.shape}")
        if float(alpha.min()) < 0.0 or float(alpha.max()) > 1.0:
            raise AssertionError("alpha left [0,1]")
        fraction = meta["band_pixels"] / float(out_w * out_h)
        if fraction >= 0.15:
            raise AssertionError(f"band fraction {fraction:.3f} >= 0.15")
        if meta["exterior_max"] != 0.0:
            raise AssertionError(f"exterior max {meta['exterior_max']}")
        if meta["interior_min"] != 1.0:
            raise AssertionError(f"interior min {meta['interior_min']}")
        if not band.any():
            raise AssertionError("band is empty on a soft-edged card")

    checker.check("alpha exterior 0 / interior 1 / range / band <15%", test_alpha_invariants)

    def test_alpha_guided_by_rgb_luma() -> None:
        import sr6k.alpha as alpha_mod

        h = w = 64
        _yy, xx = np.mgrid[0:h, 0:w]
        a_src = np.clip((40.0 - xx) / 16.0, 0.0, 1.0).astype(np.float32)
        rgb = np.empty((h, w, 3), dtype=np.float32)
        rgb[:, :] = 0.15
        rgb[:, 34:, :] = 0.85
        guide64 = luma_srgb(rgb).astype(np.float32)
        guide = np.repeat(np.repeat(guide64, 2, axis=0), 2, axis=1)

        ow = oh = 128
        a_self, band, m_self = reconstruct_alpha(
            a_src, ow, oh, radius=6, eps=4e-3, guide_luma=None
        )
        a_self2, _, m_self2 = reconstruct_alpha(
            a_src, ow, oh, radius=6, eps=4e-3
        )
        if m_self["guide"] != "self" or m_self2["guide"] != "self":
            raise AssertionError("guide=None did not record self-guidance")
        if not np.array_equal(a_self, a_self2):
            raise AssertionError("guide=None is not identical to omitted guide")

        seen: dict = {}
        original = alpha_mod.guided_filter

        def spy(guide_crop, src_crop, radius, eps):
            seen["g"] = np.array(guide_crop, copy=True)
            seen["s"] = np.array(src_crop, copy=True)
            seen["same_object"] = guide_crop is src_crop
            seen["shares_memory"] = np.shares_memory(guide_crop, src_crop)
            return original(guide_crop, src_crop, radius, eps)

        alpha_mod.guided_filter = spy
        try:
            a_lum, _, m_lum = reconstruct_alpha(
                a_src, ow, oh, radius=6, eps=4e-3, guide_luma=guide
            )
        finally:
            alpha_mod.guided_filter = original

        if m_lum["guide"] != "rec709-luma-srgb-final":
            raise AssertionError("luma guide mode not recorded")
        if "g" not in seen or "s" not in seen:
            raise AssertionError("guided_filter was not called")
        if seen["same_object"] or seen["shares_memory"]:
            raise AssertionError("guide crop aliases the alpha crop")
        if not np.all(np.isfinite(seen["g"])) or float(seen["g"].min()) < 0.0:
            raise AssertionError("guide crop is not display-referred luma")
        if seen["g"].shape != seen["s"].shape:
            raise AssertionError("guide/alpha crop shapes differ")
        if np.array_equal(seen["g"], seen["s"]):
            raise AssertionError("guide crop is identical to the alpha crop")

        def crossing(a: np.ndarray) -> float:
            values = []
            for row in a[40:88, :]:
                idx = np.flatnonzero(row >= 0.5)
                if idx.size:
                    values.append(int(idx[-1]))
            return float(np.mean(values)) if values else float("nan")

        cross_self = crossing(a_self)
        cross_lum = crossing(a_lum)
        if not cross_lum > cross_self + 0.5:
            raise AssertionError(
                f"alpha did not move toward the RGB edge "
                f"({cross_self} -> {cross_lum})"
            )
        if abs(cross_lum - 68.0) >= abs(cross_self - 68.0):
            raise AssertionError("alpha moved away from the RGB edge")
        if float(np.max(np.abs(a_self - a_lum))) < 1e-3:
            raise AssertionError("RGB-guided alpha is identical to self-guided")
        if not band.any():
            raise AssertionError("synthetic band is empty")

    checker.check("alpha guided by Rec.709 luma (not alpha)", test_alpha_guided_by_rgb_luma)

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
        est_evals=8,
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
        entry1 = run_job(job, backend, cfg, tmp_dir=TMP_ROOT / "tmp", guide_flag=True)
        if backend.calls != 8:
            raise AssertionError(f"backend calls {backend.calls} != 8")
        if entry1["output_size"] != [533, 320]:
            raise AssertionError(f"entry size {entry1['output_size']}")
        if not entry1.get("detail_protect", {}).get("enabled"):
            raise AssertionError("detail_protect was not enabled")
        if not (0.0 <= entry1["detail_mask_fraction"] <= 1.0):
            raise AssertionError("detail_mask_fraction out of range")
        if entry1["blur_ratio"] is None or not (0.0 <= entry1["blur_ratio"] <= 1.0):
            raise AssertionError("blur_ratio missing/out of range")
        if entry1["alpha_meta"].get("guide") != "rec709-luma-srgb-final":
            raise AssertionError(
                f"alpha guide is {entry1['alpha_meta'].get('guide')!r}"
            )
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
            job2, FakeX4Backend(), cfg, tmp_dir=TMP_ROOT / "tmp", guide_flag=True
        )
        if entry1["sha256"] != entry2["sha256"]:
            raise AssertionError("two identical runs produced different sha256")
        e2e_state["entry"] = entry1
        e2e_state["path"] = job.out_path

    checker.check("end-to-end run_job (533x320 RGBA, stable sha)", test_end_to_end)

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

    def test_no_zzz_upscale_import() -> None:
        import re

        package_dir = Path(__file__).resolve().parent
        files = sorted(package_dir.glob("*.py")) + [
            REPO_ROOT / "scripts" / "sr6k_test.py"
        ]
        pattern = re.compile(r"^\s*(?:from|import)\s+zzz_upscale\b", re.MULTILINE)
        for file in files:
            text = file.read_text(encoding="utf-8")
            if pattern.search(text):
                raise AssertionError(f"{file.name} imports zzz_upscale")

    checker.check("no zzz_upscale import anywhere", test_no_zzz_upscale_import)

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
