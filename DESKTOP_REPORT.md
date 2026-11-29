# Lia Desktop — ship report

## v0.7.9 — filler then real answer · answer_played — **Latest**

https://github.com/Shaman-ATTA/lia-desktop/releases/tag/v0.7.9  
CI: https://github.com/Shaman-ATTA/lia-desktop/actions/runs/46218440589 (`919f7d1`) · Latest non-draft

### Product

- Holding «Секунду…» by ~1500 ms after speech_end while Gemini/Edge are late (counts as first audio).
- Real answer always follows when text exists; beep never counts as `answer_played`. EmptyReply phrase only when no text.
- HUD always narrates answer text before/during filler.
- Late Edge preferred as soon as it lands during backup/STA wait.

### `live_turn_latency` (CI, 10 turns)

| # | engine | t_text_ready | speech_end→first_audio | answer_played_ms | answer_after_text | tts_filler | lip |
|---|--------|--------------|------------------------|------------------|-------------------|------------|-----|
| 0 | edge-ws | 711 | 906 | 905 | 194 | 0 | 8 |
| 1 | edge-ws | 749 | 910 | 910 | 161 | 0 | 8 |
| 2 | edge-ws | 671 | 866 | 865 | 194 | 0 | 24 |
| 3 | edge-ws | 681 | 914 | 913 | 232 | 0 | 8 |
| 4 | edge-ws | 789 | 956 | 955 | 166 | 0 | 8 |
| 5 | edge-ws | 742 | 1779 | 1778 | 1036 | 0 | 8 |
| 6 | edge-ws | 733 | 901 | 900 | 167 | 0 | 8 |
| 7 | edge-ws | 659 | 835 | 834 | 175 | 0 | 28 |
| 8 | edge-ws | 767 | 997 | 996 | 229 | 0 | 8 |
| 9 | edge-ws | 648 | 854 | 854 | 206 | 0 | 8 |

**engines:** `edge_ws=10` `sapi=0` `fallback_wav=0` `none=0`  
**PASS** median=**908**ms max=**1779**ms · answer_played=**10/10** · answer_after_text max=**1036**ms (≤5000)

### Other hard gates

| Gate | Result |
|------|--------|
| `frame_pacing` | PASS Idle/Listening/Thinking/Speaking |
| `tts_order` / `barge_queue_cancel` | PASS |
| `update_*` | PASS |
| Prior wake/tts/stt/idle/ltm/… | PASS |
| `SELFTEST PASS` | yes |
| Units | 80/80 |

Assets: `LiaDesktop-0.7.9-setup.exe`, `LiaDesktop-0.7.9-win-x64.zip`, `SHA256SUMS`, `selftest.txt`, update screenshots.

## v0.7.8 — TTS arbiter · Settings update notice

https://github.com/Shaman-ATTA/lia-desktop/releases/tag/v0.7.8  
CI: https://github.com/Shaman-ATTA/lia-desktop/actions/runs/46207470693 (`f1401ee`)

### TTS arbitration

Single-owner `TtsArbiter`: Edge primary → playable-by-deadline → WinRT backup → STA → pre-rendered `fallback-wav`. Hung engines abandoned (not cancelled mid-synth). A turn never ends `engine=none`.

### Offline unit matrix (fake engines)

| Case | Played engine |
|------|----------------|
| Edge ok | edge-ws |
| Edge slow | sapi |
| Edge zombie socket | sapi |
| Edge partial / empty | sapi |
| WinRT hang / throw | sapi (STA) |
| SAPI hang / all-fail | fallback-wav |
| **Local + CI unit tests** | **10/10 + full suite 77/77** |

### `live_turn_latency` (CI, 10 turns)

| # | engine | speech_end→first_audio | lip_sync |
|---|--------|------------------------|---------|
| 0 | edge-ws | 880ms | 8 |
| 1 | edge-ws | 859ms | 8 |
| 2 | edge-ws | 921ms | 16 |
| 3 | edge-ws | 854ms | 8 |
| 4 | edge-ws | 750ms | 8 |
| 5 | fallback-wav | 1609ms | 6 |
| 6 | edge-ws | 879ms | 8 |
| 7 | edge-ws | 1056ms | 22 |
| 8 | edge-ws | 811ms | 8 |
| 9 | edge-ws | 864ms | 8 |

**engines:** `edge_ws=9` `sapi=0` `fallback_wav=1` `none=0`  
**PASS** median=**871**ms max=**1609**ms (≤2500 / ≤3500)

### Other hard gates

| Gate | Result |
|------|--------|
| `frame_pacing` | PASS (Speaking hitch≤100; control_timer logged) |
| `update_check` / `update_settings` | PASS |
| `update_e2e` / upgrade / sha / offline | PASS |
| Prior wake/tts/barge/stt/idle/ltm/… | PASS |
| `SELFTEST PASS` | yes |

Assets: `LiaDesktop-0.7.8-setup.exe`, `LiaDesktop-0.7.8-win-x64.zip`, `SHA256SUMS`, `selftest.txt`, update screenshots.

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
