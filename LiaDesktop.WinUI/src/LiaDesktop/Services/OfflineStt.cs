using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vosk;

namespace LiaDesktop.Services;

/// <summary>
/// Full-vocabulary offline RU STT via vosk-model-small-ru (same model as wake word).
/// Preferred fast path before Gemini STT fallback.
/// </summary>
public static class OfflineStt
{
    static readonly object Gate = new();
    static Model? _model;
    static string? _modelPath;

    public static bool IsReady()
    {
        lock (Gate) return _model != null || VoskModelStore.IsReady();
    }

    public static async Task EnsureAsync(AppLog log, CancellationToken ct = default)
    {
        if (_model != null) return;
        var path = await VoskModelStore.EnsureAsync(log, null, ct);
        lock (Gate)
        {
            if (_model != null) return;
            Vosk.Vosk.SetLogLevel(-1);
            _model = new Model(path);
            _modelPath = path;
            log.Info("offline_stt: vosk full-vocab ready");
        }
    }

    /// <summary>Recognize 16 kHz mono PCM16. Returns empty on failure.</summary>
    public static string RecognizePcm16k(byte[] pcm, AppLog? log = null)
    {
        Model? model;
        lock (Gate) model = _model;
        if (model == null)
        {
            if (!VoskModelStore.IsReady()) return "";
            try
            {
                lock (Gate)
                {
                    if (_model == null)
                    {
                        Vosk.Vosk.SetLogLevel(-1);
                        _model = new Model(VoskModelStore.ModelPath());
                        _modelPath = VoskModelStore.ModelPath();
                    }
                    model = _model;
                }
            }
            catch (Exception ex)
            {
                log?.Info("offline_stt: model load fail — " + ex.Message);
                return "";
            }
        }

        try
        {
            pcm = NormalizePcm(pcm);
            using var rec = new VoskRecognizer(model!, 16000.0f);
            const int step = 8000; // 250 ms @ 16k mono 16-bit
            for (var i = 0; i < pcm.Length; i += step)
            {
                var n = Math.Min(step, pcm.Length - i);
                if (n <= 0) break;
                var slice = new byte[n];
                Buffer.BlockCopy(pcm, i, slice, 0, n);
                rec.AcceptWaveform(slice, n);
            }
            var json = rec.FinalResult();
            return ExtractText(json);
        }
        catch (Exception ex)
        {
            log?.Info("offline_stt: " + ex.Message);
            return "";
        }
    }

    public static string RecognizeWav(byte[] wav, AppLog? log = null)
    {
        if (!TryStripWav(wav, out var pcm, out var rate, out var ch, out var bits))
            return "";
        if (bits != 16) return "";
        if (rate != 16000 || ch != 1)
            pcm = ResampleTo16kMono(pcm, rate, ch);
        return RecognizePcm16k(pcm, log);
    }

    static string ExtractText(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("text", out var t))
                return (t.GetString() ?? "").Trim();
        }
        catch { /* */ }
        var m = Regex.Match(json, "\"text\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? Regex.Unescape(m.Groups[1].Value).Trim() : "";
    }

    /// <summary>Peak-normalize toward ~-6 dBFS (AGC).</summary>
    public static byte[] NormalizePcm(byte[] pcm)
    {
        if (pcm.Length < 4) return pcm;
        short peak = 1;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            var a = Math.Abs(s);
            if (a > peak) peak = (short)a;
        }
        // Target ~0.5 * 32767
        var gain = Math.Clamp(16000.0 / peak, 1.0, 12.0);
        if (gain < 1.05) return pcm;
        var dst = new byte[pcm.Length];
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            var v = (int)Math.Round(s * gain);
            v = Math.Clamp(v, short.MinValue, short.MaxValue);
            dst[i] = (byte)(v & 0xff);
            dst[i + 1] = (byte)((v >> 8) & 0xff);
        }
        return dst;
    }

    /// <summary>Mix white noise at ~snrDb against peak speech energy.</summary>
    public static byte[] AddNoise(byte[] pcm, double snrDb, int seed = 33)
    {
        if (pcm.Length < 4) return pcm;
        double speechPow = 0;
        var n = pcm.Length / 2;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            var f = s / 32768.0;
            speechPow += f * f;
        }
        speechPow /= Math.Max(1, n);
        if (speechPow < 1e-8) speechPow = 1e-4;
        var noisePow = speechPow / Math.Pow(10, snrDb / 10.0);
        var noiseAmp = Math.Sqrt(noisePow);
        var rng = new Random(seed);
        var dst = new byte[pcm.Length];
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            var noise = (rng.NextDouble() * 2 - 1) * noiseAmp * 32768.0;
            var v = (int)Math.Round(s + noise);
            v = Math.Clamp(v, short.MinValue, short.MaxValue);
            dst[i] = (byte)(v & 0xff);
            dst[i + 1] = (byte)((v >> 8) & 0xff);
        }
        return dst;
    }

    /// <summary>Attenuate to quiet level (~-20 dBFS peak).</summary>
    public static byte[] Quiet(byte[] pcm, double peakTarget = 0.1)
    {
        if (pcm.Length < 4) return pcm;
        short peak = 1;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            var a = Math.Abs(s);
            if (a > peak) peak = (short)a;
        }
        var gain = (peakTarget * 32767.0) / peak;
        if (gain >= 0.99) return pcm;
        var dst = new byte[pcm.Length];
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(pcm[i] | (pcm[i + 1] << 8));
            var v = (int)Math.Round(s * gain);
            v = Math.Clamp(v, short.MinValue, short.MaxValue);
            dst[i] = (byte)(v & 0xff);
            dst[i + 1] = (byte)((v >> 8) & 0xff);
        }
        return dst;
    }

    public static bool TryStripWav(byte[] wav, out byte[] pcm, out int rate, out int channels, out int bits)
    {
        pcm = Array.Empty<byte>();
        rate = channels = bits = 0;
        if (wav.Length < 44) return false;
        if (Encoding.ASCII.GetString(wav, 0, 4) != "RIFF") return false;
        rate = BitConverter.ToInt32(wav, 24);
        channels = BitConverter.ToInt16(wav, 22);
        bits = BitConverter.ToInt16(wav, 34);
        var dataOff = 12;
        while (dataOff + 8 < wav.Length)
        {
            var id = Encoding.ASCII.GetString(wav, dataOff, 4);
            var sz = BitConverter.ToInt32(wav, dataOff + 4);
            if (id == "data")
            {
                var start = dataOff + 8;
                var len = Math.Min(sz, wav.Length - start);
                pcm = new byte[len];
                Buffer.BlockCopy(wav, start, pcm, 0, len);
                return true;
            }
            dataOff += 8 + sz;
        }
        return false;
    }

    public static byte[] ResampleTo16kMono(byte[] pcm, int rate, int channels)
    {
        if (rate == 16000 && channels == 1) return pcm;
        var srcSamples = pcm.Length / 2 / Math.Max(1, channels);
        var dstSamples = (int)(srcSamples * (16000.0 / rate));
        var dst = new byte[dstSamples * 2];
        for (var i = 0; i < dstSamples; i++)
        {
            var srcPos = i * (rate / 16000.0);
            var idx = (int)srcPos;
            if (idx >= srcSamples) idx = srcSamples - 1;
            var off = idx * channels * 2;
            short s = (short)(pcm[off] | (pcm[off + 1] << 8));
            if (channels >= 2 && off + 3 < pcm.Length)
            {
                short s2 = (short)(pcm[off + 2] | (pcm[off + 3] << 8));
                s = (short)((s + s2) / 2);
            }
            dst[i * 2] = (byte)(s & 0xff);
            dst[i * 2 + 1] = (byte)((s >> 8) & 0xff);
        }
        return dst;
    }

    /// <summary>Simple word-error-rate (token edit distance / ref tokens).</summary>
    public static double Wer(string reference, string hypothesis)
    {
        var r = Tokenize(reference);
        var h = Tokenize(hypothesis);
        if (r.Count == 0) return h.Count == 0 ? 0 : 1;
        var dist = EditDistance(r, h);
        return (double)dist / r.Count;
    }

    static List<string> Tokenize(string s)
    {
        s = (s ?? "").ToLowerInvariant();
        s = Regex.Replace(s, @"[^\p{L}\p{N}\s]+", " ");
        return s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    static int EditDistance(List<string> a, List<string> b)
    {
        var n = a.Count;
        var m = b.Count;
        var dp = new int[n + 1, m + 1];
        for (var i = 0; i <= n; i++) dp[i, 0] = i;
        for (var j = 0; j <= m; j++) dp[0, j] = j;
        for (var i = 1; i <= n; i++)
        for (var j = 1; j <= m; j++)
        {
            var cost = a[i - 1] == b[j - 1] ? 0 : 1;
            dp[i, j] = Math.Min(
                Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1),
                dp[i - 1, j - 1] + cost);
        }
        return dp[n, m];
    }
}
