using System.Diagnostics;

namespace LiaDesktop.Services;

/// <summary>One TTS backend. Arbiter abandons waiting after a timeout — never cancel mid-synth
/// for WinRT/SAPI (crash risk). Edge may treat cancel as "close the socket".</summary>
public interface ITtsSynthEngine
{
    /// <summary>Stable id: <c>edge-ws</c>, <c>sapi</c>, or <c>fallback-wav</c>.</summary>
    string Name { get; }

    Task<string?> SynthesizeAsync(string text, CancellationToken cancelBestEffort);
}

/// <summary>Playable = decoded, non-empty, audible enough to ship to the speaker.</summary>
public interface ITtsPlayableCheck
{
    bool IsPlayable(string? path);
}

public sealed class TtsArbiterOptions
{
    /// <summary>Edge must produce a playable file by this mark to remain the played voice.</summary>
    public int EdgePlayableDeadlineMs { get; init; } = 1000;

    /// <summary>Stop waiting on Edge after this (abandon; do not block backup).</summary>
    public int EdgeAbandonMs { get; init; } = 2000;

    /// <summary>Defer backup synth so fast Edge never contends for offline engines.</summary>
    public int BackupDeferMs { get; init; } = 550;

    /// <summary>Max wait for backup after it is allowed to start.</summary>
    public int BackupAbandonMs { get; init; } = 4500;

    /// <summary>Max wait for STA System.Speech / COM.</summary>
    public int StaAbandonMs { get; init; } = 6000;

    /// <summary>Hard ceiling for the whole arbitration (fallback fires at or before this).</summary>
    public int OverallBudgetMs { get; init; } = 2800;

    /// <summary>
    /// When true (default), last resort is a pre-rendered beep. When false (answer synth),
    /// return <c>engine=none</c> / null path so the caller can play «Секунду...» filler and
    /// keep waiting / retry — never substitute a beep for real answer text.
    /// </summary>
    public bool AllowBeepFallback { get; init; } = true;

    /// <summary>
    /// When true, cancel the Edge attempt at the playable deadline. Answer mode sets false so
    /// a late neural file can still be stashed and played after a filler phrase.
    /// </summary>
    public bool CancelEdgeOnDeadline { get; init; } = true;
}

public sealed class TtsArbiterResult
{
    public string? Path { get; init; }
    public required string Engine { get; init; }
    public int ConnectMs { get; init; }
    public int FirstByteMs { get; init; }
    public required string PhaseLog { get; init; }
}

/// <summary>
/// Explicit single-owner TTS arbitration. No shared mutable "first byte" flags across tasks —
/// the owner loop alone decides what PLAYS.
/// <list type="number">
/// <item>Edge is primary: if playable by deadline → play Edge.</item>
/// <item>Else play backup (WinRT) if playable within its abandon window.</item>
/// <item>Else play STA (System.Speech/COM) if available.</item>
/// <item>Else play pre-rendered fallback WAV — a turn must never end with no audio.</item>
/// </list>
/// Hung engines are abandoned (stop awaiting); synth work is not cancelled mid-flight for offline
/// backends. Edge cancel is best-effort socket teardown only.
/// </summary>
public sealed class TtsArbiter
{
    public enum Phase
    {
        RaceEdge,
        TakeBackup,
        TakeSta,
        TakeFallback,
        Done,
    }

    readonly ITtsSynthEngine _edge;
    readonly ITtsSynthEngine _backup;
    readonly ITtsSynthEngine? _sta;
    readonly Func<string> _fallbackWav;
    readonly ITtsPlayableCheck _playable;
    readonly TtsArbiterOptions _opt;
    readonly Action<string> _log;

    public TtsArbiter(
        ITtsSynthEngine edge,
        ITtsSynthEngine backup,
        ITtsSynthEngine? sta,
        Func<string> fallbackWav,
        ITtsPlayableCheck playable,
        TtsArbiterOptions? options = null,
        Action<string>? log = null)
    {
        _edge = edge;
        _backup = backup;
        _sta = sta;
        _fallbackWav = fallbackWav;
        _playable = playable;
        _opt = options ?? new TtsArbiterOptions();
        _log = log ?? (_ => { });
    }

    public async Task<TtsArbiterResult> RunAsync(string text, CancellationToken ct = default)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) text = "…";

        var sw = Stopwatch.StartNew();
        var phases = new List<string>();
        var phase = Phase.RaceEdge;

        using var edgeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var edgeTask = SafeSynth(_edge, text, edgeCts.Token);

        // Backup: defer, then synth with uncancellable token (abandon wait only).
        var backupTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_opt.BackupDeferMs, CancellationToken.None);
                // If Edge already finished playable before we start, still synth — owner discards.
                return await SafeSynth(_backup, text, CancellationToken.None);
            }
            catch
            {
                return (string?)null;
            }
        });

        string? chosenPath = null;
        string chosenEngine = "fallback-wav";
        int firstByteMs = -1;
        string? lateEdgePath = null;

        while (phase != Phase.Done)
        {
            ct.ThrowIfCancellationRequested();
            var elapsed = (int)sw.ElapsedMilliseconds;

            switch (phase)
            {
                case Phase.RaceEdge:
                {
                    phases.Add($"RaceEdge@{elapsed}");
                    var deadlineAt = _opt.EdgePlayableDeadlineMs;
                    var abandonAt = Math.Min(_opt.EdgeAbandonMs, _opt.OverallBudgetMs);

                    while (true)
                    {
                        elapsed = (int)sw.ElapsedMilliseconds;
                        if (edgeTask.IsCompleted)
                        {
                            var path = await edgeTask;
                            if (_playable.IsPlayable(path) && elapsed <= deadlineAt)
                            {
                                chosenPath = path!;
                                chosenEngine = _edge.Name;
                                firstByteMs = elapsed;
                                phases.Add($"EdgePlayable@{elapsed}");
                                DiscardLater(backupTask);
                                phase = Phase.Done;
                                break;
                            }
                            if (_playable.IsPlayable(path))
                            {
                                lateEdgePath = path;
                                phases.Add($"EdgeLate@{elapsed}");
                            }
                            else
                            {
                                phases.Add($"EdgeUnplayable@{elapsed}");
                                try { if (path != null) File.Delete(path); } catch { /* */ }
                            }
                            try { edgeCts.Cancel(); } catch { /* */ }
                            phase = Phase.TakeBackup;
                            break;
                        }

                        if (elapsed >= deadlineAt)
                        {
                            phases.Add($"EdgeDeadline@{elapsed}");
                            if (_opt.CancelEdgeOnDeadline)
                            {
                                try { edgeCts.Cancel(); } catch { /* */ }
                            }
                            // Stash late playable Edge (answer mode keeps the socket alive).
                            _ = edgeTask.ContinueWith(t =>
                            {
                                try
                                {
                                    if (t.Status == TaskStatus.RanToCompletion
                                        && _playable.IsPlayable(t.Result))
                                        lateEdgePath = t.Result;
                                    else if (t.Status == TaskStatus.RanToCompletion
                                             && !string.IsNullOrEmpty(t.Result)
                                             && _opt.CancelEdgeOnDeadline)
                                        File.Delete(t.Result!);
                                }
                                catch { /* */ }
                            }, TaskContinuationOptions.None);
                            phase = Phase.TakeBackup;
                            break;
                        }

                        if (elapsed >= abandonAt)
                        {
                            phases.Add($"EdgeAbandon@{elapsed}");
                            try { edgeCts.Cancel(); } catch { /* */ }
                            DiscardLater(edgeTask, delete: true);
                            phase = Phase.TakeBackup;
                            break;
                        }

                        var slice = Math.Min(40, Math.Max(5, deadlineAt - elapsed));
                        await Task.WhenAny(edgeTask, Task.Delay(slice, CancellationToken.None));
                    }
                    break;
                }

                case Phase.TakeBackup:
                {
                    phases.Add($"TakeBackup@{elapsed}");
                    var waitMs = Math.Max(
                        50,
                        Math.Min(
                            _opt.BackupDeferMs + _opt.BackupAbandonMs - elapsed,
                            _opt.OverallBudgetMs - elapsed));
                    var backupDeadline = (int)sw.ElapsedMilliseconds + waitMs;
                    // Prefer late Edge as soon as it lands — do not sit on backup/STA after neural is ready.
                    while ((int)sw.ElapsedMilliseconds < backupDeadline)
                    {
                        if (edgeTask.IsCompleted)
                        {
                            try
                            {
                                var ep = await edgeTask;
                                if (_playable.IsPlayable(ep)) lateEdgePath = ep;
                            }
                            catch { /* */ }
                        }
                        if (TryTakeLateEdge(ref lateEdgePath, ref chosenPath, ref chosenEngine,
                                ref firstByteMs, phases, sw, "LateEdgeDuringBackup"))
                        {
                            phase = Phase.Done;
                            break;
                        }
                        if (backupTask.IsCompleted) break;
                        await Task.WhenAny(backupTask, edgeTask, Task.Delay(40, CancellationToken.None));
                    }
                    if (phase == Phase.Done) break;

                    if (TryTakeLateEdge(ref lateEdgePath, ref chosenPath, ref chosenEngine,
                            ref firstByteMs, phases, sw, "LateEdgeBeforeBackup"))
                    {
                        phase = Phase.Done;
                        break;
                    }

                    if (backupTask.IsCompleted)
                    {
                        var path = await backupTask;
                        if (_playable.IsPlayable(path))
                        {
                            chosenPath = path!;
                            chosenEngine = _backup.Name;
                            firstByteMs = (int)sw.ElapsedMilliseconds;
                            phases.Add($"BackupPlayable@{firstByteMs}");
                            phase = Phase.Done;
                            break;
                        }
                        phases.Add($"BackupUnplayable@{(int)sw.ElapsedMilliseconds}");
                    }
                    else
                    {
                        phases.Add($"BackupAbandon@{(int)sw.ElapsedMilliseconds}");
                        DiscardLater(backupTask, delete: true);
                    }
                    phase = Phase.TakeSta;
                    break;
                }

                case Phase.TakeSta:
                {
                    phases.Add($"TakeSta@{elapsed}");
                    if (_sta == null)
                    {
                        phase = Phase.TakeFallback;
                        break;
                    }

                    var remain = Math.Max(
                        50,
                        Math.Min(_opt.StaAbandonMs, _opt.OverallBudgetMs - (int)sw.ElapsedMilliseconds));
                    var staTask = SafeSynth(_sta, text, CancellationToken.None);
                    var staDeadline = (int)sw.ElapsedMilliseconds + remain;
                    while ((int)sw.ElapsedMilliseconds < staDeadline)
                    {
                        if (edgeTask.IsCompleted)
                        {
                            try
                            {
                                var ep = await edgeTask;
                                if (_playable.IsPlayable(ep)) lateEdgePath = ep;
                            }
                            catch { /* */ }
                        }
                        if (TryTakeLateEdge(ref lateEdgePath, ref chosenPath, ref chosenEngine,
                                ref firstByteMs, phases, sw, "LateEdgeDuringSta"))
                        {
                            phase = Phase.Done;
                            break;
                        }
                        if (staTask.IsCompleted) break;
                        await Task.WhenAny(staTask, edgeTask, Task.Delay(40, CancellationToken.None));
                    }
                    if (phase == Phase.Done) break;

                    if (TryTakeLateEdge(ref lateEdgePath, ref chosenPath, ref chosenEngine,
                            ref firstByteMs, phases, sw, "LateEdgeBeforeSta"))
                    {
                        phase = Phase.Done;
                        break;
                    }

                    if (staTask.IsCompleted)
                    {
                        var path = await staTask;
                        if (_playable.IsPlayable(path))
                        {
                            chosenPath = path!;
                            chosenEngine = _sta.Name;
                            firstByteMs = (int)sw.ElapsedMilliseconds;
                            phases.Add($"StaPlayable@{firstByteMs}");
                            phase = Phase.Done;
                            break;
                        }
                        phases.Add($"StaUnplayable@{(int)sw.ElapsedMilliseconds}");
                    }
                    else
                    {
                        phases.Add($"StaAbandon@{(int)sw.ElapsedMilliseconds}");
                        DiscardLater(staTask, delete: true);
                    }
                    phase = Phase.TakeFallback;
                    break;
                }

                case Phase.TakeFallback:
                {
                    phases.Add($"TakeFallback@{(int)sw.ElapsedMilliseconds}");
                    // Prefer a late-but-playable Edge file over the beep (still neural voice).
                    if (_playable.IsPlayable(lateEdgePath))
                    {
                        chosenPath = lateEdgePath!;
                        chosenEngine = _edge.Name;
                        firstByteMs = (int)sw.ElapsedMilliseconds;
                        phases.Add($"LateEdgePlayable@{firstByteMs}");
                        phase = Phase.Done;
                        break;
                    }
                    if (!_opt.AllowBeepFallback)
                    {
                        chosenPath = null;
                        chosenEngine = "none";
                        phases.Add("NoBeepAnswerMode");
                        phase = Phase.Done;
                        break;
                    }
                    var path = _fallbackWav();
                    if (!_playable.IsPlayable(path))
                        path = TtsFallbackWav.WriteBeepWav();
                    chosenPath = path;
                    chosenEngine = "fallback-wav";
                    firstByteMs = (int)sw.ElapsedMilliseconds;
                    phase = Phase.Done;
                    break;
                }

                default:
                    phase = Phase.Done;
                    break;
            }

            if ((int)sw.ElapsedMilliseconds >= _opt.OverallBudgetMs && phase is not Phase.Done)
            {
                phases.Add($"OverallBudget@{sw.ElapsedMilliseconds}");
                phase = Phase.TakeFallback;
            }
        }

        if ((string.IsNullOrEmpty(chosenPath) || !_playable.IsPlayable(chosenPath))
            && _opt.AllowBeepFallback)
        {
            chosenPath = TtsFallbackWav.WriteBeepWav();
            chosenEngine = "fallback-wav";
            firstByteMs = (int)sw.ElapsedMilliseconds;
            phases.Add("ForcedBeep");
        }
        else if (string.IsNullOrEmpty(chosenPath) || !_playable.IsPlayable(chosenPath))
        {
            chosenPath = null;
            chosenEngine = "none";
            phases.Add("NoAudio");
        }

        var logLine = string.Join(" → ", phases);
        _log($"tts_arbiter engine={chosenEngine} first_byte={firstByteMs}ms phases={logLine}");

        return new TtsArbiterResult
        {
            Path = chosenPath,
            Engine = chosenEngine,
            ConnectMs = Math.Max(0, firstByteMs),
            FirstByteMs = Math.Max(0, firstByteMs),
            PhaseLog = logLine,
        };
    }

    bool TryTakeLateEdge(
        ref string? lateEdgePath,
        ref string? chosenPath,
        ref string chosenEngine,
        ref int firstByteMs,
        List<string> phases,
        Stopwatch sw,
        string phaseTag)
    {
        if (!_playable.IsPlayable(lateEdgePath)) return false;
        chosenPath = lateEdgePath!;
        chosenEngine = _edge.Name;
        firstByteMs = (int)sw.ElapsedMilliseconds;
        phases.Add($"{phaseTag}@{firstByteMs}");
        return true;
    }

    static async Task<string?> SafeSynth(
        ITtsSynthEngine engine, string text, CancellationToken ct)
    {
        try { return await engine.SynthesizeAsync(text, ct); }
        catch { return null; }
    }

    static void DiscardLater(Task<string?> task, bool delete = true)
    {
        _ = task.ContinueWith(t =>
        {
            if (!delete) return;
            try
            {
                if (t.Status == TaskStatus.RanToCompletion && !string.IsNullOrEmpty(t.Result))
                    File.Delete(t.Result);
            }
            catch { /* */ }
        }, TaskContinuationOptions.None);
    }
}

/// <summary>Size-based playable check (unit tests / no NAudio). Production wraps <see cref="TtsAudioGate"/>.</summary>
public sealed class TtsBytePlayableCheck : ITtsPlayableCheck
{
    public long MinBytes { get; init; } = 10_000;

    public bool IsPlayable(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path)
                   && File.Exists(path)
                   && new FileInfo(path).Length >= MinBytes;
        }
        catch { return false; }
    }
}

/// <summary>Pre-rendered / generated WAV so arbitration can never return silence.</summary>
public static class TtsFallbackWav
{
    static readonly object Gate = new();
    static string? _cachedBeep;

    /// <summary>PCM WAV sine beep ≥ <see cref="TtsAudioGate.MinBytes"/> (or 10KB).</summary>
    public static string WriteBeepWav()
    {
        lock (Gate)
        {
            if (_cachedBeep != null && File.Exists(_cachedBeep) && new FileInfo(_cachedBeep).Length >= 10_000)
                return _cachedBeep;
            var path = Path.Combine(Path.GetTempPath(), "lia-tts-fallback-beep.wav");
            WriteSineWav(path, seconds: 0.6, hz: 440);
            _cachedBeep = path;
            return path;
        }
    }

    public static void WriteSineWav(string path, double seconds, double hz)
    {
        const int sampleRate = 16000;
        var samples = Math.Max(sampleRate / 2, (int)(sampleRate * seconds));
        // Ensure ≥ 10KB: 44 header + samples*2
        if (44 + samples * 2 < 10_000)
            samples = (10_000 - 44) / 2 + 1;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        var dataBytes = samples * 2;
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        for (var i = 0; i < samples; i++)
        {
            var t = (double)i / sampleRate;
            var s = (short)(Math.Sin(2 * Math.PI * hz * t) * 12000);
            bw.Write(s);
        }
    }
}
