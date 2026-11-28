using LiaDesktop;
using System.Diagnostics;
using System.Text;

namespace LiaDesktop.Services;

/// <summary>
/// Per-turn wall-clock marks: wake → speech end (VAD) → STT → first LLM token → text ready → first TTS byte → playback.
/// Critical UX metric: <see cref="SpeechEndToPlaybackMs"/> (audible reply after user stops speaking).
/// </summary>
public sealed class TurnPerf
{
    readonly object _gate = new();
    long _origin; // Stopwatch ticks; prefer speech-end once known

    public long? WakeTs { get; private set; }
    public long? SpeechEndTs { get; private set; }
    public long? SttDoneTs { get; private set; }
    public long? FirstTokenTs { get; private set; }
    public long? TextReadyTs { get; private set; }
    public long? TtsConnectTs { get; private set; }
    public long? FirstAudioTs { get; private set; }
    public long? PlaybackTs { get; private set; }
    public string? LastTranscript { get; private set; }
    public string SttEngine { get; private set; } = "";

    public int WakeMs => Ms(WakeTs);
    public int SpeechEndMs => Ms(SpeechEndTs);
    public int SttDoneMs => Ms(SttDoneTs);
    public int FirstTokenMs => Ms(FirstTokenTs);
    public int TextReadyMs => Ms(TextReadyTs);
    public int TtsConnectMs => Ms(TtsConnectTs);
    public int FirstAudioMs => Ms(FirstAudioTs);
    public int PlaybackMs => Ms(PlaybackTs);

    /// <summary>Speech-end → playback start; -1 if incomplete.</summary>
    public int SpeechEndToPlaybackMs
    {
        get
        {
            lock (_gate)
            {
                if (SpeechEndTs is not long a || PlaybackTs is not long b) return -1;
                return (int)Stopwatch.GetElapsedTime(a, b).TotalMilliseconds;
            }
        }
    }

    public void Reset(string reason = "")
    {
        lock (_gate)
        {
            WakeTs = SpeechEndTs = SttDoneTs = FirstTokenTs = TextReadyTs = TtsConnectTs = FirstAudioTs = PlaybackTs = null;
            LastTranscript = null;
            SttEngine = "";
            _origin = Stopwatch.GetTimestamp();
        }
        if (!string.IsNullOrEmpty(reason))
            PerfLog.Line($"turn reset ({reason})");
    }

    public void MarkWake()
    {
        lock (_gate)
        {
            Reset();
            WakeTs = Stopwatch.GetTimestamp();
            _origin = WakeTs.Value;
        }
        LogMark("t_wake");
    }

    public void MarkSpeechEnd()
    {
        long ts;
        lock (_gate)
        {
            if (SpeechEndTs != null) return;
            SpeechEndTs = Stopwatch.GetTimestamp();
            ts = SpeechEndTs.Value;
            _origin = ts; // critical path origin = end of user speech
        }
        LogMark("t_speech_end", ts);
    }

    public void MarkSttDone(string transcript, string engine)
    {
        long ts;
        lock (_gate)
        {
            SttDoneTs = Stopwatch.GetTimestamp();
            ts = SttDoneTs.Value;
            LastTranscript = transcript;
            SttEngine = engine;
        }
        LogMark("t_stt_done", ts, $"engine={engine} text=\"{Collapse(transcript)}\"");
    }

    public void MarkFirstToken()
    {
        long ts;
        lock (_gate)
        {
            if (FirstTokenTs != null) return;
            FirstTokenTs = Stopwatch.GetTimestamp();
            ts = FirstTokenTs.Value;
        }
        LogMark("t_first_llm_token", ts);
    }

    public void MarkTextReady()
    {
        long ts;
        lock (_gate)
        {
            if (TextReadyTs != null) return;
            TextReadyTs = Stopwatch.GetTimestamp();
            ts = TextReadyTs.Value;
            FirstTokenTs ??= TextReadyTs; // non-streaming: first token ≈ full text
        }
        LogMark("t_text_ready", ts);
    }

    public void MarkTtsConnect()
    {
        long ts;
        lock (_gate)
        {
            if (TtsConnectTs != null) return;
            TtsConnectTs = Stopwatch.GetTimestamp();
            ts = TtsConnectTs.Value;
        }
        LogMark("t_tts_connect", ts);
    }

    /// <summary>
    /// Stamp TTS connect + first-byte using offsets from speech-end (ms), so order stays
    /// correct even when marks are applied after SpeakToFile returns.
    /// </summary>
    public void MarkTtsTimingsFromSpeechEnd(int connectMs, int firstByteMs)
    {
        lock (_gate)
        {
            var origin = SpeechEndTs ?? WakeTs ?? _origin;
            if (origin <= 0) origin = Stopwatch.GetTimestamp();
            if (TtsConnectTs == null && connectMs >= 0)
                TtsConnectTs = origin + (long)(connectMs * (Stopwatch.Frequency / 1000.0));
            if (FirstAudioTs == null && firstByteMs >= 0)
                FirstAudioTs = origin + (long)(firstByteMs * (Stopwatch.Frequency / 1000.0));
        }
        if (connectMs >= 0) LogMark("t_tts_connect", TtsConnectTs);
        if (firstByteMs >= 0)
        {
            LogMark("t_first_byte", FirstAudioTs);
            LogMark("t_first_audio_byte", FirstAudioTs);
        }
    }

    public void MarkFirstAudio()
    {
        long ts;
        lock (_gate)
        {
            if (FirstAudioTs != null) return;
            FirstAudioTs = Stopwatch.GetTimestamp();
            ts = FirstAudioTs.Value;
        }
        LogMark("t_first_byte", ts);
        LogMark("t_first_audio_byte", ts);
    }

    public void MarkPlaybackStart()
    {
        long ts;
        lock (_gate)
        {
            if (PlaybackTs != null) return;
            PlaybackTs = Stopwatch.GetTimestamp();
            ts = PlaybackTs.Value;
        }
        LogMark("t_playback_start", ts);
        FlushSummary();
    }

    /// <summary>Stopwatch origin for StreamingTts relative marks (speech-end if set).</summary>
    public long OriginTimestamp
    {
        get { lock (_gate) return _origin > 0 ? _origin : Stopwatch.GetTimestamp(); }
    }

    void LogMark(string name, long? ts = null, string? extra = null)
    {
        var ms = ts is long t ? MsFromOrigin(t) : -1;
        var line = extra == null ? $"{name}={ms}ms" : $"{name}={ms}ms {extra}";
        try { App.Services?.Log.Info(line); } catch { /* boot */ }
        PerfLog.Line(line);
    }

    void FlushSummary()
    {
        var sb = new StringBuilder();
        sb.Append("turn_perf");
        sb.Append($" wake={WakeMs}");
        sb.Append($" speech_end={SpeechEndMs}");
        sb.Append($" stt={SttDoneMs}");
        sb.Append($" first_token={FirstTokenMs}");
        sb.Append($" text_ready={TextReadyMs}");
        sb.Append($" t_tts_connect={TtsConnectMs}");
        sb.Append($" t_first_byte={FirstAudioMs}");
        sb.Append($" first_audio={FirstAudioMs}");
        sb.Append($" playback={PlaybackMs}");
        sb.Append($" speech_end_to_playback={SpeechEndToPlaybackMs}ms");
        if (!string.IsNullOrEmpty(SttEngine)) sb.Append($" stt_engine={SttEngine}");
        var line = sb.ToString();
        try { App.Services?.Log.Info(line); } catch { /* */ }
        PerfLog.Line(line);
    }

    int Ms(long? mark)
    {
        if (mark is not long t) return -1;
        return MsFromOrigin(t);
    }

    int MsFromOrigin(long mark)
    {
        lock (_gate)
        {
            var origin = SpeechEndTs ?? WakeTs ?? _origin;
            if (origin <= 0) return -1;
            return (int)Stopwatch.GetElapsedTime(origin, mark).TotalMilliseconds;
        }
    }

    static string Collapse(string s)
    {
        s = s.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return s.Length <= 80 ? s : s[..80] + "…";
    }
}

/// <summary>Append-only perf.log under LocalAppData\LiaDesktop\logs (or override).</summary>
public static class PerfLog
{
    static readonly object Gate = new();
    static string? _path;

    public static string? PathOverride { get; set; }

    public static string FilePath
    {
        get
        {
            if (!string.IsNullOrEmpty(PathOverride)) return PathOverride!;
            if (_path != null) return _path;
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LiaDesktop", "logs");
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, "perf.log");
            return _path;
        }
    }

    public static void Line(string line)
    {
        try
        {
            var row = $"{DateTime.UtcNow:O} {line}";
            lock (Gate)
            {
                File.AppendAllText(FilePath, row + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch { /* never throw from perf */ }
    }
}
