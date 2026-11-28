using System.Net.Http;
using System.Security.Cryptography;
using LiaDesktop;

namespace LiaDesktop.Services;

/// <summary>
/// First-run download of GigaAM v3 (MIT) + Silero VAD (MIT) for sherpa-onnx.
/// SHA256 verified. Progress via <see cref="Progress"/> for HUD.
/// </summary>
public static class SherpaModelStore
{
    public const string GigaAmFolder = "sherpa-onnx-nemo-ctc-giga-am-v3-russian-2025-12-16";
    public const string GigaAmArchiveUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-ctc-giga-am-v3-russian-2025-12-16.tar.bz2";
    public const string GigaAmArchiveSha256 =
        "e1291d704460cab4a01716081170c86c12f6b15338a1534f71cc5956922adb52";
    public const string GigaAmModelSha256 =
        "f86ebfa0429ced91be6054fc344827e9c6c2572f3c318416cd974b06f66437ec";
    public const string GigaAmTokensSha256 =
        "17cc514451bcceac9c280068c71502f8448f99e9fb1456b8d0761651fd0392f2";

    public const string SileroVadUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx";
    public const string SileroVadSha256 =
        "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6";

    /// <summary>Selftest/CI: parent dir containing GigaAM folder + silero_vad.onnx.</summary>
    public static string? RootOverride { get; set; }

    public static event Action<string, double>? Progress; // message, 0..1

    public static string DefaultRoot() =>
        !string.IsNullOrWhiteSpace(RootOverride)
            ? RootOverride!
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LiaDesktop", "sherpa");

    public static string GigaAmDir() => Path.Combine(DefaultRoot(), GigaAmFolder);
    public static string ModelPath() => Path.Combine(GigaAmDir(), "model.int8.onnx");
    public static string TokensPath() => Path.Combine(GigaAmDir(), "tokens.txt");
    public static string SileroVadPath() => Path.Combine(DefaultRoot(), "silero_vad.onnx");

    public static bool IsReady() =>
        File.Exists(ModelPath()) && File.Exists(TokensPath()) && File.Exists(SileroVadPath());

    public static void ApplyEnvOverride()
    {
        var env = Environment.GetEnvironmentVariable("LIA_SHERPA_MODEL");
        if (string.IsNullOrWhiteSpace(env)) return;
        env = env.Trim().Trim('"');
        // env may be: sherpa root, or the GigaAM folder itself
        if (File.Exists(Path.Combine(env, "model.int8.onnx")) &&
            Path.GetFileName(env) == GigaAmFolder)
        {
            RootOverride = Path.GetDirectoryName(env);
            return;
        }
        if (Directory.Exists(Path.Combine(env, GigaAmFolder)))
        {
            RootOverride = env;
            return;
        }
        if (File.Exists(Path.Combine(env, "model.int8.onnx")))
            RootOverride = Path.GetDirectoryName(env);
    }

    public static async Task EnsureAsync(AppLog log, CancellationToken ct = default)
    {
        ApplyEnvOverride();
        if (IsReady() && VerifyLocal(log)) return;

        var root = DefaultRoot();
        Directory.CreateDirectory(root);

        if (!File.Exists(SileroVadPath()) || !VerifyFile(SileroVadPath(), SileroVadSha256))
        {
            Report("Silero VAD…", 0.02);
            await DownloadFileAsync(SileroVadUrl, SileroVadPath() + ".part", SileroVadSha256, 0.02, 0.12, log, ct);
            ReplaceFile(SileroVadPath() + ".part", SileroVadPath());
        }

        if (!File.Exists(ModelPath()) || !VerifyFile(ModelPath(), GigaAmModelSha256) ||
            !File.Exists(TokensPath()) || !VerifyFile(TokensPath(), GigaAmTokensSha256))
        {
            Report("GigaAM v3…", 0.15);
            var archive = Path.Combine(root, GigaAmFolder + ".tar.bz2");
            await DownloadFileAsync(GigaAmArchiveUrl, archive + ".part", GigaAmArchiveSha256, 0.15, 0.85, log, ct);
            ReplaceFile(archive + ".part", archive);
            Report("Распаковка GigaAM…", 0.88);
            await Task.Run(() => ExtractTarBz2(archive, root), ct);
            try { File.Delete(archive); } catch { /* */ }
            if (!VerifyFile(ModelPath(), GigaAmModelSha256) || !VerifyFile(TokensPath(), GigaAmTokensSha256))
                throw new InvalidOperationException("GigaAM extract SHA mismatch");
        }

        Report("STT готов", 1.0);
        log.Info($"sherpa models ready root={root}");
    }

    static bool VerifyLocal(AppLog log)
    {
        try
        {
            if (!VerifyFile(ModelPath(), GigaAmModelSha256) ||
                !VerifyFile(TokensPath(), GigaAmTokensSha256) ||
                !VerifyFile(SileroVadPath(), SileroVadSha256))
            {
                log.Info("sherpa: local SHA mismatch — re-download");
                return false;
            }
            return true;
        }
        catch { return false; }
    }

    static async Task DownloadFileAsync(
        string url, string destPart, string expectSha,
        double p0, double p1, AppLog log, CancellationToken ct)
    {
        log.Info("sherpa download: " + url);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LiaDesktop/" + AppVersion.Display);
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(destPart);
        var buf = new byte[256 * 1024];
        long read = 0;
        int n;
        var lastReport = DateTime.UtcNow;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            read += n;
            if ((DateTime.UtcNow - lastReport).TotalMilliseconds > 200)
            {
                lastReport = DateTime.UtcNow;
                var frac = total > 0 ? (double)read / total : 0.5;
                Report($"Загрузка STT {(total > 0 ? $"{read / 1e6:0.0}/{total / 1e6:0.0} МБ" : $"{read / 1e6:0.0} МБ")}",
                    p0 + (p1 - p0) * frac);
            }
        }
        await dst.FlushAsync(ct);
        dst.Close();
        if (!VerifyFile(destPart, expectSha))
        {
            try { File.Delete(destPart); } catch { /* */ }
            throw new InvalidOperationException("SHA256 mismatch for " + url);
        }
    }

    static void ExtractTarBz2(string archive, string destRoot)
    {
        // Prefer tar.exe on Windows runners; fallback: SharpCompress not available — use Process.
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "tar",
            Arguments = $"-xjf \"{archive}\" -C \"{destRoot}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)
                      ?? throw new InvalidOperationException("tar not found");
        p.WaitForExit(600_000);
        if (p.ExitCode != 0)
            throw new InvalidOperationException("tar extract failed: " + p.StandardError.ReadToEnd());
    }

    static void ReplaceFile(string part, string final)
    {
        if (File.Exists(final)) File.Delete(final);
        File.Move(part, final);
    }

    static bool VerifyFile(string path, string expectHex)
    {
        if (!File.Exists(path)) return false;
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return hex == expectHex.ToLowerInvariant();
    }

    static void Report(string msg, double p) => Progress?.Invoke(msg, Math.Clamp(p, 0, 1));
}
