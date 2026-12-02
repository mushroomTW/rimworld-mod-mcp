using RimWorldModMcp.Diagnostics;

namespace RimWorldModMcp.Server.Tests;

/// <summary>測試工具回傳給 agent 的形狀：以 daemon 寫進 store 的資料為輸入，經完整的 MCP 管線讀出。</summary>
public sealed class TestCycleToolTests
{
    private const string RunId = "1700000000-0123abcd";

    private McpServerFixture _server = null!;
    private TestSessionRegistry _registry = null!;
    private DiagnosticStore _diagnostics = null!;
    private GameStateStore _gameState = null!;

    [SetUp]
    public async Task SetUp()
    {
        _server = await McpServerFixture.StartAsync();
        _registry = new TestSessionRegistry(_server.Store);

        // 沒有擁有者的進行中場次：省略 run_id 時工具會接手它（等同 MCP server 重啟後留下的場次）。
        _registry.Sessions(RunId).Write(new TestSession { State = "running", RunId = RunId });
        _diagnostics = _registry.Diagnostics(RunId);
        _gameState = _registry.GameState(RunId);
    }

    [TearDown]
    public async Task TearDown() => await _server.DisposeAsync();

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs)
        => pairs.ToDictionary(p => p.Key, p => p.Value);

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    [Test]
    public async Task StatusIsIdleWithoutGameStateOnAFreshStore()
    {
        _registry.Delete(RunId);

        var status = await _server.CallAsync("test_status");

        Assert.Equal("idle", status.GetProperty("state").GetString());
        Assert.False(status.TryGetProperty("game", out _));

        var diagnostics = await _server.CallAsync("list_test_diagnostics");
        Assert.Equal(0, diagnostics.GetProperty("count").GetInt32());
    }

    /// <summary>同時有多個場次時，run_id 選出要看的那一場，各場的診斷與遊戲狀態互不混雜。</summary>
    [Test]
    public async Task RunIdSelectsOneOfSeveralSessions()
    {
        const string otherRun = "1700000001-89abcdef";
        _registry.Sessions(otherRun).Write(new TestSession { State = "running", RunId = otherRun });
        _registry.GameState(otherRun).Write(new GameStateRecord { ProgramState = "Playing", At = Now() });
        _registry.Diagnostics(otherRun).Add("error", "other", "other", "bridge", otherRun);
        _gameState.Write(new GameStateRecord { ProgramState = "Entry", At = Now() });

        var status = await _server.CallAsync("test_status", Args(("run_id", otherRun)));
        Assert.Equal(otherRun, status.GetProperty("run_id").GetString());
        Assert.Equal("Playing", status.GetProperty("game").GetProperty("program_state").GetString());

        var mine = await _server.CallAsync("list_test_diagnostics", Args(("run_id", RunId)));
        Assert.Equal(0, mine.GetProperty("count").GetInt32());

        var other = await _server.CallAsync("list_test_diagnostics", Args(("run_id", otherRun)));
        Assert.Equal("other", other.GetProperty("results")[0].GetProperty("first_line").GetString());
    }

    /// <summary>省略 run_id 而候選不只一個時不替呼叫端猜，要求指定。</summary>
    [Test]
    public async Task OmittedRunIdIsRejectedWhenSeveralSessionsQualify()
    {
        const string otherRun = "1700000001-89abcdef";
        _registry.Sessions(otherRun).Write(new TestSession { State = "running", RunId = otherRun });

        var error = (await Assert.ThrowsAsync<InvalidOperationException>(() => _server.CallAsync("test_status"))).Message;

        Assert.Contains("pass run_id", error, StringComparison.Ordinal);
    }

    [Test]
    public async Task UnknownRunIdIsAnError()
    {
        var error = (await Assert.ThrowsAsync<InvalidOperationException>(() => _server.CallAsync("test_status", Args(("run_id", "1700000002-00000000"))))).Message;

        Assert.Contains("No test session", error, StringComparison.Ordinal);
    }

    [Test]
    public async Task StatusReportsTheBridgeGameState()
    {
        _gameState.Write(new GameStateRecord
        {
            ProgramState = "Playing",
            MapLoaded = true,
            Tick = 900,
            Paused = true,
            TimeSpeed = "Paused",
            Loading = false,
            OpenWindows = ["Dialog_MessageBox"],
            Colonists = 3,
            GameVersion = "1.6.4871",
            UptimeMs = 30000,
            At = Now() - 1500,
        });

        var status = await _server.CallAsync("test_status");
        var game = status.GetProperty("game");

        Assert.Equal("Playing", game.GetProperty("program_state").GetString());
        Assert.True(game.GetProperty("map_loaded").GetBoolean());
        Assert.Equal(900, game.GetProperty("tick").GetInt32());
        Assert.True(game.GetProperty("paused").GetBoolean());
        Assert.Equal(["Dialog_MessageBox"], game.GetProperty("open_windows").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal(3, game.GetProperty("colonists").GetInt32());
        Assert.InRange(game.GetProperty("age_ms").GetInt64(), 1500, 60000);
    }

    /// <summary>wait_for_state 在狀態到達前持續等待，到達後立刻回來。</summary>
    [Test]
    public async Task WaitForStateReturnsOnceTheStateIsReached()
    {
        _gameState.Write(new GameStateRecord { ProgramState = "Entry", At = Now() });

        var call = _server.CallAsync("test_status", Args(("wait_for_state", "playing"), ("wait_seconds", 20)));

        await Task.Delay(1200);
        Assert.False(call.IsCompleted);

        _gameState.Write(new GameStateRecord { ProgramState = "Playing", At = Now() });

        var status = await call.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Playing", status.GetProperty("game").GetProperty("program_state").GetString());
    }

    /// <summary>逾時不是錯誤：回目前狀態，讓 agent 自己判斷要不要再等。</summary>
    [Test]
    public async Task WaitForStateTimesOutWithTheCurrentState()
    {
        _gameState.Write(new GameStateRecord { ProgramState = "Entry", At = Now() });

        var status = await _server.CallAsync("test_status", Args(("wait_for_state", "Playing"), ("wait_seconds", 1)));

        Assert.Equal("Entry", status.GetProperty("game").GetProperty("program_state").GetString());
    }

    [Test]
    public async Task DiagnosticsListFiltersByTypeButCountsTheWholeSession()
    {
        _diagnostics.Add("error", "NullReferenceException", "NullReferenceException\n  at Verse.Thing.Tick()", "bridge", "run-1");
        _diagnostics.Add("error", "Other failure", "Other failure", "bridge", "run-1");
        _diagnostics.Add("warning", "Slow tick", "Slow tick", "player.log", "run-1");

        var result = await _server.CallAsync("list_test_diagnostics", Args(("type", "warning")));

        Assert.Equal(1, result.GetProperty("count").GetInt32());
        Assert.Equal(1, result.GetProperty("total_count").GetInt32());
        Assert.Equal(2, result.GetProperty("error_count").GetInt32());
        Assert.Equal(RunId, result.GetProperty("run_id").GetString());
        Assert.Equal(1, result.GetProperty("warning_count").GetInt32());
        Assert.False(result.GetProperty("limit_reached").GetBoolean());

        var entry = result.GetProperty("results")[0];
        Assert.Equal("warning", entry.GetProperty("type").GetString());
        Assert.Equal("player.log", entry.GetProperty("source").GetString());

        // 單行診斷不重複送 text；未截斷省略 text_truncated；run_id 已提到頂層且移除無用的 hash。
        Assert.False(entry.TryGetProperty("text", out _));
        Assert.False(entry.TryGetProperty("text_truncated", out _));
        Assert.False(entry.TryGetProperty("run_id", out _));
        Assert.False(entry.TryGetProperty("hash", out _));
    }

    [Test]
    public async Task DiagnosticsListTruncatesLongTextAndSaysSo()
    {
        var stack = string.Join("\n", Enumerable.Range(0, 40).Select(i => $"  at Verse.Frame{i}.Tick()"));
        _diagnostics.Add("error", "boom", "boom\n" + stack, "bridge", "run-1");

        var result = await _server.CallAsync("list_test_diagnostics", Args(("max_text_length", 100)));
        var entry = result.GetProperty("results")[0];

        Assert.True(entry.GetProperty("text_truncated").GetBoolean());
        Assert.Equal(100, entry.GetProperty("text").GetString()!.Length);

        // 要完整堆疊就把上限調大。
        var full = (await _server.CallAsync("list_test_diagnostics", Args(("max_text_length", 20000)))).GetProperty("results")[0];

        Assert.False(full.TryGetProperty("text_truncated", out _));
        Assert.EndsWith("Frame39.Tick()", full.GetProperty("text").GetString());
    }

    /// <summary>
    /// since_at 是輪詢游標的第一半：拿上一次的 latest_at 回傳，只會看到之後的新東西。
    /// 游標是複合鍵 (latest_at, latest_sequence)——同毫秒可能有多筆，只傳時間會漏掉
    /// 同一毫秒的下半批或把同毫秒的舊筆重複撈回。
    /// </summary>
    [Test]
    public async Task SinceAtCursorOnlyReturnsNewerEntries()
    {
        _diagnostics.Add("error", "first", "first", "bridge", "run-1");

        var initial = await _server.CallAsync("list_test_diagnostics");
        var cursor = initial.GetProperty("latest_at").GetInt64();
        var sequence = initial.GetProperty("latest_sequence").GetInt64();
        Assert.Equal(1, initial.GetProperty("count").GetInt32());

        var nothing = await _server.CallAsync("list_test_diagnostics", Args(("since_at", cursor), ("since_sequence", sequence)));
        Assert.Equal(0, nothing.GetProperty("count").GetInt32());
        Assert.Equal(cursor, nothing.GetProperty("latest_at").GetInt64());
        Assert.Equal(sequence, nothing.GetProperty("latest_sequence").GetInt64());

        await Task.Delay(5); // 讓新紀錄的時間戳大於游標。
        _diagnostics.Add("error", "second", "second", "bridge", "run-1");

        var newer = await _server.CallAsync("list_test_diagnostics", Args(("since_at", cursor), ("since_sequence", sequence)));
        Assert.Equal(1, newer.GetProperty("count").GetInt32());
        Assert.Equal("second", newer.GetProperty("results")[0].GetProperty("first_line").GetString());
    }

    /// <summary>
    /// 一次冒出超過 limit 筆時，游標只能推進到本頁最後一筆；之前取的是全部的最大值，
    /// 被截掉的下一輪就永遠拿不到。crash loop 幾秒內就會超過預設的 50 筆。
    /// 游標是複合鍵 (latest_at, latest_sequence)：只追時間的話，同毫秒的多筆
    /// 會在下一頁被重複帶上或漏掉。
    /// </summary>
    [Test]
    public async Task CursorNeverSkipsEntriesCutOffByTheLimit()
    {
        for (var i = 0; i < 5; i++)
        {
            _diagnostics.Add("error", $"e{i}", $"e{i}", "bridge", "run-1");
            await Task.Delay(3); // 時間戳遞增，頁面切割才有意義。
        }

        var seen = new List<string>();
        long cursor = 0;
        long sequence = 0;

        for (var page = 0; page < 5; page++)
        {
            var result = await _server.CallAsync("list_test_diagnostics", Args(("limit", 2), ("since_at", cursor), ("since_sequence", sequence)));
            seen.AddRange(result.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("first_line").GetString()!));
            cursor = result.GetProperty("latest_at").GetInt64();
            sequence = result.GetProperty("latest_sequence").GetInt64();

            if (result.GetProperty("count").GetInt32() == 0)
            {
                break;
            }
        }

        Assert.Equal(["e0", "e1", "e2", "e3", "e4"], seen);
    }

    [Test]
    public async Task StopTestRequiresConfirmation()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _server.CallAsync("stop_test"));

        Assert.Contains("confirm=true", error.Message);
    }
}
