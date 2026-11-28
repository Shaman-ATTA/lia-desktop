# Third-party notices

This repository includes third-party components that remain under their own
licenses. The proprietary LICENSE at the repo root does **not** relicense them.

## Microsoft Rocketbox — Female_Adult_07

| Field | Value |
|-------|-------|
| Asset | Head mesh, 2K PBR maps, ARKit + Oculus viseme blendshapes (baked to `lia_pbr_*`) |
| Paths | `LiaDesktop.WinUI/src/LiaDesktop/Assets/models/lia_pbr_*.{bin,png,json}` |
| Source | [microsoft/Microsoft-Rocketbox](https://github.com/microsoft/Microsoft-Rocketbox) |
| License | **MIT** — Copyright (c) 2020 Microsoft |
| Notice | Full text: [`licenses/ROCKETBOX_MIT.txt`](licenses/ROCKETBOX_MIT.txt) |
| Redistribution | Allowed under MIT (notice retained). **OK for a public repo.** |

Pipeline: `tools/build_lia_pbr_head.py` (Blender bake → runtime bins/PNGs).

## Historical MakeHuman / MPFB (CC0) — not the current head

| Field | Value |
|-------|-------|
| Asset | Derived hologram bins from argus-mask `stock-02` (MakeHuman/MPFB) used in v0.4.x |
| Paths (still tracked) | `lia_holo_mesh.bin`, `lia_holo_hair.bin`, `lia_holo_lashes.bin`, `lia_holo_brows.bin`, `lia_face_morph.glb` under WinUI/legacy/assets |
| Source mesh | Never committed as `stock-02.glb`; only derived bins/glb |
| License | **CC0-1.0** (MakeHuman/MPFB stock assets) |
| Status | Replaced at runtime by Rocketbox in v0.5.0+; remnants kept for reference |
| Redistribution | CC0 allows public redistribution. **OK for a public repo.** |

## Fonts (legacy Electron UI)

| Font | Paths | License | Source |
|------|-------|---------|--------|
| Exo 2 | `legacy/electron/public/fonts/Exo2-*.ttf` | **SIL OFL 1.1** | [googlefonts/Exo-2.0](https://github.com/googlefonts/Exo-2.0) |
| Orbitron | `legacy/electron/public/fonts/Orbitron-*.ttf` | **SIL OFL 1.1** (Reserved Font Name: "Orbitron") | [theleagueof/orbitron](https://github.com/theleagueof/orbitron) |
| Rajdhani | `legacy/electron/public/fonts/Rajdhani-*.ttf` | **SIL OFL 1.1** | Indian Type Foundry / Google Fonts |

OFL permits redistribution in a public repo; Reserved Font Name rules apply to
modified fonts under a different name. **OK for a public repo** (bundled as-is).

## Voice samples

Removed from the repository (were Edge TTS demo WAVs/MP3s). Speech is synthesized at runtime via Edge TTS (`ru-RU-SvetlanaNeural`); no committed voice binaries.

## Vosk (wake word only)

| Field | Value |
|-------|-------|
| Package | NuGet `Vosk` 0.3.38 + native `libvosk` |
| Model | `vosk-model-small-ru-0.22` (downloaded on first run / CI into `%LOCALAPPDATA%\LiaDesktop\vosk`) |
| Source | [alphacep/vosk-api](https://github.com/alphacep/vosk-api) / [alphacephei.com/vosk](https://alphacephei.com/vosk/models) |
| License | **Apache-2.0** (library); model under its own Alphacephei terms |
| Use | Wake word «Лиа» grammar only — **not** follow-up STT |
| Redistribution | Native libs via NuGet; model not bundled in installer (download-on-first-run) |

## sherpa-onnx + GigaAM v3 (primary offline RU STT)

| Field | Value |
|-------|-------|
| Package | NuGet `org.k2fsa.sherpa.onnx` 2.0.3 |
| License (runtime) | **Apache-2.0** — [k2-fsa/sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) |
| ASR model | `sherpa-onnx-nemo-ctc-giga-am-v3-russian-2025-12-16` (`model.int8.onnx`) |
| Model source | [salute-developers/GigaAM](https://github.com/salute-developers/GigaAM) → sherpa export |
| Model license | **MIT** (GigaAM v2/v3; **not** the older NC GigaAM-v1 export) |
| Download | First run / CI → `%LOCALAPPDATA%\LiaDesktop\sherpa` (SHA256 verified; HUD progress) |
| Redistribution | NuGet natives in publish; **model not in installer** (~215 MB int8) |

## Silero VAD

| Field | Value |
|-------|-------|
| File | `silero_vad.onnx` via sherpa-onnx releases |
| Source | [snakers4/silero-vad](https://github.com/snakers4/silero-vad) (used through sherpa-onnx C# `VoiceActivityDetector`) |
| License | **MIT** |
| Use | Start/end-of-speech for follow-up STT (replaces energy VAD) |

## RNNoise

| Field | Value |
|-------|-------|
| Package | NuGet `YellowDogMan.RRNoise.NET` 0.1.9 (MIT wrapper) |
| Engine | [xiph/rnnoise](https://gitlab.xiph.org/xiph/rnnoise) |
| License | Wrapper **MIT**; RNNoise **BSD-3-Clause** |
| Use | Noise suppression before VAD/STT (16 kHz ↔ 48 kHz resample around 480-sample frames) |

**Not included (license / policy):** Piper, espeak-ng, Silero TTS, GPL packages, GigaAM NC (2024-10-24) export.

## Icons

| Paths | Notes |
|-------|-------|
| `icon.png`, `icon.ico`, `legacy/electron/build/icon.*`, `LiaDesktop.WinUI/.../Assets/app.ico` | ATTA CORP original branding — covered by the proprietary LICENSE |

## NuGet / runtime libraries (not vendored in-tree)

Fetched at build time; not committed as binaries:

| Package | License |
|---------|---------|
| Vortice.Direct3D11 / DXGI / D3DCompiler / Mathematics | MIT |
| Microsoft.WindowsAppSDK / Windows.SDK.BuildTools | Microsoft proprietary / Windows SDK EULA |
| Microsoft.Playwright | Apache-2.0 (runtime uses installed Edge via `channel=msedge`; **no Playwright browser binaries committed**) |
| System.Security.Cryptography.ProtectedData / System.Text.Json / System.Drawing.Common | MIT (dotnet) |

## Playwright / Edge binaries

**Not present** in the repository. CI/dev installs Playwright separately; the app targets system Edge.

## See also

- [`THIRD_PARTY.md`](THIRD_PARTY.md) — short runtime-oriented summary
- [`licenses/ROCKETBOX_MIT.txt`](licenses/ROCKETBOX_MIT.txt) — Rocketbox MIT full text
