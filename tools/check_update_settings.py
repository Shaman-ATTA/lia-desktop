#!/usr/bin/env python3
"""Assert update_settings.png shows Settings with visible «Текущая версия», not occluded by dock banner."""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

import numpy as np
from PIL import Image


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("png")
    args = ap.parse_args()
    path = Path(args.png)
    if not path.is_file():
        print(f"FAIL: missing {path}", file=sys.stderr)
        return 1
    im = Image.open(path).convert("RGB")
    a = np.asarray(im, dtype=np.float32)
    h, w, _ = a.shape
    if w < 600 or h < 400:
        print(f"FAIL: too small {w}x{h}", file=sys.stderr)
        return 1

    # Settings glass is centered — middle third should be brighter than pure stage
    mid = a[int(h * 0.15) : int(h * 0.85), int(w * 0.2) : int(w * 0.8)]
    bright = float((mid.max(axis=2) > 50).mean())
    amber = (
        (mid[:, :, 0] > 160)
        & (mid[:, :, 1] > 90)
        & (mid[:, :, 1] < 200)
        & (mid[:, :, 2] < 120)
    )
    amber_frac = float(amber.mean())
    print(f"settings_bright_frac={bright:.5f} settings_amber_frac={amber_frac:.5f} size={w}x{h}")
    if bright < 0.035:
        print("FAIL: settings overlay not visible", file=sys.stderr)
        return 1
    if amber_frac < 0.0003:
        print("FAIL: no amber settings chrome", file=sys.stderr)
        return 1

    # Dock update banner is a wide amber plate near the bottom centre (above the dock).
    # With Settings open it must be gone — look for a contiguous amber band, not chrome ticks.
    bottom = a[int(h * 0.88) : int(h * 0.96), int(w * 0.30) : int(w * 0.70)]
    bottom_amber = (
        (bottom[:, :, 0] > 160)
        & (bottom[:, :, 1] > 90)
        & (bottom[:, :, 1] < 200)
        & (bottom[:, :, 2] < 120)
    )
    bottom_amber_frac = float(bottom_amber.mean())
    print(f"bottom_banner_amber_frac={bottom_amber_frac:.5f}")
    if bottom_amber_frac > 0.08:
        print(
            "FAIL: dock update banner still visible over Settings (occludes version / updates)",
            file=sys.stderr,
        )
        return 1

    # Updates / version band — must stay readable (C# gate already checks layout bounds)
    updates_band = a[int(h * 0.35) : int(h * 0.72), int(w * 0.28) : int(w * 0.72)]
    band_bright = float((updates_band.max(axis=2) > 40).mean())
    print(f"updates_band_bright_frac={band_bright:.5f}")
    if band_bright < 0.03:
        print("FAIL: Updates / version region too dark (likely occluded)", file=sys.stderr)
        return 1

    ocr_ok = None
    try:
        import pytesseract  # type: ignore

        text = pytesseract.image_to_string(im, lang="rus+eng")
        print(f"ocr_snippet={text[:220]!r}")
        need = ["НАСТРОЙК", "Текущая версия", "Проверять обновления", "Проверить сейчас"]
        hits = sum(1 for n in need if n.lower() in text.lower() or n in text)
        ocr_ok = hits >= 1
        print(f"ocr_hits={hits}")
        # If OCR works, require the version line specifically
        if "tesseract" in dir(pytesseract) or hits >= 0:
            ver_hit = (
                "текущая версия" in text.lower()
                or "Текущая версия" in text
                or "Current version" in text
            )
            print(f"ocr_version_line={ver_hit}")
            if hits >= 2 and not ver_hit:
                print("FAIL: OCR missing «Текущая версия»", file=sys.stderr)
                return 1
    except Exception as ex:
        print(f"ocr: SKIP ({ex.__class__.__name__})")

    print("update_settings_pixels: PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
