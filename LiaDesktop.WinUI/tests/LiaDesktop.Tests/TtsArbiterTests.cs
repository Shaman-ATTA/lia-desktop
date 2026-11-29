using LiaDesktop.Services;
using Xunit;

namespace LiaDesktop.Tests;

/// <summary>
/// Offline arbitration matrix — fake engines, no network / WinRT / SAPI.
/// Every case must end with playable audio within the overall budget.
/// </summary>
public class TtsArbiterTests
{
    const int BudgetMs = 2500;

    static TtsArbiterOptions FastOpts => new()
    {
        EdgePlayableDeadlineMs = 200,
        EdgeAbandonMs = 400,
        BackupDeferMs = 50,
        BackupAbandonMs = 400,
        StaAbandonMs = 400,
        OverallBudgetMs = BudgetMs,
    };

    static string WritePlayable(string tag)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lia-fake-{tag}-{Guid.NewGuid():N}.wav");
        TtsFallbackWav.WriteSineWav(path, seconds: 0.5, hz: 520);
        Assert.True(new FileInfo(path).Length >= 10_000);
        return path;
    }

    static TtsArbiter Build(
        ITtsSynthEngine edge,
        ITtsSynthEngine backup,
        ITtsSynthEngine? sta,
        TtsArbiterOptions? opts = null)
    {
        return new TtsArbiter(
            edge,
            backup,
            sta,
            fallbackWav: TtsFallbackWav.WriteBeepWav,
            playable: new TtsBytePlayableCheck(),
            options: opts ?? FastOpts);
    }

    [Fact]
    public async Task EdgeOk_plays_edge_within_budget()
    {
        var edge = new FakeEngine("edge-ws", async (_, _) =>
        {
            await Task.Delay(30);
            return WritePlayable("edge");
        });
        var backup = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(5000);
            return WritePlayable("backup-late");
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Build(edge, backup, sta: null).RunAsync("привет");
        sw.Stop();

        Assert.Equal("edge-ws", r.Engine);
        Assert.True(File.Exists(r.Path));
        Assert.True(sw.ElapsedMilliseconds < BudgetMs, $"elapsed={sw.ElapsedMilliseconds}");
        Assert.Contains("EdgePlayable", r.PhaseLog);
    }

    [Fact]
    public async Task EdgeSlow_plays_backup()
    {
        var edge = new FakeEngine("edge-ws", async (_, _) =>
        {
            await Task.Delay(800); // past deadline 200
            return WritePlayable("edge-slow");
        });
        var backup = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(40);
            return WritePlayable("backup");
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Build(edge, backup, sta: null).RunAsync("медленно");
        sw.Stop();

        Assert.Equal("sapi", r.Engine);
        Assert.True(sw.ElapsedMilliseconds < BudgetMs);
        Assert.Contains("EdgeDeadline", r.PhaseLog);
        Assert.Contains("BackupPlayable", r.PhaseLog);
    }

    [Fact]
    public async Task EdgeZombieSocket_never_completes_plays_backup()
    {
        var edge = new FakeEngine("edge-ws", async (_, ct) =>
        {
            // Hung connect — never returns (zombie warm).
            await Task.Delay(60_000, CancellationToken.None);
            return WritePlayable("zombie");
        });
        var backup = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(20);
            return WritePlayable("backup");
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Build(edge, backup, sta: null).RunAsync("зомби");
        sw.Stop();

        Assert.Equal("sapi", r.Engine);
        Assert.True(sw.ElapsedMilliseconds < BudgetMs);
        Assert.True(
            r.PhaseLog.Contains("EdgeDeadline") || r.PhaseLog.Contains("EdgeAbandon"),
            r.PhaseLog);
    }

    [Fact]
    public async Task EdgePartialThenStall_unplayable_then_hang_plays_backup()
    {
        // Completes "fast" with empty/unplayable path (partial bytes / gate fail).
        var edge = new FakeEngine("edge-ws", async (_, _) =>
        {
            await Task.Delay(20);
            var empty = Path.Combine(Path.GetTempPath(), $"lia-partial-{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(empty, new byte[120]); // too small
            return empty;
        });
        var backup = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(15);
            return WritePlayable("backup");
        });

        var r = await Build(edge, backup, sta: null).RunAsync("partial");
        Assert.Equal("sapi", r.Engine);
        Assert.Contains("EdgeUnplayable", r.PhaseLog);
    }

    [Fact]
    public async Task EdgeEmptyFile_plays_backup()
    {
        var edge = new FakeEngine("edge-ws", async (_, _) =>
        {
            await Task.Delay(10);
            var p = Path.Combine(Path.GetTempPath(), $"lia-empty-{Guid.NewGuid():N}.wav");
            await File.WriteAllBytesAsync(p, Array.Empty<byte>());
            return p;
        });
        var backup = new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(WritePlayable("backup")));

        var r = await Build(edge, backup, sta: null).RunAsync("empty");
        Assert.Equal("sapi", r.Engine);
        Assert.False(string.IsNullOrEmpty(r.Path));
        Assert.True(new FileInfo(r.Path!).Length >= 10_000);
    }

    [Fact]
    public async Task WinRtHang_abandons_plays_sta()
    {
        var edge = new FakeEngine("edge-ws", async (_, _) =>
        {
            await Task.Delay(10);
            return null; // miss
        });
        var backup = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(60_000); // hung WinRT
            return WritePlayable("winrt-late");
        });
        var sta = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(20);
            return WritePlayable("sta");
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Build(edge, backup, sta).RunAsync("winrt-hang");
        sw.Stop();

        Assert.Equal("sapi", r.Engine);
        Assert.True(sw.ElapsedMilliseconds < BudgetMs, $"elapsed={sw.ElapsedMilliseconds}");
        Assert.Contains("BackupAbandon", r.PhaseLog);
        Assert.Contains("StaPlayable", r.PhaseLog);
    }

    [Fact]
    public async Task WinRtThrows_plays_sta()
    {
        var edge = new FakeEngine("edge-ws", (_, _) => Task.FromResult<string?>(null));
        var backup = new FakeEngine("sapi", (_, _) =>
            Task.FromException<string?>(new InvalidOperationException("WinRT boom")));
        var sta = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(10);
            return WritePlayable("sta");
        });

        var r = await Build(edge, backup, sta).RunAsync("winrt-throw");
        Assert.Equal("sapi", r.Engine);
        Assert.Contains("StaPlayable", r.PhaseLog);
    }

    [Fact]
    public async Task SapiHang_plays_fallback_wav()
    {
        var edge = new FakeEngine("edge-ws", (_, _) => Task.FromResult<string?>(null));
        var backup = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(60_000);
            return WritePlayable("backup");
        });
        var sta = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(60_000);
            return WritePlayable("sta");
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Build(edge, backup, sta).RunAsync("all-hang");
        sw.Stop();

        Assert.Equal("fallback-wav", r.Engine);
        Assert.True(File.Exists(r.Path));
        Assert.True(new FileInfo(r.Path).Length >= 10_000);
        Assert.True(sw.ElapsedMilliseconds < BudgetMs, $"elapsed={sw.ElapsedMilliseconds}");
        Assert.Contains("TakeFallback", r.PhaseLog);
    }

    [Fact]
    public async Task AllFail_plays_fallback_wav()
    {
        var edge = new FakeEngine("edge-ws", (_, _) => Task.FromResult<string?>(null));
        var backup = new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(null));
        var sta = new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(null));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Build(edge, backup, sta).RunAsync("all-fail");
        sw.Stop();

        Assert.Equal("fallback-wav", r.Engine);
        Assert.NotNull(r.Path);
        Assert.True(new FileInfo(r.Path).Length >= 10_000);
        Assert.True(sw.ElapsedMilliseconds < BudgetMs);
    }

    [Fact]
    public async Task AnswerMode_allFail_returns_none_not_beep()
    {
        var opts = new TtsArbiterOptions
        {
            EdgePlayableDeadlineMs = 100,
            EdgeAbandonMs = 200,
            BackupDeferMs = 20,
            BackupAbandonMs = 100,
            StaAbandonMs = 100,
            OverallBudgetMs = 800,
            AllowBeepFallback = false,
            CancelEdgeOnDeadline = false,
        };
        var edge = new FakeEngine("edge-ws", (_, _) => Task.FromResult<string?>(null));
        var backup = new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(null));
        var sta = new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(null));
        var r = await Build(edge, backup, sta, opts).RunAsync("answer-mode");
        Assert.Equal("none", r.Engine);
        Assert.True(string.IsNullOrEmpty(r.Path));
        Assert.Contains("NoBeepAnswerMode", r.PhaseLog);
    }

    [Fact]
    public async Task AnswerMode_lateEdge_still_returns_edge()
    {
        var opts = new TtsArbiterOptions
        {
            EdgePlayableDeadlineMs = 80,
            EdgeAbandonMs = 900,
            BackupDeferMs = 500,
            BackupAbandonMs = 50,
            StaAbandonMs = 50,
            OverallBudgetMs = 1200,
            AllowBeepFallback = false,
            CancelEdgeOnDeadline = false,
        };
        var edge = new FakeEngine("edge-ws", async (_, _) =>
        {
            await Task.Delay(250); // past deadline, before overall budget
            return WritePlayable("late-edge");
        });
        var backup = new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(null));
        var r = await Build(edge, backup, null, opts).RunAsync("late");
        Assert.Equal("edge-ws", r.Engine);
        Assert.True(File.Exists(r.Path));
        Assert.True(
            r.PhaseLog.Contains("LateEdgePlayable", StringComparison.Ordinal)
            || r.PhaseLog.Contains("LateEdgeDuring", StringComparison.Ordinal)
            || r.PhaseLog.Contains("LateEdgeBefore", StringComparison.Ordinal),
            r.PhaseLog);
    }

    [Fact]
    public async Task AnswerMode_lateEdge_beats_slow_backup_wait()
    {
        // Production-like: long backup window must not block a late-but-ready Edge file.
        var opts = new TtsArbiterOptions
        {
            EdgePlayableDeadlineMs = 80,
            EdgeAbandonMs = 2000,
            BackupDeferMs = 50,
            BackupAbandonMs = 2000,
            StaAbandonMs = 2000,
            OverallBudgetMs = 2500,
            AllowBeepFallback = false,
            CancelEdgeOnDeadline = false,
        };
        var edge = new FakeEngine("edge-ws", async (_, _) =>
        {
            await Task.Delay(200);
            return WritePlayable("late-edge-fast");
        });
        var backup = new FakeEngine("sapi", async (_, _) =>
        {
            await Task.Delay(5000); // would blow the budget if we waited on it
            return WritePlayable("backup-late");
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Build(edge, backup, null, opts).RunAsync("late-vs-backup");
        sw.Stop();
        Assert.Equal("edge-ws", r.Engine);
        Assert.True(File.Exists(r.Path));
        Assert.True(sw.ElapsedMilliseconds < 800, $"took {sw.ElapsedMilliseconds}ms — should take late Edge promptly");
        Assert.Contains("LateEdgeDuringBackup", r.PhaseLog);
    }

    [Fact]
    public async Task Matrix_every_case_ends_with_audio()
    {
        var cases = new (string Name, Func<Task<TtsArbiterResult>> Run)[]
        {
            ("edge-ok", async () => await Build(
                new FakeEngine("edge-ws", async (_, _) => { await Task.Delay(20); return WritePlayable("e"); }),
                new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(null)),
                null).RunAsync("a")),
            ("edge-slow", async () => await Build(
                new FakeEngine("edge-ws", async (_, _) => { await Task.Delay(900); return WritePlayable("e"); }),
                new FakeEngine("sapi", async (_, _) => { await Task.Delay(10); return WritePlayable("b"); }),
                null).RunAsync("b")),
            ("all-fail", async () => await Build(
                new FakeEngine("edge-ws", (_, _) => Task.FromResult<string?>(null)),
                new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(null)),
                new FakeEngine("sapi", (_, _) => Task.FromResult<string?>(null))).RunAsync("c")),
        };

        foreach (var (name, run) in cases)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await run();
            sw.Stop();
            Assert.True(File.Exists(r.Path), name);
            Assert.True(new FileInfo(r.Path).Length >= 10_000, $"{name} bytes");
            Assert.True(sw.ElapsedMilliseconds < BudgetMs, $"{name} elapsed={sw.ElapsedMilliseconds}");
            Assert.False(string.IsNullOrEmpty(r.Engine), name);
            Assert.NotEqual("none", r.Engine); // must never be none
        }
    }

    sealed class FakeEngine : ITtsSynthEngine
    {
        readonly Func<string, CancellationToken, Task<string?>> _impl;
        public string Name { get; }
        public FakeEngine(string name, Func<string, CancellationToken, Task<string?>> impl)
        {
            Name = name;
            _impl = impl;
        }
        public Task<string?> SynthesizeAsync(string text, CancellationToken cancelBestEffort)
            => _impl(text, cancelBestEffort);
    }
}
