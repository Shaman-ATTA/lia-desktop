#!/usr/bin/env python3
"""Assert update_check.png shows the bottom HUD notice (amber border + content).

Usage:
  python tools/check_update_notice.py update_check.png [--tag v9.8.7]
Exit 0 on PASS; prints notice_amber_frac= / notice_bright_frac=
"""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

import numpy as np
from PIL import Image


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("png")
    ap.add_argument("--tag", default="")
    args = ap.parse_args()
    path = Path(args.png)
    if not path.is_file():
        print(f"FAIL: missing {path}", file=sys.stderr)
        return 1

    im = Image.open(path).convert("RGB")
    a = np.asarray(im, dtype=np.float32)
    h, w, _ = a.shape
    if w < 600 or h < 400:
        print(f"FAIL: window too small {w}x{h} (need full window composite)", file=sys.stderr)
        return 1

    # Banner sits above dock (~128px) — search bottom 35% for amber border strip
    y0 = int(h * 0.55)
    band = a[y0:h, :, :]
    # LiaAmber-ish: high R, mid G, low B (approx #FF9A3C)
    r, g, b = band[:, :, 0], band[:, :, 1], band[:, :, 2]
    amber = (r > 160) & (g > 90) & (g < 200) & (b < 120) & (r > g) & (g > b)
    amber_frac = float(amber.mean())
    bright = (band.max(axis=2) > 40).mean()
    print(f"notice_amber_frac={amber_frac:.5f} notice_bright_frac={bright:.5f} size={w}x{h}")

    if amber_frac < 0.0008:
        print("FAIL: no amber notice chrome in lower window (banner not painted)", file=sys.stderr)
        return 1
    if bright < 0.02:
        print("FAIL: lower window too dark — HUD/notice missing", file=sys.stderr)
        return 1

    # Left glass / title should have some structure (not pure holo-only plate)
    left = a[40 : int(h * 0.55), 0 : int(w * 0.28)]
    left_bright = float((left.max(axis=2) > 35).mean())
    print(f"left_panel_bright_frac={left_bright:.5f}")
    if left_bright < 0.01:
        print("FAIL: left HUD panel missing — not a full window capture", file=sys.stderr)
        return 1

    # Optional OCR if tesseract present
    ocr_ok = None
    try:
        import pytesseract  # type: ignore

        crop = im.crop((int(w * 0.15), y0, int(w * 0.85), h - 80))
        text = pytesseract.image_to_string(crop, lang="rus+eng")
        print(f"ocr_text={text!r}"[:200])
        needle = "Доступно" if not args.tag else args.tag.lstrip("vV")
        ocr_ok = ("Доступно" in text) or ("обновлен" in text.lower()) or (
            args.tag and needle in text
        )
        if not ocr_ok:
            print("WARN: OCR missed notice text (pixel checks still required)")
        else:
            print("ocr: PASS")
    except Exception as ex:
        print(f"ocr: SKIP ({ex.__class__.__name__})")

    print("update_notice_pixels: PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
