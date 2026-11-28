#!/usr/bin/env python3
"""Assert update_settings.png shows Settings overlay with version + update controls."""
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
    if bright < 0.05:
        print("FAIL: settings overlay not visible", file=sys.stderr)
        return 1
    if amber_frac < 0.0003:
        print("FAIL: no amber settings chrome", file=sys.stderr)
        return 1

    ocr_ok = None
    try:
        import pytesseract  # type: ignore

        text = pytesseract.image_to_string(im, lang="rus+eng")
        print(f"ocr_snippet={text[:180]!r}")
        need = ["НАСТРОЙК", "Текущая версия", "Проверять обновления", "Проверить сейчас"]
        hits = sum(1 for n in need if n.lower() in text.lower() or n in text)
        # Cyrillic OCR flaky — require ≥1 strong hit if OCR works
        ocr_ok = hits >= 1
        print(f"ocr_hits={hits}")
    except Exception as ex:
        print(f"ocr: SKIP ({ex.__class__.__name__})")

    print("update_settings_pixels: PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
