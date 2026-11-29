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
    public string LastPathChosen { get; set; } = "none";

    /// <summary>Speak start → WS connected (ms). -1 if unused.</summary>
    public int LastConnectMs { get; private set; } = -1;

    /// <summary>Speak start → first audio byte (ms). -1 if unused.</summary>
    public int LastFirstByteMs { get; private set; } = -1;

    /// <summary>Selftest: artificial per-sentence delay after synth (ms) to prove pipeline overlap.</summary>
    public static int SelfTestSynthDelayMs { get; set; }

    /// <summary>Hedge: start a second Edge request if first byte is late.</summary>
    public const int HedgeFirstByteMs = 700;

    /// <summary>
    /// If Edge has not produced a first audio byte by this deadline, PLAY the parallel
    /// SAPI backup (neural Edge remains the default whenever it beats this mark).
    /// </summary>
    public const int SapiPlayIfNoEdgeFirstByteMs = 1000;

    /// <summary>Hard cap for Edge attempts. Keep tight so speech_end→first_audio stays ≤3500 with Gemini.</summary>
    public const int HedgeHardTimeoutMs = 2000;
    /// <summary>ConnectAsync / warm handoff budget before the attempt is abandoned.</summary>
    public const int EdgeConnectTimeoutMs = 2000;

    readonly AppLog _log;
    static readonly HttpClient DateProbe = new() { Timeout = TimeSpan.FromSeconds(8) };
    /// <summary>One WinRT SpeechSynthesizer at a time — concurrent instances fail-fasted CI (0xC0000409).</summary>
    static readonly SemaphoreSlim WinRtSynthGate = new(1, 1);
    readonly SemaphoreSlim _wsGate = new(1, 1);
    ClientWebSocket? _warmWs;
    CookieContainer? _warmCookies;

    public EdgeTts(AppLog log) => _log = log;

    public void Stop()
    {
        // Serialize with WarmAsync / ViaWebSocket warm handoff — disposing without the gate
        // raced CI into half-open sockets and occasional SpeakToFile → engine=none.
        if (!_wsGate.Wait(0))
        {
            // Warm/Speak holds the gate; best-effort abort of the field without Dispose race.
            try { _warmWs?.Abort(); } catch { /* */ }
            return;
        }
        try
        {
            DisposeWarm_NoLock();
        }
        finally
        {
            try { _wsGate.Release(); } catch { /* */ }
        }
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
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Parallel SAPI backup (WinRT-only, serialized). Defer briefly so fast Edge stays the
        // normal played voice; never cancel mid-synth; discard file if Edge wins by deadline.
        var edgeGotFirstByte = 0;
        void NoteEdgeFirst(long n)
        {
            Interlocked.Exchange(ref edgeGotFirstByte, 1);
            try { onFirstAudioByte?.Invoke(n); } catch { /* */ }
        }

        void DiscardSapiBackup(Task<(string? Path, int ReadyMs)>? task)
        {
            if (task == null) return;
            _ = task.ContinueWith(t =>
            {
                try
                {
                    var (p, _) = t.Result;
                    if (p != null) File.Delete(p);
                }
                catch { /* */ }
            }, TaskContinuationOptions.None);
        }

        Task<(string? Path, int ReadyMs)>? sapiBackupTask = null;
        if (!DisableSapi)
        {
            var backupText = text;
            sapiBackupTask = Task.Run(async () =>
            {
                var readySw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    // Defer past typical warm-Edge first byte (~50–150ms) so neural stays default
                    // and we rarely take WinRtSynthGate on the happy path.
                    await Task.Delay(550);
                    if (Volatile.Read(ref edgeGotFirstByte) != 0)
                        return ((string?)null, (int)readySw.ElapsedMilliseconds);

                    // Timed WinRT (abandon-on-timeout releases gate when orphan completes).
                    var wav = await SpeakWinRtToWavAsync(
                        backupText, CancellationToken.None, timeoutMs: 4500);
                    if (wav != null && TtsAudioGate.TryValidate(wav, out _, out _, out _))
                        return (wav, (int)readySw.ElapsedMilliseconds);
                    try { if (wav != null) File.Delete(wav); } catch { /* */ }
                }
                catch (Exception ex)
                {
                    _log.Info("tts sapi-backup synth: " + OneLine(ex.Message));
                }
                return ((string?)null, (int)readySw.ElapsedMilliseconds);
            });
        }

        // Race Edge vs play-deadline. SAPI may only PLAY when Edge has no *playable*
        // first audio by the deadline — a partial first-byte callback that never yields a
        // valid file must not block the backup (that was engine=none on CI).
        using var edgeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<string?>? edgeTask = null;
        if (!DisableWebSocket)
        {
            edgeTask = SpeakEdgeHedgedAsync(text, edgeCts.Token, NoteEdgeFirst);
            try
            {
                while (Volatile.Read(ref edgeGotFirstByte) == 0
                       && !edgeTask.IsCompleted
                       && sw.ElapsedMilliseconds < SapiPlayIfNoEdgeFirstByteMs)
                {
                    var slice = Math.Max(
                        20, SapiPlayIfNoEdgeFirstByteMs - (int)sw.ElapsedMilliseconds);
                    await Task.WhenAny(edgeTask, Task.Delay(Math.Min(slice, 50)));
                }
            }
            catch (Exception ex)
            {
                last = ex;
                _log.Info("edge-tts hedged wait: " + OneLine(ex.Message));
            }
        }

        async Task<string?> AwaitEdgeAsync(string label)
        {
            if (edgeTask == null) return null;
            try { return await edgeTask; }
            catch (Exception ex)
            {
                last = ex;
                _log.Info($"edge-tts hedged {label}: " + OneLine(ex.Message));
                if (IsForbidden(ex))
                    await TryAdjustClockSkewAsync(ct);
                return null;
            }
        }

        // 1) Edge first byte by deadline + valid file → PLAY neural (discard SAPI backup).
        string? edgePlayable = null;
        if (edgeTask != null
            && Volatile.Read(ref edgeGotFirstByte) != 0
            && LastFirstByteMs >= 0
            && LastFirstByteMs <= SapiPlayIfNoEdgeFirstByteMs)
        {
            edgePlayable = await AwaitEdgeAsync("on-time");
            if (edgePlayable != null)
            {
                DiscardSapiBackup(sapiBackupTask);
                if (SelfTestSynthDelayMs > 0)
                    await Task.Delay(SelfTestSynthDelayMs, ct);
                LastPathChosen = "edge-ws";
                LastVoiceName = VoiceOverride ?? Voice;
                _log.Info(
                    $"tts_path_chosen=edge-ws voice={LastVoiceName} " +
                    $"t_tts_connect={LastConnectMs}ms t_first_byte={LastFirstByteMs}ms " +
                    $"file={Path.GetFileName(edgePlayable)} (sapi backup discarded)");
                return edgePlayable;
            }
            _log.Info(
                "edge-tts: first-byte callback but no playable file — " +
                "falling through to SAPI backup play");
        }

        // 2) No playable Edge by deadline → PLAY parallel SAPI backup (robotic only then).
        // Budget: speech_end→first_audio ≤3500; text_ready is ~500–900ms, so ~2.5s TTS headroom.
        if (sapiBackupTask != null && edgePlayable == null)
        {
            try
            {
                var remain = Math.Max(0, 2600 - (int)sw.ElapsedMilliseconds);
                if (!sapiBackupTask.IsCompleted && remain > 0)
                    await Task.WhenAny(sapiBackupTask, Task.Delay(remain));
                if (sapiBackupTask.IsCompleted)
                {
                    var (sapiPath, sapiReadyMs) = await sapiBackupTask;
                    if (sapiPath != null)
                    {
                        try { edgeCts.Cancel(); } catch { /* */ }
                        if (SelfTestSynthDelayMs > 0)
                            await Task.Delay(SelfTestSynthDelayMs, ct);
                        LastFirstByteMs = sapiReadyMs;
                        if (LastConnectMs < 0) LastConnectMs = LastFirstByteMs;
                        onFirstAudioByte?.Invoke(new FileInfo(sapiPath).Length);
                        LastPathChosen = "sapi";
                        _log.Info(
                            $"tts_path_chosen=sapi voice={LastVoiceName} " +
                            $"(no playable Edge by {SapiPlayIfNoEdgeFirstByteMs}ms; backup ready @{sapiReadyMs}ms) " +
                            $"t_tts_connect={LastConnectMs}ms t_first_byte={LastFirstByteMs}ms " +
                            $"elapsed={sw.ElapsedMilliseconds}ms");
                        return sapiPath;
                    }
                }
            }
            catch (Exception ex)
            {
                last = ex;
                _log.Info($"TTS SAPI backup: {OneLine(ex.Message)}");
                AppLog.WriteCrash("tts-sapi-backup", ex);
            }
        }

        // 2b) Parallel backup empty — System.Speech/COM first if WinRT gate is busy (orphaned
        // backup), else full ViaSapi. Own budget; never the speak/hedge CTS.
        if (!DisableSapi && edgePlayable == null)
        {
            try
            {
                try { RotateSapiSta("sequential-after-edge-miss"); } catch { /* */ }
                var seqSw = System.Diagnostics.Stopwatch.StartNew();
                using var seqCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                string? wav = null;
                // If WinRT gate is held by an abandoned backup, skip WinRT and use STA voices.
                var winrtBusy = !WinRtSynthGate.Wait(0);
                if (!winrtBusy) WinRtSynthGate.Release();
                if (winrtBusy)
                {
                    _log.Info("tts sequential: WinRT gate busy — System.Speech/COM only");
                    wav = await ViaSapiStaOnlyAsync(text, seqCts.Token);
                }
                else
                {
                    wav = await ViaSapiAsync(text, seqCts.Token);
                }
                if (wav != null && TtsAudioGate.TryValidate(wav, out _, out _, out var sapiOk))
                {
                    try { edgeCts.Cancel(); } catch { /* */ }
                    if (SelfTestSynthDelayMs > 0)
                        await Task.Delay(SelfTestSynthDelayMs, ct);
                    LastFirstByteMs = (int)seqSw.ElapsedMilliseconds;
                    if (LastConnectMs < 0) LastConnectMs = LastFirstByteMs;
                    onFirstAudioByte?.Invoke(new FileInfo(wav).Length);
                    LastPathChosen = "sapi";
                    _log.Info(
                        $"tts_path_chosen=sapi voice={LastVoiceName} ({sapiOk}) " +
                        $"(sequential after Edge miss; parallel backup empty) " +
                        $"t_tts_connect={LastConnectMs}ms t_first_byte={LastFirstByteMs}ms");
                    return wav;
                }
            }
            catch (Exception ex)
            {
                last = ex;
                _log.Info($"TTS SAPI sequential: {OneLine(ex.Message)}");
                AppLog.WriteCrash("tts-sapi-seq", ex);
            }
        }

        // 3) Late Edge file still beats silence (neural) if hedge eventually produced audio.
        if (edgeTask != null)
        {
            var late = await AwaitEdgeAsync("late");
            if (late != null)
            {
                DiscardSapiBackup(sapiBackupTask);
                LastPathChosen = "edge-ws";
                LastVoiceName = VoiceOverride ?? Voice;
                _log.Info(
                    $"tts_path_chosen=edge-ws voice={LastVoiceName} (late Edge, no SAPI backup play) " +
                    $"t_tts_connect={LastConnectMs}ms t_first_byte={LastFirstByteMs}ms");
                return late;
            }
        }

        DiscardSapiBackup(sapiBackupTask);
        LastPathChosen = "none";
        _log.Error("TTS недоступен", OneLine(last?.Message ?? "no backend"));
        if (last != null) AppLog.WriteCrash("tts-final", last);
        return null;
    }

    /// <summary>
    /// Sequential Edge hedge: attempt A (warm); if no connect by 700ms cancel A and start B.
    /// If connected, wait for first byte until <see cref="SapiPlayIfNoEdgeFirstByteMs"/> then
    /// yield null so SpeakToFile can PLAY the parallel SAPI backup (Edge stays default when on time).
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

        async Task<(string? Path, Exception? Err)> RunEdgeAsync(bool useWarm, CancellationToken token)
        {
            var outPath = Path.Combine(Path.GetTempPath(), $"lia-tts-{Guid.NewGuid():N}.mp3");
            try
            {
                await ViaWebSocketAsync(text, outPath, token, NoteFirst, NoteConnect, useWarm);
                if (TtsAudioGate.TryValidate(outPath, out _, out _, out _))
                    return (outPath, null);
                try { File.Delete(outPath); } catch { /* */ }
                return (null, new InvalidOperationException("edge audio gate fail"));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { /* */ }
                return (null, null);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { /* */ }
                return (null, ex);
            }
        }

        using var ctsA = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
        var taskA = RunEdgeAsync(useWarm: true, ctsA.Token);

        try { await Task.WhenAny(taskA, Task.Delay(HedgeFirstByteMs, overall.Token)); }
        catch (OperationCanceledException) { /* */ }

        if (firstByte || taskA.IsCompleted)
        {
            var (p0, e0) = await taskA;
            if (p0 != null) return p0;
            if (e0 != null && overall.IsCancellationRequested) throw e0;
            // A finished with no audio — fall through to B if budget remains
        }
        else if (LastConnectMs >= 0)
        {
            // Connected (often via warm) — wait for first byte until play-deadline.
            // Zombie warm sockets report Open + fire onConnected then never deliver audio;
            // if still silent, cancel A and fall through to cold B (do NOT return null here).
            var remain = Math.Max(0, SapiPlayIfNoEdgeFirstByteMs - (int)sw.ElapsedMilliseconds);
            _log.Info(
                $"edge-tts: connected @{LastConnectMs}ms — wait ≤{remain}ms more for first byte " +
                $"(then cold B / SAPI backup if still silent)");
            if (remain > 0)
            {
                try { await Task.WhenAny(taskA, Task.Delay(remain, overall.Token)); }
                catch (OperationCanceledException) { /* */ }
            }
            if (firstByte || taskA.IsCompleted)
            {
                var (pKeep, eKeep) = await taskA;
                if (pKeep != null) return pKeep;
                if (eKeep != null && firstByte) throw eKeep;
            }
            if (!firstByte)
            {
                _log.Info(
                    $"edge-tts: warm/A silent by {SapiPlayIfNoEdgeFirstByteMs}ms — " +
                    "cancel A, start cold B (SpeakToFile may PLAY SAPI in parallel)");
                try { ctsA.Cancel(); } catch { /* */ }
                try { await taskA; } catch { /* */ }
            }
        }
        else
        {
            _log.Info($"edge-tts: sequential hedge @ {HedgeFirstByteMs}ms — no connect yet, cancel A, start B");
            try { ctsA.Cancel(); } catch { /* */ }
            try { await taskA; } catch { /* */ }
        }

        if (firstByte && taskA.IsCompleted)
        {
            var (pDone, _) = await taskA;
            if (pDone != null) return pDone;
        }

        // Cold B: use remaining hard-timeout budget (not just play-deadline remainder —
        // past the SAPI deadline SpeakToFile already races backup; B can still win as late Edge).
        if (overall.IsCancellationRequested)
            return null;

        using var ctsB = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
        var taskB = RunEdgeAsync(useWarm: false, ctsB.Token);
        var remainB = Math.Max(100, HedgeHardTimeoutMs - (int)sw.ElapsedMilliseconds);
        try { await Task.WhenAny(taskB, Task.Delay(remainB, overall.Token)); }
        catch (OperationCanceledException) { /* */ }

        if (firstByte || taskB.IsCompleted)
        {
            var (pB, eB) = await taskB;
            if (pB != null) return pB;
            if (eB != null && firstByte) throw eB;
        }
        if (!firstByte)
        {
            _log.Info(
                $"edge-tts: hedge B no first byte by {sw.ElapsedMilliseconds}ms — " +
                "yield (SpeakToFile plays SAPI backup if ready)");
            try { ctsB.Cancel(); } catch { /* */ }
            try { await taskB; } catch { /* */ }
            return null;
        }
        var (pFinal, eFinal) = await taskB;
        if (pFinal != null) return pFinal;
        if (eFinal != null) throw eFinal;
        return null;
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
        // Whole attempt budget comes from hedge CTS; keep a safety cap for orphaned receives.
        link.CancelAfter(TimeSpan.FromSeconds(12));

        ClientWebSocket ws;
        var tookWarm = false;
        await _wsGate.WaitAsync(link.Token);
        try
        {
            if (useWarm && _warmWs is { State: WebSocketState.Open })
            {
                ws = _warmWs;
                _warmWs = null;
                tookWarm = true;
                // Do NOT onConnected yet — zombie warm sockets look Open then never deliver.
                // Hedge treats LastConnectMs as "connected; wait for first byte" and skips cold B.
            }
            else
            {
                if (useWarm) DisposeWarm_NoLock();
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(link.Token);
                connCts.CancelAfter(EdgeConnectTimeoutMs);
                var conn = await ConnectWsAsync(connCts.Token);
                ws = conn.Ws;
                await SendSpeechConfigAsync(ws, connCts.Token);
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
            // Warm path: count as connected only after SSML send succeeds.
            if (tookWarm) onConnected?.Invoke();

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
        // Offline stack: WinRT first (no STA — survives cancelled System.Speech wedges on CI),
        // then System.Speech / COM on the persistent STA. Drain WinRT streams in chunks.
        var errors = new List<string>();

        try
        {
            ct.ThrowIfCancellationRequested();
            var path = await SpeakWinRtToWavAsync(text, ct, timeoutMs: 4500);
            if (path != null)
            {
                if (string.IsNullOrEmpty(LastVoiceName))
                    LastVoiceName = "WinRT.SpeechSynthesizer";
                return path;
            }
            errors.Add("WinRT: null");
        }
        catch (Exception ex)
        {
            errors.Add("WinRT: " + OneLine(ex.Message));
            AppLog.WriteCrash("tts-winrt", ex);
        }

        var sta = await ViaSapiStaOnlyAsync(text, ct);
        if (sta != null) return sta;
        errors.Add("STA: null");
        _log.Error("TTS SAPI unavailable", string.Join(" | ", errors));
        return null;
    }

    /// <summary>System.Speech + COM SAPI only (skip WinRT) — used when WinRtSynthGate is busy.</summary>
    async Task<string?> ViaSapiStaOnlyAsync(string text, CancellationToken ct)
    {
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

        if (errors.Count > 0)
            _log.Info("tts STA-only fail: " + string.Join(" | ", errors));
        return null;
    }

    // One persistent STA thread — spawning a new STA per Speak wedged System.Speech/COM
    // on CI after a handful of calls (render_role onward saw "missing file").
    // If a Speak is abandoned via WaitAsync cancel, the old thread may stay stuck inside
    // Speak(); we rotate to a fresh queue+thread so later SAPI calls can proceed.
    static BlockingCollection<(Func<string> Work, TaskCompletionSource<string> Tcs)> SapiStaQueue = new();
    static int _sapiStaStarted;
    static int _sapiStaGeneration;

    static void EnsureSapiSta()
    {
        if (Interlocked.CompareExchange(ref _sapiStaStarted, 1, 0) != 0) return;
        var gen = Volatile.Read(ref _sapiStaGeneration);
        var queue = SapiStaQueue;
        var th = new Thread(() =>
        {
            foreach (var item in queue.GetConsumingEnumerable())
            {
                try { item.Tcs.TrySetResult(item.Work()); }
                catch (Exception ex) { item.Tcs.TrySetException(ex); }
            }
        })
        {
            IsBackground = true,
            Name = $"lia-sapi-sta-{gen}",
        };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
    }

    public static void RotateSapiSta(string reason)
    {
        try
        {
            var old = Interlocked.Exchange(
                ref SapiStaQueue,
                new BlockingCollection<(Func<string> Work, TaskCompletionSource<string> Tcs)>());
            try { old.CompleteAdding(); } catch { /* */ }
            Interlocked.Increment(ref _sapiStaGeneration);
            Interlocked.Exchange(ref _sapiStaStarted, 0);
            AppLog.WriteCrash("tts-sapi-sta", $"rotate ({reason}) gen={_sapiStaGeneration}");
        }
        catch { /* */ }
        EnsureSapiSta();
    }

    static async Task<string> RunStaAsync(Func<string> work, CancellationToken ct)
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
            return await tcs.Task;
        }

        try
        {
            return await tcs.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Abandon wedged Speak on the old STA; next call gets a fresh thread.
            RotateSapiSta("WaitAsync canceled — likely wedged System.Speech");
            throw;
        }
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

    /// <summary>
    /// WinRT synth with a hard timeout. On timeout we abandon the in-flight synth and release
    /// the gate when that orphan completes — never cancel mid-Synthesize (0xC0000409 on CI)
    /// and never hold <see cref="WinRtSynthGate"/> forever.
    /// </summary>
    async Task<string?> SpeakWinRtToWavAsync(
        string text, CancellationToken ct, int timeoutMs = 4500)
    {
        await WinRtSynthGate.WaitAsync(ct);
        var holding = true;
        try
        {
            // Synth itself is uncancellable; we only abandon waiting for it.
            var synthTask = SpeakWinRtToWavUnlockedAsync(text, CancellationToken.None);
            var finished = await Task.WhenAny(synthTask, Task.Delay(timeoutMs, ct));
            if (finished != synthTask)
            {
                holding = false;
                _ = synthTask.ContinueWith(t =>
                {
                    try
                    {
                        if (t.Status == TaskStatus.RanToCompletion && t.Result != null)
                            File.Delete(t.Result);
                    }
                    catch { /* */ }
                    try { WinRtSynthGate.Release(); } catch { /* */ }
                }, TaskContinuationOptions.None);
                _log.Info($"tts WinRT abandon after {timeoutMs}ms (gate frees when orphan ends)");
                ct.ThrowIfCancellationRequested();
                return null;
            }
            return await synthTask;
        }
        finally
        {
            if (holding)
            {
                try { WinRtSynthGate.Release(); } catch { /* */ }
            }
        }
    }

    /// <summary>Caller must hold <see cref="WinRtSynthGate"/>.</summary>
    async Task<string?> SpeakWinRtToWavUnlockedAsync(string text, CancellationToken ct)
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
