using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Media.SpeechSynthesis;
using WinSpeech = Windows.Media.SpeechSynthesis.SpeechSynthesizer;
using SysSpeech = System.Speech.Synthesis.SpeechSynthesizer;

namespace LiaDesktop.Services;

/// <summary>
/// Edge neural TTS (ru-RU-SvetlanaNeural @ -4%) via C# WebSocket + Sec-MS-GEC v2.
/// No Python. Offline fallback: Windows SAPI / OneCore (prefer ru-RU).
/// </summary>
public sealed class EdgeTts
{
    public const string Voice = "ru-RU-SvetlanaNeural";
    public const string VoiceAlt = "ru-RU-DmitryNeural";
    public const string Rate = "-4%";

    /// <summary>Selftest: override Edge neural voice (null = <see cref="Voice"/>).</summary>
    public static string? VoiceOverride { get; set; }

    /// <summary>Last synth voice name (Edge neural id or SAPI voice display name).</summary>
    public string LastVoiceName { get; private set; } = "";

    /// <summary>When true, skip Edge WebSocket (selftest SAPI path / forced offline).</summary>
    public static bool DisableWebSocket { get; set; }

    /// <summary>When true, skip SAPI fallback (selftest tts_ws_only).</summary>
    public static bool DisableSapi { get; set; }

    /// <summary>
    /// Selftest: skip real Edge WS — write audible audio then throw abrupt-close exception
    /// (must still succeed via handshake-tolerant path).
    /// </summary>
    public static bool SelfTestOfflineAbruptClose { get; set; }

    /// <summary>Last successful synthesis backend: edge-ws | sapi | none.</summary>
    public string LastPathChosen { get; private set; } = "none";

    /// <summary>Speak start → WS connected (ms). -1 if unused.</summary>
    public int LastConnectMs { get; private set; } = -1;

    /// <summary>Speak start → first audio byte (ms). -1 if unused.</summary>
    public int LastFirstByteMs { get; private set; } = -1;

    /// <summary>Selftest: artificial per-sentence delay after synth (ms) to prove pipeline overlap.</summary>
    public static int SelfTestSynthDelayMs { get; set; }

    /// <summary>Hedge: start a second Edge request if first byte is late.</summary>
    public const int HedgeFirstByteMs = 700;

    /// <summary>No Edge first byte by this deadline → start SAPI in parallel (Edge keeps racing).</summary>
    public const int SapiFallbackFirstByteMs = 1000;
    /// <summary>Hard cap for hedged Edge + optional SAPI race.</summary>
    public const int HedgeHardTimeoutMs = 8000;

    readonly AppLog _log;
    static readonly HttpClient DateProbe = new() { Timeout = TimeSpan.FromSeconds(8) };
    readonly SemaphoreSlim _wsGate = new(1, 1);
    ClientWebSocket? _warmWs;
    CookieContainer? _warmCookies;

    public EdgeTts(AppLog log) => _log = log;

    public void Stop()
    {
        try { _warmWs?.Abort(); } catch { /* */ }
        try { _warmWs?.Dispose(); } catch { /* */ }
        _warmWs = null;
    }

    /// <summary>Pre-connect Edge WS (call when user starts speaking / send) to shave handshake.</summary>
    public async Task WarmAsync(CancellationToken ct = default)
    {
        if (DisableWebSocket || SelfTestOfflineAbruptClose) return;
        await _wsGate.WaitAsync(ct);
        try
        {
            if (_warmWs is { State: WebSocketState.Open }) return;
            DisposeWarm_NoLock();
            var (ws, cookies) = await ConnectWsAsync(ct);
            await SendSpeechConfigAsync(ws, ct);
            _warmWs = ws;
            _warmCookies = cookies;
            _log.Info("edge-tts: warm WS ready");
        }
        catch (Exception ex)
        {
            DisposeWarm_NoLock();
            _log.Info("edge-tts warm fail: " + OneLine(ex.Message));
        }
        finally
        {
            _wsGate.Release();
        }
    }

    public async Task<string?> SpeakToFileAsync(
        string text,
        CancellationToken ct = default,
        Action<long>? onFirstAudioByte = null)
    {
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (string.IsNullOrEmpty(text)) return null;

        LastConnectMs = LastFirstByteMs = -1;
        LastPathChosen = "none";
        Exception? last = null;

        if (!DisableWebSocket)
        {
            try
            {
                var edgePath = await SpeakEdgeHedgedAsync(text, ct, onFirstAudioByte);
                if (edgePath != null)
                {
                    if (SelfTestSynthDelayMs > 0)
                        await Task.Delay(SelfTestSynthDelayMs, ct);
                    // Hedge may have already tagged sapi when the offline race won
                    if (LastPathChosen != "sapi")
                    {
                        LastPathChosen = "edge-ws";
                        LastVoiceName = VoiceOverride ?? Voice;
                    }
                    _log.Info(
                        $"tts_path_chosen={LastPathChosen} voice={LastVoiceName} " +
                        $"t_tts_connect={LastConnectMs}ms t_first_byte={LastFirstByteMs}ms " +
                        $"file={Path.GetFileName(edgePath)}");
                    // Keep-alive: refill warm socket for the next sentence/turn
                    if (LastPathChosen == "edge-ws")
                        _ = WarmAsync(CancellationToken.None);
                    return edgePath;
                }
            }
            catch (Exception ex)
            {
                last = ex;
                _log.Info("edge-tts hedged: " + OneLine(ex.Message));
                if (IsForbidden(ex))
                    await TryAdjustClockSkewAsync(ct);
            }
        }

        if (!DisableSapi)
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var wav = await ViaSapiAsync(text, ct);
                if (wav != null)
                {
                    if (SelfTestSynthDelayMs > 0)
                        await Task.Delay(SelfTestSynthDelayMs, ct);
                    if (LastFirstByteMs < 0) LastFirstByteMs = (int)sw.ElapsedMilliseconds;
                    if (LastConnectMs < 0) LastConnectMs = LastFirstByteMs;
                    onFirstAudioByte?.Invoke(new FileInfo(wav).Length);
                    if (TtsAudioGate.TryValidate(wav, out _, out _, out var sapiOk))
                    {
                        LastPathChosen = "sapi";
                        _log.Info(
                            $"tts_path_chosen=sapi voice={LastVoiceName} ({sapiOk}) " +
                            $"t_tts_connect={LastConnectMs}ms t_first_byte={LastFirstByteMs}ms");
                        return wav;
                    }
                }
            }
            catch (Exception ex)
            {
                last = ex;
                _log.Info($"TTS SAPI: {OneLine(ex.Message)}");
                AppLog.WriteCrash("tts-sapi", ex);
            }
        }

        LastPathChosen = "none";
        _log.Error("TTS недоступен", OneLine(last?.Message ?? "no backend"));
        if (last != null) AppLog.WriteCrash("tts-final", last);
        return null;
    }

    /// <summary>
    /// Edge WS with keep-alive warm socket, hedged second connect @ 700ms,
    /// and a parallel SAPI race if no first byte by <see cref="SapiFallbackFirstByteMs"/>.
    /// Edge is never cancelled for SAPI — dead SAPI on CI must not kill a slow Edge win.
    /// </summary>
    async Task<string?> SpeakEdgeHedgedAsync(
        string text, CancellationToken ct, Action<long>? onFirstAudioByte)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        overall.CancelAfter(HedgeHardTimeoutMs);

        var firstByteLock = new object();
        var firstByte = false;
        void NoteFirst(long n)
        {
            lock (firstByteLock)
            {
                if (firstByte) return;
                firstByte = true;
                LastFirstByteMs = (int)sw.ElapsedMilliseconds;
            }
            try { onFirstAudioByte?.Invoke(n); } catch { /* */ }
        }
        void NoteConnect()
        {
            if (LastConnectMs < 0)
                LastConnectMs = (int)sw.ElapsedMilliseconds;
        }

        async Task<(string? Path, Exception? Err, string Kind)> RunEdgeAsync(bool useWarm, CancellationToken token)
        {
            var outPath = Path.Combine(Path.GetTempPath(), $"lia-tts-{Guid.NewGuid():N}.mp3");
            try
            {
                await ViaWebSocketAsync(text, outPath, token, NoteFirst, NoteConnect, useWarm);
                if (TtsAudioGate.TryValidate(outPath, out _, out _, out _))
                    return (outPath, null, "edge");
                try { File.Delete(outPath); } catch { /* */ }
                return (null, new InvalidOperationException("edge audio gate fail"), "edge");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { /* */ }
                return (null, null, "edge");
            }
            catch (Exception ex)
            {
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { /* */ }
                return (null, ex, "edge");
            }
        }

        async Task<(string? Path, Exception? Err, string Kind)> RunSapiRaceAsync(CancellationToken token)
        {
            try
            {
                var swS = System.Diagnostics.Stopwatch.StartNew();
                var wav = await ViaSapiAsync(text, token);
                if (wav != null && TtsAudioGate.TryValidate(wav, out _, out _, out _))
                {
                    lock (firstByteLock)
                    {
                        if (!firstByte)
                        {
                            firstByte = true;
                            LastFirstByteMs = (int)sw.ElapsedMilliseconds;
                            if (LastConnectMs < 0) LastConnectMs = LastFirstByteMs;
                        }
                    }
                    try { onFirstAudioByte?.Invoke(new FileInfo(wav).Length); } catch { /* */ }
                    _log.Info($"edge-tts: SAPI race won in {swS.ElapsedMilliseconds}ms (edge still pending)");
                    return (wav, null, "sapi");
                }
                return (null, null, "sapi");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return (null, null, "sapi");
            }
            catch (Exception ex)
            {
                return (null, ex, "sapi");
            }
        }

        using var ctsA = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
        var taskA = RunEdgeAsync(useWarm: true, ctsA.Token);

        try { await Task.WhenAny(taskA, Task.Delay(HedgeFirstByteMs, overall.Token)); }
        catch (OperationCanceledException) { /* */ }

        Task<(string? Path, Exception? Err, string Kind)>? taskB = null;
        CancellationTokenSource? ctsB = null;
        if (!firstByte && !taskA.IsCompleted)
        {
            _log.Info($"edge-tts: hedge @ {HedgeFirstByteMs}ms (no first byte yet)");
            ctsB = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
            taskB = RunEdgeAsync(useWarm: false, ctsB.Token);
        }

        Task<(string? Path, Exception? Err, string Kind)>? taskS = null;
        CancellationTokenSource? ctsS = null;
        var sapiStarted = false;

        string? winner = null;
        var winnerKind = "none";
        Exception? lastErr = null;
        while (winner == null && !overall.IsCancellationRequested)
        {
            var elapsed = (int)sw.ElapsedMilliseconds;
            if (!sapiStarted && !firstByte && !DisableSapi && elapsed >= SapiFallbackFirstByteMs)
            {
                sapiStarted = true;
                _log.Info($"edge-tts: SAPI race @ {SapiFallbackFirstByteMs}ms (Edge still running)");
                ctsS = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                taskS = RunSapiRaceAsync(ctsS.Token);
            }

            if (elapsed >= HedgeHardTimeoutMs)
            {
                _log.Info($"edge-tts: hard timeout {HedgeHardTimeoutMs}ms");
                break;
            }

            var wait = new List<Task> { taskA };
            if (taskB != null) wait.Add(taskB);
            if (taskS != null) wait.Add(taskS);
            var nextDeadline = !sapiStarted && !DisableSapi
                ? SapiFallbackFirstByteMs
                : HedgeHardTimeoutMs;
            wait.Add(Task.Delay(Math.Max(50, nextDeadline - elapsed + 50), CancellationToken.None));

            try { await Task.WhenAny(wait); }
            catch { /* */ }

            bool Take((string? Path, Exception? Err, string Kind) r, CancellationTokenSource? cancelPeer1, CancellationTokenSource? cancelPeer2)
            {
                if (r.Err != null) lastErr = r.Err;
                if (r.Path == null) return false;
                winner = r.Path;
                winnerKind = r.Kind;
                try { cancelPeer1?.Cancel(); } catch { /* */ }
                try { cancelPeer2?.Cancel(); } catch { /* */ }
                return true;
            }

            if (taskA.IsCompleted && Take(await taskA, ctsB, ctsS)) break;
            if (taskB is { IsCompleted: true } && Take(await taskB, ctsA, ctsS)) break;
            if (taskS is { IsCompleted: true } && Take(await taskS, ctsA, ctsB)) break;

            var edgeDone = taskA.IsCompleted && (taskB == null || taskB.IsCompleted);
            var sapiDone = taskS == null || taskS.IsCompleted;
            if (edgeDone && sapiDone && winner == null)
            {
                if (lastErr != null && taskS == null) throw lastErr;
                break;
            }
        }

        if (winner == null)
        {
            try { ctsA.Cancel(); } catch { /* */ }
            try { ctsB?.Cancel(); } catch { /* */ }
            try { ctsS?.Cancel(); } catch { /* */ }
            return null;
        }

        if (winnerKind == "sapi")
        {
            // SpeakToFile will set LastPathChosen=sapi if we returned null from hedge…
            // Return path; caller currently always tags edge-ws. Tag via LastPathChosen here.
            LastPathChosen = "sapi";
        }
        return winner;
    }

    /// <summary>WebSocket-only path for CI gate (no SAPI).</summary>
    public async Task<string?> SpeakWebSocketOnlyAsync(string text, CancellationToken ct = default)
    {
        var prevWs = DisableWebSocket;
        var prevSapi = DisableSapi;
        DisableWebSocket = false;
        DisableSapi = true;
        try { return await SpeakToFileAsync(text, ct); }
        finally
        {
            DisableWebSocket = prevWs;
            DisableSapi = prevSapi;
        }
    }

    /// <summary>
    /// SAPI-only path for CI gate — throws with detail if all offline backends fail.
    /// Always bounded (≤25s) so a wedged COM/STA cannot hang selftest forever.
    /// </summary>
    public async Task<string> SpeakSapiOnlyAsync(string text, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(25));
        string? path;
        try
        {
            path = await ViaSapiAsync(text, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("SAPI-only timed out (>25s)");
        }
        if (!TtsAudioGate.TryValidate(path, out _, out _, out var detail))
            throw new InvalidOperationException("SAPI-only produced no audible audio: " + detail);
        LastPathChosen = "sapi";
        return path!;
    }

    async Task ViaWebSocketAsync(
        string text,
        string outPath,
        CancellationToken ct,
        Action<long>? onFirstAudioByte = null,
        Action? onConnected = null,
        bool useWarm = true)
    {
        if (SelfTestOfflineAbruptClose)
        {
            // Seed audible bytes (SAPI wav), then simulate remote drop without close handshake
            var seed = await ViaSapiAsync(text, ct)
                ?? throw new InvalidOperationException("selftest abrupt-close: no seed audio");
            var bytes = await File.ReadAllBytesAsync(seed, ct);
            await File.WriteAllBytesAsync(outPath, bytes, ct);
            onConnected?.Invoke();
            onFirstAudioByte?.Invoke(bytes.Length);
            try
            {
                throw new WebSocketException(
                    "The remote party closed the WebSocket connection without completing the close handshake.");
            }
            catch (Exception ex) when (IsAbruptWsClose(ex))
            {
                if (new FileInfo(outPath).Length > 0)
                {
                    _log.Info($"edge-tts: abrupt WS close after {new FileInfo(outPath).Length}B audio — treating as OK");
                    return;
                }
                throw;
            }
        }

        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        link.CancelAfter(TimeSpan.FromSeconds(45));

        ClientWebSocket ws;
        await _wsGate.WaitAsync(link.Token);
        try
        {
            if (useWarm && _warmWs is { State: WebSocketState.Open })
            {
                ws = _warmWs;
                _warmWs = null;
                onConnected?.Invoke();
            }
            else
            {
                if (useWarm) DisposeWarm_NoLock();
                var conn = await ConnectWsAsync(link.Token);
                ws = conn.Ws;
                await SendSpeechConfigAsync(ws, link.Token);
                onConnected?.Invoke();
            }
        }
        finally
        {
            _wsGate.Release();
        }

        try
        {
            var edgeVoice = VoiceOverride ?? Voice;
            var ssml =
                $"Content-Type:application/ssml+xml\r\nX-RequestId:{Guid.NewGuid():N}\r\nPath:ssml\r\n\r\n" +
                $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='ru-RU'>" +
                $"<voice name='{edgeVoice}'><prosody rate='{Rate}'>{System.Security.SecurityElement.Escape(text)}</prosody></voice></speak>";
            await ws.SendAsync(Encoding.UTF8.GetBytes(ssml), WebSocketMessageType.Text, true, link.Token);

            await using var fs = new FileStream(
                outPath, FileMode.Create, FileAccess.Write, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buf = new byte[256 * 1024];
            var sawTurnEnd = false;
            var firstByte = false;
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buf, link.Token);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(buf, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close) break;
                    var msg = ms.ToArray();
                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        if (msg.Length < 2) continue;
                        var headerLen = (msg[0] << 8) | msg[1];
                        var dataStart = 2 + headerLen;
                        if (msg.Length > dataStart)
                        {
                            var span = msg.AsMemory(dataStart);
                            await fs.WriteAsync(span, link.Token);
                            await fs.FlushAsync(link.Token); // early first-byte mark
                            if (!firstByte)
                            {
                                firstByte = true;
                                onFirstAudioByte?.Invoke(fs.Length);
                            }
                        }
                    }
                    else
                    {
                        var s = Encoding.UTF8.GetString(msg);
                        if (s.Contains("Path:turn.end", StringComparison.Ordinal))
                        {
                            sawTurnEnd = true;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (IsAbruptWsClose(ex))
            {
                // Remote closed without close handshake — if we already have audio (or turn.end), SUCCESS
                if (fs.Length > 0 || sawTurnEnd)
                {
                    _log.Info($"edge-tts: abrupt WS close after {fs.Length}B audio — treating as OK");
                    await fs.FlushAsync(link.Token);
                    if (fs.Length > 0)
                    {
                        if (!firstByte) onFirstAudioByte?.Invoke(fs.Length);
                        return;
                    }
                }
                throw;
            }
            if (fs.Length == 0) throw new InvalidOperationException("Edge TTS returned empty audio");
            if (!firstByte) onFirstAudioByte?.Invoke(fs.Length);
        }
        finally
        {
            try { ws.Dispose(); } catch { /* */ }
        }
    }

    async Task<(ClientWebSocket Ws, CookieContainer Cookies)> ConnectWsAsync(CancellationToken ct)
    {
        var connId = Guid.NewGuid().ToString("N");
        var url = EdgeMsDrm.BuildWssUrl(connId);
        var ws = new ClientWebSocket();
        var cookies = new CookieContainer();
        ws.Options.Cookies = cookies;
        cookies.Add(
            new Uri("https://speech.platform.bing.com"),
            new Cookie("muid", EdgeMsDrm.GenerateMuid()));

        foreach (var (k, v) in EdgeMsDrm.WssHeadersWithoutCookie())
        {
            if (k.StartsWith("Sec-WebSocket", StringComparison.OrdinalIgnoreCase)) continue;
            if (k.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            try { ws.Options.SetRequestHeader(k, v); }
            catch { /* restricted */ }
        }

        await ws.ConnectAsync(new Uri(url), ct);
        return (ws, cookies);
    }

    static async Task SendSpeechConfigAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var config =
            "Content-Type:application/json; charset=utf-8\r\nPath:speech.config\r\n\r\n" +
            "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"true\"},\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}\r\n";
        await ws.SendAsync(Encoding.UTF8.GetBytes(config), WebSocketMessageType.Text, true, ct);
    }

    void DisposeWarm_NoLock()
    {
        try { _warmWs?.Abort(); } catch { /* */ }
        try { _warmWs?.Dispose(); } catch { /* */ }
        _warmWs = null;
        _warmCookies = null;
    }

    static bool IsAbruptWsClose(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException!)
        {
            var m = e.Message ?? "";
            if (m.Contains("without completing the close handshake", StringComparison.OrdinalIgnoreCase))
                return true;
            // Connection reset mid-stream after audio — common Edge quirk
            if (e is WebSocketException &&
                (m.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
                 m.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
                 m.Contains("aborted", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    async Task<string?> ViaSapiAsync(string text, CancellationToken ct)
    {
        // Offline stack (in order). System.Speech/COM need STA. WinRT Size-only reads
        // previously produced 46B header-only WAVs — we drain the stream in chunks.
        var errors = new List<string>();

        try
        {
            string? voiceName = null;
            var path = await RunStaAsync(() =>
            {
                var p = SpeakSystemSpeechToWav(text, out var v);
                voiceName = v;
                return p;
            }, ct);
            if (TtsAudioGate.TryValidate(path, out _, out _, out var ok))
            {
                LastVoiceName = voiceName ?? "System.Speech";
                _log.Info($"TTS: System.Speech voice={LastVoiceName} ({ok})");
                return path;
            }
            errors.Add("System.Speech: " + ok);
            try { File.Delete(path); } catch { /* */ }
        }
        catch (Exception ex)
        {
            errors.Add("System.Speech: " + OneLine(ex.Message));
            AppLog.WriteCrash("tts-system-speech", ex);
        }

        try
        {
            string? voiceName = null;
            var path = await RunStaAsync(() =>
            {
                var p = SpeakComSapiToWav(text, out var v);
                voiceName = v;
                return p;
            }, ct);
            if (TtsAudioGate.TryValidate(path, out _, out _, out var ok))
            {
                LastVoiceName = voiceName ?? "SAPI.SpVoice";
                _log.Info($"TTS: COM SAPI.SpVoice voice={LastVoiceName} ({ok})");
                return path;
            }
            errors.Add("COM SAPI: " + ok);
            try { File.Delete(path); } catch { /* */ }
        }
        catch (Exception ex)
        {
            errors.Add("COM SAPI: " + OneLine(ex.Message));
            AppLog.WriteCrash("tts-com-sapi", ex);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var path = await SpeakWinRtToWavAsync(text, ct);
            if (path != null && string.IsNullOrEmpty(LastVoiceName))
                LastVoiceName = "WinRT.SpeechSynthesizer";
            return path;
        }
        catch (Exception ex)
        {
            errors.Add("WinRT: " + OneLine(ex.Message));
            AppLog.WriteCrash("tts-winrt", ex);
            _log.Error("TTS SAPI unavailable", string.Join(" | ", errors));
            return null;
        }
    }

    // One persistent STA thread — spawning a new STA per Speak wedged System.Speech/COM
    // on CI after a handful of calls (render_role onward saw "missing file").
    static readonly BlockingCollection<(Func<string> Work, TaskCompletionSource<string> Tcs)> SapiStaQueue = new();
    static int _sapiStaStarted;

    static void EnsureSapiSta()
    {
        if (Interlocked.CompareExchange(ref _sapiStaStarted, 1, 0) != 0) return;
        var th = new Thread(() =>
        {
            foreach (var item in SapiStaQueue.GetConsumingEnumerable())
            {
                try { item.Tcs.TrySetResult(item.Work()); }
                catch (Exception ex) { item.Tcs.TrySetException(ex); }
            }
        })
        {
            IsBackground = true,
            Name = "lia-sapi-sta",
        };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
    }

    static Task<string> RunStaAsync(Func<string> work, CancellationToken ct)
    {
        EnsureSapiSta();
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SapiStaQueue.Add((work, tcs), ct);
        }
        catch (OperationCanceledException)
        {
            tcs.TrySetCanceled(ct);
        }
        return tcs.Task.WaitAsync(ct);
    }

    static string SpeakSystemSpeechToWav(string text, out string? voiceName)
    {
        using var synth = new SysSpeech();
        var installed = synth.GetInstalledVoices().Where(v => v.Enabled).ToList();
        if (installed.Count == 0)
            throw new InvalidOperationException("no System.Speech voices installed");

        var pick =
            installed.FirstOrDefault(v =>
                v.VoiceInfo.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase) &&
                (v.VoiceInfo.Name.Contains("Irina", StringComparison.OrdinalIgnoreCase)
                 || v.VoiceInfo.Name.Contains("Ирина", StringComparison.OrdinalIgnoreCase)))
            ?? installed.FirstOrDefault(v =>
                v.VoiceInfo.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase)
                && (v.VoiceInfo.Name.Contains("Pavel", StringComparison.OrdinalIgnoreCase)
                    || v.VoiceInfo.Name.Contains("Павел", StringComparison.OrdinalIgnoreCase)))
            ?? installed.FirstOrDefault(v =>
                v.VoiceInfo.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
            ?? installed.FirstOrDefault(v => v.VoiceInfo.Gender == System.Speech.Synthesis.VoiceGender.Female)
            ?? installed[0];

        voiceName = pick.VoiceInfo.Name;
        synth.SelectVoice(pick.VoiceInfo.Name);
        try { synth.Rate = -1; } catch { /* */ }

        var outPath = Path.Combine(Path.GetTempPath(), $"lia-tts-sapi-{Guid.NewGuid():N}.wav");
        using (var ms = new MemoryStream())
        {
            synth.SetOutputToWaveStream(ms);
            try { synth.Speak(text); }
            finally { try { synth.SetOutputToNull(); } catch { /* */ } }
            if (ms.Length < TtsAudioGate.MinBytes)
                throw new InvalidOperationException(
                    $"System.Speech wave too small ({ms.Length}B) voice={pick.VoiceInfo.Name} "
                    + $"culture={pick.VoiceInfo.Culture.Name} voices=[{string.Join(", ", installed.Select(v => v.VoiceInfo.Name))}]");
            File.WriteAllBytes(outPath, ms.ToArray());
        }
        return outPath;
    }

    static string SpeakComSapiToWav(string text, out string? voiceName)
    {
        voiceName = null;
        var voiceType = Type.GetTypeFromProgID("SAPI.SpVoice")
            ?? throw new InvalidOperationException("SAPI.SpVoice ProgID missing");
        var fileType = Type.GetTypeFromProgID("SAPI.SpFileStream")
            ?? throw new InvalidOperationException("SAPI.SpFileStream ProgID missing");
        dynamic voice = Activator.CreateInstance(voiceType)
            ?? throw new InvalidOperationException("SAPI.SpVoice create failed");
        dynamic fs = Activator.CreateInstance(fileType)
            ?? throw new InvalidOperationException("SAPI.SpFileStream create failed");

        var outPath = Path.Combine(Path.GetTempPath(), $"lia-tts-com-{Guid.NewGuid():N}.wav");
        // SSFMCreateForWrite = 3
        fs.Open(outPath, 3);
        try
        {
            voice.AudioOutputStream = fs;
            // Prefer ru-RU token if present
            try
            {
                dynamic tokens = voice.GetVoices();
                var count = (int)tokens.Count;
                for (var i = 0; i < count; i++)
                {
                    dynamic tok = tokens.Item(i);
                    string desc = tok.GetDescription();
                    if (desc.Contains("Irina", StringComparison.OrdinalIgnoreCase)
                        || desc.Contains("Russian", StringComparison.OrdinalIgnoreCase)
                        || desc.Contains("ru-", StringComparison.OrdinalIgnoreCase))
                    {
                        voice.Voice = tok;
                        voiceName = desc;
                        break;
                    }
                }
            }
            catch { /* default voice */ }

            voiceName ??= "SAPI.SpVoice";
            voice.Speak(text, 0); // SVSFDefault = sync
        }
        finally
        {
            try { fs.Close(); } catch { /* */ }
        }

        if (!File.Exists(outPath) || new FileInfo(outPath).Length < TtsAudioGate.MinBytes)
            throw new InvalidOperationException(
                $"COM SAPI wave too small ({(File.Exists(outPath) ? new FileInfo(outPath).Length : 0)}B)");
        return outPath;
    }

    async Task<string?> SpeakWinRtToWavAsync(string text, CancellationToken ct)
    {
        using var synth = new WinSpeech();
        try
        {
            var voices = WinSpeech.AllVoices;
            var ru = voices.FirstOrDefault(v =>
                v.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase) &&
                (v.DisplayName.Contains("Irina", StringComparison.OrdinalIgnoreCase)
                 || v.DisplayName.Contains("Pavel", StringComparison.OrdinalIgnoreCase)
                 || v.DisplayName.Contains("Ирина", StringComparison.OrdinalIgnoreCase)));
            ru ??= voices.FirstOrDefault(v => v.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
            ru ??= voices.FirstOrDefault();
            if (ru != null) synth.Voice = ru;
        }
        catch { /* keep default */ }

        ct.ThrowIfCancellationRequested();
        var stream = await synth.SynthesizeTextToStreamAsync(text);
        var outPath = Path.Combine(Path.GetTempPath(), $"lia-tts-winrt-{Guid.NewGuid():N}.wav");
        try
        {
            // Drain the full IRandomAccessStream in chunks (don't trust stream.Size alone)
            await using var fs = File.Create(outPath);
            using var input = stream.GetInputStreamAt(0);
            using var reader = new Windows.Storage.Streams.DataReader(input);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var n = await reader.LoadAsync(64 * 1024);
                if (n == 0) break;
                var chunk = new byte[n];
                reader.ReadBytes(chunk);
                await fs.WriteAsync(chunk, ct);
            }
            await fs.FlushAsync(ct);
        }
        finally
        {
            stream.Dispose();
        }

        if (!TtsAudioGate.TryValidate(outPath, out _, out _, out var detail))
        {
            try { File.Delete(outPath); } catch { /* */ }
            throw new InvalidOperationException("WinRT SpeechSynthesis inaudible: " + detail);
        }
        _log.Info($"TTS: WinRT SpeechSynthesis ({detail})");
        return outPath;
    }

    static bool IsForbidden(Exception ex)
    {
        var m = ex.Message ?? "";
        return m.Contains("403", StringComparison.Ordinal)
               || m.Contains("'101'", StringComparison.Ordinal);
    }

    static async Task TryAdjustClockSkewAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://speech.platform.bing.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", EdgeTtsConstants.UserAgent);
            using var res = await DateProbe.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            string? date = null;
            if (res.Headers.Date.HasValue)
                date = res.Headers.Date.Value.UtcDateTime.ToString("r");
            else if (res.Headers.TryGetValues("Date", out var vals))
                date = vals.FirstOrDefault();
            EdgeMsDrm.AdjustClockSkewFromServerDate(date);
        }
        catch
        {
            // Best-effort — next attempt still regenerates a fresh token
        }
    }

    static string OneLine(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var t = Regex.Replace(s, @"\s+", " ").Trim();
        return t.Length <= 160 ? t : t[..160] + "…";
    }
}
