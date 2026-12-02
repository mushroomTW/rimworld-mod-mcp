using System.Buffers.Text;
using System.Security.Cryptography;
using RimWorldModMcp.Core.Locking;
using RimWorldModMcp.Core.Mods;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Core.Platform;

namespace RimWorldModMcp.Diagnostics;

/// <summary>解析完成的測試選集。</summary>
public sealed record TestModSet(
    IReadOnlyList<string> ActiveMods,
    IReadOnlyList<string> SkippedLoadAfter,
    IReadOnlyList<string> LoadBeforeCoreConflicts,
    IReadOnlyList<string> DroppedDependencyOrder,
    IReadOnlyList<string> OtherModFolders);

/// <summary>
/// 在隔離環境中啟動 RimWorld 測試開發中的 Mod。
///
/// <para>
/// 隔離靠三件事：-savedatafolder 指向暫存目錄（不碰使用者的存檔與設定）、
/// 自產的 ModsConfig.xml（只啟用這次要測的 Mod 與其相依）、
/// 以及 Mods 目錄下的臨時連結（不複製檔案，改動立即生效）。
/// </para>
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "DI orchestrator injecting required services")]
public sealed class TestCycleService(
    RimWorldLocator locator,
    IProcessHost processes,
    ModCatalog catalog,
    TestEnvironmentPreparer environment,
    GameLauncher launcher,
    CriticalSectionLock locks,
    TestSessionRegistry registry,
    DaemonBootstrapper daemons,
    DaemonRecordStore daemonRecords)
{
    /// <summary>
    /// 等其他場次讓出共用 Player.log 的上限。新遊戲一啟動就會清空共用的 Player.log，
    /// 所以必須等前一場的 Bridge 把 log 換到自己的檔案（通常 10～30 秒）。
    /// 再加上佈置環境的時間，整次呼叫要壓在常見 client 約 60 秒的工具逾時之內。
    /// </summary>
    private static readonly TimeSpan SharedLogWaitTimeout = TimeSpan.FromSeconds(40);

    /// <summary>test 鎖只保護短臨界區，但佈置環境可能要就地建置 Bridge，給足等待時間。</summary>
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    /// <summary>停止的場次保留這麼久，讓 agent 停止後仍讀得到診斷。</summary>
    private static readonly TimeSpan StoppedRetention = TimeSpan.FromDays(1);

    /// <summary>本 MCP server 行程的啟動時間，用來認出自己啟動的場次（防 PID 重用）。</summary>
    private readonly DateTime? _ownerStartUtc = processes.StartTimeUtc(Environment.ProcessId);

    public TestSession Start(
        string modPath,
        IReadOnlyList<string>? companionMods,
        bool quickTest,
        IReadOnlyList<string>? seedConfig = null,
        bool noWindow = false,
        bool mute = true)
    {
        var mod = PathText.ResolveDirectory(modPath);
        var seedFiles = ResolveSeedConfig(seedConfig);
        var paths = locator.Detect();
        paths.ThrowIfUnsupported();

        if (paths.Executable is null || paths.ModsDir is null)
        {
            throw new DirectoryNotFoundException("RimWorld executable or Mods directory not found.");
        }

        var info = AboutXml.Parse(mod, "workspace", GameVersion.ReadMajorMinor(paths.InstallRoot))
            ?? throw new InvalidOperationException("The mod's About/About.xml is invalid or missing packageId.");

        var runId = $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        var modSet = ResolveModSet(info, companionMods);
        var harmonyWarning = HarmonyDependencyWarning(mod, modSet.ActiveMods);

        // 遊戲模組清單會把這些 Mod 標成順序錯誤；排序器無法同時滿足，只能回報。
        List<string> warnings = [
            .. modSet.LoadBeforeCoreConflicts.Select(id =>
                $"{id} declares loadBefore Ludeon.RimWorld, but its dependencies or load-after rules require it to load after Core, "
                + "so it was kept after Core. RimWorld will flag its position in the mod list."),
            .. modSet.DroppedDependencyOrder.Select(edge =>
                $"Dependency load order dropped ({edge}): explicit loadAfter/loadBefore rules already require the dependency to load after the mod. "
                + "modDependencies only requires the dependency to be enabled, so the launch is unaffected."),
        ];

        if (harmonyWarning is not null)
        {
            warnings.Add(harmonyWarning);
        }

        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));

        // Bridge 建置走自己的跨行程鎖（bridge-build），提前在 test 鎖（30 秒）之外執行，
        // 避免首次建置耗時數分鐘時阻塞 stop_test 與其他場次。
        environment.PrebuildBridge();

        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        // 鎖只保護「檢查其他場次 → 佈置環境 → 啟動遊戲」這段臨界區。
        // 場次開始之後由各自的狀態檔記錄——否則忘記停止的場次會把鎖
        // 留在長壽的 MCP server 程序名下，殘骸回收永遠不會觸發。
        while (true)
        {
            TestSession? blocker;

            using (locks.Hold("test", LockTimeout, new Dictionary<string, string> { ["run_id"] = runId }))
            {
                var context = new StartContext(runId, mod, info.PackageId, paths, modSet, warnings, token, seedFiles, quickTest, noWindow, mute);
                var (session, blocking) = StartLocked(context);

                if (session is not null)
                {
                    return session;
                }

                blocker = blocking;
            }

            if (elapsed.Elapsed >= SharedLogWaitTimeout)
            {
                throw new InvalidOperationException(SharedLogMessage(blocker!)
                    + " Retry run_test_cycle shortly, or stop that session with stop_test(run_id=" + blocker!.RunId + ").");
            }

            // 在鎖外等：持鎖等待會連 stop_test 與其他場次的啟動一起擋住。
            Thread.Sleep(1000);
        }
    }

    private sealed record StartContext(
        string RunId,
        string Mod,
        string PackageId,
        RimWorldPaths Paths,
        TestModSet ModSet,
        IReadOnlyList<string> Warnings,
        string Token,
        IReadOnlyList<string> SeedFiles,
        bool QuickTest,
        bool NoWindow,
        bool Mute);

    public const string StateStarting = "starting";
    public const string StateRunning = "running";
    private const string StateNeedsCleanup = "needs_cleanup";

    /// <summary>
    /// 在 test 鎖內嘗試啟動。另一個存活場次仍在使用共用的 Player.log 時回傳那個場次，
    /// 由呼叫端在鎖外等待後重試。
    /// </summary>
    private (TestSession? Session, TestSession? Blocker) StartLocked(StartContext context)
    {
        var paths = context.Paths;
        var all = registry.ReadAll();

        // 遊戲自己重開過的話記錄的 PID 已經死了，必須連重開後的行程一起看——
        // 否則下面會拆掉那個仍在執行的遊戲正在用的連結。
        var live = all.Where(s => IsSessionGameAlive(s, paths.Executable)).ToList();

        CleanupEndedSessions(all, live, paths.Executable);
        registry.PruneStopped(StoppedRetention);

        // 新遊戲一啟動就會清空共用的 Player.log。還沒把 log 換走的場次會因此遺失
        // 它的日誌，而它的 Bridge 之後複製過去的會是新遊戲的內容。
        var blocker = live.FirstOrDefault(UsesSharedPlayerLog);

        if (blocker is not null)
        {
            return (null, blocker);
        }

        EnsureNoExternalGameRunning(live, paths.Executable!);

        var tokenFile = registry.BridgeTokenFile(context.RunId);
        PreparedEnvironment? prepared = null;
        (int Pid, DateTime? StartUtc)? daemonProcess = null;
        (int Pid, DateTime? StartUtc)? launchedGame = null;

        try
        {
            prepared = environment.Prepare(new PrepareEnvironmentRequest(
                context.RunId,
                context.Mod,
                context.PackageId,
                paths,
                context.ModSet.ActiveMods,
                context.Token,
                tokenFile,
                new SeedConfigFiles(context.SeedFiles, context.ModSet.OtherModFolders),
                [.. live.Select(s => s.SaveData).OfType<string>()],
                context.Mute));

            // daemon 必須在啟動遊戲之前就緒，否則最早的診斷會漏掉。
            var (daemonState, ownedPid) = daemons.Ensure();
            daemonProcess = ownedPid is { } dp ? (dp, processes.StartTimeUtc(dp)) : null;

            var session = new TestSession
            {
                State = StateStarting,
                RunId = context.RunId,
                StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Mod = context.Mod,
                SaveData = prepared.SaveData,
                ActiveMods = prepared.ActiveMods,
                SkippedLoadAfter = context.ModSet.SkippedLoadAfter,
                Warnings = context.Warnings,
                Links = prepared.Links,
                PlayerLog = paths.PlayerLog,
                LogOffset = MeasureLogOffset(paths.PlayerLog),
                PreviousLogStamp = paths.PlayerLog is not null ? PlayerLogTailer.PreviousLogStamp(paths.PlayerLog) : null,
                BridgePort = locator.BridgePort(),
                Bridge = prepared.Bridge,
                Daemon = daemonState,
                DaemonPid = daemonProcess?.Pid,
                DaemonStartUtc = daemonProcess?.StartUtc,
                OwnerPid = Environment.ProcessId,
                OwnerStartUtc = _ownerStartUtc,
            };

            var sessions = registry.Sessions(context.RunId);
            sessions.Write(session);

            using var game = launcher.Launch(paths, prepared.SaveData, context.QuickTest, context.NoWindow, context.Token);
            launchedGame = (game.Id, processes.StartTimeUtc(game.Id));

            session = session with
            {
                State = StateRunning,
                GamePid = launchedGame.Value.Pid,
                // 記下啟動時間，stop_test 終止前比對——PID 被作業系統重用時
                // 不做比對會殺掉一個無關的行程。
                GameStartUtc = launchedGame.Value.StartUtc,
            };
            sessions.Write(session);

            return (session, null);
        }
        catch
        {
            RollbackFailedStart(
                context.RunId, tokenFile, prepared, live.Count,
                launchedGame, daemonProcess);
            throw;
        }
    }

    private void RollbackFailedStart(
        string runId,
        string tokenFile,
        PreparedEnvironment? prepared,
        int liveCount,
        (int Pid, DateTime? StartUtc)? launchedGame,
        (int Pid, DateTime? StartUtc)? daemonProcess)
    {
        // 若遊戲已啟動但寫入狀態失敗，必須先終止它再清理連結與 SaveData，避免遺留孤兒遊戲行程。
        var gameStillAlive = false;

        if (launchedGame is { } started)
        {
            if (processes.Terminate(started.Pid, started.StartUtc))
            {
                launcher.WaitForExit(started.Pid, TimeSpan.FromSeconds(10));
            }

            gameStillAlive = IsProcessMatching(started.Pid, started.StartUtc);
        }

        // Prepare 之後的失敗要把佈好的環境拆乾淨，否則使用者的 Mods 目錄
        // 會留下指向工作區的孤兒連結。只拆這次新建的：共用的連結還有別場在用。
        //（Prepare 內部的失敗由它自己回滾。）
        if (prepared is not null)
        {
            if (!gameStillAlive)
            {
                TestEnvironmentPreparer.RemoveLinks(prepared.CreatedLinks);
                TryDeleteSaveData(prepared.SaveData, gameStillAlive: false);
            }

            TestEnvironmentPreparer.DeleteBridgeToken(tokenFile);
        }

        // 自己剛啟動的 daemon 只有在沒有其他場次時才能停，否則它們的診斷會中斷。
        if (daemonProcess is { } owned && liveCount == 0)
        {
            processes.Terminate(owned.Pid, owned.StartUtc);
        }

        registry.Delete(runId);
    }

    /// <summary>
    /// 場次是否仍在寫共用的 Player.log：Bridge 不可用（整場都寫共用檔），
    /// 或 Bridge 還沒把 log 換到場次自己的檔案。
    /// </summary>
    private static bool UsesSharedPlayerLog(TestSession session)
        => session.Bridge?.State != "active"
           || session.SaveData is null
           || !File.Exists(PlayerLogTailer.RedirectedLogPath(session.SaveData));

    private static string SharedLogMessage(TestSession blocker) => blocker.Bridge?.State == "active"
        ? $"Test session {blocker.RunId} is still starting: its game has not yet moved its log out of the shared Player.log, and a new game would wipe it."
        : $"Test session {blocker.RunId} runs without the Bridge, so its game writes the shared Player.log for its whole lifetime; a new game would wipe it.";

    /// <summary>進臨界區之前就把設定檔路徑驗證完，缺檔不該走到佈置環境才失敗。</summary>
    private static List<string> ResolveSeedConfig(IReadOnlyList<string>? seedConfig)
    {
        if (seedConfig is null || seedConfig.Count == 0)
        {
            return [];
        }

        var resolved = new List<string>(seedConfig.Count);

        foreach (var entry in seedConfig)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entry);

            var full = Path.GetFullPath(PathText.ExpandUser(entry));

            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"seed_config file does not exist: {full}", full);
            }

            resolved.Add(full);
        }

        return resolved;
    }

    /// <summary>
    /// 停止測試場次並清理。與 Start 共用 test 鎖，避免拆掉啟動中的場次（F06）。
    /// <paramref name="runId"/> 省略時見 <see cref="Resolve"/>。
    /// </summary>
    public TestSession Stop(string? runId, bool terminateGame)
    {
        // 與 Start 同一把跨程序鎖：Start 在「檢查→佈置→啟動」臨界區內持有它，
        // Stop 若不取鎖會在 starting 中間狀態刪除連結與目錄，造成狀態與環境不一致。
        using var _ = locks.Hold("test", LockTimeout, new Dictionary<string, string> { ["operation"] = "stop_test" });

        var session = Resolve(runId);

        if (session.RunId is null || session.State is "idle" or "stopped")
        {
            return session;
        }

        var executable = locator.Detect().Executable;
        var others = registry.ReadAll()
            .Where(s => s.RunId != session.RunId && IsSessionGameAlive(s, executable))
            .ToList();

        // daemon 是所有場次共用的，最後一個存活的場次停止時才停它。
        return StopLocked(session, terminateGame, others, stopDaemon: others.Count == 0, executable);
    }

    /// <summary>在 test 鎖內停止一個場次。<paramref name="others"/> 是其他仍存活的場次，它們在用的連結不拆。</summary>
    private TestSession StopLocked(TestSession session, bool terminateGame, IReadOnlyList<TestSession> others, bool stopDaemon, string? executable)
    {
        var runId = session.RunId!;
        var (daemonStopped, gameStopped, survivors) = TerminateProcesses(session, terminateGame, stopDaemon, executable);

        // 記錄的 PID 死了（或被其他程序重用）不代表遊戲結束了：遊戲自己重開後換了新 PID。
        SessionGame? aliveGame = null;
        if (session.GamePid is { } alivePid && IsProcessMatching(alivePid, session.GameStartUtc))
        {
            aliveGame = new SessionGame(alivePid, session.GameStartUtc);
        }
        else
        {
            var remainingGames = survivors ?? FindRestartedGames(session, executable);
            if (remainingGames.Count > 0)
            {
                aliveGame = remainingGames[0];
            }
        }
        var gameStillAlive = aliveGame is not null;

        // 其他存活場次也在用的連結（共用的 Bridge、同一個 Mod）交給它們，不拆也不再追蹤。
        var shared = others.SelectMany(s => s.Links).Select(l => l.Link).ToHashSet(StringComparer.FromComparison(PathText.Comparison));
        var ownLinks = session.Links.Where(l => !shared.Contains(l.Link)).ToList();

        // 遊戲還活著就不拆連結：它仍透過這些連結載入 Mod（例如切換語言後的重載）。
        // 連結留在 needs_cleanup 狀態裡，由之後的 stop_test(terminate_game=true) 清掉。
        var remaining = gameStillAlive ? ownLinks : RemoveSessionLinks(ownLinks);

        TestEnvironmentPreparer.DeleteBridgeToken(registry.BridgeTokenFile(runId));

        TryDeleteSaveData(session.SaveData, gameStillAlive);

        var saveDataRemaining = session.SaveData is not null && Directory.Exists(session.SaveData);
        var terminated = new TerminationResult { Daemon = daemonStopped, Game = gameStopped };
        var sessions = registry.Sessions(runId);

        // 遊戲仍存活或仍有殘留資源時，不可寫無動作的 stopped（會丟掉 PID 與連結追蹤，
        // 下一次 Stop(true) 因提前返回而永遠清不掉，F05）。
        if (gameStillAlive || remaining.Count > 0 || saveDataRemaining)
        {
            var pending = session with
            {
                State = "needs_cleanup",
                Links = remaining,
                GamePid = aliveGame?.Pid,
                GameStartUtc = aliveGame?.StartUtc,
                PreviousRun = runId,
                Terminated = terminated,
            };

            sessions.Write(pending);
            return pending;
        }

        var stopped = new TestSession
        {
            State = "stopped",
            // run_id 留著：場次目錄以它為名，停止後仍要能以 run_id 讀到這一場的診斷。
            RunId = runId,
            StartedAt = session.StartedAt,
            Mod = session.Mod,
            OwnerPid = session.OwnerPid,
            OwnerStartUtc = session.OwnerStartUtc,
            PreviousRun = runId,
            Terminated = terminated,
            // 沒能移除的連結要留在狀態裡，讓使用者知道 Mods 目錄還有殘留，
            // 也讓下一次 stop_test 有機會補清。
            Links = remaining,
        };

        sessions.Write(stopped);

        // 場次結束後就沒有遊戲了；留著舊狀態會讓 test_status 看起來像遊戲還在跑。
        registry.GameState(runId).Clear();
        return stopped;
    }

    public TestSession Status(string? runId) => Resolve(runId);

    /// <summary>
    /// 找出工具呼叫指的場次。指定 run_id 就用它；省略時依序找：
    /// 本 MCP 行程啟動、仍在進行的唯一場次 → 擁有者行程已結束的唯一進行中場次
    ///（MCP server 重啟後接回原本的場次）→ 本行程最近一次啟動的場次。
    /// 候選不只一個時要求指定 run_id，不替呼叫端猜。
    /// </summary>
    public TestSession Resolve(string? runId)
    {
        if (!string.IsNullOrWhiteSpace(runId))
        {
            return registry.Exists(runId)
                ? registry.Sessions(runId).Read()
                : throw new KeyNotFoundException($"No test session with run_id={runId}.");
        }

        var all = registry.ReadAll();
        var active = all.Where(s => s.State is "starting" or "running" or "needs_cleanup").ToList();

        var mine = active.Where(IsOwnedByThisServer).ToList();

        if (mine.Count > 0)
        {
            return Single(mine, "started from this server");
        }

        var orphans = active.Where(s => !IsOwnerAlive(s)).ToList();

        if (orphans.Count > 0)
        {
            return Single(orphans, "whose MCP server has exited");
        }

        return all.Where(IsOwnedByThisServer).MaxBy(s => s.StartedAt) ?? TestSession.Idle;

        static TestSession Single(List<TestSession> candidates, string description) => candidates.Count == 1
            ? candidates[0]
            : throw new InvalidOperationException(
                $"Several test sessions {description} are active ({string.Join(", ", candidates.Select(s => s.RunId))}); pass run_id.");
    }

    private bool IsOwnedByThisServer(TestSession session)
        => session.OwnerPid == Environment.ProcessId
           && DaemonBootstrapper.StartTimesMatch(session.OwnerStartUtc, _ownerStartUtc);

    private bool IsOwnerAlive(TestSession session)
        => session.OwnerPid is { } pid
           && processes.IsAlive(pid)
           && DaemonBootstrapper.StartTimesMatch(session.OwnerStartUtc, processes.StartTimeUtc(pid));

    private bool IsProcessMatching(int pid, DateTime? expectedStartUtc)
        => processes.IsAlive(pid) && DaemonBootstrapper.StartTimesMatch(expectedStartUtc, processes.StartTimeUtc(pid));

    private TestModSet ResolveModSet(ModInfo mod, IReadOnlyList<string>? companionMods)
    {
        var installedMods = catalog.Installed();
        var duplicates = DuplicateLocalCopies(mod.PackageId, mod.Path, installedMods);

        if (duplicates.Count > 0)
        {
            throw new InvalidOperationException(
                $"Another local copy of {mod.PackageId} is in the Mods folder ({string.Join(", ", duplicates)}). "
                + "RimWorld loads only one mod per packageId, so the test could run that copy instead of this one. "
                + "Move or rename the other copy, or test it in place by passing its path.");
        }

        // 同一個 packageId 可能同時出現在 Mods\ 與 Workshop，受測 Mod 也可能本來就住在 Mods\ 裡；
        // 以 packageId 去重，受測 Mod 一律以呼叫者指定的路徑為準。
        var available = new Dictionary<string, ModInfo>(StringComparer.Ordinal);

        foreach (var installed in catalog.BuiltinPacks().Concat(installedMods))
        {
            available.TryAdd(installed.PackageId, installed);
        }

        available[mod.PackageId] = mod;

        var selected = new List<ModInfo> { mod };

        foreach (var companion in companionMods ?? [])
        {
            if (!available.TryGetValue(companion.Trim().ToLowerInvariant(), out var match))
            {
                throw new KeyNotFoundException($"Companion mod not found: {companion}");
            }

            selected.Add(match);
        }

        var order = LoadOrderResolver.Resolve(selected, [.. available.Values]);

        if (order.Missing.Count > 0)
        {
            throw new InvalidOperationException($"Missing required mod dependencies: {string.Join(", ", order.Missing)}");
        }

        // 受測 Mod 以外的 Mod 在測試場次裡沿用原本的資料夾名，seed_config 帶進來的
        // 它們的 ModSettings 不能跟著改名。
        var otherFolders = order.Active
            .Where(id => id != mod.PackageId)
            .Select(id => Path.GetFileName(Path.TrimEndingDirectorySeparator(available[id].Path)))
            .ToList();

        return new TestModSet(order.Active, order.SkippedLoadAfter, order.LoadBeforeCoreConflicts, order.DroppedDependencyOrder, otherFolders);
    }

    /// <summary>重開循環中終止一代可能正好生出下一代，重掃的上限輪數。</summary>
    private const int MaxRestartScans = 3;

    /// <summary>
    /// 終止遊戲與 daemon。<c>survivors</c> 是最後一輪掃描到、卻沒能終止的本場次遊戲行程；
    /// 沒掃描（未要求終止遊戲）或輪數用完時為 null，呼叫端要自己再掃一次。
    /// </summary>
    private (bool daemonStopped, bool gameStopped, IReadOnlyList<SessionGame>? survivors) TerminateProcesses(
        TestSession session, bool terminateGame, bool stopDaemon, string? executable)
    {
        // 順序很重要：必須先讓遊戲退出，才能移除連結。
        // RimWorld 執行中會透過這些連結載入 Mod 組件，此時刪除 reparse point
        // 會因為檔案被佔用而失敗，留下工具自己建立的孤兒連結。
        //
        // 只有明確要求時才終止遊戲。使用者自行啟動的 RimWorld 從不在此範圍內——
        // 那個行程的 PID 根本不會被記錄。啟動時間一併比對，防 PID 重用。
        var waitBudget = System.Diagnostics.Stopwatch.StartNew();
        var maxWait = TimeSpan.FromSeconds(20);
        var waitedPids = new HashSet<int>();

        var gameStopped = terminateGame
            && session.GamePid is { } gamePid
            && processes.Terminate(gamePid, session.GameStartUtc);

        if (gameStopped && session.GamePid is { } stoppedPid)
        {
            waitedPids.Add(stoppedPid);
            launcher.WaitForExit(stoppedPid, maxWait);
        }

        IReadOnlyList<SessionGame>? survivors = null;

        if (terminateGame)
        {
            var (restartedStopped, foundSurvivors) = TerminateRestartedGames(
                session, executable, waitedPids, waitBudget, maxWait);
            gameStopped |= restartedStopped;
            survivors = foundSurvivors;
        }

        // daemon 由所有場次共用，誰啟動的不重要：最後一個存活場次停止時依自述檔停它。
        // 自述檔帶啟動時間，防 PID 重用誤殺無關行程。
        var daemonStopped = stopDaemon
            && daemonRecords.Read() is { } daemon
            && processes.Terminate(daemon.Pid, daemon.StartTimeUtc);

        return (daemonStopped, gameStopped, survivors);
    }

    private void CleanupEndedSessions(
        IReadOnlyList<TestSession> all,
        IReadOnlyList<TestSession> live,
        string? executable)
    {
        // 遊戲已經結束、卻沒有人呼叫 stop_test 的場次（例如崩潰）：它的連結還躺在
        // 使用者的 Mods 目錄裡，這是清理它們的時機。daemon 不停——馬上就要用。
        foreach (var ended in all.Where(s => IsActiveState(s.State) && !live.Contains(s)))
        {
            StopLocked(ended, terminateGame: false, live, stopDaemon: false, executable);
        }
    }

    private void EnsureNoExternalGameRunning(IReadOnlyList<TestSession> live, string executable)
    {
        // 使用者自己開著遊戲時不能動 Mods 目錄——連結會被鎖住，而且會干擾他的存檔。
        // 測試場次的遊戲（含重開後的行程）不算。
        var sessionGames = live
            .SelectMany(s => FindRestartedGames(s, executable).Select(game => game.Pid).Append(s.GamePid ?? -1))
            .ToHashSet();

        if (launcher.RunningGamePids(executable).Any(pid => !sessionGames.Contains(pid)))
        {
            throw new InvalidOperationException("RimWorld is running outside a test session. Close the game before starting a test.");
        }
    }

    private static long MeasureLogOffset(string? playerLog)
        => playerLog is not null && File.Exists(playerLog) ? new FileInfo(playerLog).Length : 0;

    private static bool IsActiveState(string? state)
        => state is StateStarting or StateRunning or StateNeedsCleanup;

    private (bool StoppedAny, IReadOnlyList<SessionGame>? Survivors) TerminateRestartedGames(
        TestSession session,
        string? executable,
        HashSet<int> waitedPids,
        System.Diagnostics.Stopwatch waitBudget,
        TimeSpan maxWait)
    {
        var stoppedAny = false;

        // 遊戲自己重開過的話，記錄的 PID 早已結束，真正在跑的是命令列相同的新行程。
        // 放在上面之後再找：終止舊行程的瞬間它可能正好把新行程生出來；
        // 同理終止這一代時也可能再生出下一代，所以重掃到沒有可終止的為止。
        for (var pass = 0; pass < MaxRestartScans; pass++)
        {
            var found = FindRestartedGames(session, executable);
            var restarted = found
                .Where(game => !waitedPids.Contains(game.Pid) && processes.Terminate(game.Pid, game.StartUtc))
                .ToList();

            foreach (var pid in restarted.Select(game => game.Pid))
            {
                waitedPids.Add(pid);
                var remaining = maxWait - waitBudget.Elapsed;
                if (remaining > TimeSpan.Zero)
                {
                    launcher.WaitForExit(pid, remaining);
                }
            }

            stoppedAny |= restarted.Count > 0;

            if (restarted.Count == 0)
            {
                return (stoppedAny, found);
            }
        }

        return (stoppedAny, null);
    }

    /// <summary>進行中（或待清理）的場次，其記錄的遊戲行程或重開後的行程是否還在執行。</summary>
    private bool IsSessionGameAlive(TestSession session, string? executable)
        => IsActiveState(session.State)
           && ((session.GamePid is { } pid && IsProcessMatching(pid, session.GameStartUtc))
               || FindRestartedGames(session, executable).Count > 0);

    /// <summary>本場次重開後的遊戲行程，見 <see cref="GameLauncher.FindSessionGames"/>。</summary>
    private IReadOnlyList<SessionGame> FindRestartedGames(TestSession session, string? executable)
        => executable is null || session.SaveData is null
            ? []
            : launcher.FindSessionGames(executable, session.SaveData);

    private static List<TestLink> RemoveSessionLinks(IEnumerable<TestLink> links)
    {
        var remaining = new List<TestLink>();

        foreach (var link in links)
        {
            // Removed 以外的結果都要留在狀態裡：Failed 是還被佔用（下次可補清），
            // NotOurs 是路徑被別的東西佔著——使用者需要知道 Mods 目錄有殘留。
            if (TestEnvironmentPreparer.RemoveLink(link) != LinkRemoval.Removed)
            {
                remaining.Add(link);
            }
        }

        return remaining;
    }

    private static void TryDeleteSaveData(string? saveData, bool gameStillAlive)
    {
        if (saveData is not null && Directory.Exists(saveData) && !gameStillAlive)
        {
            // 遊戲還活著就跳過刪除。Windows 上檔案鎖會擋下來，但 POSIX 允許
            // 刪除開啟中的檔案——terminate_game=false（預設）時在 Linux/macOS
            // 會把執行中遊戲的存檔整個刪掉。
            try
            {
                Directory.Delete(saveData, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 檔案仍被鎖住或是唯讀；下次啟動的清理會處理掉。漏接 UnauthorizedAccessException
                // 會讓 Stop 在連結已拆、daemon 已殺之後中斷，場次狀態停在 running。
            }
        }
    }

    /// <summary>
    /// Mods/ 底下與受測 Mod 同 packageId 的其他本機副本。RimWorld 對同 packageId 只載入一份
    /// 並記 Log.Error（ModLister.TryAddMod），測到的可能是舊副本。Workshop 副本不算——
    /// RimWorld 會替它加 _steam 後綴，兩者可並存；本工具自己的連結（上一場的殘骸）也不算。
    /// </summary>
    internal static IReadOnlyList<string> DuplicateLocalCopies(string packageId, string modPath, IEnumerable<ModInfo> installed)
    {
        var self = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modPath));

        return [.. installed
            .Where(m => m.Source == "local" && m.PackageId == packageId)
            .Where(m => !DirectoryLink.HasOwnedPrefix(m.Path))
            .Select(m => m.Path)
            .Where(p => !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)), self, PathText.Comparison))];
    }

    private const string HarmonyPackageId = "brrainz.harmony";
    private static readonly char[] PathSeparators = ['/', '\\'];

    /// <summary>
    /// 受測 Mod 的組件參考了 0Harmony、自己卻沒帶 0Harmony.dll，而選集裡也沒有 Harmony Mod 時的警告。
    ///
    /// <para>
    /// Bridge 自帶 0Harmony.dll，所以這種 Mod 在測試場次裡照樣能跑——少宣告的
    /// brrainz.harmony 相依被掩蓋了，到玩家那邊才會壞。
    /// </para>
    /// </summary>
    internal static string? HarmonyDependencyWarning(string modPath, IReadOnlyCollection<string> activeMods)
    {
        if (activeMods.Contains(HarmonyPackageId, StringComparer.Ordinal))
        {
            return null;
        }

        var libraries = Directory
            .EnumerateFiles(modPath, "*.dll", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(path => !Path.GetRelativePath(modPath, path)
                .Split(PathSeparators)
                .SkipLast(1)
                .Any(segment => segment.Equals("Source", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
                    || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (libraries.Any(path => Path.GetFileName(path).Equals("0Harmony.dll", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var user = libraries.FirstOrDefault(ReferencesHarmony);

        return user is null
            ? null
            : $"{Path.GetFileName(user)} references 0Harmony, but the mod does not declare {HarmonyPackageId} in modDependencies. "
              + "It only works in this test session because the Bridge bundles Harmony; players without the Harmony mod will get load errors.";
    }

    private static bool ReferencesHarmony(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new System.Reflection.PortableExecutable.PEReader(stream);

            if (!pe.HasMetadata)
            {
                return false;
            }

            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);

            return metadata.AssemblyReferences
                .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
                .Any(name => name == "0Harmony");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            // 原生 DLL、損壞或被鎖住的檔案：無從判斷，不警告。
            return false;
        }
    }
}
