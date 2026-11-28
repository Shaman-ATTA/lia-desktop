using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Vortice.DXGI;

namespace LiaDesktop.Services;

/// <summary>Settings → Диагностика: zip logs + perf + sanitized settings + hardware to Desktop.</summary>
public static class DiagReport
{
    public static string WriteDesktopZip(AppServices s, TurnPerf perf, FrameStatsSnapshot? frames)
    {
        var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var name = $"Lia-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        var path = Path.Combine(desk, name);
        var tmp = Path.Combine(Path.GetTempPath(), "lia-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            File.WriteAllText(Path.Combine(tmp, "turn_timings.txt"), FormatTurn(perf), Encoding.UTF8);
            if (frames != null)
                File.WriteAllText(Path.Combine(tmp, "frame_stats.txt"), frames.Format(), Encoding.UTF8);
            try
            {
                if (File.Exists(PerfLog.FilePath))
                    File.Copy(PerfLog.FilePath, Path.Combine(tmp, "perf.log"), true);
            }
            catch { /* */ }

            // Recent daily logs (no secrets beyond redaction already in AppLog)
            try
            {
                var logRoot = AppLog.LogRootOverride
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "LiaDesktop", "logs");
                if (Directory.Exists(logRoot))
                {
                    foreach (var f in Directory.GetFiles(logRoot, "lia-*.log")
                                 .OrderByDescending(File.GetLastWriteTimeUtc).Take(3))
                        File.Copy(f, Path.Combine(tmp, Path.GetFileName(f)), true);
                }
            }
            catch { /* */ }

            var cfg = s.Secrets.Load();
            var sanitized = new
            {
                cfg.Provider,
                ApiKey = string.IsNullOrWhiteSpace(cfg.ApiKey) ? "" : "(set)",
                cfg.Model,
                cfg.VisionModel,
                cfg.TtsVoice,
                cfg.AudioOutputDeviceId,
                cfg.AudioInputDeviceId,
                cfg.WorkspacePath,
                cfg.WakeWordEnabled,
                cfg.WakeWordSensitivity,
                cfg.ConfirmDestructiveActions,
                cfg.AutoCheckUpdates,
                cfg.PreferOfflineStt,
            };
            File.WriteAllText(Path.Combine(tmp, "settings.json"),
                JsonSerializer.Serialize(sanitized, new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);

            File.WriteAllText(Path.Combine(tmp, "hardware.txt"), HardwareInfo(), Encoding.UTF8);

            if (File.Exists(path)) File.Delete(path);
            ZipFile.CreateFromDirectory(tmp, path, CompressionLevel.Optimal, includeBaseDirectory: false);
            s.Log.Info("диагностика: отчёт → " + path);
            return path;
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { /* */ }
        }
    }

    public static string FormatTurn(TurnPerf p) =>
        $"wake_ms={p.WakeMs}\n" +
        $"speech_end_ms={p.SpeechEndMs}\n" +
        $"stt_done_ms={p.SttDoneMs}\n" +
        $"first_token_ms={p.FirstTokenMs}\n" +
        $"text_ready_ms={p.TextReadyMs}\n" +
        $"first_audio_ms={p.FirstAudioMs}\n" +
        $"playback_ms={p.PlaybackMs}\n" +
        $"speech_end_to_playback_ms={p.SpeechEndToPlaybackMs}\n" +
        $"stt_engine={p.SttEngine}\n" +
        $"transcript={p.LastTranscript}\n";

    static string HardwareInfo()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"os={Environment.OSVersion}");
        sb.AppendLine($"64bit={Environment.Is64BitProcess}");
        sb.AppendLine($"cpus={Environment.ProcessorCount}");
        sb.AppendLine($"ver={Assembly.GetExecutingAssembly().GetName().Version}");
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    var d = adapter.Description1;
                    sb.AppendLine($"gpu[{i}]={d.Description.TrimEnd('\0')} flags={d.Flags} dedicated={d.DedicatedVideoMemory / (1024 * 1024)}MB");
                }
            }
        }
        catch (Exception ex) { sb.AppendLine("gpu: " + ex.Message); }
        try
        {
            sb.AppendLine($"on_battery={SystemTelemetry.IsOnBattery()}");
            sb.AppendLine($"vosk_ready={VoskModelStore.IsReady()}");
        }
        catch { /* */ }
        return sb.ToString();
    }
}

public sealed class FrameStatsSnapshot
{
    public string Mode { get; init; } = "";
    public double TargetMs { get; init; }
    public int Samples { get; init; }
    public double P50 { get; init; }
    public double P99 { get; init; }
    public double Max { get; init; }
    public int HitchesOver100 { get; init; }

    public string Format() =>
        $"mode={Mode} target_ms={TargetMs:F1} n={Samples} p50={P50:F1} p99={P99:F1} max={Max:F1} hitches_gt_100ms={HitchesOver100}";
}
