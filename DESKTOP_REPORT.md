# Lia Desktop — ship report

## v0.7.7 — field report: latency · pacing · GigaAM · диагностика — **Latest**

(CI run id + selftest summary filled after hard-green ship.)

### Hearing pipeline (license-safe)

RNNoise (BSD-3) → Silero VAD (MIT) → GigaAM v3 CTC via sherpa-onnx (Apache-2.0 + MIT model) → Gemini fallback. Vosk small = wake «Лиа» only. Models download on first run (SHA256 + HUD); not in installer. No Piper / espeak-ng / Silero TTS / NC GigaAM-v1.

### New hard gates

| Gate | Criteria |
|------|----------|
| `live_turn_latency` | median of 5 live turns speech_end→playback ≤2500ms (GigaAM path) |
| `frame_pacing` | 20s × Idle/Listening/Thinking/Speaking; no hitch >100ms; p99 ≤2× target |
| `stt_accuracy` | 20 RU phrases × noise/quiet, mean WER ≤15% on GigaAM; logs `mean_wer_gigaam` vs `mean_wer_vosk` |
| `update_check` / notice+settings pixels | full HWND + noticed=True |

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
