using LiaDesktop;
using System.Diagnostics;

namespace LiaDesktop.Services;

/// <summary>
/// Speak-from-first-sentence pipeline: split → prefetch synth (window ~2) → ordered play.
/// If answer audio is late: play «Секунду...» filler while Edge/SAPI keep synthesizing the
/// real reply, then play the answer. Never substitutes EmptyReply phrase for real text.
/// Barge-in / Abort cancels current playback and all queued sentences.
/// </summary>
public sealed class StreamingTtsService
{
    public const int FillerDeadlineMs = 1000;
    public const int AnswerBudgetMs = 4500;

    readonly EdgeTts _tts;
    readonly BargeInService _barge;
    readonly AppLog _log;

    CancellationTokenSource? _pipeCts;
    readonly object _gate = new();
    readonly List<int> _playedOrder = [];
    static string? _cachedFillerWav;
    static readonly object FillerGate = new();

    /// <summary>Origin tick (Stopwatch) for the current user turn — set by AgentService.</summary>
    public long TurnOriginTimestamp { get; set; }

    public int LastTextReadyMs { get; private set; } = -1;
    public int LastTtsConnectMs { get; private set; } = -1;
    public int LastFirstAudioByteMs { get; private set; } = -1;
    public int LastPlaybackStartMs { get; private set; } = -1;
    public int LastFullSynthMs { get; private set; } = -1;
    /// <summary>Mouth morph ticks driven during the last SpeakAsync (lip sync active if &gt; 0).</summary>
    public int LastLipSyncTicks { get; private set; }

    /// <summary>1 if «Секунду...» filler played while waiting for the real answer.</summary>
    public int LastTtsFiller { get; private set; }

    /// <summary>1 if the real answer audio (not filler / EmptyReply) was played this turn.</summary>
    public int LastAnswerPlayed { get; private set; }

    /// <summary>speech_end-relative ms when answer audio started (or -1).</summary>
    public int LastAnswerPlayedMs { get; private set; } = -1;

    public IReadOnlyList<int> LastPlayedOrder
    {
        get { lock (_gate) return _playedOrder.ToList(); }
    }

    public event Action<string>? SpeakFile;
    public event Action<float, float, float>? Mouth;
    public event Action? PipelineEnded;

    public StreamingTtsService(EdgeTts tts, BargeInService barge, AppLog log)
    {
        _tts = tts;
        _barge = barge;
        _log = log;
        _barge.MouthStop += () => Mouth?.Invoke(0, 0, 0);
    }

    public void Cancel()
    {
        try { _pipeCts?.Cancel(); } catch { /* */ }
        _barge.AbortPlayback();
    }

    public async Task SpeakAsync(string reply, CancellationToken external)
    {
        Cancel();
        var pipeCts = CancellationTokenSource.CreateLinkedTokenSource(external);
        _pipeCts = pipeCts;
        var ct = pipeCts.Token;
        lock (_gate) _playedOrder.Clear();
        LastTextReadyMs = LastTtsConnectMs = LastFirstAudioByteMs = LastPlaybackStartMs = LastFullSynthMs = -1;
        LastLipSyncTicks = 0;
        LastTtsFiller = 0;
        LastAnswerPlayed = 0;
        LastAnswerPlayedMs = -1;
        try { _tts.LastPathChosen = "none"; } catch { /* */ }

        var origin = TurnOriginTimestamp > 0 ? TurnOriginTimestamp : Stopwatch.GetTimestamp();
        int ElapsedMs() => (int)Stopwatch.GetElapsedTime(origin).TotalMilliseconds;

        LastTextReadyMs = ElapsedMs();
        _log.Info($"t_text_ready={LastTextReadyMs}ms");
        try { App.Services.Turn.MarkTextReady(); } catch { /* */ }

        var hasRealAnswer = !string.IsNullOrWhiteSpace(reply)
            && !string.Equals(reply.Trim(), AgentService.EmptyReplyFallbackPhrase, StringComparison.Ordinal);
        var sentences = SentenceSplitter.Split(reply);
        if (sentences.Count == 0)
        {
            _log.Info($"tts_pipeline: empty reply after split — synth «{AgentService.EmptyReplyFallbackPhrase}»");
            sentences = [AgentService.EmptyReplyFallbackPhrase];
            hasRealAnswer = false;
        }

        _log.Info($"tts_pipeline: {sentences.Count} sentence(s) has_real_answer={(hasRealAnswer ? 1 : 0)}");
        try
        {
            using var warmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            warmCts.CancelAfter(1500);
            await _tts.WarmAsync(warmCts.Token);
        }
        catch (Exception ex) { _log.Info("tts warm: " + ex.Message); }

        var synthSw = Stopwatch.StartNew();
        var synthTasks = new Task<(int Idx, string Text, string? Path, int FirstAudioMs)>[sentences.Count];
        var synthGate = new object();

        Task<(int Idx, string Text, string? Path, int FirstAudioMs)> EnsureSynth(int idx)
        {
            lock (synthGate)
            {
                if (synthTasks[idx] != null) return synthTasks[idx];
                var t = idx == 0 && hasRealAnswer
                    ? SynthAnswerWithFillerAsync(0, sentences[0], ElapsedMs, ct)
                    : SynthOneAsync(idx, sentences[idx], ElapsedMs, ct, allowBeep: !hasRealAnswer);
                synthTasks[idx] = t;
                return t;
            }
        }

        _ = EnsureSynth(0);

        var fullSynthTask = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < sentences.Count; i++)
                    await EnsureSynth(i);
            }
            catch { /* cancelled */ }
            finally
            {
                LastFullSynthMs = (int)synthSw.ElapsedMilliseconds;
                _log.Info($"t_full_synth={LastFullSynthMs}ms sentences={sentences.Count}");
            }
        }, CancellationToken.None);

        try
        {
            for (var i = 0; i < sentences.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (i + 1 < sentences.Count) _ = EnsureSynth(i + 1);

                var item = await EnsureSynth(i);
                if (string.IsNullOrEmpty(item.Path) || !File.Exists(item.Path))
                {
                    _log.Info($"tts_pipeline: skip empty sentence[{item.Idx}]");
                    continue;
                }

                // Sentence 0 with real answer: SynthAnswerWithFillerAsync already played filler+answer.
                if (i == 0 && hasRealAnswer)
                {
                    lock (_gate) _playedOrder.Add(item.Idx);
                    continue;
                }

                if (i == 0 && item.FirstAudioMs >= 0)
                {
                    LastFirstAudioByteMs = item.FirstAudioMs;
                    _log.Info($"t_first_audio_byte={LastFirstAudioByteMs}ms");
                    try { App.Services.Turn.MarkFirstAudio(); } catch { /* */ }
                }

                SpeakFile?.Invoke(item.Path);
                if (i == 0)
                {
                    LastPlaybackStartMs = ElapsedMs();
                    _log.Info($"t_playback_start={LastPlaybackStartMs}ms");
                    try { App.Services.Turn.MarkPlaybackStart(); } catch { /* */ }
                }

                _log.Info($"tts_play_seq={item.Idx} text={Truncate(item.Text, 60)}");
                lock (_gate) _playedOrder.Add(item.Idx);

                using var mouthCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var mouthTask = DriveMouthAsync(item.Text, mouthCts.Token);
                try
                {
                    var end = await _barge.PlayFileAsync(item.Path!, item.Text, ct);
                    if (end is BargeInService.PlayEnd.Barged or BargeInService.PlayEnd.Cancelled)
                    {
                        _log.Info($"tts_pipeline: stop after sentence[{item.Idx}] end={end} — cancel queue");
                        pipeCts.Cancel();
                        break;
                    }
                }
                finally
                {
                    mouthCts.Cancel();
                    try { await mouthTask; } catch { /* */ }
                }

                if (i == 0 && !hasRealAnswer)
                {
                    // EmptyReply phrase itself counts as the only audio for that turn.
                    LastAnswerPlayed = 1;
                    LastAnswerPlayedMs = ElapsedMs();
                }
            }
        }
        catch (OperationCanceledException)
        {
            _log.Info("tts_pipeline: cancelled");
        }
        finally
        {
            try { await fullSynthTask; } catch { /* */ }
            PipelineEnded?.Invoke();
        }
    }

    /// <summary>
    /// Race answer synth vs filler deadline. Play «Секунду...» if answer is late, then the
    /// real answer. Sets LastAnswerPlayed when answer audio starts.
    /// </summary>
    async Task<(int Idx, string Text, string? Path, int FirstAudioMs)> SynthAnswerWithFillerAsync(
        int idx, string text, Func<int> elapsedMs, CancellationToken ct)
    {
        int? firstByteAt = null;
        void OnFirst(long _)
        {
            if (firstByteAt == null) firstByteAt = elapsedMs();
        }

        var answerTask = _tts.SpeakAnswerToFileAsync(text, ct, OnFirst, AnswerBudgetMs);

        // Wait until answer ready or filler deadline (from speak start ≈ text_ready).
        var speakStart = elapsedMs();
        var deadlineAt = speakStart + FillerDeadlineMs;
        while (!answerTask.IsCompleted && elapsedMs() < deadlineAt && !ct.IsCancellationRequested)
            await Task.WhenAny(answerTask, Task.Delay(40, CancellationToken.None));

        string? answerPath = null;
        if (answerTask.IsCompleted)
        {
            try { answerPath = await answerTask; } catch { answerPath = null; }
        }

        var answerReady = !string.IsNullOrEmpty(answerPath) && File.Exists(answerPath)
                          && TtsAudioGate.TryValidate(answerPath, out _, out _, out _);

        if (!answerReady)
        {
            LastTtsFiller = 1;
            _log.Info($"tts_pipeline: answer late — play filler «{AgentService.TtsFillerPhrase}»");
            var fillerPath = await EnsureFillerWavAsync(ct);
            // First audible for the turn = filler (latency gate).
            var fillerAt = elapsedMs();
            firstByteAt ??= fillerAt;
            MarkFirstAudioIfNeeded(fillerAt, elapsedMs);
            SpeakFile?.Invoke(fillerPath);
            LastPlaybackStartMs = elapsedMs();
            try { App.Services.Turn.MarkPlaybackStart(); } catch { /* */ }
            using (var mouthCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var mouthTask = DriveMouthAsync(AgentService.TtsFillerPhrase, mouthCts.Token);
                try { await _barge.PlayFileAsync(fillerPath, AgentService.TtsFillerPhrase, ct); }
                finally
                {
                    mouthCts.Cancel();
                    try { await mouthTask; } catch { /* */ }
                }
            }

            // Keep waiting / retry for the real answer.
            if (!answerTask.IsCompleted)
            {
                var remain = Math.Max(200, AnswerBudgetMs - (elapsedMs() - speakStart));
                await Task.WhenAny(answerTask, Task.Delay(remain, CancellationToken.None));
            }
            try { answerPath = answerTask.IsCompleted ? await answerTask : null; }
            catch { answerPath = null; }
            answerReady = !string.IsNullOrEmpty(answerPath) && File.Exists(answerPath)
                          && TtsAudioGate.TryValidate(answerPath, out _, out _, out _);
            if (!answerReady)
            {
                _log.Info("tts_pipeline: answer still missing — fresh Edge/SAPI retry");
                try
                {
                    answerPath = await _tts.SpeakAnswerToFileAsync(text, ct, OnFirst, budgetMs: 3500);
                }
                catch { answerPath = null; }
                answerReady = !string.IsNullOrEmpty(answerPath) && File.Exists(answerPath)
                              && TtsAudioGate.TryValidate(answerPath, out _, out _, out _);
            }
        }

        if (!answerReady)
        {
            _log.Info("tts_pipeline: could not synth answer after filler — STA last try");
            try
            {
                // SpeakToFile with beep allowed as absolute last floor for the ANSWER text
                // (not EmptyReply phrase — we still have real text to convey somehow).
                answerPath = await _tts.SpeakToFileAsync(text, ct, OnFirst);
                answerReady = !string.IsNullOrEmpty(answerPath) && File.Exists(answerPath);
            }
            catch { /* */ }
        }

        if (answerReady)
        {
            var answerAt = elapsedMs();
            firstByteAt ??= answerAt;
            if (LastFirstAudioByteMs < 0)
                MarkFirstAudioIfNeeded(firstByteAt.Value, elapsedMs);
            SpeakFile?.Invoke(answerPath!);
            if (LastPlaybackStartMs < 0)
            {
                LastPlaybackStartMs = elapsedMs();
                _log.Info($"t_playback_start={LastPlaybackStartMs}ms");
                try { App.Services.Turn.MarkPlaybackStart(); } catch { /* */ }
            }
            _log.Info($"tts_play_answer engine={_tts.LastPathChosen} text={Truncate(text, 60)}");
            using (var mouthCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var mouthTask = DriveMouthAsync(text, mouthCts.Token);
                try { await _barge.PlayFileAsync(answerPath!, text, ct); }
                finally
                {
                    mouthCts.Cancel();
                    try { await mouthTask; } catch { /* */ }
                }
            }
            LastAnswerPlayed = 1;
            LastAnswerPlayedMs = answerAt;
            _log.Info($"answer_played=1 at={answerAt}ms tts_filler={LastTtsFiller} engine={_tts.LastPathChosen}");
        }
        else
        {
            _log.Info("answer_played=0 — no playable answer audio");
            try { _tts.LastPathChosen = LastTtsFiller > 0 ? "fallback-wav" : "none"; } catch { /* */ }
        }

        StampSentence0Marks(firstByteAt ?? elapsedMs());
        return (idx, text, answerPath, firstByteAt ?? elapsedMs());
    }

    void MarkFirstAudioIfNeeded(int atMs, Func<int> elapsedMs)
    {
        if (LastFirstAudioByteMs >= 0) return;
        LastFirstAudioByteMs = atMs;
        _log.Info($"t_first_audio_byte={LastFirstAudioByteMs}ms");
        try { App.Services.Turn.MarkFirstAudio(); } catch { /* */ }
        _ = elapsedMs;
    }

    void StampSentence0Marks(int firstFromSpeech)
    {
        var textReady = Math.Max(0, LastTextReadyMs);
        var connectFromSpeech = _tts.LastConnectMs >= 0
            ? textReady + _tts.LastConnectMs
            : textReady;
        if (_tts.LastFirstByteMs >= 0)
            firstFromSpeech = textReady + _tts.LastFirstByteMs;
        LastTtsConnectMs = connectFromSpeech;
        try
        {
            App.Services.Turn.MarkTtsTimingsFromSpeechEnd(connectFromSpeech, firstFromSpeech);
        }
        catch { /* */ }
        _log.Info(
            $"t_tts_connect={connectFromSpeech}ms t_first_byte={firstFromSpeech}ms " +
            $"path={_tts.LastPathChosen} tts_filler={LastTtsFiller} answer_played={LastAnswerPlayed}");
    }

    async Task<(int Idx, string Text, string? Path, int FirstAudioMs)> SynthOneAsync(
        int idx, string text, Func<int> elapsedMs, CancellationToken ct, bool allowBeep)
    {
        int? firstByteAt = null;
        void OnFirst(long _)
        {
            if (firstByteAt == null) firstByteAt = elapsedMs();
        }
        var path = allowBeep
            ? await _tts.SpeakToFileAsync(text, ct, OnFirst)
            : await _tts.SpeakAnswerToFileAsync(text, ct, OnFirst);
        if ((string.IsNullOrEmpty(path) || !File.Exists(path)) && allowBeep)
        {
            path = TtsFallbackWav.WriteBeepWav();
            firstByteAt ??= elapsedMs();
            OnFirst(0);
            try { _tts.LastPathChosen = "fallback-wav"; } catch { /* */ }
            _log.Info($"tts_pipeline: sentence[{idx}] forced fallback-wav");
        }
        if (idx == 0 && !string.IsNullOrEmpty(path))
            StampSentence0Marks(firstByteAt ?? elapsedMs());
        return (idx, text, path, firstByteAt ?? elapsedMs());
    }

    async Task<string> EnsureFillerWavAsync(CancellationToken ct)
    {
        lock (FillerGate)
        {
            if (_cachedFillerWav != null
                && File.Exists(_cachedFillerWav)
                && TtsAudioGate.TryValidate(_cachedFillerWav, out _, out _, out _))
                return _cachedFillerWav;
        }
        string? path = null;
        try
        {
            path = await _tts.SpeakAnswerToFileAsync(AgentService.TtsFillerPhrase, ct, budgetMs: 2500);
        }
        catch { /* */ }
        if (string.IsNullOrEmpty(path) || !File.Exists(path)
            || !TtsAudioGate.TryValidate(path, out _, out _, out _))
        {
            try { path = await _tts.SpeakToFileAsync(AgentService.TtsFillerPhrase, ct); }
            catch { path = null; }
        }
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            path = Path.Combine(Path.GetTempPath(), "lia-tts-filler-sec.wav");
            TtsFallbackWav.WriteSineWav(path, seconds: 0.45, hz: 480);
            _log.Info("tts filler: using tone stand-in (synth unavailable)");
        }
        lock (FillerGate) _cachedFillerWav = path;
        return path!;
    }

    async Task DriveMouthAsync(string text, CancellationToken ct)
    {
        try
        {
            var vowels = text.Where(c => "аеёиоуыэюяaeiouАЕЁИОУЫЭЮЯ".Contains(c)).ToArray();
            if (vowels.Length == 0) vowels = ['а'];
            for (var i = 0; i < Math.Max(8, vowels.Length) && !ct.IsCancellationRequested; i++)
            {
                var shape = Visemes.FromChar(vowels[i % vowels.Length]);
                var (j, f, w) = Visemes.Morph(shape, 0.85f);
                Mouth?.Invoke(j, f, w);
                LastLipSyncTicks++;
                await Task.Delay(120, ct);
            }
            Mouth?.Invoke(0, 0, 0);
        }
        catch (OperationCanceledException) { Mouth?.Invoke(0, 0, 0); }
    }

    static string Truncate(string s, int n) =>
        s.Length <= n ? s : s[..n] + "…";
}
