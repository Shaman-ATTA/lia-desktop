using LiaDesktop;
using System.Diagnostics;

namespace LiaDesktop.Services;

/// <summary>
/// Speak-from-first-sentence pipeline: split → prefetch synth (window ~2) → ordered play.
/// Holding filler «Секунду...» plays by ~1500ms after speech_end while Gemini/TTS are late;
/// real answer follows. Never substitutes EmptyReply phrase for real text.
/// Barge-in / Abort cancels current playback and all queued sentences.
/// </summary>
public sealed class StreamingTtsService
{
    public const int FillerDeadlineMs = 1000;
    /// <summary>Play holding filler by this mark after speech_end if nothing audible yet.</summary>
    public const int HoldingFillerSpeechEndMs = 1500;
    /// <summary>Max ms after text_ready for real answer audio to start (additional gate).</summary>
    public const int AnswerAfterTextMs = 5000;
    public const int AnswerBudgetMs = 4500;

    readonly EdgeTts _tts;
    readonly BargeInService _barge;
    readonly AppLog _log;

    CancellationTokenSource? _pipeCts;
    CancellationTokenSource? _holdingCts;
    /// <summary>When true, SpeakAsync may keep first-audio marks stamped by the holding filler.</summary>
    bool _holdingTurnActive;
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

    /// <summary>1 if «Секунду...» filler played while waiting for Gemini and/or the real answer.</summary>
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
        try { _holdingCts?.Cancel(); } catch { /* */ }
        try { _pipeCts?.Cancel(); } catch { /* */ }
        _barge.AbortPlayback();
    }

    /// <summary>Reset turn TTS marks at speech_end / turn start (before Gemini).</summary>
    public void BeginTurn(long originTimestamp)
    {
        try { _holdingCts?.Cancel(); } catch { /* */ }
        _holdingTurnActive = true;
        TurnOriginTimestamp = originTimestamp;
        lock (_gate) _playedOrder.Clear();
        LastTextReadyMs = LastTtsConnectMs = LastFirstAudioByteMs = LastPlaybackStartMs = LastFullSynthMs = -1;
        LastLipSyncTicks = 0;
        LastTtsFiller = 0;
        LastAnswerPlayed = 0;
        LastAnswerPlayedMs = -1;
        try { _tts.LastPathChosen = "none"; } catch { /* */ }
    }

    /// <summary>
    /// While Gemini thinks: if nothing is audible by <see cref="HoldingFillerSpeechEndMs"/> after
    /// speech_end, play «Секунду…». Cancel when text is ready / SpeakAsync starts.
    /// </summary>
    public async Task RunHoldingFillerWatchdogAsync(CancellationToken ct)
    {
        var origin = TurnOriginTimestamp > 0 ? TurnOriginTimestamp : Stopwatch.GetTimestamp();
        int ElapsedMs() => (int)Stopwatch.GetElapsedTime(origin).TotalMilliseconds;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _holdingCts = linked;
        try
        {
            while (ElapsedMs() < HoldingFillerSpeechEndMs && !linked.IsCancellationRequested)
                await Task.Delay(40, CancellationToken.None);

            if (linked.IsCancellationRequested) return;
            if (LastFirstAudioByteMs >= 0 || LastPlaybackStartMs >= 0) return;

            LastTtsFiller = 1;
            _log.Info(
                $"tts_pipeline: holding filler at speech_end+{ElapsedMs()}ms «{AgentService.TtsFillerPhrase}»");
            var fillerPath = await EnsureFillerWavAsync(linked.Token, allowSynth: false);
            if (linked.IsCancellationRequested) return;
            if (LastFirstAudioByteMs >= 0 || LastPlaybackStartMs >= 0) return;

            var fillerAt = ElapsedMs();
            MarkFirstAudioIfNeeded(fillerAt, ElapsedMs);
            SpeakFile?.Invoke(fillerPath);
            LastPlaybackStartMs = ElapsedMs();
            _log.Info($"t_playback_start={LastPlaybackStartMs}ms (holding filler)");
            try { App.Services.Turn.MarkPlaybackStart(); } catch { /* */ }

            using var mouthCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            var mouthTask = DriveMouthAsync(AgentService.TtsFillerPhrase, mouthCts.Token);
            try { await _barge.PlayFileAsync(fillerPath, AgentService.TtsFillerPhrase, linked.Token); }
            catch (OperationCanceledException) { /* SpeakAsync / Abort cuts filler */ }
            finally
            {
                mouthCts.Cancel();
                try { await mouthTask; } catch { /* */ }
            }
        }
        catch (OperationCanceledException) { /* expected */ }
        catch (Exception ex) { _log.Info("holding filler: " + ex.Message); }
    }

    public async Task SpeakAsync(string reply, CancellationToken external)
    {
        // Cut holding filler; only preserve first-audio marks from THIS turn's holding watchdog.
        try { _holdingCts?.Cancel(); } catch { /* */ }
        _barge.AbortPlayback();
        try { _pipeCts?.Cancel(); } catch { /* */ }

        var preserveHolding = _holdingTurnActive && LastTtsFiller > 0 && LastFirstAudioByteMs >= 0;
        var priorFirst = preserveHolding ? LastFirstAudioByteMs : -1;
        var priorPlay = preserveHolding ? LastPlaybackStartMs : -1;
        var priorFiller = preserveHolding ? LastTtsFiller : 0;
        _holdingTurnActive = false;

        var pipeCts = CancellationTokenSource.CreateLinkedTokenSource(external);
        _pipeCts = pipeCts;
        var ct = pipeCts.Token;
        lock (_gate) _playedOrder.Clear();
        LastTtsConnectMs = LastFullSynthMs = -1;
        LastAnswerPlayed = 0;
        LastAnswerPlayedMs = -1;
        LastLipSyncTicks = 0;
        LastFirstAudioByteMs = priorFirst;
        LastPlaybackStartMs = priorPlay;
        LastTtsFiller = priorFiller;
        if (!preserveHolding)
            try { _tts.LastPathChosen = "none"; } catch { /* */ }

        var origin = TurnOriginTimestamp > 0 ? TurnOriginTimestamp : Stopwatch.GetTimestamp();
        int ElapsedMs() => (int)Stopwatch.GetElapsedTime(origin).TotalMilliseconds;

        LastTextReadyMs = ElapsedMs();
        _log.Info($"t_text_ready={LastTextReadyMs}ms tts_filler={LastTtsFiller}");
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

        // Budget is from speak start (≈ text_ready). Gate measures answer_played − text_ready ≤ 5s.
        int RemainAfterText() =>
            Math.Max(600, (LastTextReadyMs >= 0 ? LastTextReadyMs : elapsedMs()) + AnswerAfterTextMs - elapsedMs());

        var speakStart = elapsedMs();
        var answerTask = _tts.SpeakAnswerToFileAsync(text, ct, OnFirst, AnswerBudgetMs);

        // Wait until answer ready or filler deadline (from speak start ≈ text_ready).
        var deadlineAt = speakStart + FillerDeadlineMs;
        while (!answerTask.IsCompleted && elapsedMs() < deadlineAt && !ct.IsCancellationRequested)
            await Task.WhenAny(answerTask, Task.Delay(40, CancellationToken.None));

        string? answerPath = null;
        if (answerTask.IsCompleted)
        {
            try { answerPath = await answerTask; } catch { answerPath = null; }
        }

        var answerReady = IsPlayableAnswer(answerPath);

        if (!answerReady)
        {
            if (LastTtsFiller == 0)
            {
                LastTtsFiller = 1;
                _log.Info($"tts_pipeline: answer late — play filler «{AgentService.TtsFillerPhrase}»");
                // Never synth here — mid-answer Edge/SAPI contention delayed the real reply on CI.
                var fillerPath = await EnsureFillerWavAsync(ct, allowSynth: false);
                var fillerAt = elapsedMs();
                firstByteAt ??= fillerAt;
                MarkFirstAudioIfNeeded(fillerAt, elapsedMs);
                SpeakFile?.Invoke(fillerPath);
                if (LastPlaybackStartMs < 0)
                {
                    LastPlaybackStartMs = elapsedMs();
                    try { App.Services.Turn.MarkPlaybackStart(); } catch { /* */ }
                }

                using (var mouthCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var mouthTask = DriveMouthAsync(AgentService.TtsFillerPhrase, mouthCts.Token);
                    var playTask = _barge.PlayFileAsync(fillerPath, AgentService.TtsFillerPhrase, ct);
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            if (answerTask.IsCompleted)
                            {
                                try { answerPath = await answerTask; } catch { answerPath = null; }
                                answerReady = IsPlayableAnswer(answerPath);
                                if (answerReady)
                                {
                                    _log.Info("tts_pipeline: answer ready during filler — cut filler");
                                    _barge.AbortPlayback();
                                    break;
                                }
                                break;
                            }
                            if (playTask.IsCompleted) break;
                            await Task.WhenAny(answerTask, playTask, Task.Delay(40, CancellationToken.None));
                        }
                    }
                    finally
                    {
                        mouthCts.Cancel();
                        try { await mouthTask; } catch { /* */ }
                        try { await playTask; } catch { /* */ }
                    }
                }
            }
            else
            {
                _log.Info("tts_pipeline: holding filler already played — wait for answer");
                firstByteAt ??= LastFirstAudioByteMs >= 0 ? LastFirstAudioByteMs : elapsedMs();
            }

            if (!answerReady)
            {
                if (!answerTask.IsCompleted)
                {
                    var wait = Math.Min(RemainAfterText(), AnswerBudgetMs);
                    await Task.WhenAny(answerTask, Task.Delay(wait, CancellationToken.None));
                }
                try { answerPath = answerTask.IsCompleted ? await answerTask : null; }
                catch { answerPath = null; }
                answerReady = IsPlayableAnswer(answerPath);
            }
            if (!answerReady && RemainAfterText() > 900)
            {
                _log.Info("tts_pipeline: answer still missing — fresh Edge/SAPI retry");
                try
                {
                    try { await _tts.WarmAsync(ct); } catch { /* */ }
                    answerPath = await _tts.SpeakAnswerToFileAsync(
                        text, ct, OnFirst, Math.Min(AnswerBudgetMs, RemainAfterText()));
                }
                catch { answerPath = null; }
                answerReady = IsPlayableAnswer(answerPath);
            }
        }

        if (!answerReady)
        {
            _log.Info("tts_pipeline: could not synth answer after filler — SpeakToFile last try (no beep counts)");
            try
            {
                // Prefer real speech; beep WAV must not count as answer_played.
                answerPath = await _tts.SpeakToFileAsync(text, ct, OnFirst);
                answerReady = IsPlayableAnswer(answerPath)
                              && _tts.LastPathChosen is "edge-ws" or "sapi";
            }
            catch { /* */ }
        }

        if (answerReady && _tts.LastPathChosen is "edge-ws" or "sapi")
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
            // Stamp before PlayFile so barge_queue_cancel sees order if cancelled mid-play.
            LastAnswerPlayed = 1;
            LastAnswerPlayedMs = answerAt;
            lock (_gate)
            {
                if (!_playedOrder.Contains(idx))
                    _playedOrder.Add(idx);
            }
            _log.Info(
                $"answer_played=1 at={answerAt}ms after_text={answerAt - Math.Max(0, LastTextReadyMs)}ms " +
                $"tts_filler={LastTtsFiller} engine={_tts.LastPathChosen}");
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
        }
        else
        {
            _log.Info(
                $"answer_played=0 — no real answer audio (path={_tts.LastPathChosen} " +
                $"filler={LastTtsFiller})");
            if (_tts.LastPathChosen is not ("edge-ws" or "sapi"))
            {
                try { _tts.LastPathChosen = LastTtsFiller > 0 ? "fallback-wav" : "none"; }
                catch { /* */ }
            }
        }

        StampSentence0Marks(firstByteAt ?? elapsedMs());
        return (idx, text, answerPath, firstByteAt ?? elapsedMs());
    }

    static bool IsPlayableAnswer(string? path) =>
        !string.IsNullOrEmpty(path) && File.Exists(path)
        && TtsAudioGate.TryValidate(path, out _, out _, out _);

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
        // Filler (or already-marked first audio) wins over late Edge first-byte bookkeeping —
        // speech_end_to_first_audio must reflect what the user actually heard first.
        if (LastFirstAudioByteMs >= 0)
            firstFromSpeech = LastFirstAudioByteMs;
        else if (LastTtsFiller == 0 && _tts.LastFirstByteMs >= 0)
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

    /// <summary>Pre-synth «Секунду…» at warm so a late answer never blocks on filler TTS.</summary>
    public async Task PrimeFillerAsync(CancellationToken ct = default)
    {
        try
        {
            var path = await EnsureFillerWavAsync(ct, allowSynth: true);
            _log.Info($"tts filler primed path={path}");
        }
        catch (Exception ex)
        {
            _log.Info("tts filler prime: " + ex.Message);
        }
    }

    async Task<string> EnsureFillerWavAsync(CancellationToken ct, bool allowSynth = true)
    {
        lock (FillerGate)
        {
            if (_cachedFillerWav != null
                && File.Exists(_cachedFillerWav)
                && TtsAudioGate.TryValidate(_cachedFillerWav, out _, out _, out _))
                return _cachedFillerWav;
        }
        string? path = null;
        if (allowSynth)
        {
            try
            {
                // SpeakToFile (beep OK) — filler is not the answer; keep Edge free of answer-mode budget.
                path = await _tts.SpeakToFileAsync(AgentService.TtsFillerPhrase, ct);
            }
            catch { /* */ }
        }
        if (string.IsNullOrEmpty(path) || !File.Exists(path)
            || !TtsAudioGate.TryValidate(path, out _, out _, out _))
        {
            path = Path.Combine(Path.GetTempPath(), "lia-tts-filler-sec.wav");
            TtsFallbackWav.WriteSineWav(path, seconds: 0.45, hz: 480);
            _log.Info(allowSynth
                ? "tts filler: using tone stand-in (synth unavailable)"
                : "tts filler: instant tone (no mid-answer synth)");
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
