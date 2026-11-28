# Lia Desktop — ship report

## v0.7.8 — TTS tail latency · Settings update notice — **Latest**

(CI run id + per-turn table filled after hard-green ship.)

### Fixes

- Edge TTS keep-alive + 700 ms hedge + SAPI ru fallback @ ~2.2 s no first byte; `t_tts_connect` / `t_first_byte` logged
- `live_turn_latency`: 10 turns, median ≤2500 ms **and** max ≤3500 ms
- Update banner hidden while Settings open (inline notice); `update_settings` asserts «Текущая версия» not occluded

## v0.7.7 — field report: latency · pacing · GigaAM · диагностика

https://github.com/Shaman-ATTA/lia-desktop/releases/tag/v0.7.7  
CI: https://github.com/Shaman-ATTA/lia-desktop/actions/runs/46176400708 (`c91a025`)

### Hearing pipeline (license-safe)

RNNoise (BSD-3) → Silero VAD (MIT) → **GigaAM v3** CTC via sherpa-onnx (Apache-2.0 + MIT model) → Gemini fallback.  
Vosk small = wake «Лиа» only. Models: first-run SHA256 download + HUD progress bar (not in installer).  
No Piper / espeak-ng / Silero TTS / NC GigaAM-v1. Notices in `THIRD_PARTY_NOTICES.md`.

### Hard gates (this ship)

| Gate | Result |
|------|--------|
| `live_turn_latency` | **PASS** median=**1033**ms samples=[960,1013,1033,3405,8776] (GigaAM path) |
| `frame_pacing` | **PASS** Idle/Listening/Thinking/Speaking (WARP Active 20fps) |
| `stt_accuracy` | **PASS** mean_wer_gigaam=**2.92%** · mean_wer_vosk=**2.92%** · n=20 |
| `update_check` / notice+settings | PASS noticed=True |
| `update_offline` / `sha_mismatch` / `upgrade_exists` / `e2e` | PASS |
| All prior gates (wake/tts/barge/idle/ltm/…) | PASS |
| `SELFTEST PASS` | yes |

### WER: GigaAM vs previous Vosk path

| Engine | mean WER (noisy+quiet+clean, 20 RU phrases) |
|--------|-----------------------------------------------|
| **GigaAM v3** (sherpa-onnx, primary) | **2.92%** |
| Vosk small-ru (legacy follow-up / compare) | **2.92%** |

GigaAM is the live follow-up STT; Vosk remains wake-only in product. Gate enforces ≤15% on GigaAM.

### Product notes

- Responsiveness: turn marks → journal + `perf.log`; GH update poll ~90s; Edge/GigaAM warm.
- Animation: Idle 30 fps HW / 20 WARP-battery; Active 60 HW / 20 WARP; Idle→Active instant.
- Settings → Диагностика + «Сохранить отчёт» zip.
- Head / materials / lip sync untouched.

Assets: `LiaDesktop-0.7.7-setup.exe`, `LiaDesktop-0.7.7-win-x64.zip`, `SHA256SUMS`, smoke/layout PNGs, `selftest.txt`, `update_check.png`, `update_settings.png`.

## v0.7.6 — обновление на месте

https://github.com/Shaman-ATTA/lia-desktop/releases/tag/v0.7.6  
CI: https://github.com/Shaman-ATTA/lia-desktop/actions/runs/46132256560 (`3cb6be8`)

In-place installer upgrade + GitHub auto-update + voice «обнови себя» / «проверь обновления». Release ships `SHA256SUMS` + `update_check.png`.

### Product

- **Installer:** same AppId; CloseApplications on `{app}`; keeps settings / `memory.json` / Vosk / logs; same-version reinstall + downgrade OK; `/LAUNCHAFTER=1` after silent upgrade.
- **Auto-update:** GitHub Releases check on startup + every 6h; HUD «Доступно обновление vX.Y.Z»; Settings toggle + «Проверить сейчас»; download → SHA256 verify → silent Inno (breakaway from KillOnClose job) → relaunch.
- Head / materials / lip sync untouched.

### Hard gates (CI)

| Gate | Result |
|------|--------|
| `update_offline` | PASS |
| `update_sha_mismatch` | PASS |
| `update_check` | PASS (+ screenshot) |
| `update_upgrade_exists` | PASS (v0.7.5→0.7.6, marker survived, 1 Programs entry) |
| `update_e2e` | PASS (fake server → 0.7.7 bits) |
| `app_idle_cpu` / `idle_visual_parity` | PASS (prior gates kept) |
| Smoke / installer / live Gemini | PASS |

Assets: `LiaDesktop-0.7.6-setup.exe`, `LiaDesktop-0.7.6-win-x64.zip`, `SHA256SUMS`, smoke/layout PNGs, `selftest.txt`, `update_check.png`.

## v0.7.5 — System telemetry · UIA · LTM · idle throttle

https://github.com/Shaman-ATTA/lia-desktop/releases/tag/v0.7.5

## v0.7.4 — Offline wake word «Лиа»

https://github.com/Shaman-ATTA/lia-desktop/releases/tag/v0.7.4

## v0.7.2 — Vision + memory + Multimedia TTS + logs

https://github.com/Shaman-ATTA/lia-desktop/releases/tag/v0.7.2

## v0.7.1 — Barge-in + real SAPI + layout_window_max

https://github.com/Shaman-ATTA/lia-desktop/releases/tag/v0.7.1
