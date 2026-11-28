using LiaDesktop;
using System.Collections.Concurrent;
using NAudio.Wave;

namespace LiaDesktop.Services;

/// <summary>
/// Mic capture (WaveInEvent) + energy VAD → offline Vosk full-vocab STT (default) → Gemini STT fallback.
/// Injectable capture (selftest): set <see cref="UseInjectableCapture"/> and feed via <see cref="PushCapturePcm"/>.
/// </summary>
public sealed class MicGeminiListen : IDisposable
{
    public const int NoSpeechTimeoutMs = 8000;

    readonly GeminiClient _gemini;
    readonly AppLog _log;
    readonly ConcurrentQueue<byte[]> _chunks = new();
    WaveInEvent? _capture;
    WaveFormat? _format;
    CancellationTokenSource? _session;
    Task? _pipeline;
    bool _armed;
    Func<LiaConfig>? _cfg;

    public bool IsListening { get; private set; }
    public bool UseInjectableCapture { get; set; }
    public Func<byte[]?>? MockCapturePull { get; set; }

    /// <summary>Optional: prefer offline STT even when Gemini key present.</summary>
    public bool PreferOfflineStt { get; set; } = true;

    public event Action<string>? FinalResult;
    public event Action? TimedOut;
    public event Action? SpeechEnded;

    public MicGeminiListen(GeminiClient gemini, AppLog log, Func<LiaConfig>? cfg = null)
    {
        _gemini = gemini;
        _log = log;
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

        if (UseInjectableCapture || MockCapturePull != null)
        {
            _log.Info("Микрофон: STT (injectable capture)…");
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
                BufferMilliseconds = 40,
            };
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += (_, _) => { };
            _capture.StartRecording();
            var name = deviceNumber >= 0 && deviceNumber < WaveIn.DeviceCount
                ? WaveIn.GetCapabilities(deviceNumber).ProductName
                : "default";
            _log.Info($"Микрофон: WaveIn device={deviceNumber} «{name}» 16k mono…");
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
        // Prefer first non-mapper device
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
            {
                var c = WaveIn.GetCapabilities(i);
                list.Add((i, c.ProductName));
            }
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
        var pcm = new MemoryStream();
        var speechStarted = false;
        var silenceMs = 0;
        var speechMs = 0;
        // Tuned: don't cut words (longer hangover), don't wait forever (cap silence)
        const int maxMs = 12000;
        const int silenceEndMs = 700;   // was 900 — snappier end-of-speech
        const int minSpeechMs = 280;
        const float startRms = 0.015f;  // slightly more sensitive
        const float silenceRms = 0.010f;
        var frameMsEst = 20;
        var timedOut = false;

        try
        {
            var idleMs = 0;
            while (!ct.IsCancellationRequested && _armed)
            {
                if (!_chunks.TryDequeue(out var chunk))
                {
                    await Task.Delay(20, ct);
                    idleMs += 20;
                    if (!speechStarted && idleMs >= NoSpeechTimeoutMs)
                    {
                        _log.Info($"Микрофон: таймаут {NoSpeechTimeoutMs}ms без речи — возврат в ОЖИДАНИЕ.");
                        timedOut = true;
                        break;
                    }
                    if (speechStarted)
                    {
                        silenceMs += 20;
                        if (silenceMs >= silenceEndMs && speechMs >= minSpeechMs)
                            break;
                    }
                    continue;
                }

                var rms = Rms16(_format!, chunk);
                frameMsEst = Math.Max(10, chunk.Length * 1000 / Math.Max(1, _format!.AverageBytesPerSecond));

                if (!speechStarted)
                {
                    if (rms > startRms)
                    {
                        speechStarted = true;
                        idleMs = 0;
                        silenceMs = 0;
                        pcm.Write(chunk);
                        speechMs += frameMsEst;
                    }
                    else
                    {
                        idleMs += frameMsEst;
                        if (idleMs >= NoSpeechTimeoutMs)
                        {
                            _log.Info($"Микрофон: таймаут {NoSpeechTimeoutMs}ms без речи — возврат в ОЖИДАНИЕ.");
                            timedOut = true;
                            break;
                        }
                    }
                    continue;
                }

                idleMs = 0;
                pcm.Write(chunk);
                speechMs += frameMsEst;
                if (rms < silenceRms) silenceMs += frameMsEst;
                else silenceMs = 0;

                if (silenceMs >= silenceEndMs && speechMs >= minSpeechMs) break;
                if (speechMs >= maxMs) break;
            }

            if (timedOut)
            {
                TimedOut?.Invoke();
                return;
            }

            if (pcm.Length < 1000)
            {
                _log.Info("Микрофон: нет речи — возврат в ОЖИДАНИЕ.");
                TimedOut?.Invoke();
                return;
            }

            // User stopped speaking — critical latency origin
            try { App.Services.Turn.MarkSpeechEnd(); } catch { /* */ }
            SpeechEnded?.Invoke();

            var raw = pcm.ToArray();
            var normalized = OfflineStt.NormalizePcm(raw);
            string? text = null;
            var engine = "";

            var preferOffline = PreferOfflineStt;
            try { preferOffline = _cfg?.Invoke().PreferOfflineStt ?? PreferOfflineStt; } catch { /* */ }

            if (preferOffline)
            {
                try
                {
                    await OfflineStt.EnsureAsync(_log, ct);
                    text = OfflineStt.RecognizePcm16k(normalized, _log);
                    if (!string.IsNullOrWhiteSpace(text))
                        engine = "vosk";
                }
                catch (Exception ex)
                {
                    _log.Info("offline_stt fail: " + ex.Message);
                }
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                _log.Info("Микрофон: распознаю через Gemini…");
                var wav = ToWav(normalized, _format!);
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
            CleanupCapture();
            IsListening = false;
            _armed = false;
        }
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

    static float Rms16(WaveFormat fmt, byte[] chunk)
    {
        if (fmt.BitsPerSample != 16) return 0.05f;
        var n = chunk.Length / 2;
        if (n <= 0) return 0;
        double sum = 0;
        for (var i = 0; i + 1 < chunk.Length; i += 2)
        {
            short s = (short)(chunk[i] | (chunk[i + 1] << 8));
            var f = s / 32768.0;
            sum += f * f;
        }
        return (float)Math.Sqrt(sum / n);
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
    }
}
