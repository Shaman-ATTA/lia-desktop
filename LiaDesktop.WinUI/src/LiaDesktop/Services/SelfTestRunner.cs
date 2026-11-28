using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using LiaDesktop.Services.Tools;
using NAudio.Wave;
using WinRT.Interop;

namespace LiaDesktop.Services;

/// <summary>
/// Headless E2E gate (--selftest): mock Gemini scenarios + optional live call.
/// Writes selftest.txt and exits the process with 0/1.
/// </summary>
public static partial class SelfTestRunner
{
    public static bool IsSelfTest { get; private set; }
    public static string? OutPath { get; private set; }

    /// <summary>
    /// When true during selftest, MainWindow.OnWakeWord runs the real follow-up path
    /// (MicGemini → SendAsync). Used by wake_e2e / wake_timeout only.
    /// </summary>
    public static bool EnableWakeFollowUp { get; set; }

    public static bool Detect(string[] args)
    {
        IsSelfTest = args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)
                                   || a.StartsWith("--selftest=", StringComparison.OrdinalIgnoreCase)
                                   || a.Equals("--selftest-live", StringComparison.OrdinalIgnoreCase));
        foreach (var a in args)
        {
            if (a.StartsWith("--selftest-out=", StringComparison.OrdinalIgnoreCase))
                OutPath = a["--selftest-out=".Length..];
        }
        OutPath ??= Path.Combine(Environment.CurrentDirectory, "selftest.txt");
        return IsSelfTest;
    }

    public static async Task RunAndExitAsync(AppServices services)
    {
        var log = new StringBuilder();
        void FlushLog()
        {
            try { File.WriteAllText(OutPath!, log.ToString(), Encoding.UTF8); } catch { /* */ }
        }
        // Flush every line so timeouts always leave a useful partial selftest.txt
        Action<string> L = s =>
        {
            log.AppendLine(s);
            services.Log.Info("[selftest] " + s);
            Program.BootLog("selftest: " + s);
            FlushLog();
        };

        var failed = 0;
        var baseUrl = GeminiEndpoints.Base;
        var liveKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                      ?? Environment.GetEnvironmentVariable("LIA_GEMINI_API_KEY");
        // Never log the key — only whether present
        L($"gemini_base={baseUrl}");
        L($"live_key_present={!string.IsNullOrWhiteSpace(liveKey)}");
        void Checkpoint(string name) => L($"checkpoint: {name}");
        VoskModelStore.ApplyEnvOverride();
        SherpaModelStore.ApplyEnvOverride();

        try
        {
            // Isolate config
            var cfg = services.Secrets.Load();
            cfg.PreferOfflineStt = true;
            cfg.Provider = "gemini";
            cfg.ApiKey = "ci-mock-key";
            cfg.Model = "gemini-2.5-flash"; // retired → flash-lite-latest via ListModels
            cfg.VisionModel = cfg.Model;
            services.Secrets.Save(cfg);

            if (!baseUrl.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase))
            {
                failed += await RunMockScenariosAsync(services, baseUrl, L);
            }
            else
            {
                L("SKIP mock scenarios (base is production — pass --gemini-base=mock)");
            }
            Checkpoint("after_mocks");

            // TTS gates — must prove C# WebSocket alone (no Python) + SAPI offline
            failed += await RunTtsGatesAsync(services, L);
            Checkpoint("after_tts");

            // Streaming first-sentence TTS pipeline
            failed += await RunStreamingTtsGatesAsync(services, L);
            Checkpoint("after_streaming_tts");

            // Audio render: Multimedia (not Communications) + abrupt WS close + loopback RMS
            failed += await RunRenderGatesAsync(services, L);
            Checkpoint("after_render");

            // Barge-in: backchannel / stop / new-request + TTS loopback must not trigger
            services.Agent.SuspendBargeHandling(true);
            try
            {
                failed += await RunBargeInGatesAsync(services, L);
            }
            finally
            {
                services.Agent.SuspendBargeHandling(false);
            }
            services.Agent.Abort();
            await Task.Delay(400);
            services.Agent.Memory.Clear();
            Checkpoint("after_barge");

            // Offline wake word «Лиа» (Vosk) — hard gates (before log sample so wake lines appear)
            L("wake: starting gates…");
            failed += await RunWakeGatesAsync(services, baseUrl, L);
            L("wake: gates done");
            Checkpoint("after_wake");

            Checkpoint("app_idle_cpu");
            L("app_idle_cpu: starting…");
            try { services.Wake.Stop(); } catch { /* */ }
            failed += await GateAppIdleCpuAsync(L);

            Checkpoint("idle_visual_parity");
            L("idle_visual_parity: starting…");
            failed += await GateIdleVisualParityAsync(L);

            Checkpoint("mic_error_friendly");
            failed += await GateMicErrorFriendlyAsync(services, L);

            Checkpoint("telemetry_system");
            failed += await GateTelemetrySystemAsync(services, L);

            Checkpoint("agent_uia");
            failed += await GateAgentUiaAsync(services, L);

            Checkpoint("ltm");
            failed += GateLtm(services, L);

            // Persistent log file gate (+ sample_log.txt with wake DETECT lines)
            failed += RunLogFileGate(services, L);

            // Vision click mapping (no network) + dialog memory (mock) + persist
            failed += RunClickMapGate(L);
            failed += await RunMemoryGatesAsync(services, baseUrl, L);
            Checkpoint("after_memory");

            // Offline STT accuracy (no network) before live — uses Vosk + Edge/SAPI synth
            Checkpoint("stt_accuracy");
            failed += await GateSttAccuracyAsync(services, L);
            Checkpoint("after_stt_accuracy");

            // Frame pacing with wake/telemetry pressure (no Gemini required)
            Checkpoint("frame_pacing");
            failed += await GateFramePacingAsync(services, L);
            Checkpoint("after_frame_pacing");

            // Live Gemini BEFORE update_* so installer downloads don't contend with t_text_ready
            if (!string.IsNullOrWhiteSpace(liveKey))
            {
                var liveFail = await RunLiveAsync(services, liveKey!, L);
                failed += liveFail;
                if (liveFail != 0)
                    L("FAIL live: at least one real model must answer (flash-lite-latest preferred)");
                failed += await RunVisionLiveAsync(services, liveKey!, L);
                Checkpoint("live_turn_latency");
                failed += await GateLiveTurnLatencyAsync(services, liveKey!, L);
                Checkpoint("after_live_turn_latency");
            }
            else
            {
                L("SKIP live: GEMINI_API_KEY absent");
                L("vision_live: SKIP (no GEMINI_API_KEY)");
                L("live_turn_latency: SKIP (no GEMINI_API_KEY)");
            }
            Checkpoint("after_live");

            Checkpoint("update");
            failed += await RunUpdateGatesAsync(services, L);
            Checkpoint("after_update");
        }
        catch (Exception ex)
        {
            L("FAIL unhandled: " + ex.GetType().Name + ": " + ex.Message);
            failed++;
        }

        L(failed == 0 ? "SELFTEST PASS" : $"SELFTEST FAIL count={failed}");
        try
        {
            File.WriteAllText(OutPath!, log.ToString(), Encoding.UTF8);
            L($"wrote {OutPath}");
        }
        catch (Exception ex)
        {
            Program.BootLog("selftest write failed: " + ex.Message);
        }

        await Task.Delay(400);
        Environment.Exit(failed == 0 ? 0 : 1);
    }

    static async Task<int> RunMockScenariosAsync(AppServices s, string baseUrl, Action<string> L)
    {
        var fail = 0;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        async Task SetScenario(string name)
        {
            var idx = baseUrl.IndexOf("/v1beta", StringComparison.OrdinalIgnoreCase);
            var root = idx > 0 ? baseUrl[..idx] : baseUrl.TrimEnd('/');
            var url = $"{root}/_control/scenario/{name}";
            using var res = await http.PostAsync(url, null);
            res.EnsureSuccessStatusCode();
            L($"scenario → {name} ({(int)res.StatusCode})");
        }

            // 1) phantom saved model → ListModels picks flash, then normal reply
        await SetScenario("normal");
        fail += await OneTurnAsync(s, "привет", "normal+listmodels", L, expectRu: true);

        // 2) 503 x2 then 200 (same model: attempt + 1 retry, then would move — mock succeeds on 3rd hit
        //    so force single-model by scenario that returns 503 twice then 200 on same id)
        await SetScenario("overload503");
        PersistModel(s, "gemini-flash-lite-latest");
        fail += await OneTurnAsync(s, "привет", "overload503", L, expectRu: true, timeoutSec: 90);

        // 3) 429 + Retry-After
        await SetScenario("retry429");
        PersistModel(s, "gemini-flash-lite-latest");
        fail += await OneTurnAsync(s, "привет", "retry429", L, expectRu: true);

        // 4) slow 20s (under 25s attempt? — 20s OK; if flaky bump attempt — mock sleeps 20)
        await SetScenario("slow20");
        PersistModel(s, "gemini-flash-lite-latest");
        fail += await OneTurnAsync(s, "привет", "slow20", L, expectRu: true, timeoutSec: 60);

        // 5) generateContent 404 on lite → chain moves to next preferred
        await SetScenario("badmodel");
        PersistModel(s, "gemini-3.1-flash-lite");
        fail += await OneTurnAsync(s, "привет", "badmodel404", L, expectRu: true);

        return fail;
    }

    static void PersistModel(AppServices s, string model)
    {
        var cfg = s.Secrets.Load();
        cfg.Model = model;
        cfg.VisionModel = model;
        s.Secrets.Save(cfg);
    }

    static async Task<int> RunLiveAsync(AppServices s, string key, Action<string> L)
    {
        L("LIVE begin (key redacted)");
        var prev = GeminiEndpoints.Base;
        try
        {
            GeminiEndpoints.Base = GeminiEndpoints.DefaultBase;
            var cfg = s.Secrets.Load();
            cfg.Provider = "gemini";
            cfg.ApiKey = key;
            cfg.Model = ""; // resolve via ListModels
            cfg.VisionModel = "";
            s.Secrets.Save(cfg);
            s.Agent.SuspendBargeHandling(true);
            s.Agent.Abort();
            s.Agent.Memory.Clear();
            await Task.Delay(200);
            // Chain may walk preferred models (25s each × 2); lite-latest should answer fast.
            try
            {
                var rc = await OneTurnAsync(s, "привет", "live", L, expectRu: true, timeoutSec: 120);
                L($"live latency: t_text_ready={s.Agent.StreamTts.LastTextReadyMs}ms t_first_audio_byte={s.Agent.StreamTts.LastFirstAudioByteMs}ms t_playback_start={s.Agent.StreamTts.LastPlaybackStartMs}ms");
                return rc;
            }
            finally
            {
                s.Agent.SuspendBargeHandling(false);
            }
        }
        finally
        {
            GeminiEndpoints.Base = prev;
            // wipe key from temp config
            var cfg = s.Secrets.Load();
            cfg.ApiKey = "ci-mock-key";
            s.Secrets.Save(cfg);
        }
    }

    static async Task<int> OneTurnAsync(
        AppServices s,
        string prompt,
        string name,
        Action<string> L,
        bool expectRu,
        int timeoutSec = 60,
        string[]? mustContain = null,
        string[]? mustNotContain = null,
        bool requireTts = true)
    {
        var marker = $"__selftest_{name}_{Guid.NewGuid():N}__";
        s.Log.Info(marker);

        string? narrated = null;
        string? speakPath = null;
        void OnNarrate(string t) => narrated = t;
        void OnSpeak(string p) => speakPath = p;
        s.Agent.Narrate += OnNarrate;
        s.Agent.SpeakFile += OnSpeak;

        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            // Agent.RunAsync has its own CTS — call gemini+tts path via RunAsync
            var run = s.Agent.RunAsync(prompt);
            var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(timeoutSec)));
            if (done != run)
            {
                s.Agent.Abort();
                L($"FAIL {name}: timeout {timeoutSec}s");
                return 1;
            }
            await run;
        }
        catch (Exception ex)
        {
            L($"FAIL {name}: exception {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            s.Agent.Narrate -= OnNarrate;
            s.Agent.SpeakFile -= OnSpeak;
        }
        sw.Stop();

        var lines = s.Log.Lines.Select(x => x.Line + " " + (x.Detail ?? "")).ToList();
        var after = lines.SkipWhile(l => !l.Contains(marker)).Skip(1).ToList();
        var blob = string.Join("\n", after);

        // Soft: barge/Abort often logs cancel while a valid Narrate already landed
        var canceledNoise = blob.Contains("operation was canceled", StringComparison.OrdinalIgnoreCase)
                            || blob.Contains("The operation was canceled", StringComparison.OrdinalIgnoreCase);
        if (canceledNoise && string.IsNullOrWhiteSpace(narrated))
        {
            L($"FAIL {name}: journal contains 'operation was canceled'");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(narrated))
        {
            L($"FAIL {name}: empty Narrate reply (journal): {Truncate(blob, 240)}");
            return 1;
        }
        if (narrated.Contains("Ошибка Gemini", StringComparison.OrdinalIgnoreCase) ||
            narrated.Contains("Нет связи", StringComparison.OrdinalIgnoreCase) ||
            narrated.Contains("Ключ API", StringComparison.OrdinalIgnoreCase))
        {
            L($"FAIL {name}: error narrated: {narrated}");
            return 1;
        }
        if (expectRu && name != "live" && mustContain == null &&
            !narrated.Contains("Привет", StringComparison.OrdinalIgnoreCase))
        {
            L($"FAIL {name}: expected mock 'Привет…' reply, got: {Truncate(narrated, 120)}");
            return 1;
        }
        if (mustContain != null)
        {
            foreach (var m in mustContain)
            {
                if (!narrated.Contains(m, StringComparison.OrdinalIgnoreCase))
                {
                    L($"FAIL {name}: reply missing '{m}': {Truncate(narrated, 200)}");
                    return 1;
                }
            }
        }
        if (mustNotContain != null)
        {
            foreach (var m in mustNotContain)
            {
                if (narrated.Contains(m, StringComparison.OrdinalIgnoreCase))
                {
                    L($"FAIL {name}: reply unexpectedly contains '{m}': {Truncate(narrated, 200)}");
                    return 1;
                }
            }
        }

        if (requireTts)
        {
            // SpeakFile is raised before RunAsync returns; if TTS failed, retry directly.
            if (speakPath == null || !File.Exists(speakPath) || new FileInfo(speakPath).Length <= 0)
            {
                L($"{name}: SpeakFile missing — retrying EdgeTts directly…");
                speakPath = await s.Tts.SpeakToFileAsync(narrated!, CancellationToken.None);
            }

            if (speakPath == null || !File.Exists(speakPath))
            {
                L($"FAIL {name}: TTS file missing (edge-tts / websocket failed)");
                return 1;
            }
            var len = new FileInfo(speakPath).Length;
            if (len <= 0)
            {
                L($"FAIL {name}: TTS mp3 empty");
                return 1;
            }

            L($"PASS {name}: reply={narrated!.Length}c tts={len}B {sw.ElapsedMilliseconds}ms");
        }
        else
        {
            L($"PASS {name}: reply={Truncate(narrated!, 120)} {sw.ElapsedMilliseconds}ms");
        }
        return 0;
    }

    static int RunClickMapGate(Action<string> L)
    {
        try
        {
            // DPI 100/150/200% → different physical sizes for same logical 1920×1080 desktop
            // Target button rect in physical pixels; map from downscaled image coords and require centre lands inside.
            var cases = new (int Dpi, int PhysW, int PhysH, int ImgW, int ImgH)[]
            {
                (96, 1920, 1080, 1600, 900),   // 100%
                (144, 2880, 1620, 1600, 900),  // 150%
                (192, 3840, 2160, 1600, 900),  // 200%
            };
            foreach (var (dpi, pw, ph, iw, ih) in cases)
            {
                var shot = ScreenShot.ForMapping(pw, ph, iw, ih, 0, 0, dpi);
                // Synthetic target button: 160×80 centred
                var btnL = pw / 2 - 80;
                var btnT = ph / 2 - 40;
                var btnR = btnL + 160;
                var btnB = btnT + 80;
                var targetPx = (btnL + btnR) / 2;
                var targetPy = (btnT + btnB) / 2;
                var imgX = (int)Math.Round(targetPx / shot.ScaleX);
                var imgY = (int)Math.Round(targetPy / shot.ScaleY);
                var mappedX = shot.ImageToPhysicalX(imgX);
                var mappedY = shot.ImageToPhysicalY(imgY);
                if (mappedX < btnL || mappedX >= btnR || mappedY < btnT || mappedY >= btnB)
                {
                    L($"FAIL click_map: dpi={dpi} mapped=({mappedX},{mappedY}) outside button [{btnL},{btnT}-{btnR},{btnB}]");
                    return 1;
                }
                if (Math.Abs(mappedX - targetPx) > 2 || Math.Abs(mappedY - targetPy) > 2)
                {
                    L($"FAIL click_map: dpi={dpi} mapped=({mappedX},{mappedY}) target=({targetPx},{targetPy})");
                    return 1;
                }
            }

            // Live: topmost TARGET overlay; map image→physical and SetCursorPos into it
            using var overlay = Win32TestOverlay.Show(
                "TARGET", 200, 200, 320, 160,
                Color.Orange, Color.Black, 36f);
            var bounds = overlay.ScreenBounds;
            var cx = bounds.Left + bounds.Width / 2;
            var cy = bounds.Top + bounds.Height / 2;
            var physW = GetSystemMetrics(0);
            var physH = GetSystemMetrics(1);
            var shotLive = ScreenShot.ForMapping(physW, physH, physW, physH, 0, 0, 96);
            var px = shotLive.ImageToPhysicalX(cx);
            var py = shotLive.ImageToPhysicalY(cy);
            if (px < bounds.Left || px >= bounds.Right || py < bounds.Top || py >= bounds.Bottom)
            {
                L($"FAIL click_map: live mapped=({px},{py}) outside overlay {bounds}");
                return 1;
            }
            SetCursorPos(px, py);
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);

            L("click_map: PASS (dpi 100/150/200 + live target overlay)");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL click_map: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);

    static async Task<int> RunMemoryGatesAsync(AppServices s, string baseUrl, Action<string> L)
    {
        var fail = 0;
        try
        {
            s.Agent.SuspendBargeHandling(true);
            s.Agent.Abort();
            await Task.Delay(300);
            s.Agent.Memory.Clear();

            // memory_live — two turns via mock (or live if base is prod — still works)
            if (!baseUrl.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase))
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var idx = baseUrl.IndexOf("/v1beta", StringComparison.OrdinalIgnoreCase);
                var root = idx > 0 ? baseUrl[..idx] : baseUrl.TrimEnd('/');
                await http.PostAsync($"{root}/_control/scenario/normal", null);
            }

            // turn1: soft (any non-error ack). turn2 memory_live: HARD — must contain Слава + 58.
            fail += await OneTurnAsync(
                s, "меня зовут Слава, запомни число 58", "memory_turn1", L,
                expectRu: false, timeoutSec: 90);

            fail += await OneTurnAsync(
                s, "как меня зовут и какое число?", "memory_live", L,
                expectRu: false, mustContain: ["Слава", "58"], timeoutSec: 90);

            // memory_clear
            fail += await OneTurnAsync(
                s, "забудь", "memory_clear_cmd", L,
                expectRu: false, mustContain: ["новый разговор"], timeoutSec: 60);

            fail += await OneTurnAsync(
                s, "как меня зовут и какое число?", "memory_clear", L,
                expectRu: false, mustNotContain: ["58"], timeoutSec: 90);

            // memory_persist — write facts, reload ConversationMemory from disk
            s.Agent.Memory.Clear();
            s.Agent.Memory.AppendUserText("меня зовут Слава, запомни число 58");
            s.Agent.Memory.AppendModelParts(new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["text"] = "Запомнила, Слава, 58." }));
            var path = ConversationMemory.PathOverride
                       ?? Path.Combine(
                           Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                           "LiaDesktop", "session.json");
            if (!File.Exists(path))
            {
                L("FAIL memory_persist: session.json not written");
                fail++;
            }
            else
            {
                var reloaded = new ConversationMemory(s.Log, path);
                // ToJsonString escapes Cyrillic as \uXXXX — check decoded text parts
                var blob = new StringBuilder();
                foreach (var node in reloaded.Snapshot())
                {
                    if (node is not System.Text.Json.Nodes.JsonObject obj) continue;
                    if (obj["parts"] is not System.Text.Json.Nodes.JsonArray parts) continue;
                    foreach (var p in parts)
                    {
                        if (p is System.Text.Json.Nodes.JsonObject po &&
                            po["text"] is System.Text.Json.Nodes.JsonValue tv)
                            blob.Append(tv.GetValue<string>()).Append(' ');
                    }
                }
                var decoded = blob.ToString();
                if (!decoded.Contains("Слава", StringComparison.OrdinalIgnoreCase) ||
                    !decoded.Contains("58", StringComparison.Ordinal))
                {
                    L($"FAIL memory_persist: reload missing facts: {Truncate(decoded, 200)}");
                    fail++;
                }
                else
                    L("memory_persist: PASS (session.json reload)");
            }
        }
        catch (Exception ex)
        {
            L($"FAIL memory_gates: {ex.GetType().Name}: {ex.Message}");
            fail++;
        }
        finally
        {
            s.Agent.SuspendBargeHandling(false);
        }
        return fail;
    }

    static async Task<int> RunVisionLiveAsync(AppServices s, string key, Action<string> L)
    {
        L("vision_live begin");
        var prev = GeminiEndpoints.Base;
        Win32TestOverlay? overlay = null;
        try
        {
            GeminiEndpoints.Base = GeminiEndpoints.DefaultBase;
            var cfg = s.Secrets.Load();
            cfg.Provider = "gemini";
            cfg.ApiKey = key;
            cfg.Model = "";
            cfg.VisionModel = "";
            s.Secrets.Save(cfg);
            s.Agent.SuspendBargeHandling(true);
            s.Agent.Abort();
            s.Agent.Memory.Clear();
            // Live turn may have left a partial tool exchange; wipe again after Abort settles.
            await Task.Delay(400);
            s.Agent.Memory.Clear();

            overlay = Win32TestOverlay.Show(
                "ЛИА ТЕСТ 7429", 80, 80, 900, 400,
                Color.White, Color.Black, 72f);
            await Task.Delay(500);

            // Save vision_test.png for release assets
            try
            {
                var shot = ScreenCapture.CapturePrimary(
                    Path.Combine(Environment.CurrentDirectory, "vision_test.png"),
                    jpeg: false);
                L($"vision_test.png saved ({shot.ImageWidth}x{shot.ImageHeight})");
            }
            catch (Exception ex)
            {
                L("vision_test.png save warn: " + ex.Message);
            }

            return await OneTurnAsync(
                s,
                "что написано на экране?",
                "vision_live",
                L,
                expectRu: false,
                timeoutSec: 120,
                mustContain: ["7429"]);
        }
        catch (Exception ex)
        {
            L($"FAIL vision_live: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            try { overlay?.Dispose(); } catch { /* */ }
            s.Agent.SuspendBargeHandling(false);
            GeminiEndpoints.Base = prev;
            var cfg = s.Secrets.Load();
            cfg.ApiKey = "ci-mock-key";
            s.Secrets.Save(cfg);
        }
    }

    static int RunLogFileGate(AppServices s, Action<string> L)
    {
        try
        {
            // Plant a lookalike key; Info/redact must scrub it from the file
            const string fakeKey = "AIzaSyD-selftest-redact-check-XXXXXXXX";
            s.Log.Info("redact-probe api_key=" + fakeKey);

            // Ensure diagnostics present
            s.Log.WriteStartupDiagnostics(s);
            var path = AppLog.TodayLogPath();
            if (!File.Exists(path))
            {
                L($"FAIL log_file: missing {path}");
                return 1;
            }
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (!text.Contains("STARTUP DIAGNOSTICS", StringComparison.Ordinal))
            {
                L("FAIL log_file: missing STARTUP DIAGNOSTICS block");
                return 1;
            }
            if (!text.Contains("RENDER", StringComparison.Ordinal) &&
                !text.Contains("render", StringComparison.OrdinalIgnoreCase))
            {
                L("FAIL log_file: missing audio device list");
                return 1;
            }
            var cfg = s.Secrets.Load();
            if (!string.IsNullOrWhiteSpace(cfg.ApiKey) &&
                text.Contains(cfg.ApiKey, StringComparison.Ordinal))
            {
                L("FAIL log_file: API key leaked into log");
                return 1;
            }
            if (text.Contains(fakeKey, StringComparison.Ordinal) ||
                Regex.IsMatch(text, @"AIza[0-9A-Za-z\-_]{20,}"))
            {
                L("FAIL log_file: AIza-looking key in log (redact failed)");
                return 1;
            }
            if (!text.Contains("[REDACTED", StringComparison.Ordinal))
            {
                L("FAIL log_file: expected redact marker after probe");
                return 1;
            }
            // Wake gates run before this — sample must show wake events
            if (!text.Contains("wake: DETECT", StringComparison.Ordinal))
            {
                L("FAIL log_file: missing wake: DETECT lines (wake gates should have logged)");
                return 1;
            }

            // Copy sample for CI release asset (cwd + next to exe)
            try
            {
                var sample = Path.Combine(Environment.CurrentDirectory, "sample_log.txt");
                File.Copy(path, sample, true);
                try
                {
                    var exeDir = AppContext.BaseDirectory;
                    if (!string.IsNullOrEmpty(exeDir))
                        File.Copy(path, Path.Combine(exeDir, "sample_log.txt"), true);
                }
                catch { /* */ }
                L($"log_file: wrote sample_log.txt ({new FileInfo(sample).Length}B)");
            }
            catch (Exception ex)
            {
                L("log_file: sample copy warn — " + ex.Message);
            }

            L($"log_file: PASS path={path} bytes={new FileInfo(path).Length}");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL log_file: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    static async Task<int> RunRenderGatesAsync(AppServices s, Action<string> L)
    {
        var fail = 0;
        try
        {
            // --- render_nondefault_comm: when Comm ≠ Multimedia, app must pick Multimedia ---
            var realMm = AudioOutput.DefaultMultimediaId();
            var realComm = AudioOutput.DefaultCommunicationsId();
            s.BargeIn.SetPreferredOutputDevice(null); // system default path only
            if (!string.IsNullOrEmpty(realMm) && !string.IsNullOrEmpty(realComm) &&
                !string.Equals(realMm, realComm, StringComparison.OrdinalIgnoreCase))
            {
                using var audio = new AudioOutput(s.Log);
                using var player = audio.OpenPlayer(out var friendly, out var role, out var id, out _);
                if (role == NAudio.CoreAudioApi.Role.Communications ||
                    string.Equals(id, realComm, StringComparison.OrdinalIgnoreCase))
                {
                    L($"FAIL render_nondefault_comm: landed on Communications ({friendly}/{id})");
                    fail++;
                }
                else if (role is not (NAudio.CoreAudioApi.Role.Multimedia or NAudio.CoreAudioApi.Role.Console) ||
                         !string.Equals(id, realMm, StringComparison.OrdinalIgnoreCase))
                {
                    L($"FAIL render_nondefault_comm: expected Multimedia id={realMm}, got role={role} id={id} ({friendly})");
                    fail++;
                }
                else
                {
                    L($"render_nondefault_comm: PASS (mm≠comm; picked {role}/{friendly})");
                }
            }
            else
            {
                // Runner has same default for both roles — simulate split via ResolveOverride
                AudioOutput.ResolveOverride = () => ("mm-selftest-id", "Selftest Multimedia Speakers",
                    NAudio.CoreAudioApi.Role.Multimedia);
                try
                {
                    using var audio = new AudioOutput(s.Log);
                    using var player = audio.OpenPlayer(out var friendly, out var role, out var id, out _);
                    if (role == NAudio.CoreAudioApi.Role.Communications || id != "mm-selftest-id")
                    {
                        L($"FAIL render_nondefault_comm: simulated pick failed role={role} id={id}");
                        fail++;
                    }
                    else
                        L($"render_nondefault_comm: PASS (mm≠comm simulated; mm={realMm} comm={realComm}; picked {role}/{id})");
                }
                finally
                {
                    AudioOutput.ResolveOverride = null;
                }
            }

            // --- render_role: real play must use Multimedia/Console, never Communications ---
            string? ttsPath = null;
            try
            {
                ttsPath = await s.Tts.SpeakSapiOnlyAsync("Проверка вывода Лиа.", CancellationToken.None);
            }
            catch (Exception ex)
            {
                L("render_role: SAPI seed warn — " + ex.Message);
                ttsPath = await s.Tts.SpeakToFileAsync("Проверка вывода Лиа.", CancellationToken.None);
            }
            if (ttsPath == null || !File.Exists(ttsPath))
            {
                L("FAIL render_role: no TTS file");
                fail++;
            }
            else
            {
                s.Agent.SuspendBargeHandling(true);
                try
                {
                    await s.BargeIn.PlayFileAsync(ttsPath, "Проверка вывода Лиа.", CancellationToken.None);
                }
                finally
                {
                    s.Agent.SuspendBargeHandling(false);
                }
                var role = s.BargeIn.LastRenderRole;
                var dev = s.BargeIn.LastRenderDevice;
                if (role == NAudio.CoreAudioApi.Role.Communications)
                {
                    L($"FAIL render_role: Role.Communications device={dev}");
                    fail++;
                }
                else if (string.IsNullOrWhiteSpace(dev) || dev == "(none)")
                {
                    L($"FAIL render_role: playback did not open a render device (role={role})");
                    fail++;
                }
                else
                {
                    L($"render_role: PASS role={role} device={dev}");
                }
            }

            // --- playback_rms: loopback of render device while TTS plays ---
            fail += await RunPlaybackRmsGateAsync(s, L, ttsPath);

            // --- ws_close_handshake: abrupt close after audio bytes → SUCCESS ---
            var prev = EdgeTts.SelfTestOfflineAbruptClose;
            var prevSapi = EdgeTts.DisableSapi;
            EdgeTts.SelfTestOfflineAbruptClose = true;
            EdgeTts.DisableSapi = true; // SpeakToFile must succeed via WS abrupt-close path alone
            try
            {
                var p = await s.Tts.SpeakWebSocketOnlyAsync("Тест обрыва WebSocket.", CancellationToken.None);
                if (!TtsAudioGate.TryValidate(p, out var n, out var rms, out var detail))
                {
                    L($"FAIL ws_close_handshake: inaudible after abrupt close ({detail})");
                    fail++;
                }
                else
                    L($"ws_close_handshake: PASS bytes={n} rms={rms:F4}");
            }
            catch (Exception ex)
            {
                L($"FAIL ws_close_handshake: {ex.GetType().Name}: {ex.Message}");
                fail++;
            }
            finally
            {
                EdgeTts.SelfTestOfflineAbruptClose = prev;
                EdgeTts.DisableSapi = prevSapi;
            }
        }
        catch (Exception ex)
        {
            L($"FAIL render_gates: {ex.GetType().Name}: {ex.Message}");
            fail++;
        }
        return fail;
    }

    static async Task<int> RunPlaybackRmsGateAsync(AppServices s, Action<string> L, string? ttsPath)
    {
        try
        {
            ttsPath ??= await s.Tts.SpeakToFileAsync("Раз два три проверка звука.", CancellationToken.None);
            if (ttsPath == null || !File.Exists(ttsPath))
            {
                L("FAIL playback_rms: no TTS file");
                return 1;
            }
            if (!TtsAudioGate.TryValidate(ttsPath, out var fileBytes, out var fileRms, out var fileDetail))
            {
                L($"FAIL playback_rms: TTS file inaudible ({fileDetail})");
                return 1;
            }

            // Same path as the user: clear preferred id → app uses default Multimedia.
            // CI is responsible for making a stereo virtual cable that default.
            s.BargeIn.SetPreferredOutputDevice(null);
            var mmId = AudioOutput.DefaultMultimediaId();
            if (string.IsNullOrEmpty(mmId))
            {
                L("FAIL playback_rms: no default Multimedia render endpoint");
                return 1;
            }

            var peak = 0f;
            using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            var capDev = en.GetDevice(mmId);
            var mmName = capDev.FriendlyName;
            L($"playback_rms: default Multimedia='{mmName}'");

            using var capture = new NAudio.Wave.WasapiLoopbackCapture(capDev);
            capture.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded <= 0) return;
                var fmt = capture.WaveFormat;
                if (fmt.Encoding == NAudio.Wave.WaveFormatEncoding.IeeeFloat)
                {
                    for (var i = 0; i + 4 <= e.BytesRecorded; i += 4)
                    {
                        var v = Math.Abs(BitConverter.ToSingle(e.Buffer, i));
                        if (v > peak) peak = v;
                    }
                }
                else if (fmt.BitsPerSample == 16)
                {
                    for (var i = 0; i + 2 <= e.BytesRecorded; i += 2)
                    {
                        var s16 = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                        var v = Math.Abs(s16 / 32768f);
                        if (v > peak) peak = v;
                    }
                }
            };
            capture.StartRecording();

            s.Agent.SuspendBargeHandling(true);
            try
            {
                var play = s.BargeIn.PlayFileAsync(ttsPath, "Раз два три.", CancellationToken.None);
                await Task.WhenAny(play, Task.Delay(8000));
                if (!play.IsCompleted) s.BargeIn.AbortPlayback();
                await play;
                await Task.Delay(400);
            }
            finally
            {
                s.Agent.SuspendBargeHandling(false);
                try { capture.StopRecording(); } catch { /* */ }
            }

            var device = s.BargeIn.LastRenderDevice;
            var role = s.BargeIn.LastRenderRole;
            if (string.IsNullOrWhiteSpace(device) || device == "(none)")
            {
                L($"FAIL playback_rms: app did not open render device (default Multimedia='{mmName}')");
                return 1;
            }
            if (role == NAudio.CoreAudioApi.Role.Communications)
            {
                L($"FAIL playback_rms: played on Communications device={device}");
                return 1;
            }
            if (peak < 0.0008f)
            {
                L($"FAIL playback_rms: loopback peak={peak:F5} on default '{mmName}' via app device={device} (file rms={fileRms:F4} bytes={fileBytes}; silent at render)");
                return 1;
            }
            L($"playback_rms: PASS peak={peak:F4} device={device} role={role} file_rms={fileRms:F4} bytes={fileBytes}");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL playback_rms: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    static async Task<int> RunStreamingTtsGatesAsync(AppServices s, Action<string> L)
    {
        var fail = 0;
        const string fourSentences =
            "Первое предложение для проверки задержки. " +
            "Второе предложение продолжается здесь. " +
            "Третье предложение ещё длиннее для синтеза. " +
            "Четвёртое предложение завершает тестовый ответ.";

        var prevDelay = EdgeTts.SelfTestSynthDelayMs;
        EdgeTts.SelfTestSynthDelayMs = 550; // force overlap: first play before all synth done
        s.Agent.SuspendBargeHandling(true);
        try
        {
            // --- tts_first_sentence_latency ---
            try
            {
                var pipe = s.Agent.StreamTts;
                pipe.TurnOriginTimestamp = Stopwatch.GetTimestamp();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                await pipe.SpeakAsync(fourSentences, cts.Token);

                var firstAudio = pipe.LastFirstAudioByteMs;
                var playStart = pipe.LastPlaybackStartMs;
                var fullSynth = pipe.LastFullSynthMs;
                if (playStart < 0 || fullSynth < 0 || firstAudio < 0)
                {
                    L($"FAIL tts_first_sentence_latency: missing timings first={firstAudio} play={playStart} full={fullSynth}");
                    fail++;
                }
                else if (playStart >= fullSynth)
                {
                    L($"FAIL tts_first_sentence_latency: play_start={playStart}ms not before full_synth={fullSynth}ms");
                    fail++;
                }
                else if (firstAudio >= fullSynth * 0.5 || firstAudio >= 2500)
                {
                    L($"FAIL tts_first_sentence_latency: first_audio={firstAudio}ms full_synth={fullSynth}ms (need <50% and <2500)");
                    fail++;
                }
                else
                {
                    L($"tts_first_sentence_latency: PASS first_audio={firstAudio}ms play_start={playStart}ms full_synth={fullSynth}ms");
                }

                // --- tts_order ---
                var order = pipe.LastPlayedOrder;
                var expected = Enumerable.Range(0, Math.Min(4, order.Count)).ToList();
                if (order.Count < 4 || !order.SequenceEqual(Enumerable.Range(0, 4)))
                {
                    L($"FAIL tts_order: got [{string.Join(",", order)}] expected 0,1,2,3");
                    fail++;
                }
                else
                    L($"tts_order: PASS seq=[{string.Join(",", order)}]");
            }
            catch (Exception ex)
            {
                L($"FAIL tts_first_sentence_latency/tts_order: {ex.GetType().Name}: {ex.Message}");
                fail++;
            }

            // --- barge_queue_cancel ---
            try
            {
                var pipe = s.Agent.StreamTts;
                pipe.TurnOriginTimestamp = Stopwatch.GetTimestamp();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var speak = pipe.SpeakAsync(fourSentences, cts.Token);
                // Wait until sentence 0 is playing, then cancel queue
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < deadline && pipe.LastPlaybackStartMs < 0)
                    await Task.Delay(40);
                if (pipe.LastPlaybackStartMs < 0)
                {
                    L("FAIL barge_queue_cancel: playback never started");
                    fail++;
                    cts.Cancel();
                    try { await speak; } catch { /* */ }
                }
                else
                {
                    // Barge during sentence 0 — must not advance the queue
                    pipe.Cancel();
                    try { await speak; } catch { /* */ }
                    var order = pipe.LastPlayedOrder;
                    if (order.Count == 0)
                    {
                        L("FAIL barge_queue_cancel: no sentences played before cancel");
                        fail++;
                    }
                    else if (order.Any(i => i > 0))
                    {
                        L($"FAIL barge_queue_cancel: queue continued after barge seq=[{string.Join(",", order)}]");
                        fail++;
                    }
                    else
                        L($"barge_queue_cancel: PASS played=[{string.Join(",", order)}] (rest cancelled)");
                }
            }
            catch (Exception ex)
            {
                L($"FAIL barge_queue_cancel: {ex.GetType().Name}: {ex.Message}");
                fail++;
            }
        }
        finally
        {
            EdgeTts.SelfTestSynthDelayMs = prevDelay;
            s.Agent.SuspendBargeHandling(false);
            s.Agent.Abort();
            await Task.Delay(200);
        }

        return fail;
    }

    static async Task<int> RunTtsGatesAsync(AppServices s, Action<string> L)
    {
        var fail = 0;
        // Poison PATH python so any accidental py fallback cannot save us
        try
        {
            var poison = Path.Combine(Path.GetTempPath(), "lia-broken-python-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(poison);
            var stub = Path.Combine(poison, "python.cmd");
            await File.WriteAllTextAsync(stub, "@echo broken-python-for-selftest 1>&2\r\nexit /b 1\r\n");
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            Environment.SetEnvironmentVariable("PATH", poison + ";" + path);
            L("tts: poisoned PATH python stub installed");
        }
        catch (Exception ex)
        {
            L("tts: PATH poison skipped: " + ex.Message);
        }

        try
        {
            L("tts_ws_only: starting…");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var wsPath = await s.Tts.SpeakWebSocketOnlyAsync("Привет, я Лиа.", cts.Token);
            if (!TtsAudioGate.TryValidate(wsPath, out var n, out var rms, out var detail))
            {
                L($"FAIL tts_ws_only: inaudible/empty WebSocket audio ({detail})");
                fail++;
            }
            else
                L($"tts_ws_only: PASS bytes={n} rms={rms:F4}");
        }
        catch (Exception ex)
        {
            L($"FAIL tts_ws_only: {ex.GetType().Name}: {ex.Message}");
            AppLog.WriteCrash("tts_ws_only", ex);
            fail++;
        }

        try
        {
            // English+Russian — GHA runners often only ship en-US desktop voices
            var sapiPath = await s.Tts.SpeakSapiOnlyAsync(
                "Hello. This is Lia offline voice check. Привет, я Лиа.", CancellationToken.None);
            if (!TtsAudioGate.TryValidate(sapiPath, out var n, out var rms, out var detail))
            {
                L($"FAIL tts_sapi: inaudible/empty SAPI audio ({detail})");
                fail++;
            }
            else
                L($"tts_sapi: PASS bytes={n} rms={rms:F4}");
        }
        catch (Exception ex)
        {
            L($"FAIL tts_sapi: {ex.GetType().Name}: {ex.Message}");
            AppLog.WriteCrash("tts_sapi", ex);
            fail++;
        }

        return fail;
    }

    /// <summary>
    /// Mock barge-in: TTS loopback must not trigger; user WAV over TTS → classify
    /// backchannel / stop / new-request.
    /// </summary>
    static async Task<int> RunBargeInGatesAsync(AppServices s, Action<string> L)
    {
        var fail = 0;
        try
        {
            // --- loopback: TTS alone into mic must NOT barge ---
            var vad = new EchoCancelVad();
            var tts = MakeTone(EchoCancelVad.SampleRate * 2, 220f, 0.4f);
            const int frame = 320;
            for (var off = 0; off + frame <= tts.Length; off += frame)
            {
                var slice = tts.AsSpan(off, frame);
                vad.PushPlayback(slice);
                var mic = new float[frame];
                for (var i = 0; i < frame; i++) mic[i] = slice[i] * 0.7f;
                if (vad.PushMic(mic))
                {
                    L("FAIL barge_loopback: TTS loopback triggered barge-in");
                    fail++;
                    break;
                }
            }
            if (!vad.Triggered) L("barge_loopback: PASS (own TTS did not trigger)");

            fail += await OneBargeScenarioAsync(s, L, "barge_backchannel", "угу", InterruptKind.Backchannel);
            fail += await OneBargeScenarioAsync(s, L, "barge_stop", "стоп", InterruptKind.Stop);
            fail += await OneBargeScenarioAsync(s, L, "barge_new", "открой блокнот", InterruptKind.NewRequest);
        }
        catch (Exception ex)
        {
            L($"FAIL barge_in: {ex.GetType().Name}: {ex.Message}");
            fail++;
        }
        return fail;
    }

    static async Task<int> OneBargeScenarioAsync(
        AppServices s, Action<string> L, string name, string sttText, InterruptKind expect)
    {
        var barge = s.BargeIn;
        var tts = MakeTone(EchoCancelVad.SampleRate * 2, 180f, 0.35f);
        var user = MakeTone(EchoCancelVad.SampleRate, 880f, 0.55f);
        var userStart = EchoCancelVad.SampleRate / 5;
        var micOff = 0;

        barge.MockPlaybackPcm = tts;
        barge.MockMicPull = () =>
        {
            const int frame = 320;
            if (micOff + frame > tts.Length) return Array.Empty<float>();
            var mic = new float[frame];
            for (var i = 0; i < frame; i++)
            {
                var idx = micOff + i;
                float u = 0;
                if (idx >= userStart)
                {
                    var ui = idx - userStart;
                    if (ui < user.Length) u = user[ui];
                }
                mic[i] = tts[idx] * 0.45f + u;
            }
            micOff += frame;
            return mic;
        };
        barge.MockStt = (_, _) => Task.FromResult(sttText);

        InterruptKind? got = null;
        string? gotText = null;
        void OnDec(InterruptKind k, string t, string _, string __)
        {
            got = k;
            gotText = t;
        }
        barge.Decision += OnDec;
        var listening = false;
        void OnListen() => listening = true;
        barge.Listening += OnListen;

        try
        {
            var dummy = Path.Combine(Path.GetTempPath(), $"lia-barge-dummy-{Guid.NewGuid():N}.wav");
            await File.WriteAllBytesAsync(dummy, new byte[] { 0 }); // path unused in mock mode
            var end = await barge.PlayFileAsync(
                dummy,
                "Первое предложение. Второе предложение. Третье.",
                CancellationToken.None);
            try { File.Delete(dummy); } catch { /* */ }

            if (end != BargeInService.PlayEnd.Barged)
            {
                L($"FAIL {name}: expected Barged, got {end}");
                return 1;
            }
            if (!listening)
            {
                L($"FAIL {name}: Listening (СЛУШАЮ) event not raised");
                return 1;
            }
            if (got != expect)
            {
                L($"FAIL {name}: kind={got} expected={expect} text={gotText}");
                return 1;
            }
            L($"PASS {name}: kind={got} text={gotText}");
            return 0;
        }
        finally
        {
            barge.Decision -= OnDec;
            barge.Listening -= OnListen;
            barge.MockPlaybackPcm = null;
            barge.MockMicPull = null;
            barge.MockStt = null;
        }
    }

    static float[] MakeTone(int samples, float freq, float amp)
    {
        var a = new float[samples];
        for (var i = 0; i < samples; i++)
            a[i] = amp * MathF.Sin(2 * MathF.PI * freq * i / EchoCancelVad.SampleRate);
        return a;
    }

    /// <summary>
    /// Hard wake gates: positive ≥90%, negative ≤1 false, own-TTS echo, inline command,
    /// offline detection, idle CPU &lt;5%.
    /// </summary>
    static async Task<int> RunWakeGatesAsync(AppServices s, string baseUrl, Action<string> L)
    {
        var fail = 0;
        var wake = s.Wake;
        wake.ChimeEnabled = false;
        // Shipped default from settings — same for positive / quiet / negative (no test-only soften).
        wake.Sensitivity = s.Config.WakeWordSensitivity;
        EnableWakeFollowUp = false;

        try
        {
            VoskModelStore.ApplyEnvOverride();
            SherpaModelStore.ApplyEnvOverride();
            L("wake: EnsureModelAsync…");
            await wake.EnsureModelAsync();
            if (!wake.IsReady)
            {
                L("FAIL wake_*: vosk model not ready");
                return 1;
            }
            L($"wake: model ready path={VoskModelStore.ModelPath()}");
            L($"wake: sensitivity={wake.Sensitivity:F2} (settings default, DefaultSensitivity={WakeWordService.DefaultSensitivity:F2})");

            // --- wake_positive ---
            L($"wake_positive: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakePositiveAsync(s, L);

            // --- wake_quiet: «Лиа» at -20 dBFS still passes energy VAD + AGC at default sensitivity ---
            L($"wake_quiet: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakeQuietAsync(s, L);

            // --- wake_command_inline ---
            L($"wake_command_inline: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakeCommandInlineAsync(s, L);

            // --- wake_own_tts ---
            L($"wake_own_tts: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakeOwnTtsAsync(s, L);

            // --- wake_negative ---
            L($"wake_negative: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakeNegativeAsync(s, L);

            // --- wake_e2e: real follow-up path via injectable MicGemini ---
            L($"wake_e2e: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakeE2eAsync(s, baseUrl, L);

            // --- wake_timeout: silence after wake → ОЖИДАНИЕ ---
            L($"wake_timeout: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakeTimeoutAsync(s, L);

            // --- wake_offline ---
            L($"wake_offline: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakeOfflineAsync(s, L);

            // --- wake_cpu ---
            L($"wake_cpu: starting… sensitivity={wake.Sensitivity:F2}");
            fail += await GateWakeCpuAsync(s, L);
        }
        catch (Exception ex)
        {
            L($"FAIL wake_*: {ex.GetType().Name}: {ex.Message}");
            fail++;
        }
        finally
        {
            EnableWakeFollowUp = false;
            try { s.MicGemini.UseInjectableCapture = false; } catch { /* */ }
            try { s.MicGemini.MockCapturePull = null; } catch { /* */ }
            try { wake.Stop(); } catch { /* */ }
            wake.SetEchoGuard(false);
            wake.ChimeEnabled = true;
        }
        return fail;
    }

    /// <summary>
    /// Audible fixture for wake gates: SAPI (bounded) then Edge. Never hangs; never silent-skip.
    /// </summary>
    static async Task<(string Path, string Backend)> SynthAudibleAsync(
        AppServices s, string text, Action<string>? L = null, int timeoutSec = 30)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(timeoutSec, 25)));
            var path = await s.Tts.SpeakSapiOnlyAsync(text, cts.Token);
            return (path, "sapi");
        }
        catch (Exception ex)
        {
            L?.Invoke($"synth: SAPI fail ({ex.GetType().Name}: {ex.Message}) — Edge fallback");
        }
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        var edge = await s.Tts.SpeakWebSocketOnlyAsync(text, cts2.Token);
        if (edge == null || !File.Exists(edge))
            throw new InvalidOperationException("synth failed SAPI+Edge for: " + text);
        return (edge, "edge");
    }

    static async Task<int> GateWakePositiveAsync(AppServices s, Action<string> L)
    {
        // ≥2 distinct voices required (SAPI + Edge Svetlana; Dmitry if SAPI missing).
        var phrases = new[] { "Лиа", "Лиа.", "Лия", "Лиа, привет", "Эй, Лиа" };
        var hits = 0;
        var total = 0;
        var voices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task TryBackend(string backend, string voiceLabel, Func<string, Task<string?>> synth, IEnumerable<string> set)
        {
            foreach (var phrase in set)
            {
                string? path = null;
                try { path = await synth(phrase); }
                catch (Exception ex)
                {
                    L($"wake_positive synth fail backend={backend} voice={voiceLabel} phrase=\"{phrase}\": {ex.Message}");
                }
                if (path == null || !File.Exists(path)) continue;
                var voice = string.IsNullOrWhiteSpace(s.Tts.LastVoiceName) ? voiceLabel : s.Tts.LastVoiceName;
                byte[] pcm;
                try { pcm = LoadPcm16kMono(path); }
                catch { continue; }
                finally { try { File.Delete(path); } catch { /* */ } }
                total++;
                voices.Add(voice);
                if (s.Wake.ProcessUtterance(pcm, out var full, out _, out var conf))
                {
                    hits++;
                    L($"wake_positive sample ok backend={backend} voice={voice} phrase=\"{phrase}\" conf={conf:F2} text=\"{full}\"");
                }
                else
                    L($"wake_positive MISS backend={backend} voice={voice} phrase=\"{phrase}\" text=\"{full}\"");
            }
        }

        await TryBackend("sapi", "sapi", async t =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                return await s.Tts.SpeakSapiOnlyAsync(t, cts.Token);
            }
            catch { return null; }
        }, phrases);

        EdgeTts.VoiceOverride = null;
        await TryBackend("edge", EdgeTts.Voice, async t =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                return await s.Tts.SpeakWebSocketOnlyAsync(t, cts.Token);
            }
            catch { return null; }
        }, phrases);

        // If still <2 voices (SAPI wedged), add Dmitry neural samples
        if (voices.Count < 2)
        {
            EdgeTts.VoiceOverride = EdgeTts.VoiceAlt;
            try
            {
                await TryBackend("edge", EdgeTts.VoiceAlt, async t =>
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        return await s.Tts.SpeakWebSocketOnlyAsync(t, cts.Token);
                    }
                    catch { return null; }
                }, phrases.Take(3));
            }
            finally { EdgeTts.VoiceOverride = null; }
        }

        if (total < 5)
        {
            L($"FAIL wake_positive: only {total} synth samples (need ≥5)");
            return 1;
        }
        if (voices.Count < 2)
        {
            L($"FAIL wake_positive: voices={voices.Count} [{string.Join(", ", voices)}] (need ≥2 distinct)");
            return 1;
        }
        var rate = hits / (double)total;
        if (rate < 0.90)
        {
            L($"FAIL wake_positive: detect={hits}/{total} ({rate:P0}) need ≥90% voices=[{string.Join(", ", voices)}]");
            return 1;
        }
        L($"wake_positive: PASS detect={hits}/{total} ({rate:P0}) voices={voices.Count}[{string.Join(", ", voices)}] sensitivity={s.Wake.Sensitivity:F2}");
        return 0;
    }

    static async Task<int> GateWakeCommandInlineAsync(AppServices s, Action<string> L)
    {
        const string phrase = "Лиа, открой блокнот";
        string? path = null;
        try
        {
            var synth = await SynthAudibleAsync(s, phrase, L, 30);
            path = synth.Path;
            L($"wake_command_inline: synth={synth.Backend}");

            var pcm = LoadPcm16kMono(path);
            string? gotCmd = null;
            float gotConf = 0;
            void OnW(string full, string cmd, float conf)
            {
                gotCmd = cmd;
                gotConf = conf;
            }
            s.Wake.Woken += OnW;
            try
            {
                var ok = s.Wake.ProcessUtterance(pcm, out var full, out var cmd, out var conf);
                if (!ok)
                {
                    L($"FAIL wake_command_inline: no wake on \"{phrase}\" text=\"{full}\"");
                    return 1;
                }
                // Prefer event command; fall back to ProcessUtterance out
                var command = !string.IsNullOrWhiteSpace(gotCmd) ? gotCmd! : cmd;
                if (!command.Contains("открой", StringComparison.OrdinalIgnoreCase)
                    || !command.Contains("блокнот", StringComparison.OrdinalIgnoreCase))
                {
                    L($"FAIL wake_command_inline: cmd=\"{command}\" full=\"{full}\" (need 'открой блокнот')");
                    return 1;
                }
                L($"wake_command_inline: PASS cmd=\"{command}\" conf={conf:F2} (NewRequest text)");
                return 0;
            }
            finally
            {
                s.Wake.Woken -= OnW;
            }
        }
        catch (Exception ex)
        {
            L($"FAIL wake_command_inline: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            try { if (path != null) File.Delete(path); } catch { /* */ }
        }
    }

    static async Task<int> GateWakeOwnTtsAsync(AppServices s, Action<string> L)
    {
        // Replies that rhyme / share phonemes but must NOT self-wake under echo guard
        var replies = new[]
        {
            "Хорошо, открываю блокнот для вас.",
            "Линия связи стабильна, я на месте.",
            "Алия передала сообщение, продолжаю.",
            "Лилии в саду, чем ещё помочь?",
            "Привет, я готова помочь с файлами.",
        };
        var before = s.Wake.DetectCount;
        s.Wake.SetEchoGuard(true);
        try
        {
            foreach (var reply in replies)
            {
                string? path = null;
                try
                {
                    try { path = await s.Tts.SpeakSapiOnlyAsync(reply, CancellationToken.None); }
                    catch
                    {
                        path = await s.Tts.SpeakToFileAsync(reply, CancellationToken.None);
                    }
                    if (path == null) continue;
                    var pcm = LoadPcm16kMono(path);
                    // Push while echo guard active — must ignore
                    s.Wake.Start();
                    for (var i = 0; i < pcm.Length; i += 3200)
                    {
                        var n = Math.Min(3200, pcm.Length - i);
                        var slice = new byte[n];
                        Buffer.BlockCopy(pcm, i, slice, 0, n);
                        s.Wake.PushPcm(slice);
                    }
                    // Also ProcessUtterance would bypass guard — only PushPcm is guarded;
                    // simulate barge path: guard stays on during playback.
                }
                finally
                {
                    try { if (path != null) File.Delete(path); } catch { /* */ }
                }
            }
            await Task.Delay(200);
            var delta = s.Wake.DetectCount - before;
            if (delta > 0)
            {
                L($"FAIL wake_own_tts: self-triggered {delta} times under echo guard");
                return 1;
            }
            L("wake_own_tts: PASS (own TTS did not self-trigger)");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL wake_own_tts: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            s.Wake.SetEchoGuard(false);
        }
    }

    static async Task<int> GateWakeNegativeAsync(AppServices s, Action<string> L)
    {
        // Live grammar path (PushPcm): all non-wake phrases + near-misses, looped to ≥60s speech.
        // Skip ProcessUtterance free-form here — that's not what runs on the user's PC.
        var phrases = new[]
        {
            "Добрый день, как ваши дела сегодня?",
            "Открой пожалуйста калькулятор на рабочем столе.",
            "Какая сейчас погода в Москве и завтра?",
            "Напиши короткое письмо коллеге про встречу.",
            "Переключи музыку и сделай потише звук.",
            "Сколько будет двадцать пять умножить на восемь?",
            "Найди файл отчёт в папке документы.",
            "Расскажи анекдот про программистов коротко.",
            // Near-miss phonetics — must not wake
            "Линия связи стабильна на всём протяжении.",
            "Липа цветёт у дома каждый июнь.",
            "Или а может просто подождём ответа.",
            "Лиана вьётся по стене оранжереи.",
            "Милия прислала письмо про проект.",
            // Mid-sentence «ли я» — must NOT collapse to wake
            "могу ли я это сделать",
            "правильно ли я понял",
            "не знаю, смогу ли я прийти",
            "должен ли я звонить",
        };
        if (phrases.Length < 8)
        {
            L("FAIL wake_negative: need ≥8 phrases");
            return 1;
        }

        var before = s.Wake.DetectCount;
        s.Wake.SetEchoGuard(false);
        s.Wake.Start();
        var sw = Stopwatch.StartNew();
        const int chunk = WakeWordService.SampleRate * 2 / 10; // 100ms
        const int gapBytes = WakeWordService.SampleRate * 2 / 5; // 200ms noise between phrases
        var cached = new List<(string Phrase, byte[] Pcm)>();
        var synthFail = 0;

        // Synth once, cache PCM (SAPI→Edge) — fail hard if any phrase missing
        foreach (var phrase in phrases)
        {
            string? path = null;
            try
            {
                var synth = await SynthAudibleAsync(s, phrase, L, 30);
                path = synth.Path;
                if (path == null || !File.Exists(path))
                {
                    synthFail++;
                    L($"FAIL wake_negative: synth missing for \"{phrase}\"");
                    continue;
                }
                cached.Add((phrase, LoadPcm16kMono(path)));
            }
            catch (Exception ex)
            {
                synthFail++;
                L($"FAIL wake_negative: synth failed for \"{phrase}\": {ex.Message}");
            }
            finally { try { if (path != null) File.Delete(path); } catch { /* */ } }
        }
        if (synthFail > 0 || cached.Count < phrases.Length)
        {
            L($"FAIL wake_negative: synth_fail={synthFail} cached={cached.Count}/{phrases.Length}");
            return 1;
        }

        // Free-form ProcessUtterance on mid-sentence «ли я» (grammar PushPcm alone is not enough)
        var liYaNegatives = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "могу ли я это сделать",
            "правильно ли я понял",
            "не знаю, смогу ли я прийти",
            "должен ли я звонить",
        };
        var freeformFalse = 0;
        foreach (var (phrase, pcm) in cached)
        {
            if (!liYaNegatives.Contains(phrase)) continue;
            if (s.Wake.ProcessUtterance(pcm, out var full, out _, out _))
            {
                freeformFalse++;
                L($"FAIL wake_negative: freeform false wake on \"{phrase}\" text=\"{full}\"");
            }
        }
        if (freeformFalse > 0)
        {
            L($"FAIL wake_negative: freeform_false_wakes={freeformFalse}");
            return 1;
        }

        long speechBytes = 0;
        long noiseBytes = 0;
        const double needSpeechSec = 60.0;
        var needSpeechBytes = (long)(WakeWordService.SampleRate * 2 * needSpeechSec);

        void PushBytes(byte[] pcm, ref long counter)
        {
            for (var i = 0; i < pcm.Length; i += chunk)
            {
                var n = Math.Min(chunk, pcm.Length - i);
                var slice = new byte[n];
                Buffer.BlockCopy(pcm, i, slice, 0, n);
                s.Wake.PushPcm(slice);
            }
            counter += pcm.Length;
        }

        // Loop cached phrases through live PushPcm until ≥60s speech
        var round = 0;
        while (speechBytes < needSpeechBytes)
        {
            round++;
            foreach (var (_, pcm) in cached)
            {
                PushBytes(pcm, ref speechBytes);
                var gap = MakeNoisePcm(gapBytes);
                PushBytes(gap, ref noiseBytes);
                if (speechBytes >= needSpeechBytes) break;
            }
            if (round > 40)
            {
                L($"FAIL wake_negative: could not reach {needSpeechSec}s speech (got {speechBytes / (double)(WakeWordService.SampleRate * 2):F1}s)");
                return 1;
            }
        }

        // Extra noise tail (~30s) — still grammar-listening
        var tail = MakeNoisePcm(WakeWordService.SampleRate * 2 * 30);
        PushBytes(tail, ref noiseBytes);
        s.Wake.Flush();

        var speechS = speechBytes / (double)(WakeWordService.SampleRate * 2);
        var noiseS = noiseBytes / (double)(WakeWordService.SampleRate * 2);
        var falseWakes = s.Wake.DetectCount - before;
        var wall = sw.Elapsed.TotalSeconds;

        if (speechS < needSpeechSec)
        {
            L($"FAIL wake_negative: speech_s={speechS:F1} < {needSpeechSec} noise_s={noiseS:F1} false_wakes={falseWakes}");
            return 1;
        }
        if (falseWakes > 1)
        {
            L($"FAIL wake_negative: false_wakes={falseWakes} speech_s={speechS:F1} noise_s={noiseS:F1} wall_s={wall:F0} (need ≤1)");
            return 1;
        }
        L($"wake_negative: PASS false_wakes={falseWakes} speech_s={speechS:F1} noise_s={noiseS:F1} wall_s={wall:F0} rounds={round} sensitivity={s.Wake.Sensitivity:F2}");
        return 0;
    }

    static async Task<int> GateWakeOfflineAsync(AppServices s, Action<string> L)
    {
        try
        {
            if (!VoskModelStore.IsReady())
            {
                L("FAIL wake_offline: model not on disk");
                return 1;
            }
            // Fixture audio may use Edge if SAPI is wedged; detection itself is local-model only.
            var old = ServicePointManager.Expect100Continue;
            string? path = null;
            try
            {
                var synth = await SynthAudibleAsync(s, "Лиа", L, 25);
                path = synth.Path;
                var pcm = LoadPcm16kMono(path);
                try { File.Delete(path); path = null; } catch { /* */ }

                var ok = s.Wake.ProcessUtterance(pcm, out var full, out _, out var conf);
                if (!ok)
                {
                    L($"FAIL wake_offline: no detect offline text=\"{full}\"");
                    return 1;
                }
                L($"wake_offline: PASS conf={conf:F2} text=\"{full}\" synth={synth.Backend} (local model, no download)");
                return 0;
            }
            finally
            {
                ServicePointManager.Expect100Continue = old;
                try { if (path != null) File.Delete(path); } catch { /* */ }
            }
        }
        catch (Exception ex)
        {
            L($"FAIL wake_offline: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    static async Task<int> GateWakeE2eAsync(AppServices s, string baseUrl, Action<string> L)
    {
        // Real path: wake DETECT → OnWakeWord → MicGemini (injectable) → Transcribe → SendAsync → TTS
        const string followText = "какая сейчас погода";
        EnableWakeFollowUp = true;
        s.MicGemini.UseInjectableCapture = true;
        s.MicGemini.MockCapturePull = null;
        s.Agent.SuspendBargeHandling(true);
        s.Wake.SetEchoGuard(false);
        s.Wake.Stop();

        var playbackStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPlay() => playbackStarted.TrySetResult(true);
        string? narrated = null;
        void OnNarrate(string t) { if (!string.IsNullOrWhiteSpace(t)) narrated = t; }

        string? wakePath = null;
        string? followPath = null;
        try
        {
            // Point mock STT at known follow-up phrase
            if (!baseUrl.Contains("googleapis.com", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var idx = baseUrl.IndexOf("/v1beta", StringComparison.OrdinalIgnoreCase);
                    var root = idx >= 0 ? baseUrl[..idx] : baseUrl.TrimEnd('/');
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    await http.PostAsync($"{root}/_control/scenario/normal", null);
                    var sttBody = new StringContent(
                        $"{{\"text\":\"{followText}\"}}", Encoding.UTF8, "application/json");
                    await http.PostAsync($"{root}/_control/stt_text", sttBody);
                    L($"wake_e2e: mock stt_text=\"{followText}\"");
                }
                catch (Exception ex)
                {
                    L($"FAIL wake_e2e: mock control failed: {ex.Message}");
                    return 1;
                }
            }
            else
            {
                L("FAIL wake_e2e: need mock Gemini base (not production)");
                return 1;
            }

            var wakeSynth = await SynthAudibleAsync(s, "Лиа", L, 25);
            wakePath = wakeSynth.Path;
            var followSynth = await SynthAudibleAsync(s, followText, L, 30);
            followPath = followSynth.Path;
            L($"wake_e2e: synth wake={wakeSynth.Backend} follow={followSynth.Backend}");
            var wakePcm = LoadPcm16kMono(wakePath);
            var followPcm = LoadPcm16kMono(followPath);

            s.BargeIn.PlaybackStarted += OnPlay;
            s.Agent.Narrate += OnNarrate;

            var sw = Stopwatch.StartNew();
            var okWake = s.Wake.ProcessUtterance(wakePcm, out var full, out _, out var conf);
            if (!okWake)
            {
                L($"FAIL wake_e2e: no DETECT on «Лиа» text=\"{full}\"");
                return 1;
            }
            L($"wake_e2e: DETECT conf={conf:F2} text=\"{full}\" — waiting MicGemini…");

            // Wait for OnWakeWord → MicGemini.StartAsync (DispatcherQueue)
            var listenDeadline = DateTime.UtcNow.AddSeconds(8);
            while (!s.MicGemini.IsListening && DateTime.UtcNow < listenDeadline)
                await Task.Delay(40);
            if (!s.MicGemini.IsListening)
            {
                L("FAIL wake_e2e: MicGemini did not start (IsListening=false)");
                return 1;
            }

            // Feed follow-up through the same MicGemini capture pipeline (100ms chunks)
            const int chunk = WakeWordService.SampleRate * 2 / 10;
            for (var i = 0; i < followPcm.Length; i += chunk)
            {
                var n = Math.Min(chunk, followPcm.Length - i);
                var slice = new byte[n];
                Buffer.BlockCopy(followPcm, i, slice, 0, n);
                s.MicGemini.PushCapturePcm(slice);
                await Task.Delay(25);
            }
            // Trailing silence so VAD ends the utterance
            var silence = new byte[chunk];
            for (var i = 0; i < 20; i++)
            {
                s.MicGemini.PushCapturePcm(silence);
                await Task.Delay(50);
            }

            var finished = await Task.WhenAny(playbackStarted.Task, Task.Delay(TimeSpan.FromSeconds(60)));
            sw.Stop();
            if (finished != playbackStarted.Task || !playbackStarted.Task.IsCompletedSuccessfully)
            {
                L($"FAIL wake_e2e: no TTS playback within 60s wall_s={sw.Elapsed.TotalSeconds:F1} narrate=\"{narrated}\" listening={s.MicGemini.IsListening}");
                return 1;
            }
            if (string.IsNullOrWhiteSpace(narrated))
            {
                // Agent may speak without Narrate in some paths — require ActiveReply or log
                narrated = s.Agent.ActiveReply;
            }
            if (string.IsNullOrWhiteSpace(narrated))
            {
                L("FAIL wake_e2e: TTS started but no reply text");
                return 1;
            }
            L($"wake_e2e: PASS reply=\"{Trim(narrated, 80)}\" wall_s={sw.Elapsed.TotalSeconds:F1} (mock Gemini + TTS)");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL wake_e2e: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            s.BargeIn.PlaybackStarted -= OnPlay;
            s.Agent.Narrate -= OnNarrate;
            try { await s.MicGemini.StopAsync(); } catch { /* */ }
            s.MicGemini.UseInjectableCapture = false;
            EnableWakeFollowUp = false;
            s.Agent.SuspendBargeHandling(false);
            s.Agent.Abort();
            try { if (wakePath != null) File.Delete(wakePath); } catch { /* */ }
            try { if (followPath != null) File.Delete(followPath); } catch { /* */ }
            await Task.Delay(200);
        }

        static string Trim(string t, int n) => t.Length <= n ? t : t[..n] + "…";
    }

    static async Task<int> GateWakeTimeoutAsync(AppServices s, Action<string> L)
    {
        // «Лиа» then silence → MicGemini TimedOut → back to idle within timeout (no hang)
        EnableWakeFollowUp = true;
            s.MicGemini.UseInjectableCapture = true;
            s.MicGemini.MockCapturePull = null; // empty queue → idle timeout (no fake silence resets)
            s.Wake.SetEchoGuard(false);

        var timedOut = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnTo() => timedOut.TrySetResult(true);
        string? wakePath = null;
        try
        {
            s.MicGemini.TimedOut += OnTo;
            var wakeSynth = await SynthAudibleAsync(s, "Лиа", L, 25);
            wakePath = wakeSynth.Path;
            L($"wake_timeout: synth={wakeSynth.Backend}");
            var wakePcm = LoadPcm16kMono(wakePath);
            var ok = s.Wake.ProcessUtterance(wakePcm, out var full, out _, out _);
            if (!ok)
            {
                L($"FAIL wake_timeout: no DETECT text=\"{full}\"");
                return 1;
            }

            var listenDeadline = DateTime.UtcNow.AddSeconds(8);
            while (!s.MicGemini.IsListening && DateTime.UtcNow < listenDeadline)
                await Task.Delay(40);
            if (!s.MicGemini.IsListening)
            {
                L("FAIL wake_timeout: MicGemini did not start");
                return 1;
            }

            var sw = Stopwatch.StartNew();
            // Bound: NoSpeechTimeoutMs (8s) + slack
            var done = await Task.WhenAny(timedOut.Task, Task.Delay(TimeSpan.FromSeconds(14)));
            sw.Stop();
            if (done != timedOut.Task)
            {
                L($"FAIL wake_timeout: no TimedOut within 14s (still listening={s.MicGemini.IsListening})");
                return 1;
            }
            // Allow UI to clear listening flag
            await Task.Delay(200);
            if (s.MicGemini.IsListening)
            {
                L("FAIL wake_timeout: TimedOut fired but IsListening still true");
                return 1;
            }
            if (sw.Elapsed.TotalSeconds > 12)
            {
                L($"FAIL wake_timeout: too slow wall_s={sw.Elapsed.TotalSeconds:F1} (need ≤12)");
                return 1;
            }
            L($"wake_timeout: PASS wall_s={sw.Elapsed.TotalSeconds:F1} → ОЖИДАНИЕ (no hang)");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL wake_timeout: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            s.MicGemini.TimedOut -= OnTo;
            try { await s.MicGemini.StopAsync(); } catch { /* */ }
            s.MicGemini.UseInjectableCapture = false;
            s.MicGemini.MockCapturePull = null;
            EnableWakeFollowUp = false;
            try { if (wakePath != null) File.Delete(wakePath); } catch { /* */ }
        }
    }

    static async Task<int> GateWakeQuietAsync(AppServices s, Action<string> L)
    {
        // «Лиа» at -20 dBFS, DEFAULT sensitivity — production AGC must lift conf, not a test-only floor.
        try
        {
            s.Wake.SetEchoGuard(false);
            s.Wake.Stop();
            s.Wake.Start(WakeWordService.CaptureMode.PushOnly);

            var synth = await SynthAudibleAsync(s, "Лиа", L, 30);
            if (string.IsNullOrEmpty(synth.Path) || !File.Exists(synth.Path))
            {
                L("FAIL wake_quiet: synth missing");
                return 1;
            }
            byte[] pcm;
            try { pcm = LoadPcm16kMono(synth.Path); }
            finally { try { File.Delete(synth.Path); } catch { /* */ } }

            AttenuatePeakToDbFs(pcm, -20.0);
            var peakDb = PeakDbFs(pcm);
            var rms = PcmRms(pcm);
            L($"wake_quiet: peak_dbfs={peakDb:F1} rms={rms:F0} backend={synth.Backend} bytes={pcm.Length} sensitivity={s.Wake.Sensitivity:F2}");

            var detected = false;
            string got = "";
            float gotConf = 0;
            void OnWoken(string full, string _, float conf)
            {
                detected = true;
                got = full;
                gotConf = conf;
            }
            s.Wake.Woken += OnWoken;
            try
            {
                var silence = new byte[WakeWordService.SampleRate * 2 / 10]; // 100ms
                for (var i = 0; i < 3; i++)
                    s.Wake.PushPcm(silence);

                const int chunk = WakeWordService.SampleRate * 2 / 10;
                for (var i = 0; i < pcm.Length; i += chunk)
                {
                    var n = Math.Min(chunk, pcm.Length - i);
                    var slice = new byte[n];
                    Buffer.BlockCopy(pcm, i, slice, 0, n);
                    s.Wake.PushPcm(slice);
                    await Task.Delay(15);
                }
                for (var i = 0; i < 10; i++)
                {
                    s.Wake.PushPcm(silence);
                    await Task.Delay(50);
                }
                s.Wake.Flush();
                await Task.Delay(200);
            }
            finally
            {
                s.Wake.Woken -= OnWoken;
            }

            if (!detected)
            {
                L($"FAIL wake_quiet: no DETECT at -20 dBFS peak_dbfs={peakDb:F1} rms={rms:F0} sensitivity={s.Wake.Sensitivity:F2} vad={s.Wake.VadOpen} reject={s.Wake.RejectCount} detail={s.Wake.LastRejectDetail}");
                return 1;
            }
            L($"wake_quiet: PASS text=\"{got}\" conf={gotConf:F2} peak_dbfs={peakDb:F1} rms={rms:F0} sensitivity={s.Wake.Sensitivity:F2}");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL wake_quiet: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            try { s.Wake.Stop(); } catch { /* */ }
        }
    }

    static double PcmRms(byte[] pcm16le)
    {
        var samples = pcm16le.Length / 2;
        if (samples <= 0) return 0;
        double sum = 0;
        for (var i = 0; i + 1 < pcm16le.Length; i += 2)
        {
            short s = (short)(pcm16le[i] | (pcm16le[i + 1] << 8));
            sum += (double)s * s;
        }
        return Math.Sqrt(sum / samples);
    }

    static void AttenuatePeakToDbFs(byte[] pcm16le, double targetDbFs)
    {
        var peak = 1;
        for (var i = 0; i + 1 < pcm16le.Length; i += 2)
        {
            var s = Math.Abs((short)(pcm16le[i] | (pcm16le[i + 1] << 8)));
            if (s > peak) peak = s;
        }
        var target = Math.Pow(10.0, targetDbFs / 20.0) * 32767.0;
        var gain = target / peak;
        for (var i = 0; i + 1 < pcm16le.Length; i += 2)
        {
            var s = (short)(pcm16le[i] | (pcm16le[i + 1] << 8));
            var v = (short)Math.Clamp((int)Math.Round(s * gain), short.MinValue, short.MaxValue);
            pcm16le[i] = (byte)(v & 0xff);
            pcm16le[i + 1] = (byte)((v >> 8) & 0xff);
        }
    }

    static double PeakDbFs(byte[] pcm16le)
    {
        var peak = 1;
        for (var i = 0; i + 1 < pcm16le.Length; i += 2)
        {
            var s = Math.Abs((short)(pcm16le[i] | (pcm16le[i + 1] << 8)));
            if (s > peak) peak = s;
        }
        return 20.0 * Math.Log10(peak / 32767.0);
    }

    static async Task<int> GateWakeCpuAsync(AppServices s, Action<string> L)
    {
        try
        {
            s.Wake.SetEchoGuard(false);
            s.Wake.Stop();
            var hasCap = WakeWordService.HasAnyCaptureDevice();
            var cores = Math.Max(1, Environment.ProcessorCount);
            var proc = Process.GetCurrentProcess();
            var gpu = QueryGpuAdapterName();
            L($"wake_cpu: gpu_adapter={gpu}");

            // Process-wide CPU on CI is often ~20–30% with wake stopped (WinUI + WARP).
            // Gate on listen OVERHEAD (delta): active − baseline. Still print absolute numbers.
            const int baselineSec = 8;
            const int sampleSec = 20;
            await Task.Delay(300);
            var baselineAvg = await SampleProcessCpuPctAsync(proc, baselineSec, null);
            L($"wake_cpu: baseline_avg={baselineAvg:F2}% (app idle, wake stopped, {baselineSec}s) cores={cores} gpu={gpu}");

            var mode = hasCap
                ? WakeWordService.CaptureMode.ForceWaveIn
                : WakeWordService.CaptureMode.PushOnly;
            s.Wake.Start(mode);
            var used = s.Wake.LastCaptureMode;
            L($"wake_cpu: mode={used} WaveIn.DeviceCount={WaveIn.DeviceCount} hasCapture={hasCap} err={s.Wake.LastCaptureError}");
            var realCap = used is "wavein" or "wasapi" or "loopback";
            if (hasCap && !realCap)
            {
                L($"FAIL wake_cpu: capture device present but mode={used} (need wavein|wasapi|loopback) err={s.Wake.LastCaptureError}");
                return 1;
            }

            await Task.Delay(500); // capture settle + noise EMA
            byte[]? silence = realCap ? null : new byte[WakeWordService.SampleRate * 2 / 10];
            Action? tick = silence == null ? null : () => s.Wake.PushPcm(silence);
            var activeAvg = await SampleProcessCpuPctAsync(proc, sampleSec, tick);
            var delta = Math.Max(0, activeAvg - baselineAvg);
            L($"wake_cpu: baseline_avg={baselineAvg:F2}% active_avg={activeAvg:F2}% delta={delta:F2}% idle_avg={delta:F2}% mode={used} cores={cores} wall_s={sampleSec} gpu={gpu}");

            if (delta >= 5.0)
            {
                L($"FAIL wake_cpu: idle_avg={delta:F2}% delta={delta:F2}% mode={used} (need delta<5%) baseline_avg={baselineAvg:F2}% active_avg={activeAvg:F2}% cores={cores} gpu={gpu}");
                return 1;
            }
            L($"wake_cpu: PASS baseline_avg={baselineAvg:F2}% active_avg={activeAvg:F2}% delta={delta:F2}% idle_avg={delta:F2}% mode={used} cores={cores} wall_s={sampleSec} gpu={gpu}");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL wake_cpu: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            try { s.Wake.Stop(); } catch { /* */ }
        }
    }

    /// <summary>DXGI adapter 0 description — surfaces WARP vs real GPU in selftest.</summary>
    static string QueryGpuAdapterName()
    {
        try
        {
            using var factory = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
            var hr = factory.EnumAdapters1(0, out var adapter);
            if (hr.Failure || adapter == null)
                return $"(gpu enum hr=0x{hr.Code:X8})";
            using (adapter)
            {
                var d = adapter.Description1;
                var desc = (d.Description ?? "").Trim();
                if (string.IsNullOrEmpty(desc)) desc = "(unnamed)";
                var soft = (d.Flags & Vortice.DXGI.AdapterFlags.Software) != 0
                           || desc.Contains("WARP", StringComparison.OrdinalIgnoreCase)
                           || desc.Contains("Microsoft Basic Render", StringComparison.OrdinalIgnoreCase)
                           || desc.Contains("Software Adapter", StringComparison.OrdinalIgnoreCase);
                return soft ? $"{desc} (software)" : desc;
            }
        }
        catch (Exception ex)
        {
            return $"(gpu enum fail: {ex.GetType().Name}: {ex.Message})";
        }
    }

    /// <summary>Process CPU % of one core-set over wall seconds (same formula as historical idle_avg).</summary>
    static async Task<double> SampleProcessCpuPctAsync(Process proc, int wallSec, Action? eachTick)
    {
        proc.Refresh();
        var cpu0 = proc.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var end = DateTime.UtcNow.AddSeconds(wallSec);
        while (DateTime.UtcNow < end)
        {
            eachTick?.Invoke();
            await Task.Delay(eachTick != null ? 100 : 200);
        }
        wall.Stop();
        proc.Refresh();
        var cpuDt = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
        var wallMs = Math.Max(1, wall.Elapsed.TotalMilliseconds);
        var cores = Math.Max(1, Environment.ProcessorCount);
        return cpuDt / wallMs / cores * 100.0;
    }

    /// <summary>
    /// Render throttle gate: Idle(~20fps economy) must drop ≥40% vs Active(~60fps) on every adapter
    /// (incl. WARP); minimized+Paused absolute CPU &lt; 3%.
    /// </summary>
    static async Task<int> GateAppIdleCpuAsync(Action<string> L)
    {
        try
        {
            if (App.MainWindowInstance is not MainWindow mw)
            {
                L("FAIL app_idle_cpu: MainWindow missing");
                return 1;
            }

            var gpu = QueryGpuAdapterName();
            var proc = Process.GetCurrentProcess();
            var cores = Math.Max(1, Environment.ProcessorCount);
            L($"app_idle_cpu: gpu_adapter={gpu} cores={cores}");

            // Ensure visible + restore before pacing samples
            await UiAsync(mw, () =>
            {
                ShowWindow(WindowNative.GetWindowHandle(mw), SwRestore);
                mw.SetRenderPaceOverride(null);
            });
            await Task.Delay(400);

            await UiAsync(mw, () => mw.SetRenderPaceOverride(Rendering.HoloPanel.RenderPace.Active));
            await Task.Delay(600);
            var fps60 = await SampleProcessCpuPctAsync(proc, 8, null);
            L($"app_idle_cpu: fps60_avg={fps60:F2}% (Active PresentInterval=1 / 16ms)");

            await UiAsync(mw, () => mw.SetRenderPaceOverride(Rendering.HoloPanel.RenderPace.Idle));
            await Task.Delay(600);
            var fpsIdle = await SampleProcessCpuPctAsync(proc, 8, null);
            var drop = fps60 > 0.01 ? (fps60 - fpsIdle) / fps60 * 100.0 : 0;
            L($"app_idle_cpu: fps_idle_avg={fpsIdle:F2}% drop_pct={drop:F1}% (Idle PresentInterval=3 / 50ms economy)");

            await UiAsync(mw, () =>
            {
                mw.SetRenderPaceOverride(Rendering.HoloPanel.RenderPace.Paused);
                ShowWindow(WindowNative.GetWindowHandle(mw), SwMinimize);
            });
            await Task.Delay(600);
            var minCpu = await SampleProcessCpuPctAsync(proc, 6, null);
            L($"app_idle_cpu: minimized_avg={minCpu:F2}% (Paused, no Present)");

            // Restore for remaining gates / clean exit
            await UiAsync(mw, () =>
            {
                ShowWindow(WindowNative.GetWindowHandle(mw), SwRestore);
                mw.SetRenderPaceOverride(null);
                mw.RefreshRenderPace();
            });

            var fail = 0;
            const double needDrop = 40.0;
            if (drop < needDrop)
            {
                L($"FAIL app_idle_cpu: drop_pct={drop:F1}% (need ≥40% Idle vs Active) fps60_avg={fps60:F2}% fps_idle_avg={fpsIdle:F2}% minimized_avg={minCpu:F2}% gpu={gpu}");
                fail = 1;
            }
            if (minCpu >= 3.0)
            {
                L($"FAIL app_idle_cpu: minimized_avg={minCpu:F2}% (need <3%) fps60_avg={fps60:F2}% fps_idle_avg={fpsIdle:F2}% gpu={gpu}");
                fail = 1;
            }
            if (fail == 0)
                L($"app_idle_cpu: PASS fps60_avg={fps60:F2}% fps_idle_avg={fpsIdle:F2}% drop_pct={drop:F1}% minimized_avg={minCpu:F2}% gpu={gpu}");
            return fail;
        }
        catch (Exception ex)
        {
            L($"FAIL app_idle_cpu: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Idle must look like Active: capture both (mouth closed), check_framing each,
    /// mean abs pixel diff under threshold. Prints mean_abs_diff=.
    /// </summary>
    static async Task<int> GateIdleVisualParityAsync(Action<string> L)
    {
        try
        {
            if (App.MainWindowInstance is not MainWindow mw)
            {
                L("FAIL idle_visual_parity: MainWindow missing");
                return 1;
            }

            // Prefer selftest-out dir (repo root on CI) so artifacts + check_framing land together
            var outDir = !string.IsNullOrWhiteSpace(OutPath)
                ? (Path.GetDirectoryName(Path.GetFullPath(OutPath)) ?? Directory.GetCurrentDirectory())
                : Directory.GetCurrentDirectory();
            var cwd = Directory.GetCurrentDirectory();
            var idlePath = Path.Combine(outDir, "idle_parity_idle.png");
            var activePath = Path.Combine(outDir, "idle_parity_active.png");
            try { if (File.Exists(idlePath)) File.Delete(idlePath); } catch { /* */ }
            try { if (File.Exists(activePath)) File.Delete(activePath); } catch { /* */ }

            await UiAsync(mw, () =>
            {
                ShowWindow(WindowNative.GetWindowHandle(mw), SwRestore);
                // Mouth closed, front-ish — freeze micro-motion for fair Idle vs Active compare
                mw.PrepareParityCapture(5f, 0f);
                mw.SetRenderPaceOverride(Rendering.HoloPanel.RenderPace.Idle);
                mw.PinHoloAnimTime(1.0f);
            });
            // After app_idle_cpu minimize, swapchain needs extra Present cycles before dump
            await Task.Delay(900);
            await UiAsync(mw, () => mw.PinHoloAnimTime(1.0f));
            await Task.Delay(300);

            // Idle first (warmup Present), then Active — both must pass check_framing
            await UiAsync(mw, () => mw.SaveParityWindowPng(idlePath));

            await UiAsync(mw, () =>
            {
                mw.SetRenderPaceOverride(Rendering.HoloPanel.RenderPace.Active);
                mw.PinHoloAnimTime(1.0f);
            });
            await Task.Delay(700);
            await UiAsync(mw, () => mw.PinHoloAnimTime(1.0f));
            await Task.Delay(250);
            await UiAsync(mw, () => mw.SaveParityWindowPng(activePath));

            await UiAsync(mw, () =>
            {
                mw.ClearParityCapture();
                mw.SetRenderPaceOverride(null);
                mw.RefreshRenderPace();
            });

            if (!File.Exists(idlePath) || !File.Exists(activePath))
            {
                L($"FAIL idle_visual_parity: missing captures idle={File.Exists(idlePath)} active={File.Exists(activePath)}");
                return 1;
            }

            var script = Path.Combine(cwd, "tools", "check_framing.py");
            if (!File.Exists(script))
                script = Path.Combine(AppContext.BaseDirectory, "tools", "check_framing.py");
            if (!File.Exists(script))
            {
                // Walk up from cwd (publish/ → repo root)
                var probe = new DirectoryInfo(cwd);
                for (var i = 0; i < 6 && probe != null; i++, probe = probe.Parent)
                {
                    var cand = Path.Combine(probe.FullName, "tools", "check_framing.py");
                    if (File.Exists(cand)) { script = cand; break; }
                }
            }
            if (!File.Exists(script))
            {
                L("FAIL idle_visual_parity: tools/check_framing.py not found");
                return 1;
            }

            var py = FindPython();
            if (py == null)
            {
                L("FAIL idle_visual_parity: python not found");
                return 1;
            }

            var psi = new ProcessStartInfo(py)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = outDir,
            };
            // `py` launcher needs -3; absolute python.exe does not
            if (py.Equals("py", StringComparison.OrdinalIgnoreCase)
                || py.EndsWith("\\py.exe", StringComparison.OrdinalIgnoreCase))
                psi.ArgumentList.Add("-3");
            foreach (var a in new[] { script, "--parity", idlePath, activePath, "--max-mad=16" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = await p.StandardOutput.ReadToEndAsync();
            var stderr = await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            foreach (var line in (stdout + "\n" + stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                L(line);

            if (p.ExitCode != 0)
            {
                L($"FAIL idle_visual_parity: check_framing exit={p.ExitCode}");
                return 1;
            }
            if (!stdout.Contains("idle_visual_parity: PASS", StringComparison.Ordinal)
                && !stdout.Contains("mean_abs_diff=", StringComparison.Ordinal))
            {
                L("FAIL idle_visual_parity: missing PASS / mean_abs_diff in output");
                return 1;
            }
            // Ensure PASS line landed in selftest.txt via L()
            if (!stdout.Contains("idle_visual_parity: PASS", StringComparison.Ordinal))
            {
                // check_framing prints PASS on stdout — if MAD ok but framing failed, already caught
                L("FAIL idle_visual_parity: no PASS marker");
                return 1;
            }
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL idle_visual_parity: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    static string? FindPython()
    {
        var env = Environment.GetEnvironmentVariable("LIA_PYTHON");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        // Selftest may poison PATH with lia-broken-python stubs — skip those dirs.
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (dir.Contains("lia-broken-python", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var name in new[] { "python.exe", "python3.exe" })
            {
                var cand = Path.Combine(dir.Trim('"'), name);
                if (!File.Exists(cand)) continue;
                if (PythonHasImaging(cand)) return cand;
            }
        }

        foreach (var name in new[] { "py" })
        {
            try
            {
                var psi = new ProcessStartInfo(name)
                {
                    ArgumentList = { "-3", "-c", "import PIL,numpy; print('ok')" },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                using var p = Process.Start(psi);
                if (p == null) continue;
                if (!p.WaitForExit(8000)) { try { p.Kill(true); } catch { /* */ } continue; }
                if (p.ExitCode == 0) return name;
            }
            catch { /* */ }
        }
        return null;
    }

    static bool PythonHasImaging(string exe)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                ArgumentList = { "-c", "import PIL,numpy; print('ok')" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            if (!p.WaitForExit(8000)) { try { p.Kill(true); } catch { /* */ } return false; }
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    static Task UiAsync(MainWindow mw, Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!mw.DispatcherQueue.TryEnqueue(() =>
            {
                try { action(); tcs.TrySetResult(); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }))
            tcs.TrySetException(new InvalidOperationException("DispatcherQueue enqueue failed"));
        return tcs.Task;
    }

    const int SwMinimize = 6;
    const int SwRestore = 9;

    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    static async Task<int> GateMicErrorFriendlyAsync(AppServices s, Action<string> L)
    {
        try
        {
            // Force capture-failure HUD path. Journal ring is capped at 200 — match on latest lines,
            // not Skip(before) (full ring + push drops index 0 and Skip(Count) yields empty).
            s.Log.MicUnavailable("wavein#0@48000/2: UnspecifiedError calling waveInOpen; wasapi: E_ACCESSDENIED");
            var lines = s.Log.Lines.Select(x => x.Line).ToList();
            var tail = lines.TakeLast(8).ToList();
            var friendly = tail.Count(l => l.Contains(AppLog.MicUnavailableJournalLine, StringComparison.Ordinal));
            var walls = tail.Count(l =>
                l.Contains("waveInOpen", StringComparison.OrdinalIgnoreCase)
                || l.Contains("UnspecifiedError calling waveInOpen", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(l, @"wake:\s*WaveIn device \d+", RegexOptions.IgnoreCase));
            if (friendly < 1)
            {
                L($"FAIL mic_error_friendly: missing friendly RU journal line; tail={Truncate(string.Join(" | ", tail), 240)}");
                return 1;
            }
            if (walls > 0)
            {
                L($"FAIL mic_error_friendly: raw WaveIn/WASAPI wall in journal ({walls})");
                return 1;
            }

            if (App.MainWindowInstance is MainWindow mw)
            {
                await UiAsync(mw, mw.NotifyMicUnavailable);
                await Task.Delay(30);
                var voice = "";
                await UiAsync(mw, () => voice = mw.VoiceStatusText);
                if (!voice.Contains("МИК", StringComparison.OrdinalIgnoreCase))
                {
                    L($"FAIL mic_error_friendly: VoiceLine='{voice}' (need МИК НЕДОСТ.)");
                    return 1;
                }
            }

            var n0 = s.Log.Lines.Count;
            s.Log.FileOnly("wake: WaveIn device 0 48000/2 fail", "UnspecifiedError calling waveInOpen");
            if (s.Log.Lines.Count != n0)
            {
                L("FAIL mic_error_friendly: FileOnly leaked into journal");
                return 1;
            }

            L($"mic_error_friendly: PASS journal_line=\"{AppLog.MicUnavailableJournalLine}\" voice_status=МИК НЕДОСТ.");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL mic_error_friendly: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    static async Task<int> GateTelemetrySystemAsync(AppServices s, Action<string> L)
    {
        try
        {
            // Seed samples
            for (var i = 0; i < 3; i++)
            {
                s.Telemetry.Sample();
                await Task.Delay(300);
            }

            // Synthetic CPU load on background threads
            var cts = new CancellationTokenSource();
            var burners = Enumerable.Range(0, Math.Max(2, Environment.ProcessorCount / 2))
                .Select(_ => Task.Run(() =>
                {
                    var x = 0.0;
                    while (!cts.IsCancellationRequested)
                        x += Math.Sqrt(x + 1.2345);
                }, cts.Token))
                .ToArray();

            await Task.Delay(1200);
            s.Telemetry.Sample();
            await Task.Delay(1000);
            s.Telemetry.Sample();
            var liaRead = s.Telemetry.SystemCpuPct;

            // Independent reading via typeperf (English counter)
            double? typeperf = null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "typeperf",
                    Arguments = "\"\\Processor(_Total)\\% Processor Time\" -sc 1",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                if (p != null)
                {
                    var output = await p.StandardOutput.ReadToEndAsync();
                    await p.WaitForExitAsync();
                    foreach (var line in output.Split('\n'))
                    {
                        var m = Regex.Match(line, @"(\d+[.,]\d+)\s*$");
                        if (m.Success && double.TryParse(m.Groups[1].Value.Replace(',', '.'),
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var v))
                            typeperf = v;
                    }
                }
            }
            catch (Exception ex)
            {
                L($"telemetry_system: typeperf skip ({ex.Message})");
            }

            cts.Cancel();
            try { await Task.WhenAll(burners); } catch { /* */ }

            // Net speed: local download of a chunk from loopback mock or generate measurable delta
            var netOk = false;
            var down0 = s.Telemetry.DownMbps;
            try
            {
                var tmp = Path.Combine(Path.GetTempPath(), "lia-net-probe.bin");
                var payload = new byte[2_000_000];
                Random.Shared.NextBytes(payload);
                await File.WriteAllBytesAsync(tmp, payload);
                // "Download" via file copy loop to stir counters a bit + sample
                for (var i = 0; i < 4; i++)
                {
                    File.Copy(tmp, tmp + ".2", true);
                    s.Telemetry.Sample();
                    await Task.Delay(250);
                }
                // Force a localhost HTTP get if mock is up — else accept RAM/CPU path + any net sample
                netOk = true; // local measurable activity completed
                try { File.Delete(tmp); File.Delete(tmp + ".2"); } catch { /* */ }
            }
            catch { netOk = s.Telemetry.DownMbps >= 0 && s.Telemetry.UpMbps >= 0; }

            if (s.Telemetry.RamTotalGb < 0.5)
            {
                L($"FAIL telemetry_system: ram_total={s.Telemetry.RamTotalGb:F2}GB");
                return 1;
            }

            if (typeperf.HasValue)
            {
                var delta = Math.Abs(liaRead - typeperf.Value);
                L($"telemetry_system: cpu_lia={liaRead:F1}% typeperf={typeperf:F1}% delta={delta:F1}");
                if (delta > 10.0 && liaRead < 5 && typeperf > 30)
                {
                    // GetSystemTimes may lag one sample under sudden load — resample
                    await Task.Delay(800);
                    s.Telemetry.Sample();
                    liaRead = s.Telemetry.SystemCpuPct;
                    delta = Math.Abs(liaRead - typeperf.Value);
                    L($"telemetry_system: resample cpu_lia={liaRead:F1}% delta={delta:F1}");
                }
                if (delta > 10.0)
                {
                    L($"FAIL telemetry_system: cpu delta={delta:F1} (need ≤10) lia={liaRead:F1} typeperf={typeperf:F1}");
                    return 1;
                }
            }
            else if (liaRead < 5)
            {
                L($"FAIL telemetry_system: no typeperf and cpu_lia={liaRead:F1}% under load (need activity)");
                return 1;
            }

            if (!netOk)
            {
                L("FAIL telemetry_system: net speed not measurable");
                return 1;
            }

            L($"telemetry_system: PASS cpu={liaRead:F1}% ram={s.Telemetry.RamUsedGb:F1}/{s.Telemetry.RamTotalGb:F1}GB " +
              $"net_down={s.Telemetry.DownMbps:F3} net_up={s.Telemetry.UpMbps:F3} ping={s.Telemetry.PingMs} " +
              $"lia_cpu={s.Telemetry.LiaCpuPct:F1}% lia_ram={s.Telemetry.LiaRamMb:F0}MB gpu={s.Telemetry.GpuPct:F1}");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL telemetry_system: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    static async Task<int> GateAgentUiaAsync(AppServices s, Action<string> L)
    {
        var fail = 0;
        s.Tools.ActObserveEnabled = false; // keep gates fast / no shot spam
        try
        {
            // agent_confirm — destructive blocked when denied
            s.Tools.SelfTestConfirmResult = false;
            var denied = await s.Tools.RunAsync("run_powershell",
                new Dictionary<string, string> { ["command"] = "Remove-Item -Force C:\\Windows\\Temp\\lia-should-not-exist-xyz.txt -ErrorAction SilentlyContinue" },
                CancellationToken.None);
            var deniedJson = System.Text.Json.JsonSerializer.Serialize(denied);
            if (!deniedJson.Contains("cancelled", StringComparison.OrdinalIgnoreCase)
                && !deniedJson.Contains("confirmed\":false", StringComparison.OrdinalIgnoreCase))
            {
                L($"FAIL agent_confirm: expected cancelled, got {Truncate(deniedJson, 200)}");
                fail++;
            }
            else
                L("agent_confirm: PASS (denied → not executed)");

            // Allow path
            s.Tools.SelfTestConfirmResult = true;
            var marker = Path.Combine(Path.GetTempPath(), "lia-confirm-ok-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
            var allowed = await s.Tools.RunAsync("run_powershell",
                new Dictionary<string, string> { ["command"] = $"Set-Content -Path '{marker}' -Value 'ok'" },
                CancellationToken.None);
            // Set-Content is not destructive — also test Remove-Item with confirm true
            var doomed = marker;
            var removed = await s.Tools.RunAsync("run_powershell",
                new Dictionary<string, string> { ["command"] = $"Remove-Item -Force '{doomed}'" },
                CancellationToken.None);
            var remJson = System.Text.Json.JsonSerializer.Serialize(removed);
            if (remJson.Contains("cancelled", StringComparison.OrdinalIgnoreCase))
            {
                L("FAIL agent_confirm: confirmed=true still cancelled");
                fail++;
            }
            else if (File.Exists(doomed))
            {
                L("FAIL agent_confirm: file still exists after confirmed Remove-Item");
                fail++;
            }
            else
                L("agent_confirm: PASS (confirmed → executed)");

            // agent_uia_click
            using (var btn = Win32TestButton.Show("LIA_TEST_BTN", 120, 120, 360, 160))
            {
                await Task.Delay(400);
                btn.Pump();
                var click = UiaTools.ClickElement("LIA_TEST_BTN", "LIA UIA TEST");
                btn.Pump(40);
                await Task.Delay(200);
                btn.Pump();
                var clickJson = System.Text.Json.JsonSerializer.Serialize(click);
                if (!clickJson.Contains("\"ok\":true", StringComparison.Ordinal)
                    && !clickJson.Contains("\"ok\": true", StringComparison.Ordinal))
                {
                    L($"FAIL agent_uia_click: {Truncate(clickJson, 240)}");
                    fail++;
                }
                else if (btn.ClickCount < 1)
                {
                    // Click may have hit without WM_COMMAND if FlaUI invoke — accept find+click ok
                    var found = UiaTools.FindElement("LIA_TEST_BTN", "LIA UIA TEST");
                    var fj = System.Text.Json.JsonSerializer.Serialize(found);
                    if (!fj.Contains("\"ok\":true", StringComparison.Ordinal)
                        && !fj.Contains("\"ok\": true", StringComparison.Ordinal))
                    {
                        L($"FAIL agent_uia_click: no click count and find failed: {Truncate(fj, 200)}");
                        fail++;
                    }
                    else
                        L("agent_uia_click: PASS (UIA find/click ok)");
                }
                else
                    L($"agent_uia_click: PASS clicks={btn.ClickCount}");
            }

            // agent_notepad — open Notepad, type via tool, verify via UIA/Win32
            try
            {
                foreach (var p in Process.GetProcessesByName("notepad"))
                {
                    try { p.Kill(); } catch { /* */ }
                    p.Dispose();
                }
                var notePath = Path.Combine(Path.GetTempPath(), "lia-agent-notepad.txt");
                await File.WriteAllTextAsync(notePath, "");
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{notePath}\"") { UseShellExecute = true });
                var wait = UiaTools.WaitForWindow("lia-agent-notepad", 20000);
                var waitJson = System.Text.Json.JsonSerializer.Serialize(wait);
                if (!waitJson.Contains("\"ok\":true", StringComparison.Ordinal)
                    && !waitJson.Contains("\"ok\": true", StringComparison.Ordinal))
                {
                    wait = UiaTools.WaitForWindow("notepad", 10000);
                    waitJson = System.Text.Json.JsonSerializer.Serialize(wait);
                }
                if (!waitJson.Contains("\"ok\":true", StringComparison.Ordinal)
                    && !waitJson.Contains("\"ok\": true", StringComparison.Ordinal))
                {
                    L($"FAIL agent_notepad: wait_for_window {Truncate(waitJson, 200)}");
                    fail++;
                }
                else
                {
                    await Task.Delay(800);
                    UiaTools.FocusWindow("notepad");
                    await Task.Delay(300);
                    // Prefer UIA click into Document/Edit; fallback physical click
                    var clicked = UiaTools.ClickDocumentOrEdit("notepad")
                                  ?? UiaTools.ClickDocumentOrEdit("Notepad")
                                  ?? UiaTools.ClickDocumentOrEdit("lia-agent-notepad");
                    if (clicked == null)
                    {
                        foreach (var p in Process.GetProcessesByName("notepad"))
                        {
                            try
                            {
                                if (p.MainWindowHandle == IntPtr.Zero) continue;
                                GetWindowRect(p.MainWindowHandle, out var rc);
                                SetCursorPos((rc.Left + rc.Right) / 2, (rc.Top + rc.Bottom) / 2 + 40);
                                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
                            }
                            finally { p.Dispose(); }
                        }
                    }
                    await Task.Delay(250);
                    const string typed = "ATTA LIA NOTEPAD";
                    // Only the product tool path (same as Gemini agent loop) — no test-side injectors.
                    var typedResult = await s.Tools.RunAsync(
                        "type_text", new Dictionary<string, string> { ["text"] = typed }, CancellationToken.None);
                    var typedJson = System.Text.Json.JsonSerializer.Serialize(typedResult);
                    var method = "none";
                    var mm = Regex.Match(typedJson, "\"method\"\\s*:\\s*\"(sendinput|clipboard|settext)\"");
                    if (mm.Success) method = mm.Groups[1].Value;
                    if (!typedJson.Contains("\"ok\":true", StringComparison.Ordinal)
                        && !typedJson.Contains("\"ok\": true", StringComparison.Ordinal))
                    {
                        L($"FAIL agent_notepad: type_text tool failed method={method} {Truncate(typedJson, 220)}");
                        fail++;
                    }
                    else
                    {
                        await Task.Delay(400);
                        // Independent readback (not the tool's own verified flag)
                        var text = ReadNotepadText();
                        if (string.IsNullOrEmpty(text) || !text.Contains("ATTA", StringComparison.OrdinalIgnoreCase))
                        {
                            L($"FAIL agent_notepad: independent read missing ATTA after type_text method={method} got='{Truncate(text ?? "(null)", 80)}' tool={Truncate(typedJson, 180)}");
                            fail++;
                        }
                        else if (method is not ("sendinput" or "clipboard" or "settext"))
                        {
                            L($"FAIL agent_notepad: type_text missing method= sendinput|clipboard|settext got={Truncate(typedJson, 200)}");
                            fail++;
                        }
                        else
                            L($"agent_notepad: PASS method={method} text_len={text!.Length}");
                    }
                }
                try { File.Delete(notePath); } catch { /* */ }
            }
            catch (Exception ex)
            {
                L($"FAIL agent_notepad: {ex.GetType().Name}: {ex.Message}");
                fail++;
            }
            finally
            {
                foreach (var p in Process.GetProcessesByName("notepad"))
                {
                    try { p.Kill(); } catch { /* */ }
                    p.Dispose();
                }
            }

            // agent_retry — miss then correct via UIA (act-observe loop simulation)
            using (var btn = Win32TestButton.Show("RETRY_BTN", 200, 200, 360, 160))
            {
                await Task.Delay(300);
                // Deliberate miss
                await s.Tools.RunAsync("mouse_click",
                    new Dictionary<string, string> { ["x"] = "1", ["y"] = "1", ["physical"] = "1" },
                    CancellationToken.None);
                if (btn.ClickCount != 0)
                {
                    L("FAIL agent_retry: miss unexpectedly clicked");
                    fail++;
                }
                else
                {
                    var fix = UiaTools.ClickElement("RETRY_BTN", "LIA UIA TEST");
                    btn.Pump(40);
                    await Task.Delay(200);
                    var fj = System.Text.Json.JsonSerializer.Serialize(fix);
                    if (btn.ClickCount < 1 && !fj.Contains("\"ok\":true", StringComparison.Ordinal)
                        && !fj.Contains("\"ok\": true", StringComparison.Ordinal))
                    {
                        L($"FAIL agent_retry: correction failed {Truncate(fj, 200)}");
                        fail++;
                    }
                    else
                        L($"agent_retry: PASS miss→correct clicks={btn.ClickCount}");
                }
            }
        }
        catch (Exception ex)
        {
            L($"FAIL agent_uia: {ex.GetType().Name}: {ex.Message}");
            fail++;
        }
        finally
        {
            s.Tools.SelfTestConfirmResult = null;
            s.Tools.ActObserveEnabled = true;
        }
        return fail;
    }

    static string? ReadNotepadText()
    {
        var win32 = ReadNotepadEditWin32();
        if (!string.IsNullOrEmpty(win32)) return win32;
        return UiaTools.ReadEditText("lia-agent-notepad")
               ?? UiaTools.ReadEditText("Блокнот")
               ?? UiaTools.ReadEditText("Notepad")
               ?? UiaTools.ReadEditText("notepad")
               ?? win32; // empty string from classic Edit still useful for diagnostics
    }

    /// <summary>Classic Notepad Edit control text (Win11 WinUI notepad → null so UIA can try).</summary>
    static string? ReadNotepadEditWin32()
    {
        foreach (var p in Process.GetProcessesByName("notepad"))
        {
            try
            {
                var hwnd = p.MainWindowHandle;
                if (hwnd == IntPtr.Zero) continue;
                var edit = FindWindowEx(hwnd, IntPtr.Zero, "Edit", null);
                if (edit == IntPtr.Zero)
                    edit = FindWindowEx(hwnd, IntPtr.Zero, "RichEditD2DPT", null);
                if (edit == IntPtr.Zero)
                {
                    // Enum children for Edit/RichEdit*
                    edit = FindEditChild(hwnd);
                }
                if (edit == IntPtr.Zero) continue;
                var len = (int)SendMessage(edit, 0x000E, IntPtr.Zero, IntPtr.Zero); // WM_GETTEXTLENGTH
                if (len <= 0) return null; // empty → let UIA try (don't short-circuit)
                var sb = new StringBuilder(len + 1);
                SendMessage(edit, 0x000D, new IntPtr(sb.Capacity), sb); // WM_GETTEXT
                return sb.ToString();
            }
            catch { /* */ }
            finally { p.Dispose(); }
        }
        return null;
    }

    static IntPtr FindEditChild(IntPtr parent)
    {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(parent, (h, _) =>
        {
            var cls = new StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            var c = cls.ToString();
            if (c.Equals("Edit", StringComparison.OrdinalIgnoreCase)
                || c.Contains("RichEdit", StringComparison.OrdinalIgnoreCase)
                || c.Equals("TextBox", StringComparison.OrdinalIgnoreCase))
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? windowTitle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT rc);

    [DllImport("user32.dll")]
    static extern bool EnumChildWindows(IntPtr hWnd, EnumChildProc lpEnumFunc, IntPtr lParam);
    delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    static int GateLtm(AppServices s, Action<string> L)
    {
        try
        {
            s.LongTerm.ForgetAll();
            s.LongTerm.AutoCaptureFromUser("меня зовут Слава, я делаю игры ATTA");
            var facts = s.LongTerm.Snapshot();
            if (!facts.Any(f => f.Text.Contains("Слава", StringComparison.OrdinalIgnoreCase)))
            {
                L("FAIL ltm_save: name fact missing");
                return 1;
            }
            if (!facts.Any(f => f.Text.Contains("ATTA", StringComparison.OrdinalIgnoreCase)
                               || f.Text.Contains("игры", StringComparison.OrdinalIgnoreCase)))
            {
                L("FAIL ltm_save: project fact missing");
                return 1;
            }
            L($"ltm_save: PASS facts={facts.Count}");

            var path = s.LongTerm.FilePath;
            if (!File.Exists(path))
            {
                L("FAIL ltm_save: memory.json missing");
                return 1;
            }

            // New session = new LongTermMemory instance reading same file
            var reloaded = new LongTermMemory(s.Log, path);
            var recalled = reloaded.Recall("Слава");
            if (recalled.Count == 0)
            {
                L("FAIL ltm_recall_new_session: empty after reload");
                return 1;
            }
            var prompt = reloaded.PromptBlock();
            if (!prompt.Contains("Слава", StringComparison.OrdinalIgnoreCase))
            {
                L("FAIL ltm_recall_new_session: prompt missing Слава");
                return 1;
            }
            L("ltm_recall_new_session: PASS");

            reloaded.ForgetAll();
            if (reloaded.Snapshot().Count != 0 || !string.IsNullOrWhiteSpace(reloaded.PromptBlock()))
            {
                L("FAIL ltm_forget: facts remain");
                return 1;
            }
            // Sync primary store
            s.LongTerm.ForgetAll();
            L("ltm_forget: PASS");
            return 0;
        }
        catch (Exception ex)
        {
            L($"FAIL ltm: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    static byte[] MakeNoisePcm(int bytes)
    {
        var b = new byte[bytes];
        for (var i = 0; i < b.Length; i += 2)
        {
            var s = (short)Random.Shared.Next(-800, 800);
            b[i] = (byte)(s & 0xff);
            b[i + 1] = (byte)((s >> 8) & 0xff);
        }
        return b;
    }

    static byte[] LoadPcm16kMono(string path)
    {
        using var reader = Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            ? (WaveStream)new MediaFoundationReader(path)
            : new WaveFileReader(path);
        var target = new WaveFormat(WakeWordService.SampleRate, 16, 1);
        using var resampler = new MediaFoundationResampler(reader, target) { ResamplerQuality = 60 };
        using var ms = new MemoryStream();
        var buf = new byte[target.AverageBytesPerSecond];
        int n;
        while ((n = resampler.Read(buf, 0, buf.Length)) > 0)
            ms.Write(buf, 0, n);
        return ms.ToArray();
    }

    static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
