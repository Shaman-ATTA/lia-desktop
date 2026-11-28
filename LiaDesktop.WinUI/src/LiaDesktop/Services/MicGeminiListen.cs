using System.Collections.Concurrent;
using LiaDesktop;
using NAudio.Wave;
using SherpaOnnx;

namespace LiaDesktop.Services;

/// <summary>
/// Mic → RNNoise → Silero VAD → GigaAM v3 (sherpa-onnx) → Gemini STT fallback.
/// Vosk is wake-word only (elsewhere). Injectable capture for selftest.
/// </summary>
public sealed class MicGeminiListen : IDisposable
{
    public const int NoSpeechTimeoutMs = 8000;

    readonly GeminiClient _gemini;
    readonly AppLog _log;
    readonly ConcurrentQueue<byte[]> _chunks = new();
    readonly SherpaStt _sherpa;
    WaveInEvent? _capture;
    WaveFormat? _format;
    CancellationTokenSource? _session;
    Task? _pipeline;
    bool _armed;
    Func<LiaConfig>? _cfg;
    RnNoiseDenoiser? _rnnoise;

    public bool IsListening { get; private set; }
    public bool UseInjectableCapture { get; set; }
    public Func<byte[]?>? MockCapturePull { get; set; }
    public bool PreferOfflineStt { get; set; } = true;

    public event Action<string>? FinalResult;
    public event Action? TimedOut;
    public event Action? SpeechEnded;

    public MicGeminiListen(GeminiClient gemini, AppLog log, SherpaStt sherpa, Func<LiaConfig>? cfg = null)
    {
        _gemini = gemini;
        _log = log;
        _sherpa = sherpa;
        _cfg = cfg;
    }

    public async Task StartAsync()
    {
        if (IsListening) return;
        _session?.Cancel();
        _session = new CancellationTokenSource();
        var ct = _session.Token;

        while (_chunks.TryDequeue(out _)) { }

        _format = new WaveFormat(16000, 16, 1);
        IsListening = true;
        _armed = true;

        try
        {
            await _sherpa.EnsureAsync(_log, ct);
            _rnnoise ??= new RnNoiseDenoiser(_log);
        }
        catch (Exception ex)
        {
            _log.Info("sherpa/rnnoise warm: " + ex.Message);
        }

        if (UseInjectableCapture || MockCapturePull != null)
        {
            _log.Info("Микрофон: STT pipeline (injectable)…");
            _pipeline = Task.Run(() => PipelineAsync(ct), ct);
            if (MockCapturePull != null)
                _ = Task.Run(() => PullLoopAsync(ct), ct);
            await Task.CompletedTask;
            return;
        }

        try
        {
            var deviceNumber = ResolveWaveInDevice();
            _capture = new WaveInEvent
            {
                DeviceNumber = deviceNumber,
                WaveFormat = _format,
                BufferMilliseconds = 32,
            };
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += (_, _) => { };
            _capture.StartRecording();
            var name = deviceNumber >= 0 && deviceNumber < WaveIn.DeviceCount
                ? WaveIn.GetCapabilities(deviceNumber).ProductName
                : "default";
            _log.Info($"Микрофон: WaveIn={deviceNumber} «{name}» → RNNoise → Silero → GigaAM");
            _pipeline = Task.Run(() => PipelineAsync(ct), ct);
        }
        catch (Exception ex)
        {
            CleanupCapture();
            IsListening = false;
            _armed = false;
            _log.MicUnavailable(ex.ToString());
            throw;
        }
        await Task.CompletedTask;
    }

    int ResolveWaveInDevice()
    {
        try
        {
            var id = _cfg?.Invoke().AudioInputDeviceId?.Trim() ?? "";
            if (int.TryParse(id, out var n) && n >= 0 && n < WaveIn.DeviceCount)
                return n;
        }
        catch { /* */ }
        try
        {
            for (var i = 0; i < WaveIn.DeviceCount; i++)
            {
                var c = WaveIn.GetCapabilities(i);
                if (!c.ProductName.Contains("mapper", StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        catch { /* */ }
        return 0;
    }

    public static IReadOnlyList<(int Index, string Name)> ListCaptureDevices()
    {
        var list = new List<(int, string)>();
        try
        {
            for (var i = 0; i < WaveIn.DeviceCount; i++)
                list.Add((i, WaveIn.GetCapabilities(i).ProductName));
        }
        catch { /* */ }
        return list;
    }

    public void PushCapturePcm(byte[] pcm16le, int bytes = -1)
    {
        if (!_armed) return;
        var n = bytes < 0 ? pcm16le.Length : bytes;
        if (n <= 0) return;
        var buf = new byte[n];
        Buffer.BlockCopy(pcm16le, 0, buf, 0, n);
        _chunks.Enqueue(buf);
    }

    public async Task StopAsync()
    {
        _armed = false;
        try { _capture?.StopRecording(); } catch { /* */ }
        _session?.Cancel();
        if (_pipeline != null)
        {
            try { await _pipeline; } catch { /* */ }
        }
        CleanupCapture();
        IsListening = false;
    }

    void OnData(object? sender, WaveInEventArgs e)
    {
        if (!_armed || e.BytesRecorded <= 0) return;
        var buf = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, buf, 0, e.BytesRecorded);
        _chunks.Enqueue(buf);
    }

    async Task PullLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _armed)
        {
            try
            {
                var chunk = MockCapturePull?.Invoke();
                if (chunk is { Length: > 0 })
                    _chunks.Enqueue(chunk);
                await Task.Delay(50, ct);
            }
            catch (OperationCanceledException) { break; }
            catch { /* */ }
        }
    }

    async Task PipelineAsync(CancellationToken ct)
    {
        var preferOffline = PreferOfflineStt;
        try { preferOffline = _cfg?.Invoke().PreferOfflineStt ?? PreferOfflineStt; } catch { /* */ }

        VoiceActivityDetector? vad = null;
        var win = 512;
        var vadBuf = new List<float>(win * 2);
        var speechStarted = false;
        var idleMs = 0;
        var speechMs = 0;
        var rawPcm = new MemoryStream();
        var timedOut = false;
        float[]? pendingSeg = null;

        try
        {
            if (preferOffline && _sherpa.IsReady)
            {
                try { vad = _sherpa.CreateVad(); }
                catch (Exception ex)
                {
                    _log.Info("silero vad create fail: " + ex.Message);
                    vad = null;
                }
            }

            while (!ct.IsCancellationRequested && _armed)
            {
                if (!_chunks.TryDequeue(out var chunk))
                {
                    await Task.Delay(15, ct);
                    idleMs += 15;
                    if (!speechStarted && idleMs >= NoSpeechTimeoutMs)
                    {
                        timedOut = true;
                        break;
                    }
                    if (vad != null && speechStarted && idleMs > 50)
                    {
                        pendingSeg = TryPopVad(vad);
                        if (pendingSeg != null) break;
                    }
                    continue;
                }

                rawPcm.Write(chunk);
                var floats = Pcm16ToFloat(chunk);

                if (_rnnoise is { IsAvailable: true })
                {
                    try { floats = _rnnoise.ProcessFloat16k(floats); }
                    catch { /* keep raw */ }
                }

                if (vad != null)
                {
                    foreach (var s in floats) vadBuf.Add(s);
                    while (vadBuf.Count >= win)
                    {
                        var frame = new float[win];
                        vadBuf.CopyTo(0, frame, 0, win);
                        vadBuf.RemoveRange(0, win);
                        vad.AcceptWaveform(frame);
                        if (vad.IsSpeechDetected())
                        {
                            if (!speechStarted)
                            {
                                speechStarted = true;
                                idleMs = 0;
                            }
                            speechMs += win * 1000 / 16000;
                        }
                        pendingSeg = TryPopVad(vad);
                        if (pendingSeg != null)
                        {
                            speechStarted = true;
                            break;
                        }
                    }
                    if (pendingSeg != null) break;
                    idleMs = speechStarted ? 0 : idleMs;
                    if (!speechStarted && idleMs >= NoSpeechTimeoutMs)
                    {
                        timedOut = true;
                        break;
                    }
                    if (speechMs >= 12000)
                    {
                        try { vad.Flush(); pendingSeg = TryPopVad(vad) ?? floats; } catch { pendingSeg = floats; }
                        break;
                    }
                    continue;
                }

                var rms = RmsFloat(floats);
                if (!speechStarted)
                {
                    if (rms > 0.015f)
                    {
                        speechStarted = true;
                        idleMs = 0;
                        speechMs += floats.Length * 1000 / 16000;
                    }
                    else
                    {
                        idleMs += floats.Length * 1000 / 16000;
                        if (idleMs >= NoSpeechTimeoutMs) { timedOut = true; break; }
                    }
                }
                else
                {
                    speechMs += floats.Length * 1000 / 16000;
                    if (rms < 0.010f) idleMs += floats.Length * 1000 / 16000;
                    else idleMs = 0;
                    if (idleMs >= 700 && speechMs >= 280) break;
                    if (speechMs >= 12000) break;
                }
            }

            if (timedOut)
            {
                _log.Info($"Микрофон: таймаут {NoSpeechTimeoutMs}ms без речи.");
                TimedOut?.Invoke();
                return;
            }

            if (vad != null && pendingSeg == null)
            {
                try
                {
                    while (vadBuf.Count >= win)
                    {
                        var frame = new float[win];
                        vadBuf.CopyTo(0, frame, 0, win);
                        vadBuf.RemoveRange(0, win);
                        vad.AcceptWaveform(frame);
                    }
                    vad.Flush();
                    pendingSeg = TryPopVad(vad);
                }
                catch { /* */ }
            }

            float[] utterance;
            if (pendingSeg is { Length: > 800 })
                utterance = pendingSeg;
            else if (rawPcm.Length >= 1000)
                utterance = Pcm16ToFloat(rawPcm.ToArray());
            else
            {
                _log.Info("Микрофон: нет речи — ОЖИДАНИЕ.");
                TimedOut?.Invoke();
                return;
            }

            try { App.Services.Turn.MarkSpeechEnd(); } catch { /* */ }
            SpeechEnded?.Invoke();

            string? text = null;
            var engine = "";

            if (preferOffline && _sherpa.IsReady)
            {
                try
                {
                    text = _sherpa.RecognizeFloat16k(utterance);
                    if (!string.IsNullOrWhiteSpace(text))
                        engine = "gigaam-v3";
                }
                catch (Exception ex)
                {
                    _log.Info("gigaam fail: " + ex.Message);
                }
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                _log.Info("Микрофон: распознаю через Gemini…");
                var pcmBytes = FloatToPcm16(utterance);
                if (_rnnoise is { IsAvailable: true })
                {
                    try { pcmBytes = _rnnoise.ProcessPcm16k(pcmBytes); } catch { /* */ }
                }
                var wav = ToWav(pcmBytes, _format!);
                text = await _gemini.TranscribeRuAsync(wav, ct);
                engine = "gemini";
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                var t = text.Trim();
                try { App.Services.Turn.MarkSttDone(t, engine); } catch { /* */ }
                FinalResult?.Invoke(t);
            }
            else
                _log.Info("Микрофон: пустая расшифровка.");
        }
        catch (OperationCanceledException) { /* stop */ }
        catch (Exception ex)
        {
            var c = GeminiModels.Classify(ex);
            _log.Error($"Микрофон STT: {c.UserMessage}", c.Detail);
        }
        finally
        {
            try { vad?.Dispose(); } catch { /* */ }
            CleanupCapture();
            IsListening = false;
            _armed = false;
        }
    }

    static float[]? TryPopVad(VoiceActivityDetector vad)
    {
        float[]? best = null;
        while (!vad.IsEmpty())
        {
            var seg = vad.Front();
            vad.Pop();
            if (seg.Samples is { Length: > 800 })
            {
                if (best == null) best = seg.Samples;
                else
                {
                    var m = new float[best.Length + seg.Samples.Length];
                    Array.Copy(best, m, best.Length);
                    Array.Copy(seg.Samples, 0, m, best.Length, seg.Samples.Length);
                    best = m;
                }
            }
        }
        return best;
    }

    static float[] Pcm16ToFloat(byte[] pcm)
    {
        var n = pcm.Length / 2;
        var f = new float[n];
        for (var i = 0; i < n; i++)
        {
            short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
            f[i] = s / 32768f;
        }
        return f;
    }

    static byte[] FloatToPcm16(float[] f)
    {
        var dst = new byte[f.Length * 2];
        for (var i = 0; i < f.Length; i++)
        {
            var v = (int)Math.Round(Math.Clamp(f[i], -1f, 1f) * 32767f);
            dst[i * 2] = (byte)(v & 0xff);
            dst[i * 2 + 1] = (byte)((v >> 8) & 0xff);
        }
        return dst;
    }

    static float RmsFloat(float[] f)
    {
        if (f.Length == 0) return 0;
        double s = 0;
        foreach (var x in f) s += x * x;
        return (float)Math.Sqrt(s / f.Length);
    }

    void CleanupCapture()
    {
        if (_capture != null)
        {
            try { _capture.DataAvailable -= OnData; } catch { /* */ }
            try { _capture.Dispose(); } catch { /* */ }
            _capture = null;
        }
    }

    static byte[] ToWav(byte[] pcm, WaveFormat fmt)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lia-mic-{Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new WaveFileWriter(path, fmt))
                writer.Write(pcm, 0, pcm.Length);
            return File.ReadAllBytes(path);
        }
        finally
        {
            try { File.Delete(path); } catch { /* */ }
        }
    }

    public void Dispose()
    {
        _armed = false;
        _session?.Cancel();
        CleanupCapture();
        try { _rnnoise?.Dispose(); } catch { /* */ }
        // Sherpa owned by AppServices — do not dispose here
    }
}
