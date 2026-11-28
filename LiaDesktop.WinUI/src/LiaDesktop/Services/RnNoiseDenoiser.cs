using RNNoise.NET;

namespace LiaDesktop.Services;

/// <summary>
/// RNNoise (BSD-3 via YellowDogMan.RRNoise.NET MIT wrapper) at 48 kHz.
/// Input/output: 16 kHz mono PCM16 — resampled around the denoiser.
/// </summary>
public sealed class RnNoiseDenoiser : IDisposable
{
    const int Frame48 = 480; // RNNoise frame
    Denoiser? _den;
    readonly object _gate = new();
    bool _ok;

    public bool IsAvailable => _ok;

    public RnNoiseDenoiser(AppLog? log = null)
    {
        try
        {
            _den = new Denoiser();
            _ok = true;
        }
        catch (Exception ex)
        {
            _ok = false;
            log?.Info("rnnoise: unavailable — " + ex.Message);
        }
    }

    /// <summary>Denoise 16 kHz mono PCM16 in-place copy; returns cleaned PCM16 @ 16 kHz.</summary>
    public byte[] ProcessPcm16k(byte[] pcm16k)
    {
        if (!_ok || _den == null || pcm16k.Length < 4)
            return pcm16k;

        lock (_gate)
        {
            // PCM16 → float @16k → upsample 3× → 48k float → RNNoise → downsample → PCM16
            var n16 = pcm16k.Length / 2;
            var f16 = new float[n16];
            for (var i = 0; i < n16; i++)
            {
                short s = (short)(pcm16k[i * 2] | (pcm16k[i * 2 + 1] << 8));
                f16[i] = s / 32768f;
            }

            var f48 = Upsample3(f16);
            // Process in 480-sample frames; pad last
            var pad = (Frame48 - (f48.Length % Frame48)) % Frame48;
            if (pad > 0)
            {
                var padded = new float[f48.Length + pad];
                Array.Copy(f48, padded, f48.Length);
                f48 = padded;
            }

            var frame = new float[Frame48];
            for (var off = 0; off < f48.Length; off += Frame48)
            {
                Array.Copy(f48, off, frame, 0, Frame48);
                _den.Denoise(frame, false);
                Array.Copy(frame, 0, f48, off, Frame48);
            }

            var out16 = Downsample3(f48, n16);
            var dst = new byte[n16 * 2];
            for (var i = 0; i < n16; i++)
            {
                var v = (int)Math.Round(Math.Clamp(out16[i], -1f, 1f) * 32767f);
                dst[i * 2] = (byte)(v & 0xff);
                dst[i * 2 + 1] = (byte)((v >> 8) & 0xff);
            }
            return dst;
        }
    }

    /// <summary>Streaming-friendly: denoise one 16 kHz chunk (any length).</summary>
    public float[] ProcessFloat16k(float[] samples16k)
    {
        if (!_ok || _den == null || samples16k.Length == 0)
            return samples16k;
        lock (_gate)
        {
            var f48 = Upsample3(samples16k);
            var pad = (Frame48 - (f48.Length % Frame48)) % Frame48;
            if (pad > 0)
            {
                var padded = new float[f48.Length + pad];
                Array.Copy(f48, padded, f48.Length);
                f48 = padded;
            }
            var frame = new float[Frame48];
            for (var off = 0; off < f48.Length; off += Frame48)
            {
                Array.Copy(f48, off, frame, 0, Frame48);
                _den.Denoise(frame, false);
                Array.Copy(frame, 0, f48, off, Frame48);
            }
            return Downsample3(f48, samples16k.Length);
        }
    }

    static float[] Upsample3(float[] x)
    {
        var y = new float[x.Length * 3];
        for (var i = 0; i < x.Length; i++)
        {
            var a = x[i];
            var b = i + 1 < x.Length ? x[i + 1] : a;
            y[i * 3] = a;
            y[i * 3 + 1] = a * 0.6667f + b * 0.3333f;
            y[i * 3 + 2] = a * 0.3333f + b * 0.6667f;
        }
        return y;
    }

    static float[] Downsample3(float[] x48, int n16)
    {
        var y = new float[n16];
        for (var i = 0; i < n16; i++)
        {
            var j = i * 3;
            if (j + 2 < x48.Length)
                y[i] = (x48[j] + x48[j + 1] + x48[j + 2]) / 3f;
            else if (j < x48.Length)
                y[i] = x48[j];
        }
        return y;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try { _den?.Dispose(); } catch { /* */ }
            _den = null;
            _ok = false;
        }
    }
}
