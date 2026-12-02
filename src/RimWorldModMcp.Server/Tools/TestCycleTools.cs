using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using RimWorldModMcp.Diagnostics;

namespace RimWorldModMcp.Server.Tools;

#pragma warning disable IDE1006 // 參數名刻意使用 snake_case，見 IndexTools 的說明。

/// <summary>Tools for testing mods in an isolated session and reading diagnostics.</summary>
[McpServerToolType]
public sealed class TestCycleTools(
    TestCycleService testCycle,
    TestSessionRegistry registry)
{
    private const string RunIdDescription = "Session run_id from run_test_cycle; omit if single active session, required if multiple.";

    // 新場次會清掉已結束場次的殘留連結，且執行的 Mod 與橋接建置可能存取外部服務。
    [McpServerTool(Name = "run_test_cycle", UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Launch RimWorld with the mod in an isolated save dir (build C# mods first; close non-MCP RimWorld instances). Returns run_id; supports concurrent sessions (waits ~40s if another is starting). Read errors with list_test_diagnostics.")]
    public TestSessionResult RunTestCycle(
        [Description("Mod directory to test.")]
        string path,
        [Description("Installed mod packageIds to enable alongside.")]
        string[]? companion_mods = null,
        [Description("Use -quicktest to load a test map directly.")]
        bool quicktest = true,
        [Description("Config file paths (not dirs, no ModsConfig.xml) to copy to session Config. Mod_<folder>_<class>.xml auto-renames for the tested mod.")]
        string[]? seed_config = null,
        [Description("Hide window via -NoWindow (still renders; suppresses crash dialogs).")]
        bool no_window = true,
        [Description("Zero volume in isolated Prefs.xml (needs existing Prefs.xml).")]
        bool mute = true,
        CancellationToken cancellationToken = default) => ToolGuard.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ToResult(testCycle.Start(path, companion_mods, quicktest, seed_config, no_window, mute), game: null);
    });

    [McpServerTool(Name = "test_status", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Report session bridge/daemon health and in-game state (null until bridge connects). Use wait_for_state=Playing to block until loaded.")]
    public Task<TestSessionResult> TestStatus(
        [Description("Block until game.program_state matches: Entry, MapInitializing, or Playing.")]
        string? wait_for_state = null,
        [Description("Max block seconds for wait_for_state (0-50).")]
        int wait_seconds = 30,
        [Description(RunIdDescription)]
        string? run_id = null,
        CancellationToken cancellationToken = default) => ToolGuard.RunAsync(async () =>
    {
        var target = ToolGuard.OneOf(wait_for_state, nameof(wait_for_state), "Entry", "MapInitializing", "Playing");
        var session = testCycle.Status(run_id);

        if (session.RunId is null)
        {
            return ToResult(session, game: null);
        }

        var gameState = registry.GameState(session.RunId);
        var state = gameState.Read();

        if (target is not null)
        {
            var (overrideSession, updatedState) = await WaitForTargetStateAsync(
                session.RunId, target, wait_seconds, state, cancellationToken).ConfigureAwait(false);
            if (overrideSession is not null)
            {
                return ToResult(overrideSession, updatedState);
            }

            state = updatedState;
        }

        // 狀態在等待期間可能已改變（例如被停止或清除），回傳時安全重讀。
        return registry.Exists(session.RunId)
            ? ToResult(testCycle.Status(session.RunId), state)
            : ToResult(TestSession.Idle, game: null);
    });

    private async Task<(TestSession? OverrideSession, GameStateRecord? State)> WaitForTargetStateAsync(
        string runId,
        string target,
        int waitSeconds,
        GameStateRecord? state,
        CancellationToken cancellationToken)
    {
        // 與 list_test_diagnostics 相同的理由：daemon 是另一個行程寫檔，只能輪詢，
        // 但把輪詢留在 server 端，agent 的一次呼叫就抵過原本十次「到了沒」。
        var gameState = registry.GameState(runId);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0, 50));

        while (!Reached(state, target) && elapsed.Elapsed < budget)
        {
            // 場次已停止或目錄被移除時立刻跳出，不必空等滿 50 秒。
            if (!registry.Exists(runId))
            {
                return (TestSession.Idle, null);
            }

            var current = registry.Sessions(runId).Read();
            if (current.State is not (TestCycleService.StateStarting or TestCycleService.StateRunning))
            {
                return (current, state);
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            state = gameState.Read();
        }

        return (null, state);
    }

    private static bool Reached(GameStateRecord? state, string target)
        => state is not null && string.Equals(state.ProgramState, target, StringComparison.OrdinalIgnoreCase);

    [McpServerTool(Name = "stop_test", UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Stop a test session: clean up temporary links/save data and stop daemon if last active session. Diagnostics remain readable by run_id.")]
    public TestSessionResult StopTest(
        [Description("Must be true.")]
        bool confirm = false,
        [Description("Also kill the game process.")]
        bool terminate_game = false,
        [Description(RunIdDescription)]
        string? run_id = null,
        CancellationToken cancellationToken = default) => ToolGuard.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!confirm)
        {
            // 補一個參數就能重試的情境，訊息必須送達呼叫端。
            throw new ModelContextProtocol.McpException("Stopping the test removes the links and terminates the daemon; confirm=true is required.");
        }

        return ToResult(testCycle.Stop(run_id, terminate_game), game: null);
    });

    [McpServerTool(Name = "list_test_diagnostics", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List deduplicated session diagnostics. Poll incrementally by passing previous latest_at/latest_sequence as since_at/since_sequence with wait_seconds > 0.")]
#pragma warning disable S107 // MCP 工具參數直接對應 inputSchema 契約，不可合併為物件
    public Task<ListDiagnosticsResult> ListTestDiagnostics(
        [Description("Filter: error, warning, diagnostic, loaded_mods, performance.")]
        string? type = null,
        [Description("Max chars per entry (100-20000; raise for full stack traces).")]
        int max_text_length = 600,
        [Description("Max results (1-500).")]
        int limit = 50,
        [Description("Unix-ms cursor (previous latest_at; 0 for all).")]
        long since_at = 0,
        [Description("Sequence cursor paired with since_at (previous latest_sequence; 0 with since_at=0).")]
        long since_sequence = 0,
        [Description("Long-poll seconds when empty (0-50).")]
        int wait_seconds = 0,
        [Description(RunIdDescription)]
        string? run_id = null,
        CancellationToken cancellationToken = default) => ToolGuard.RunAsync(async () =>
#pragma warning restore S107
    {
        var session = testCycle.Status(run_id);

        // 沒有任何場次時就是空清單。存取 store 會建出場次目錄，所以先擋掉。
        var diagnostics = session.RunId is null ? null : registry.Diagnostics(session.RunId);

        // 上限 50 秒：常見 MCP client 的單次工具呼叫逾時約 60 秒，超過的話 client 先報錯、
        // server 還在等，agent 看到的是工具壞掉而不是空結果。
        // (since_at, since_sequence) 是 DiagnosticCursor 的線上契約形狀：參數必須維持兩個
        // snake_case 欄位，內部先綁成一個游標再用，避免兩值散落傳遞。
        type = ToolGuard.OneOf(type, nameof(type), "error", "warning", "diagnostic", "loaded_mods", "performance");
        var since = new DiagnosticCursor(since_at, since_sequence);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(wait_seconds, 0, 50));
        var records = Filter(diagnostics?.ReadSince(since) ?? [], type);

        // 沒有新東西就等：daemon 是另一個行程寫檔，這裡只能輪詢，但把輪詢
        // 留在 server 端，agent 的一次呼叫就抵過原本十次「問了又沒有」。
        while (records.Count == 0 && diagnostics is not null && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            records = Filter(diagnostics.ReadSince(since), type);
        }

        var textLimit = Math.Clamp(max_text_length, 100, 20000);

        // crash loop 可以在幾秒內產生數千筆診斷，一定要有筆數與總回應字元上限——
        // 這是所有查詢型工具裡最容易爆量的一個。
        var effectiveLimit = Math.Clamp(limit, 1, 500);
        var (page, last) = OldestFirstPage(records, effectiveLimit, textLimit);

        // error_count / warning_count 是整個場次的**累計**數：不受 since_at 影響，
        // 也不受保留容量上限影響。數「保留中的紀錄」是錯的——crash loop 會在幾秒內
        // 塞滿 200 筆並開始淘汰，輪詢中的 agent 會看到數字從 500 掉回 180、甚至掉到 0，
        // 然後據此下「測試無錯誤」的結論。
        var totals = diagnostics?.Totals ?? new DiagnosticTotals();

        return new ListDiagnosticsResult
        {
            RunId = session.RunId,
            Results = [.. page.Select(r => ToSummary(r, textLimit))],
            Count = page.Count,
            TotalCount = records.Count,
            LimitReached = records.Count > page.Count,
            ErrorCount = totals.Error,
            WarningCount = totals.Warning,
            // 游標只能推進到「這一頁實際回傳」的最後一筆。複合鍵 (At, Sequence)
            // 讓同毫秒的整批也能切開：limit 是硬上限，被截掉的下半批在下一輪
            // 用這個 (latest_at, latest_sequence) 照樣拿得到。
            LatestAt = last?.At ?? since.At,
            LatestSequence = last?.Sequence ?? since.Sequence,
        };
    });

    /// <summary>單次 list_test_diagnostics 回應的總文字預算，避免 limit=500 × max_text_length=20000 產出 10 MB 回應。</summary>
    private const int MaxTotalDiagnosticChars = 512 * 1024;

    /// <summary>
    /// 依 (At, Sequence) 由舊到新取一頁。複合鍵保證同毫秒的整批有穩定全序，
    /// 切頁不會把同毫秒的筆整批帶上或漏掉，<paramref name="limit"/> 與總字元預算因此是硬上限。
    /// 回傳頁尾那筆當作下一頁的游標。
    /// </summary>
    private static (List<DiagnosticRecord> Page, DiagnosticRecord? Cursor) OldestFirstPage(
        IReadOnlyList<DiagnosticRecord> records, int limit, int textLimit)
    {
        if (records.Count == 0)
        {
            return ([], null);
        }

        var ordered = records.OrderBy(r => r.At).ThenBy(r => r.Sequence).ToList();
        var page = new List<DiagnosticRecord>(Math.Min(ordered.Count, limit));
        var totalChars = 0;

        foreach (var record in ordered)
        {
            if (page.Count >= limit)
            {
                break;
            }

            var entryChars = Math.Min(record.FirstLine.Length, textLimit)
                + (record.Text == record.FirstLine ? 0 : Math.Min(record.Text.Length, textLimit));

            // 至少保留第一筆，避免單筆超過預算導致游標永遠不前進。
            if (page.Count > 0 && totalChars + entryChars > MaxTotalDiagnosticChars)
            {
                break;
            }

            page.Add(record);
            totalChars += entryChars;
        }

        return (page, page[^1]);
    }

    private static IReadOnlyList<DiagnosticRecord> Filter(IReadOnlyList<DiagnosticRecord> records, string? type)
        => string.IsNullOrEmpty(type)
            ? records
            : [.. records.Where(r => string.Equals(r.Type, type, StringComparison.OrdinalIgnoreCase))];

    private static TestSessionResult ToResult(TestSession session, GameStateRecord? game) => new()
    {
        State = session.State,
        RunId = session.RunId,
        Mod = session.Mod,
        ActiveMods = session.ActiveMods,
        SkippedLoadAfter = ToolJson.NonEmpty(session.SkippedLoadAfter),
        Warnings = ToolJson.NonEmpty(session.Warnings),
        SaveData = session.SaveData,
        // Bridge 把 log 換到場次專屬檔案之後，共用的 Player.log 已經不是這一場的了。
        PlayerLog = session.SaveData is not null && File.Exists(PlayerLogTailer.RedirectedLogPath(session.SaveData))
            ? PlayerLogTailer.RedirectedLogPath(session.SaveData)
            : session.PlayerLog,
        BridgePort = session.BridgePort,
        BridgeState = session.Bridge?.State,
        BridgeOrigin = session.Bridge?.Origin,
        BridgeReason = session.Bridge?.Reason,
        DaemonState = session.Daemon?.State,
        DaemonReason = session.Daemon?.Reason,
        GamePid = session.GamePid,
        PreviousRun = session.PreviousRun,
        TerminatedDaemon = session.Terminated?.Daemon,
        TerminatedGame = session.Terminated?.Game,
        LinksRemaining = session.Links.Count > 0 ? [.. session.Links.Select(l => l.Link)] : null,
        Game = game is null ? null : new GameStateSummary
        {
            ProgramState = game.ProgramState,
            MapLoaded = game.MapLoaded,
            Tick = game.Tick,
            Paused = game.Paused,
            TimeSpeed = game.TimeSpeed,
            Loading = game.Loading,
            OpenWindows = game.OpenWindows,
            Colonists = game.Colonists,
            GameVersion = game.GameVersion,
            UptimeMs = game.UptimeMs,
            AgeMs = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - game.At),
        },
    };

    private static string? FormatDiagnosticText(string text, string firstLine, int maxTextLength)
    {
        if (text == firstLine)
        {
            return null;
        }

        if (text.Length > maxTextLength)
        {
            return text[..maxTextLength];
        }

        return text;
    }

    private static DiagnosticSummary ToSummary(DiagnosticRecord record, int maxTextLength) => new()
    {
        Type = record.Type,
        FirstLine = record.FirstLine.Length > maxTextLength ? record.FirstLine[..maxTextLength] : record.FirstLine,
        // 單行診斷的 text 就是 first_line，重複送一次沒有意義。
        Text = FormatDiagnosticText(record.Text, record.FirstLine, maxTextLength),
        TextTruncated = record.FirstLine.Length > maxTextLength || (record.Text != record.FirstLine && record.Text.Length > maxTextLength) ? true : null,
        Source = record.Source,
        Count = record.Count,
        At = record.At,
        Sequence = record.Sequence,
    };
}

/// <summary>Test session state.</summary>
public sealed record TestSessionResult
{
    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }

    [JsonPropertyName("mod")]
    public string? Mod { get; init; }

    [JsonPropertyName("active_mods")]
    public IReadOnlyList<string> ActiveMods { get; init; } = [];

    /// <summary>Soft load-after targets absent from the selection, hence skipped. Omitted when empty.</summary>
    [JsonPropertyName("skipped_load_after")]
    public IReadOnlyList<string>? SkippedLoadAfter { get; init; }

    /// <summary>Problems that did not block the launch but need fixing, e.g. a Harmony dependency masked by the Bridge's bundled Harmony. Omitted when empty.</summary>
    [JsonPropertyName("warnings")]
    public IReadOnlyList<string>? Warnings { get; init; }

    [JsonPropertyName("save_data")]
    public string? SaveData { get; init; }

    [JsonPropertyName("player_log")]
    public string? PlayerLog { get; init; }

    [JsonPropertyName("bridge_port")]
    public int BridgePort { get; init; }

    [JsonPropertyName("bridge_state")]
    public string? BridgeState { get; init; }

    /// <summary>prebuilt (shipped with the tool, no SDK needed) or built (compiled locally against the installed game).</summary>
    [JsonPropertyName("bridge_origin")]
    public string? BridgeOrigin { get; init; }

    [JsonPropertyName("bridge_reason")]
    public string? BridgeReason { get; init; }

    /// <summary>started, reused, or unavailable.</summary>
    [JsonPropertyName("daemon_state")]
    public string? DaemonState { get; init; }

    /// <summary>Why the daemon is unavailable. Bridge diagnostics fall back to Player.log when set.</summary>
    [JsonPropertyName("daemon_reason")]
    public string? DaemonReason { get; init; }

    [JsonPropertyName("game_pid")]
    public int? GamePid { get; init; }

    [JsonPropertyName("previous_run")]
    public string? PreviousRun { get; init; }

    [JsonPropertyName("terminated_daemon")]
    public bool? TerminatedDaemon { get; init; }

    [JsonPropertyName("terminated_game")]
    public bool? TerminatedGame { get; init; }

    /// <summary>
    /// Links that could not be removed after stopping. Usually the game still holds them —
    /// close the game and call stop_test again to finish cleanup. Omitted when empty.
    /// </summary>
    [JsonPropertyName("links_remaining")]
    public IReadOnlyList<string>? LinksRemaining { get; init; }

    /// <summary>In-game state last reported by the bridge; null until the bridge connects. Only test_status fills it.</summary>
    [JsonPropertyName("game")]
    public GameStateSummary? Game { get; init; }
}

/// <summary>In-game state as reported by the bridge.</summary>
public sealed record GameStateSummary
{
    /// <summary>Entry (main menu), MapInitializing, or Playing.</summary>
    [JsonPropertyName("program_state")]
    public required string ProgramState { get; init; }

    [JsonPropertyName("map_loaded")]
    public required bool MapLoaded { get; init; }

    [JsonPropertyName("tick")]
    public required int Tick { get; init; }

    [JsonPropertyName("paused")]
    public required bool Paused { get; init; }

    [JsonPropertyName("time_speed")]
    public string? TimeSpeed { get; init; }

    /// <summary>A long operation (loading, map generation) is running or queued.</summary>
    [JsonPropertyName("loading")]
    public required bool Loading { get; init; }

    /// <summary>Open window type names, bottom to top. A Dialog_* here usually means something is blocking the game.</summary>
    [JsonPropertyName("open_windows")]
    public IReadOnlyList<string> OpenWindows { get; init; } = [];

    [JsonPropertyName("colonists")]
    public required int Colonists { get; init; }

    [JsonPropertyName("game_version")]
    public string? GameVersion { get; init; }

    [JsonPropertyName("uptime_ms")]
    public required long UptimeMs { get; init; }

    /// <summary>Milliseconds since this report arrived. The bridge sends at least every 5 seconds; a much larger value means the game stopped responding.</summary>
    [JsonPropertyName("age_ms")]
    public required long AgeMs { get; init; }
}

/// <summary>Diagnostic listing.</summary>
public sealed record ListDiagnosticsResult
{
    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }

    [JsonPropertyName("results")]
    public required IReadOnlyList<DiagnosticSummary> Results { get; init; }

    [JsonPropertyName("count")]
    public required int Count { get; init; }

    /// <summary>Total matching type and since_at; above count means limit cut some off.</summary>
    [JsonPropertyName("total_count")]
    public required int TotalCount { get; init; }

    [JsonPropertyName("limit_reached")]
    public required bool LimitReached { get; init; }

    /// <summary>
    /// Whole-session error count, regardless of type and since_at. Cumulative: it never
    /// decreases, even when individual diagnostics are evicted by the retention cap.
    /// </summary>
    [JsonPropertyName("error_count")]
    public required int ErrorCount { get; init; }

    /// <summary>Whole-session warning count, regardless of type and since_at. Cumulative, like error_count.</summary>
    [JsonPropertyName("warning_count")]
    public required int WarningCount { get; init; }

    /// <summary>
    /// Cursor for the next poll: pass it back as since_at.
    /// Equals since_at when nothing was returned.
    /// </summary>
    [JsonPropertyName("latest_at")]
    public required long LatestAt { get; init; }

    /// <summary>
    /// Second half of the polling cursor: pass back as since_sequence alongside latest_at.
    /// Pins the exact position when several entries share latest_at's millisecond.
    /// </summary>
    [JsonPropertyName("latest_sequence")]
    public required long LatestSequence { get; init; }
}

/// <summary>One diagnostic.</summary>
public sealed record DiagnosticSummary
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("first_line")]
    public required string FirstLine { get; init; }

    /// <summary>Full text, possibly truncated. Omitted when the diagnostic is a single line (identical to first_line).</summary>
    [JsonPropertyName("text")]
    public string? Text { get; init; }

    /// <summary>Only present (true) when text was truncated by max_text_length.</summary>
    [JsonPropertyName("text_truncated")]
    public bool? TextTruncated { get; init; }

    /// <summary>bridge or player.log.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    /// <summary>Occurrence count of this diagnostic in this session.</summary>
    [JsonPropertyName("count")]
    public required int Count { get; init; }

    [JsonPropertyName("at")]
    public required long At { get; init; }

    /// <summary>Write sequence; together with at, forms the pagination cursor (latest_sequence).</summary>
    [JsonPropertyName("sequence")]
    public required long Sequence { get; init; }
}
