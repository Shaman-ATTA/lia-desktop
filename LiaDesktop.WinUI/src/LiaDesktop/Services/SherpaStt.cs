using SherpaOnnx;

namespace LiaDesktop.Services;

/// <summary>
/// Primary offline RU STT: GigaAM v3 CTC via sherpa-onnx (Apache-2.0) + Silero VAD.
/// Non-streaming model; VAD segments enable near-realtime utterance decode.
/// </summary>
public sealed class SherpaStt : IDisposable
{
    readonly object _gate = new();
    OfflineRecognizer? _rec;
    VadModelConfig _vadCfg;
    bool _vadCfgReady;
    AppLog? _log;
    bool _ready;

    public bool IsReady => _ready;

    public async Task EnsureAsync(AppLog log, CancellationToken ct = default)
    {
        _log = log;
        await SherpaModelStore.EnsureAsync(log, ct);
        lock (_gate)
        {
            if (_ready && _rec != null) return;
            try { _rec?.Dispose(); } catch { /* */ }

            // OfflineRecognizerConfig / OfflineModelConfig / NeMoCtc are structs —
            // build via nested object initializers (field assignment).
            var cfg = new OfflineRecognizerConfig
            {
                DecodingMethod = "greedy_search",
                ModelConfig = new OfflineModelConfig
                {
                    Tokens = SherpaModelStore.TokensPath(),
                    NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 2),
                    Provider = "cpu",
                    Debug = 0,
                    NeMoCtc = new OfflineNemoEncDecCtcModelConfig
                    {
                        Model = SherpaModelStore.ModelPath(),
                    },
                },
            };
            _rec = new OfflineRecognizer(cfg);

            _vadCfg = new VadModelConfig
            {
                SileroVad = new SileroVadModelConfig
                {
                    Model = SherpaModelStore.SileroVadPath(),
                    Threshold = 0.45f,
                    MinSilenceDuration = 0.55f,
                    MinSpeechDuration = 0.25f,
                    MaxSpeechDuration = 12.0f,
                    WindowSize = 512,
                },
                SampleRate = 16000,
                NumThreads = 1,
                Provider = "cpu",
                Debug = 0,
            };
            _vadCfgReady = true;
            _ready = true;
            log.Info("sherpa_stt: GigaAM v3 + Silero VAD ready");
        }
    }

    public VoiceActivityDetector CreateVad(float bufferSizeInSeconds = 60f)
    {
        if (!_vadCfgReady) throw new InvalidOperationException("sherpa not ready");
        return new VoiceActivityDetector(_vadCfg, bufferSizeInSeconds);
    }

    /// <summary>Recognize float32 mono @ 16 kHz (already denoised).</summary>
    public string RecognizeFloat16k(float[] samples)
    {
        if (!_ready || _rec == null || samples.Length < 1600) return "";
        lock (_gate)
        {
            try
            {
                using var stream = _rec.CreateStream();
                stream.AcceptWaveform(16000, samples);
                _rec.Decode(stream);
                return (stream.Result?.Text ?? "").Trim();
            }
            catch (Exception ex)
            {
                _log?.Info("sherpa_stt: " + ex.Message);
                return "";
            }
        }
    }

    public string RecognizePcm16k(byte[] pcm)
    {
        if (pcm.Length < 4) return "";
        var n = pcm.Length / 2;
        var f = new float[n];
        for (var i = 0; i < n; i++)
        {
            short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
            f[i] = s / 32768f;
        }
        return RecognizeFloat16k(f);
    }

    /// <summary>Run Silero VAD over full buffer; concatenate speech segments; recognize.</summary>
    public string RecognizeWithVad(float[] samples16k)
    {
        if (!_ready || samples16k.Length < 512) return RecognizeFloat16k(samples16k);
        try
        {
            using var vad = CreateVad();
            var win = _vadCfg.SileroVad.WindowSize;
            if (win <= 0) win = 512;
            var frame = new float[win];
            for (var i = 0; i + win <= samples16k.Length; i += win)
            {
                Array.Copy(samples16k, i, frame, 0, win);
                vad.AcceptWaveform(frame);
            }
            vad.Flush();
            var parts = new List<float>();
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                if (seg.Samples is { Length: > 0 })
                    parts.AddRange(seg.Samples);
                vad.Pop();
            }
            if (parts.Count < 1600) return RecognizeFloat16k(samples16k);
            return RecognizeFloat16k(parts.ToArray());
        }
        catch (Exception ex)
        {
            _log?.Info("sherpa vad+stt: " + ex.Message);
            return RecognizeFloat16k(samples16k);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try { _rec?.Dispose(); } catch { /* */ }
            _rec = null;
            _ready = false;
            _vadCfgReady = false;
        }
    }
}
