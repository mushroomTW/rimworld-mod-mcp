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
    private const string RunIdDescription = "Test session to use: the run_id returned by run_test_cycle. Omit it to use the only active session started from this server (or the one left by a restarted server, else this server's latest). Required when this server has several active sessions.";

    // 新場次會清掉已結束場次的殘留連結，且執行的 Mod 與橋接建置可能存取外部服務。
    [McpServerTool(Name = "run_test_cycle", UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Launch RimWorld with the given mod in an isolated save directory; the user's saves and settings stay untouched. Build C# mods first; after launch, read errors with list_test_diagnostics. Several sessions can run at once, each with its own run_id; while another session's game is still starting, this waits up to about 40 seconds. RimWorld instances not started by run_test_cycle must be closed. Testing the same packageId from two different folders at once is refused.")]
    public TestSessionResult RunTestCycle(
        [Description("Directory of the mod to test.")]
        string path,
        [Description("packageIds of installed mods to enable alongside, e.g. the mod you are patching or checking compatibility with.")]
        string[]? companion_mods = null,
        [Description("Launch with -quicktest to skip the main menu and load a test map directly.")]
        bool quicktest = true,
        [Description("Array of config file paths (not a folder; a bare string or directory is rejected) to copy into the isolated session's Config directory before launch, e.g. the mod's saved ModSettings. Files named Mod_<folder>_<class>.xml are renamed to match the test session's mod folder so RimWorld picks them up, unless <folder> belongs to another active mod (a companion or dependency), whose settings keep their name. ModsConfig.xml is rejected.")]
        string[]? seed_config = null,
        [Description("Launch with -NoWindow (default): the game window stays hidden but the game still renders, so screenshots work (RimWorld 1.7). Crash dialogs are suppressed too; read errors with list_test_diagnostics. Pass false to show the game window.")]
        bool no_window = true,
        [Description("Mute the game (default): volume prefs in the isolated session are set to 0, your own settings stay untouched. Needs an existing Prefs.xml; without one the game uses its default volume. Pass false to hear audio.")]
        bool mute = true) => ToolGuard.Run(() =>
        ToResult(testCycle.Start(path, companion_mods, quicktest, seed_config, no_window, mute), game: null));

    [McpServerTool(Name = "test_status", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Report a test session's state: whether the bridge and diagnostics daemon are healthy, and game (the in-game state the bridge last reported: program_state Entry/MapInitializing/Playing, map_loaded, tick, paused, loading, open_windows, age_ms). game is null until the bridge reports. Pass wait_for_state to block until program_state reaches it, e.g. wait_for_state=Playing before checking for errors.")]
    public Task<TestSessionResult> TestStatus(
        [Description("Long-poll until game.program_state equals this value (Entry, MapInitializing, or Playing; case-insensitive). Returns the current state when wait_seconds elapses first.")]
        string? wait_for_state = null,
        [Description("How long wait_for_state may block, 0-50 seconds. Keep it below your client's tool-call timeout.")]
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
            // 與 list_test_diagnostics 相同的理由：daemon 是另一個行程寫檔，只能輪詢，
            // 但把輪詢留在 server 端，agent 的一次呼叫就抵過原本十次「到了沒」。
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(wait_seconds, 0, 50));

            while (!Reached(state, target) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                state = gameState.Read();
            }
        }

        // 狀態在等待期間可能已改變（例如被停止），回傳時重讀一次。
        return ToResult(testCycle.Status(session.RunId), state);
    });

    private static bool Reached(GameStateRecord? state, string target)
        => state is not null && string.Equals(state.ProgramState, target, StringComparison.OrdinalIgnoreCase);

    [McpServerTool(Name = "stop_test", UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Stop a test session: remove its temporary links (those still used by other running sessions stay), clean up its temporary save data, and terminate the diagnostics daemon once no other session is running. Its diagnostics stay readable by run_id afterwards.")]
    public TestSessionResult StopTest(
        [Description("Must be explicitly true to proceed.")]
        bool confirm = false,
        [Description("Also terminate the game process; otherwise the user closes the game themselves.")]
        bool terminate_game = false,
        [Description(RunIdDescription)]
        string? run_id = null) => ToolGuard.Run(() =>
    {
        if (!confirm)
        {
            // 補一個參數就能重試的情境，訊息必須送達呼叫端。
            throw new ModelContextProtocol.McpException("Stopping the test removes the links and terminates the daemon; confirm=true is required.");
        }

        return ToResult(testCycle.Stop(run_id, terminate_game), game: null);
    });

    [McpServerTool(Name = "list_test_diagnostics", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List errors and warnings collected in this test session. Identical entries are merged with an occurrence count. To poll: pass the previous result's latest_at (and latest_sequence) as since_at (and since_sequence) and a wait_seconds so the call blocks until something new arrives instead of re-reading the whole list.")]
    public Task<ListDiagnosticsResult> ListTestDiagnostics(
        [Description("Return only this type: error, warning, diagnostic, loaded_mods, or performance.")]
        string? type = null,
        [Description("Character limit per entry, 100-20000; the default keeps the message and the top frames; raise it for the full stack trace.")]
        int max_text_length = 600,
        [Description("Maximum results, 1-500.")]
        int limit = 50,
        [Description("Only entries new or re-occurring after this Unix-millisecond timestamp (use latest_at from the previous call). 0 returns everything.")]
        long since_at = 0,
        [Description("Second half of the polling cursor: the previous page's last entry sequence (use latest_sequence from the previous call). Combined with since_at it pins the exact position, so entries sharing since_at's millisecond are still returned exactly once. Use 0 when since_at is 0.")]
        long since_sequence = 0,
        [Description("Long-poll: when nothing matches, keep waiting up to this many seconds (0-50) for new entries before returning. Keep it below your client's tool-call timeout.")]
        int wait_seconds = 0,
        [Description(RunIdDescription)]
        string? run_id = null,
        CancellationToken cancellationToken = default) => ToolGuard.RunAsync(async () =>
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

        // crash loop 可以在幾秒內產生數千筆診斷，一定要有筆數上限——
        // 這是所有查詢型工具裡最容易爆量的一個。
        var effectiveLimit = Math.Clamp(limit, 1, 500);
        var (page, last) = OldestFirstPage(records, effectiveLimit);

        // error_count / warning_count 是整個場次的**累計**數：不受 since_at 影響，
        // 也不受保留容量上限影響。數「保留中的紀錄」是錯的——crash loop 會在幾秒內
        // 塞滿 200 筆並開始淘汰，輪詢中的 agent 會看到數字從 500 掉回 180、甚至掉到 0，
        // 然後據此下「測試無錯誤」的結論。
        var totals = diagnostics?.Totals ?? new DiagnosticTotals();

        return new ListDiagnosticsResult
        {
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

    /// <summary>
    /// 依 (At, Sequence) 由舊到新取一頁。複合鍵保證同毫秒的整批有穩定全序，
    /// 切頁不會把同毫秒的筆整批帶上或漏掉，<paramref name="limit"/> 因此是硬上限。
    /// 回傳頁尾那筆當作下一頁的游標。
    /// </summary>
    private static (List<DiagnosticRecord> Page, DiagnosticRecord? Cursor) OldestFirstPage(
        IReadOnlyList<DiagnosticRecord> records, int limit)
    {
        if (records.Count == 0)
        {
            return ([], null);
        }

        var ordered = records.OrderBy(r => r.At).ThenBy(r => r.Sequence).ToList();
        var page = ordered.Count <= limit ? ordered : ordered[..limit];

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
        SkippedLoadAfter = session.SkippedLoadAfter,
        Warnings = session.Warnings,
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
        LinksRemaining = [.. session.Links.Select(l => l.Link)],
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
        Hash = record.Hash,
        Type = record.Type,
        FirstLine = record.FirstLine,
        // 單行診斷的 text 就是 first_line，重複送一次沒有意義。
        Text = FormatDiagnosticText(record.Text, record.FirstLine, maxTextLength),
        TextTruncated = record.Text != record.FirstLine && record.Text.Length > maxTextLength,
        Source = record.Source,
        RunId = record.RunId,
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

    /// <summary>Soft load-after targets absent from the selection, hence skipped.</summary>
    [JsonPropertyName("skipped_load_after")]
    public IReadOnlyList<string> SkippedLoadAfter { get; init; } = [];

    /// <summary>Problems that did not block the launch but need fixing, e.g. a Harmony dependency masked by the Bridge's bundled Harmony.</summary>
    [JsonPropertyName("warnings")]
    public IReadOnlyList<string> Warnings { get; init; } = [];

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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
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
    /// close the game and call stop_test again to finish cleanup.
    /// </summary>
    [JsonPropertyName("links_remaining")]
    public IReadOnlyList<string> LinksRemaining { get; init; } = [];

    /// <summary>In-game state last reported by the bridge; null until the bridge connects. Only test_status fills it.</summary>
    [JsonPropertyName("game")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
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
    [JsonPropertyName("hash")]
    public required string Hash { get; init; }

    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("first_line")]
    public required string FirstLine { get; init; }

    /// <summary>Full text, possibly truncated. Omitted when the diagnostic is a single line (identical to first_line).</summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    [JsonPropertyName("text_truncated")]
    public required bool TextTruncated { get; init; }

    /// <summary>bridge or player.log.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; init; }

    /// <summary>Occurrence count of this diagnostic in this session.</summary>
    [JsonPropertyName("count")]
    public required int Count { get; init; }

    [JsonPropertyName("at")]
    public required long At { get; init; }

    /// <summary>Write sequence; together with at, forms the pagination cursor (latest_sequence).</summary>
    [JsonPropertyName("sequence")]
    public required long Sequence { get; init; }
}
