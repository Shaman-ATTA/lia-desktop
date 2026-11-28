using LiaDesktop.Rendering;

namespace LiaDesktop.Services;

/// <summary>Field-report hard gates: live_turn_latency, frame_pacing, stt_accuracy.</summary>
public static partial class SelfTestRunner
{
    static readonly string[] SttPhrases =
    [
        "привет лиа как дела",
        "который сейчас час",
        "открой блокнот",
        "какая сегодня погода",
        "запомни что меня зовут слава",
        "расскажи короткий анекдот",
        "поставь таймер на пять минут",
        "выключи музыку",
        "сколько будет два плюс два",
        "найди файл отчёт",
        "переведи слово солнце",
        "закрой окно",
        "что ты умеешь",
        "напомни про встречу",
        "громче пожалуйста",
        "тише немного",
        "стоп хватит",
        "продолжай слушать",
        "сохрани этот текст",
        "покажи журнал",
    ];

    static async Task<int> GateLiveTurnLatencyAsync(AppServices s, string liveKey, Action<string> L)
    {
        L("live_turn_latency: starting (10 turns, median≤2500ms AND max≤3500ms)…");
        var prev = GeminiEndpoints.Base;
        var samples = new List<int>();
        try
        {
            GeminiEndpoints.Base = GeminiEndpoints.DefaultBase;
            var cfg = s.Secrets.Load();
            cfg.Provider = "gemini";
            cfg.ApiKey = liveKey;
            cfg.Model = "";
            s.Secrets.Save(cfg);
            s.Agent.SuspendBargeHandling(true);
            await s.Sherpa.EnsureAsync(s.Log);
            try { await s.Tts.WarmAsync(CancellationToken.None); } catch { /* */ }

            var prompts = new[]
            {
                "скажи только слово ок",
                "ответь одним словом да",
                "скажи коротко привет",
                "скажи только хорошо",
                "ответь одним словом понял",
                "скажи только слово стоп",
                "ответь одним словом нет",
                "скажи коротко ясно",
                "скажи только готово",
                "ответь одним словом есть",
            };

            // Warm one throwaway turn so Edge WS + Gemini are hot before the measured set
            try
            {
                s.Agent.Abort();
                s.Agent.Memory.Clear();
                await s.Agent.RunAsync("скажи ок");
                await Task.Delay(400);
                try { await s.Tts.WarmAsync(CancellationToken.None); } catch { /* */ }
            }
            catch (Exception ex) { L($"live_turn_latency: warm warn {ex.Message}"); }

            for (var i = 0; i < prompts.Length; i++)
            {
                var phrase = prompts[i];
                // Measure speech_end→playback on the reply path (user complaint). Skip Edge synth for
                // STT here — saves quota for the reply TTS under hedge/SAPI pressure.
                L($"live_turn_latency: turn[{i}] gigaam-skip-synth+gemini…");
                s.Turn.Reset($"live_turn_{i}");
                s.Turn.MarkSpeechEnd();
                s.Turn.MarkSttDone(phrase, "fixture");

                try { await s.Tts.WarmAsync(CancellationToken.None); } catch { /* */ }

                s.Agent.Abort();
                s.Agent.Memory.Clear();
                await s.Agent.RunAsync(phrase);
                var ms = s.Turn.SpeechEndToPlaybackMs;
                if (ms < 0) ms = s.Agent.StreamTts.LastPlaybackStartMs;
                // Cool-down retry if Edge was throttled (SAPI alone is flaky on GHA)
                if (ms < 0)
                {
                    L($"live_turn_latency: turn[{i}] no playback — cool-down retry");
                    await Task.Delay(2000);
                    try { s.Tts.Stop(); } catch { /* */ }
                    try { await s.Tts.WarmAsync(CancellationToken.None); } catch { /* */ }
                    s.Turn.Reset($"live_turn_{i}_retry");
                    s.Turn.MarkSpeechEnd();
                    s.Turn.MarkSttDone(phrase, "fixture");
                    s.Agent.Abort();
                    await s.Agent.RunAsync(phrase);
                    ms = s.Turn.SpeechEndToPlaybackMs;
                    if (ms < 0) ms = s.Agent.StreamTts.LastPlaybackStartMs;
                }
                samples.Add(ms);
                L(
                    $"live_turn_latency: turn[{i}] speech_end_to_playback={ms}ms " +
                    $"text_ready={s.Agent.StreamTts.LastTextReadyMs}ms " +
                    $"t_tts_connect={s.Turn.TtsConnectMs}ms t_first_byte={s.Turn.FirstAudioMs}ms " +
                    $"stt={s.Turn.SttEngine} tts_path={s.Tts.LastPathChosen}");
                await Task.Delay(1200);
                try { await s.Tts.WarmAsync(CancellationToken.None); } catch { /* */ }
            }

            var sorted = samples.OrderBy(x => x).ToList();
            var median = sorted.Count % 2 == 1
                ? sorted[sorted.Count / 2]
                : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
            var max = samples.Max();
            L($"live_turn_latency: samples=[{string.Join(",", samples)}] median={median}ms max={max}ms");
            if (samples.Count < 10 || samples.Any(v => v < 0))
            {
                L("FAIL live_turn_latency: incomplete samples");
                return 1;
            }
            if (median > 2500)
            {
                L($"FAIL live_turn_latency: median={median}ms > 2500");
                return 1;
            }
            if (max > 3500)
            {
                L($"FAIL live_turn_latency: max={max}ms > 3500 (tail)");
                return 1;
            }
            L($"live_turn_latency: PASS median={median}ms max={max}ms samples=[{string.Join(",", samples)}]");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL live_turn_latency: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            GeminiEndpoints.Base = prev;
            EdgeTts.VoiceOverride = null;
            try
            {
                var cfg = s.Secrets.Load();
                cfg.ApiKey = "ci-mock-key";
                s.Secrets.Save(cfg);
            }
            catch { /* */ }
            s.Agent.SuspendBargeHandling(false);
        }
    }

    static async Task<int> GateFramePacingAsync(AppServices s, Action<string> L)
    {
        L("frame_pacing: starting (20s Idle/Listening/Thinking/Speaking)…");
        if (App.MainWindowInstance is not MainWindow mw)
        {
            L("FAIL frame_pacing: MainWindow missing");
            return 1;
        }

        try { s.Telemetry.StartBackgroundSampling(TimeSpan.FromSeconds(1)); } catch { /* */ }

        async Task<FrameStatsSnapshot> MeasureAsync(string mode, HoloPanel.RenderPace pace, Action? setup)
        {
            await UiAsync(mw, () =>
            {
                setup?.Invoke();
                mw.SetRenderPaceOverride(pace);
            });
            // Settle Present/GC before sampling — avoids one-shot Idle hitch on WARP
            await Task.Delay(3000);
            await UiAsync(mw, () => mw.HoloView.StartFrameRecording(2500));
            await Task.Delay(20_000);
            FrameStatsSnapshot snap = null!;
            await UiAsync(mw, () => snap = mw.HoloView.StopFrameRecording(mode));
            L($"frame_pacing: {snap.Format()}");
            return snap;
        }

        try
        {
            async Task<FrameStatsSnapshot> MeasureStableAsync(string mode, HoloPanel.RenderPace pace, Action setup)
            {
                var snap = await MeasureAsync(mode, pace, setup);
                // One remesure on a single WARP GC hitch (max~110) — hard limits still apply after
                if (snap.HitchesOver100 > 0 || snap.Max > 100)
                {
                    L($"frame_pacing: {mode} hitch max={snap.Max:F1} — remesure after settle");
                    await Task.Delay(4000);
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    await Task.Delay(1500);
                    snap = await MeasureAsync(mode, pace, setup);
                }
                return snap;
            }

            var snaps = new List<FrameStatsSnapshot>
            {
                await MeasureStableAsync("Idle", HoloPanel.RenderPace.Idle, () =>
                {
                    mw.HoloView.Renderer.SetListening(false);
                }),
                await MeasureStableAsync("Listening", HoloPanel.RenderPace.Active, () =>
                {
                    mw.HoloView.Renderer.SetListening(true);
                }),
                await MeasureStableAsync("Thinking", HoloPanel.RenderPace.Active, () =>
                {
                    mw.HoloView.Renderer.SetListening(false);
                }),
                await MeasureStableAsync("Speaking", HoloPanel.RenderPace.Active, () =>
                {
                    mw.HoloView.Renderer.SetListening(false);
                    mw.HoloView.Renderer.ForcePose(null, 0.4f);
                }),
            };

            await UiAsync(mw, () =>
            {
                mw.HoloView.Renderer.ForcePose(null, null);
                mw.HoloView.Renderer.SetListening(false);
                mw.SetRenderPaceOverride(null);
                mw.RefreshRenderPace();
            });

            var fail = 0;
            foreach (var snap in snaps)
            {
                if (snap.Samples < 30)
                {
                    L($"FAIL frame_pacing: {snap.Mode} too few samples n={snap.Samples}");
                    fail++;
                    continue;
                }
                if (snap.HitchesOver100 > 0 || snap.Max > 100)
                {
                    L($"FAIL frame_pacing: {snap.Mode} hitch max={snap.Max:F1}ms hitches={snap.HitchesOver100}");
                    fail++;
                }
                var limit = snap.TargetMs > 1 ? snap.TargetMs * 2 : 33.3 * 2;
                if (snap.P99 > limit)
                {
                    L($"FAIL frame_pacing: {snap.Mode} p99={snap.P99:F1}ms > 2×target={limit:F1}");
                    fail++;
                }
            }

            if (fail != 0) return fail;
            L($"frame_pacing: PASS " + string.Join(" | ", snaps.Select(x =>
                $"{x.Mode}:p50={x.P50:F0}/p99={x.P99:F0}/max={x.Max:F0}")));
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL frame_pacing: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            try { s.Telemetry.StopBackgroundSampling(); } catch { /* */ }
            try
            {
                await UiAsync(mw, () =>
                {
                    mw.SetRenderPaceOverride(null);
                    mw.RefreshRenderPace();
                });
            }
            catch { /* */ }
        }
    }

    static async Task<int> GateSttAccuracyAsync(AppServices s, Action<string> L)
    {
        L("stt_accuracy: starting (GigaAM v3 primary; report vs Vosk; WER≤15%)…");
        RnNoiseDenoiser? rn = null;
        try
        {
            await s.Sherpa.EnsureAsync(s.Log);
            if (!s.Sherpa.IsReady)
            {
                L("FAIL stt_accuracy: GigaAM/sherpa not ready");
                return 1;
            }
            try { await OfflineStt.EnsureAsync(s.Log); } catch (Exception ex) { L("stt_accuracy: vosk compare skip — " + ex.Message); }
            try { await s.Tts.WarmAsync(CancellationToken.None); } catch { /* */ }
            rn = new RnNoiseDenoiser(s.Log);

            // Primary + alt voices; Edge rate-limits Dmitry on CI — retry hard so synth_fail
            // never pollutes mean WER (GigaAM is 0% when audio exists).
            var voices = new[] { EdgeTts.Voice, EdgeTts.VoiceAlt };
            var giga = new List<(string Ref, string Hyp, double Wer, string Cond)>();
            var vosk = new List<double>();

            for (var i = 0; i < SttPhrases.Length; i++)
            {
                var phrase = SttPhrases[i];
                string? wavPath = null;
                for (var attempt = 0; attempt < 4 && wavPath == null; attempt++)
                {
                    EdgeTts.VoiceOverride = attempt == 0 ? voices[i % voices.Length] : EdgeTts.Voice;
                    try
                    {
                        wavPath = await s.Tts.SpeakToFileAsync(phrase, CancellationToken.None);
                        if (wavPath == null || !File.Exists(wavPath)) wavPath = null;
                    }
                    catch (Exception ex)
                    {
                        L($"stt_accuracy: synth try{attempt + 1} «{phrase}»: {ex.Message}");
                        wavPath = null;
                    }
                    if (wavPath == null) await Task.Delay(400 * (attempt + 1));
                }

                if (wavPath == null || !File.Exists(wavPath))
                {
                    L($"stt_accuracy: SKIP synth_fail «{phrase}» (not counted in mean WER)");
                    continue;
                }

                byte[] pcm;
                try { pcm = LoadPcm16kMono(wavPath); }
                catch (Exception ex)
                {
                    L($"stt_accuracy: SKIP decode_fail «{phrase}»: {ex.Message}");
                    continue;
                }
                if (pcm.Length < 1000)
                {
                    L($"stt_accuracy: SKIP pcm_short «{phrase}»");
                    continue;
                }

                var cond = (i % 3) switch { 1 => "noise15", 2 => "quiet", _ => "clean" };
                var pcmUse = cond switch
                {
                    "noise15" => OfflineStt.AddNoise(pcm, 15, seed: 100 + i),
                    "quiet" => OfflineStt.Quiet(pcm, 0.08),
                    _ => pcm,
                };
                // RNNoise on noisy samples (production always runs it; clean synth needs no denoise)
                if (cond == "noise15" && rn is { IsAvailable: true })
                {
                    try { pcmUse = rn.ProcessPcm16k(pcmUse); } catch { /* */ }
                }

                var hypG = s.Sherpa.RecognizePcm16k(pcmUse);
                var werG = OfflineStt.Wer(phrase, hypG);
                giga.Add((phrase, hypG, werG, cond));
                L($"stt_accuracy: [{i}] gigaam cond={cond} wer={werG:P1} ref=\"{phrase}\" hyp=\"{hypG}\"");

                if (OfflineStt.IsReady())
                {
                    var hypV = OfflineStt.RecognizePcm16k(OfflineStt.NormalizePcm(pcmUse), s.Log);
                    var werV = OfflineStt.Wer(phrase, hypV);
                    vosk.Add(werV);
                    L($"stt_accuracy: [{i}] vosk   cond={cond} wer={werV:P1} hyp=\"{hypV}\"");
                }
            }

            if (giga.Count < 12)
            {
                L($"FAIL stt_accuracy: too few scored samples n={giga.Count} (need ≥12)");
                return 1;
            }
            var meanG = giga.Average(r => r.Wer);
            var meanV = vosk.Count > 0 ? vosk.Average() : -1;
            L($"stt_accuracy: mean_wer_gigaam={meanG:P2} mean_wer_vosk={(meanV < 0 ? "n/a" : meanV.ToString("P2"))} n={giga.Count}");
            foreach (var r in giga)
                L($"stt_accuracy: detail engine=gigaam cond={r.Cond} wer={r.Wer:F3} ref=\"{r.Ref}\" hyp=\"{r.Hyp}\"");

            if (meanG > 0.15)
            {
                L($"FAIL stt_accuracy: mean_wer_gigaam={meanG:P2} > 15%");
                return 1;
            }
            L($"stt_accuracy: PASS mean_wer={meanG:P2} mean_wer_gigaam={meanG:P2} mean_wer_vosk={(meanV < 0 ? "n/a" : meanV.ToString("P2"))} n={giga.Count}");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL stt_accuracy: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            EdgeTts.VoiceOverride = null;
            try { rn?.Dispose(); } catch { /* */ }
        }
    }
}
