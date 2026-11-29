using LiaDesktop;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LiaDesktop.Services.Tools;

namespace LiaDesktop.Services;

public sealed class AgentService
{
    public const string SystemPromptBase =
        "Ты — Лиа, женский голосовой ИИ-ассистент ATTA CORP (N-33). Отвечай коротко по-русски, тёплым живым тоном, женский род. " +
        "Ты управляешь ПК пользователя (личное некоммерческое использование). Кратко озвучивай действия. " +
        "Когда нужно — вызывай инструменты (файлы, PowerShell, браузер, экран, мышь/клавиатура, UI Automation). " +
        "После mouse_click/type_text/run_powershell/browser_open смотри verification-скриншот и при ошибке исправь (act-observe, max несколько шагов). " +
        "Для кнопок по имени предпочитай click_element; для окон — wait_for_window / focus_window вместо sleep. " +
        "Если пользователь спрашивает «что на экране», «посмотри», «нажми на …» — сначала вызови look_at_screen " +
        "(или screenshot), дождись изображения, опиши экран и кликай mouse_click по координатам ЭТОГО изображения. " +
        "Долгие факты (имя, предпочтения, проекты) сохраняй через remember_fact; «забудь всё обо мне» → forget_fact query=all. " +
        "Помни факты из текущего разговора, пока пользователь не скажет «забудь» / «новый разговор».";

    /// <summary>Backward-compatible alias for tests / callers that read SystemPrompt.</summary>
    public static string SystemPrompt => SystemPromptBase;

    static readonly Regex StopRe = new(@"лиа[,\s]+стоп", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex ClearMemRe = new(
        @"^\s*(забудь|новый\s+разговор|новый\s+диалог|очисти\s+память)\s*[.!]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
    static readonly Regex ForgetAllAboutMeRe = new(
        @"забудь\s+вс[её]\s+обо\s+мне",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex VisionAskRe = new(
        @"что\s+на\s+экране|посмотри|нажми\s+на|что\s+написано",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    readonly GeminiClient _gemini;
    readonly SecretsStore _secrets;
    readonly AppLog _log;
    readonly ToolHost _tools;
    readonly EdgeTts _tts;
    readonly BargeInService _barge;
    readonly StreamingTtsService _streamTts;
    readonly ConversationMemory _memory;
    readonly LongTermMemory _ltm;
    CancellationTokenSource? _cts;
    string? _activeReply;
    bool _bargeHandlingSuspended;

    public event Action<string>? Narrate;
    public event Action<float, float, float>? Mouth; // jaw, funnel, wide
    public event Action<string>? SpeakFile;
    public event Action? BargeInListening; // HUD → СЛУШАЮ
    public event Action? BargeInEnded;

    public string? ActiveReply => _activeReply;
    public ConversationMemory Memory => _memory;
    public LongTermMemory LongTerm => _ltm;
    public StreamingTtsService StreamTts => _streamTts;

    public AgentService(
        GeminiClient gemini,
        SecretsStore secrets,
        AppLog log,
        ToolHost tools,
        EdgeTts tts,
        BargeInService barge,
        ConversationMemory? memory = null,
        LongTermMemory? ltm = null)
    {
        _gemini = gemini;
        _secrets = secrets;
        _log = log;
        _tools = tools;
        _tts = tts;
        _barge = barge;
        _memory = memory ?? new ConversationMemory(log);
        _ltm = ltm ?? new LongTermMemory(log);
        _streamTts = new StreamingTtsService(tts, barge, log);
        _streamTts.SpeakFile += p => SpeakFile?.Invoke(p);
        _streamTts.Mouth += (j, f, w) => Mouth?.Invoke(j, f, w);
        _streamTts.PipelineEnded += () => BargeInEnded?.Invoke();

        _barge.MouthStop += () => Mouth?.Invoke(0, 0, 0);
        _barge.Listening += () => BargeInListening?.Invoke();
        _barge.Decision += OnBargeDecision;
    }

    string BuildSystemPrompt()
    {
        var block = _ltm.PromptBlock();
        return string.IsNullOrWhiteSpace(block) ? SystemPromptBase : SystemPromptBase + "\n\n" + block;
    }

    public void Abort()
    {
        _cts?.Cancel();
        _streamTts.Cancel();
        // Soft-stop warm WS under the gate so we don't dispose a socket WarmAsync is still
        // handing off (Abort-during-Warm left half-open sockets / wedged _wsGate on CI).
        try { _tts.Stop(); } catch { /* */ }
        _barge.AbortPlayback();
        _activeReply = null;
        _log.Info("Остановлено.");
    }

    public void ClearMemory()
    {
        _memory.Clear();
        _log.Info("Память очищена (HUD/команда).");
    }

    /// <summary>Selftest: ignore barge Decision→RunAsync so scenarios don't interleave agent turns.</summary>
    public void SuspendBargeHandling(bool suspend) => _bargeHandlingSuspended = suspend;

    /// <summary>How many empty model replies occurred in the last <see cref="RunAsync"/> (0–2).</summary>
    public int LastEmptyReplyCount { get; private set; }

    /// <summary>1 if the last turn retried the model after an empty reply; else 0.</summary>
    public int LastModelRetryCount { get; private set; }

    /// <summary>True if the last turn spoke the hardcoded empty-reply fallback phrase.</summary>
    public bool LastUsedEmptyReplyFallback { get; private set; }

    public const string EmptyReplyFallbackPhrase = "Не получилось ответить, повтори, пожалуйста.";

    /// <summary>Spoken while the real answer is still synthesizing (Edge late). Not an empty-reply.</summary>
    public const string TtsFillerPhrase = "Секунду…";

    public static bool IsStopPhrase(string text) => StopRe.IsMatch(text);
    public static bool IsClearMemoryPhrase(string text) => ClearMemRe.IsMatch(text?.Trim() ?? "");

    public async Task RunAsync(string userText)
    {
        LastEmptyReplyCount = 0;
        LastModelRetryCount = 0;
        LastUsedEmptyReplyFallback = false;

        if (IsStopPhrase(userText))
        {
            Abort();
            return;
        }

        if (ForgetAllAboutMeRe.IsMatch(userText))
        {
            _ltm.ForgetAll();
            ClearMemory();
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            await SpeakReplyAsync("Хорошо, я забыла всё о вас.", _cts.Token);
            return;
        }

        if (IsClearMemoryPhrase(userText))
        {
            ClearMemory();
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            await SpeakReplyAsync("Хорошо, начинаем новый разговор.", _cts.Token);
            return;
        }

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _log.Info($"→ {userText}");
        try { _ltm.AutoCaptureFromUser(userText); } catch { /* */ }
        // Prefer speech-end origin when follow-up STT already marked it; else turn start.
        long originTs;
        try
        {
            var turn = App.Services.Turn;
            if (turn.SpeechEndTs == null)
                turn.Reset("text_turn");
            originTs = turn.OriginTimestamp;
        }
        catch
        {
            originTs = Stopwatch.GetTimestamp();
        }
        _streamTts.BeginTurn(originTs);

        // Warm Edge while Gemini thinks — do NOT link to abort ct (Abort mid-Warm
        // left _wsGate / half-open sockets and killed the next Speak on CI).
        _ = Task.Run(async () =>
        {
            try
            {
                using var warmCts = new CancellationTokenSource(2000);
                await _tts.WarmAsync(warmCts.Token);
            }
            catch { /* best-effort */ }
        });

        // Holding «Секунду…» by ~1500ms after speech_end if Gemini/TTS still silent.
        using var holdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var holdTask = _streamTts.RunHoldingFillerWatchdogAsync(holdCts.Token);

        try
        {
            var cfg = _secrets.Load();
            async Task<string> OnceAsync() =>
                cfg.Provider == "ollama"
                    ? await OllamaChatAsync(cfg, userText, ct)
                    : await GeminiAgentLoopAsync(userText, ct);

            var reply = await OnceAsync();
            if (string.IsNullOrWhiteSpace(reply))
            {
                LastEmptyReplyCount++;
                LastModelRetryCount = 1;
                _log.Info("agent: empty_reply=1 — automatic model retry");
                reply = await OnceAsync();
            }
            if (string.IsNullOrWhiteSpace(reply))
            {
                LastEmptyReplyCount++;
                LastUsedEmptyReplyFallback = true;
                reply = EmptyReplyFallbackPhrase;
                _log.Info(
                    $"agent: empty_reply={LastEmptyReplyCount} model_retry={LastModelRetryCount} " +
                    $"— spoken fallback «{EmptyReplyFallbackPhrase}»");
            }
            else if (LastEmptyReplyCount > 0)
            {
                _log.Info(
                    $"agent: empty_reply={LastEmptyReplyCount} model_retry={LastModelRetryCount} " +
                    "— retry produced text");
            }

            // Stop holding watchdog; SpeakAsync cuts filler audio and plays the real answer.
            try { holdCts.Cancel(); } catch { /* */ }
            // text_ready after retry/fallback so e2e includes empty-reply recovery
            try { App.Services.Turn.MarkTextReady(); } catch { /* */ }
            if (ct.IsCancellationRequested) return;
            await SpeakReplyAsync(reply, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _log.Info("Отменено.");
        }
        catch (OperationCanceledException ex)
        {
            var c = GeminiModels.Classify(ex, 408);
            _log.Error(c.UserMessage, c.Detail);
            Narrate?.Invoke(c.UserMessage);
        }
        catch (GeminiUserException g)
        {
            _log.Error(g.Classified.UserMessage, g.Classified.Detail);
            Narrate?.Invoke(g.Classified.UserMessage);
        }
        catch (Exception ex)
        {
            var c = GeminiModels.Classify(ex);
            _log.Error(c.UserMessage, c.Detail);
            Narrate?.Invoke(c.UserMessage);
        }
        finally
        {
            try { holdCts.Cancel(); } catch { /* */ }
            try { await holdTask; } catch { /* */ }
        }
    }

    async Task SpeakReplyAsync(string reply, CancellationToken ct)
    {
        _activeReply = reply;
        // Always push answer text to the HUD before / regardless of TTS path (filler vs neural).
        Narrate?.Invoke(reply);
        _log.Info(reply.Length > 160 ? reply[..160] + "…" : reply);

        // Sentence pipeline: synth+play sentence 1 ASAP, prefetch the rest (ordered).
        // Late Edge → «Секунду…» filler then real answer audio; EmptyReply phrase only when no text.
        try
        {
            await _streamTts.SpeakAsync(reply, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            /* aborted */
        }
        catch (Exception ex)
        {
            _log.Info("tts pipeline: " + ex.Message);
        }
        finally
        {
            if (_activeReply == reply) _activeReply = null;
        }
    }

    void OnBargeDecision(InterruptKind kind, string userText, string spoken, string remaining)
    {
        if (_bargeHandlingSuspended) return;
        _ = HandleBargeDecisionAsync(kind, userText, spoken, remaining);
    }

    async Task HandleBargeDecisionAsync(
        InterruptKind kind, string userText, string spoken, string remaining)
    {
        try
        {
            switch (kind)
            {
                case InterruptKind.Stop:
                    _log.Info("Barge-in: стоп — молчу.");
                    if (!string.IsNullOrWhiteSpace(spoken))
                        _memory.AppendSpokenTruncated(spoken);
                    _activeReply = null;
                    _cts?.Cancel();
                    BargeInEnded?.Invoke();
                    break;

                case InterruptKind.Backchannel:
                    _log.Info("Barge-in: backchannel — продолжаю.");
                    if (string.IsNullOrWhiteSpace(remaining))
                    {
                        BargeInEnded?.Invoke();
                        break;
                    }
                    // Resume remainder without a new Gemini turn
                    _cts ??= new CancellationTokenSource();
                    var ctResume = _cts.Token;
                    await SpeakReplyAsync(remaining, ctResume);
                    break;

                case InterruptKind.NewRequest:
                default:
                    _log.Info("Barge-in: новый запрос.");
                    if (!string.IsNullOrWhiteSpace(spoken))
                        _memory.AppendSpokenTruncated(spoken);
                    _activeReply = null;
                    _cts?.Cancel();
                    var ctx =
                        "Пользователь прервал ответ. " +
                        (string.IsNullOrWhiteSpace(spoken)
                            ? "Ты ещё почти ничего не сказала. "
                            : $"Ты уже сказала: «{spoken}». ") +
                        "Остаток прежнего ответа отменён. " +
                        $"Новый запрос пользователя: {userText}";
                    await RunAsync(ctx);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Error("Barge-in handle", ex.Message);
            BargeInEnded?.Invoke();
        }
    }

    async Task<string> GeminiAgentLoopAsync(string userText, CancellationToken ct)
    {
        _memory.AppendUserText(userText);
        var contents = _memory.Snapshot();

        for (var step = 0; step < 8; step++)
        {
            ct.ThrowIfCancellationRequested();
            var turn = await _gemini.GenerateTurnAsync(BuildSystemPrompt(), contents, ToolDefs.Declarations, ct);

            if (turn.Calls.Count == 0)
            {
                var text = string.IsNullOrWhiteSpace(turn.Text) ? "Готово." : turn.Text;
                _memory.AppendModelParts(new JsonArray(new JsonObject { ["text"] = text }));
                return text;
            }

            _memory.AppendModelParts(turn.ModelParts);

            var responseParts = new JsonArray();
            foreach (var call in turn.Calls)
            {
                _log.Info($"⚙ {call.Name}");
                object result;
                try
                {
                    result = await _tools.RunAsync(call.Name, call.Args, ct);
                }
                catch (Exception ex)
                {
                    result = new { error = ex.Message };
                }

                ScreenShot? shot = null;
                object meta;
                if (result is ToolResult tr)
                {
                    meta = tr.Meta;
                    shot = tr.Observe;
                }
                else if (result is ScreenShot s)
                {
                    shot = s;
                    meta = s.Meta();
                }
                else
                    meta = result;

                var payload = JsonSerializer.Serialize(meta);
                if (payload.Length > 6000) payload = payload[..6000] + "…";

                // functionResponse must immediately follow the model functionCall turn.
                // Keep FR parts together; attach vision bytes as sibling inline_data in the
                // SAME user turn (Gemini accepts this; splitting can break call/response pairing).
                var fr = new JsonObject
                {
                    ["functionResponse"] = new JsonObject
                    {
                        ["name"] = call.Name,
                        ["response"] = JsonNode.Parse(payload) is JsonObject jo
                            ? jo
                            : new JsonObject { ["content"] = payload },
                    },
                };
                responseParts.Add(fr);

                if (shot != null && !string.IsNullOrEmpty(shot.Base64))
                {
                    responseParts.Add(new JsonObject
                    {
                        ["inline_data"] = new JsonObject
                        {
                            ["mime_type"] = shot.MimeType,
                            ["data"] = shot.Base64,
                        },
                    });
                }
            }
            _memory.AppendUserParts(responseParts);
            contents = _memory.Snapshot();
        }

        return "Готово (лимит шагов агента).";
    }

    async Task<string> OllamaChatAsync(LiaConfig cfg, string userText, CancellationToken ct)
    {
        if (VisionAskRe.IsMatch(userText))
        {
            return "Сейчас я на Ollama без зрения — экран не вижу. Переключись на Gemini, и посмотрю.";
        }

        // Keep short local history for Ollama too (text-only)
        _memory.AppendUserText(userText);
        var hist = _memory.Snapshot();
        var messages = new List<object> { new { role = "system", content = BuildSystemPrompt() } };
        foreach (var node in hist)
        {
            if (node is not JsonObject obj) continue;
            var role = obj["role"]?.GetValue<string>() ?? "user";
            var text = "";
            if (obj["parts"] is JsonArray parts)
            {
                foreach (var p in parts)
                {
                    if (p is JsonObject po && po["text"] is JsonValue tv)
                        text += tv.GetValue<string>() + " ";
                }
            }
            text = text.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;
            messages.Add(new { role = role == "model" ? "assistant" : "user", content = text });
        }

        using var http = new HttpClient { BaseAddress = new Uri(cfg.BaseUrl.TrimEnd('/') + "/") };
        var body = new
        {
            model = string.IsNullOrWhiteSpace(cfg.Model) ? "qwen2.5-vl" : cfg.Model,
            messages,
            stream = false,
        };
        using var res = await http.PostAsJsonAsync("chat/completions", body, ct);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var reply = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()
               ?? "Готово.";
        _memory.AppendModelParts(new JsonArray(new JsonObject { ["text"] = reply }));
        return reply;
    }
}
