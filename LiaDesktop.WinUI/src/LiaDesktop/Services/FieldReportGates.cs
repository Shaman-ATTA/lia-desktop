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
        L("live_turn_latency: starting (5 turns, speech_end→playback ≤2500ms median)…");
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
            await OfflineStt.EnsureAsync(s.Log);

            var prompts = new[]
            {
                "скажи только слово ок",
                "ответь одним словом да",
                "скажи коротко привет",
                "скажи только хорошо",
                "ответь одним словом понял",
            };

            for (var i = 0; i < prompts.Length; i++)
            {
                var phrase = prompts[i];
                L($"live_turn_latency: turn[{i}] synth+stt+gemini…");
                byte[]? pcm = null;
                try
                {
                    var wavPath = await s.Tts.SpeakToFileAsync(phrase, CancellationToken.None);
                    if (wavPath != null && File.Exists(wavPath))
                    {
                        var wav = await File.ReadAllBytesAsync(wavPath);
                        if (OfflineStt.TryStripWav(wav, out var raw, out var rate, out var ch, out _))
                            pcm = rate == 16000 && ch == 1 ? raw : OfflineStt.ResampleTo16kMono(raw, rate, ch);
                    }
                }
                catch (Exception ex) { L($"live_turn_latency: synth warn {ex.Message}"); }

                s.Turn.Reset($"live_turn_{i}");
                // Speech end = user finished the utterance we synthesized
                s.Turn.MarkSpeechEnd();

                string text;
                if (pcm is { Length: > 1000 })
                {
                    text = OfflineStt.RecognizePcm16k(OfflineStt.NormalizePcm(pcm), s.Log);
                    if (string.IsNullOrWhiteSpace(text))
                        text = phrase; // still exercise live LLM+TTS
                    else
                        s.Turn.MarkSttDone(text, "vosk");
                }
                else
                {
                    text = phrase;
                    s.Turn.MarkSttDone(text, "fixture");
                }

                s.Agent.Abort();
                s.Agent.Memory.Clear();
                await s.Agent.RunAsync(text);
                var ms = s.Turn.SpeechEndToPlaybackMs;
                if (ms < 0) ms = s.Agent.StreamTts.LastPlaybackStartMs;
                samples.Add(ms);
                L($"live_turn_latency: turn[{i}] speech_end_to_playback={ms}ms text_ready={s.Agent.StreamTts.LastTextReadyMs}ms stt={s.Turn.SttEngine}");
                await Task.Delay(400);
            }

            samples.Sort();
            var median = samples.Count % 2 == 1
                ? samples[samples.Count / 2]
                : (samples[samples.Count / 2 - 1] + samples[samples.Count / 2]) / 2;
            L($"live_turn_latency: samples=[{string.Join(",", samples)}] median={median}ms");
            if (samples.Count < 5 || samples.Any(v => v < 0))
            {
                L("FAIL live_turn_latency: incomplete samples");
                return 1;
            }
            if (median > 2500)
            {
                L($"FAIL live_turn_latency: median={median}ms > 2500");
                return 1;
            }
            L($"live_turn_latency: PASS median={median}ms samples=[{string.Join(",", samples)}]");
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

        // Keep wake + telemetry pressure while measuring (wake already on in selftest after Ensure).
        try { s.Telemetry.StartBackgroundSampling(TimeSpan.FromSeconds(1)); } catch { /* */ }

        async Task<FrameStatsSnapshot> MeasureAsync(string mode, HoloPanel.RenderPace pace, Action? setup)
        {
            await UiAsync(mw, () =>
            {
                setup?.Invoke();
                mw.SetRenderPaceOverride(pace);
                mw.Holo.StartFrameRecording(2500);
            });
            await Task.Delay(20_000);
            FrameStatsSnapshot snap = null!;
            await UiAsync(mw, () => snap = mw.Holo.StopFrameRecording(mode));
            L($"frame_pacing: {snap.Format()}");
            return snap;
        }

        try
        {
            var snaps = new List<FrameStatsSnapshot>
            {
                await MeasureAsync("Idle", HoloPanel.RenderPace.Idle, () =>
                {
                    mw.Holo.Renderer.SetListening(false);
                }),
                await MeasureAsync("Listening", HoloPanel.RenderPace.Active, () =>
                {
                    mw.Holo.Renderer.SetListening(true);
                }),
                await MeasureAsync("Thinking", HoloPanel.RenderPace.Active, () =>
                {
                    mw.Holo.Renderer.SetListening(false);
                    // Thinking = Active without mouth drive (LLM wait)
                }),
                await MeasureAsync("Speaking", HoloPanel.RenderPace.Active, () =>
                {
                    mw.Holo.Renderer.SetListening(false);
                    mw.Holo.Renderer.ForcePose(null, 0.4f);
                }),
            };

            await UiAsync(mw, () =>
            {
                mw.Holo.Renderer.ForcePose(null, null);
                mw.Holo.Renderer.SetListening(false);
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
            try
            {
                if (!IsSelfTest) { /* */ }
                // selftest keeps background sampling optional; stop to avoid PDH noise later
                s.Telemetry.StopBackgroundSampling();
            }
            catch { /* */ }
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
        L("stt_accuracy: starting (20 phrases × voices + noise/quiet, WER≤15%)…");
        try
        {
            await OfflineStt.EnsureAsync(s.Log);
            if (!OfflineStt.IsReady())
            {
                L("FAIL stt_accuracy: vosk model missing");
                return 1;
            }

            // Two Edge voices if available; else SAPI path still produces audio via SpeakToFileAsync
            var voices = new[] { EdgeTts.Voice, EdgeTts.VoiceAlt };
            var results = new List<(string Ref, string Hyp, double Wer, string Cond)>();

            for (var i = 0; i < SttPhrases.Length; i++)
            {
                var phrase = SttPhrases[i];
                var voice = voices[i % voices.Length];
                EdgeTts.VoiceOverride = voice;

                string? wavPath = null;
                try { wavPath = await s.Tts.SpeakToFileAsync(phrase, CancellationToken.None); }
                catch (Exception ex) { L($"stt_accuracy: synth fail «{phrase}»: {ex.Message}"); }

                if (wavPath == null || !File.Exists(wavPath))
                {
                    // Fallback: generate tone-free silence PCM with embedded... can't. Skip as fail.
                    results.Add((phrase, "", 1.0, "synth_fail"));
                    continue;
                }

                var wav = await File.ReadAllBytesAsync(wavPath);
                if (!OfflineStt.TryStripWav(wav, out var pcm, out var rate, out var ch, out _))
                {
                    results.Add((phrase, "", 1.0, "wav_parse_fail"));
                    continue;
                }
                if (rate != 16000 || ch != 1)
                    pcm = OfflineStt.ResampleTo16kMono(pcm, rate, ch);

                // Alternate conditions: clean / +15dB SNR noise / quiet
                var cond = (i % 3) switch
                {
                    1 => "noise15",
                    2 => "quiet",
                    _ => "clean",
                };
                var pcmUse = cond switch
                {
                    "noise15" => OfflineStt.AddNoise(pcm, 15, seed: 100 + i),
                    "quiet" => OfflineStt.Quiet(pcm, 0.08),
                    _ => pcm,
                };

                var hyp = OfflineStt.RecognizePcm16k(OfflineStt.NormalizePcm(pcmUse), s.Log);
                var wer = OfflineStt.Wer(phrase, hyp);
                results.Add((phrase, hyp, wer, cond));
                L($"stt_accuracy: [{i}] cond={cond} wer={wer:P1} ref=\"{phrase}\" hyp=\"{hyp}\"");
            }

            var meanWer = results.Average(r => r.Wer);
            L($"stt_accuracy: mean_wer={meanWer:P2} n={results.Count}");
            foreach (var r in results)
                L($"stt_accuracy: detail cond={r.Cond} wer={r.Wer:F3} ref=\"{r.Ref}\" hyp=\"{r.Hyp}\"");

            if (meanWer > 0.15)
            {
                L($"FAIL stt_accuracy: mean_wer={meanWer:P2} > 15%");
                return 1;
            }
            L($"stt_accuracy: PASS mean_wer={meanWer:P2} n={results.Count}");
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
        }
    }
}
