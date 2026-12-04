using System.Diagnostics;
using RimWorldModMcp.Core.Locking;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Indexing.Decompilation;
using RimWorldModMcp.Indexing.Metadata;
using RimWorldModMcp.Indexing.Storage;

namespace RimWorldModMcp.Indexing.Pipeline;

/// <summary>原始碼索引的進度。</summary>
public sealed record SourceIndexProgress(bool Running, bool Completed, int FilesIndexed, long ElapsedMilliseconds, string? Error);

/// <summary>
/// 第三層索引：把整個組件反編譯後存進資料庫供全文搜尋。
///
/// <para>
/// 這是唯一分鐘級的步驟，所以刻意不放在 rebuild_index 的同步流程裡。
/// Def 搜尋、符號查詢與單一成員反編譯都不依賴它，因此索引建好之後立刻可用；
/// 只有 search_source 需要等這一層完成。
/// </para>
/// <para>
/// 反編譯結果存進 source_file 表而不是落地成上萬個檔案——Python 版
/// 在快取目錄產生的檔案樹，每次 search_source 都要整個掃過一遍。
/// </para>
/// </summary>
/// <remarks>
/// <paramref name="locks"/> 有值時，背景索引以跨行程鎖互斥：同一台機器常同時開著好幾個 server，
/// 各自看到「沒建完、本行程也沒在跑」就會各跑一份，重複反編譯同一批組件並互搶寫鎖。
/// </remarks>
public sealed class SourceIndexer(IndexDatabase database, RimWorldLocator locator, CriticalSectionLock? locks = null) : IDisposable
{
    /// <summary>背景原始碼索引的跨行程鎖名。</summary>
    public const string LockName = "source-index";

    private readonly Lock _gate = new();
    private Task? _current;
    private CancellationTokenSource? _cancellation;
    private SourceIndexProgress _progress = new(false, false, 0, 0, null);
    private bool _restartPending;
    private bool _disposed;

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _restartPending = false;
        }

        Cancel();

        lock (_gate)
        {
            _cancellation?.Dispose();
            _cancellation = null;
        }
    }

    /// <summary>每批寫入的檔案數。200 個反編譯檔約數 MB，交易只持續毫秒級。</summary>
    private const int BatchSize = 200;

    /// <summary>index_meta 鍵前綴：某個組件已完整索引，值是該 DLL 的 stamp。</summary>
    public const string DoneKeyPrefix = "source_done:";

    /// <summary>
    /// index_meta 鍵：第一層索引的建置世代，每次 rebuild_index 換新值。
    /// 背景索引開跑時記下它，寫完成標記前確認沒變——另一個行程的重建清空了
    /// source_file 的話，本行程的 <see cref="Cancel"/> 管不到那邊，只能靠這個比對。
    /// </summary>
    public const string GenerationKey = "build_generation";

    /// <summary>index_meta 鍵：第三層（原始碼）索引的錯誤訊息。</summary>
    public const string SourceIndexErrorKey = "source_index_error";

    /// <summary>
    /// 世代仍是 <paramref name="generation"/> 才執行 <paramref name="write"/> 並提交。
    /// 用 IMMEDIATE 交易：讀世代與寫入之間，重建的寫交易插不進來。
    /// </summary>
    internal static bool CommitIfCurrent(
        Microsoft.Data.Sqlite.SqliteConnection connection, string? generation, Action<Microsoft.Data.Sqlite.SqliteConnection> write)
    {
        using var transaction = connection.BeginTransaction(deferred: false);

        if (IndexMetaRepository.Get(connection, GenerationKey) != generation)
        {
            return false;
        }

        write(connection);
        transaction.Commit();
        return true;
    }

    public SourceIndexProgress Progress
    {
        get
        {
            lock (_gate)
            {
                return _progress;
            }
        }
    }

    /// <summary>
    /// 在背景啟動原始碼索引。已在執行中就直接返回目前進度，不會重複啟動。
    /// </summary>
    public SourceIndexProgress StartInBackground(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return _progress;
            }

            if (_current is { IsCompleted: false })
            {
                // 若上一輪已被 Cancel() 仍在收尾，記下待重啟旗標，待它結束後自動接續新世代索引。
                if (_cancellation is { IsCancellationRequested: true })
                {
                    _restartPending = true;
                }

                return _progress;
            }

            _restartPending = false;
            return StartNewLocked(cancellationToken);
        }
    }

    private SourceIndexProgress StartNewLocked(CancellationToken cancellationToken)
    {
        // 保留 CTS 才有辦法叫停——沒有它，rebuild_index 清空 source_file 時
        // 上一輪背景索引還在往裡寫，而且沒有任何路徑能停止它。
        _cancellation?.Dispose();
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cancellation.Token;

        _progress = new SourceIndexProgress(true, false, 0, 0, null);
        _current = Task.Run(() => RunAndChain(token), token);

        return _progress;
    }

    private void RunAndChain(CancellationToken token)
    {
        try
        {
            RunExclusive(token);
        }
        finally
        {
            lock (_gate)
            {
                if (_restartPending && !_disposed)
                {
                    _restartPending = false;
                    StartNewLocked(CancellationToken.None);
                }
            }
        }
    }

    /// <summary>
    /// 取消進行中的背景索引並等它停下。沒有在跑時什麼都不做。
    /// </summary>
    public void Cancel()
    {
        Task? current;

        lock (_gate)
        {
            current = _current;
            _cancellation?.Cancel();
        }

        if (current is null)
        {
            return;
        }

        try
        {
            // 最多等一小段時間讓當前交易收尾；等不到也沒關係，
            // 呼叫端接下來的資料庫操作會靠 busy_timeout 與已取消的 token 收斂。
            current.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
        }
        catch (AggregateException)
        {
            // 取消或失敗的結果已經記錄在 _progress，這裡不需要重拋。
        }
    }

    /// <summary>
    /// 取得跨行程鎖後執行；另一個行程正在建時直接收手，不記成錯誤——
    /// 那邊建完的結果大家共用，之後的檢查看到 source_indexed=true 就不會再啟動。
    /// </summary>
    private void RunExclusive(CancellationToken cancellationToken)
    {
        if (locks is null)
        {
            Run(cancellationToken);
            return;
        }

        try
        {
            using var _ = locks.Hold(LockName, new Dictionary<string, string> { ["operation"] = "source_index" });
            Run(cancellationToken);
        }
        catch (LockHeldException)
        {
            Report(new SourceIndexProgress(false, false, 0, 0, null));
        }
    }

    /// <summary>同步執行原始碼索引，主要供測試與 CLI 使用。</summary>
    public SourceIndexProgress Run(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        IndexingContext? context = null;
        string? generation = null;

        try
        {
            var paths = locator.Detect();
            paths.ThrowIfUnsupported();

            if (paths.ManagedDir is null)
            {
                throw new DirectoryNotFoundException("RimWorld Managed directory not found.");
            }

            using var decompiler = new MemberDecompiler(locator);
            using var connection = database.Open();

            IndexMetaRepository.Set(connection, SourceIndexErrorKey, string.Empty);
            generation = IndexMetaRepository.Get(connection, GenerationKey);
            context = new IndexingContext(connection, decompiler, generation, stopwatch, cancellationToken);

            var assemblies = GameAssemblyCatalog.Find(paths.ManagedDir);

            // 關係圖排在反編譯之前：只讀 metadata、幾秒就完成，不必等分鐘級的反編譯才能查呼叫端。
            if (!TryIndexGraph(context, assemblies))
            {
                return Superseded(stopwatch, context.Indexed);
            }

            foreach (var assembly in assemblies)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!TryIndexAssembly(context, assembly))
                {
                    return Superseded(stopwatch, context.Indexed);
                }
            }

            // 收尾前再檢查一次取消。Rebuild 只等 Cancel 最多 10 秒
            // （見 SourceIndexer.Cancel），超時就放行並清空 source_file；
            // 這裡不檢查的話，被取消的任務會在 rebuild 提交 source_indexed=false
            // 之後把它改回 true，與剛被清空的表不符——呼叫端於是看到
            // 「已索引完成」卻搜不到任何東西。
            cancellationToken.ThrowIfCancellationRequested();

            // 用同一條連線寫 meta。開第二條連線時第一條還活著——WAL 下沒事，
            // 但快取目錄落在 OneDrive／網路磁碟時會退回 DELETE journal，
            // 兩條連線會互卡到 busy_timeout 之後拋 SQLITE_BUSY。
            // 型別層級略過數一律寫入 meta 以便可觀察（F12）；個別型別失敗不影響整體完成判定。
            // F12：有組件反編譯失敗時不可標完成，否則壞 DLL 被永久當成成功快取；
            // 明確區分完成與部分完成，失敗原因寫入 meta 以便可觀察。
            var failureMessage = BuildFailureMessage(context);

            var committed = CommitIfCurrent(connection, generation, c =>
            {
                IndexMetaRepository.Set(c, "source_skipped_types", context.SkippedTypes.ToString());
                IndexMetaRepository.Set(c, "source_indexed", failureMessage is null ? "true" : "false");
                IndexMetaRepository.Set(c, "source_file_count", context.Indexed.ToString());

                if (failureMessage is not null)
                {
                    IndexMetaRepository.Set(c, SourceIndexErrorKey, failureMessage);
                }
            });

            if (!committed)
            {
                return Superseded(stopwatch, context.Indexed);
            }

            stopwatch.Stop();

            if (failureMessage is not null)
            {
                return Report(new SourceIndexProgress(false, false, context.Indexed, stopwatch.ElapsedMilliseconds, failureMessage));
            }

            return Report(new SourceIndexProgress(false, true, context.Indexed, stopwatch.ElapsedMilliseconds, null));
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return Report(new SourceIndexProgress(false, false, context?.Indexed ?? 0, stopwatch.ElapsedMilliseconds, "cancelled"));
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (SqliteCorruption.IsTransientBusy(e))
        {
            // 跨行程寫鎖衝突屬暫時性：不污染 source_index_error，讓下一次查詢自然重試。
            stopwatch.Stop();
            return Report(new SourceIndexProgress(false, false, context?.Indexed ?? 0, stopwatch.ElapsedMilliseconds, e.Message));
        }
        catch (Exception e)
        {
            stopwatch.Stop();
            PersistError(generation, e.Message);
            return Report(new SourceIndexProgress(false, false, context?.Indexed ?? 0, stopwatch.ElapsedMilliseconds, e.Message));
        }
    }

    private static string? BuildFailureMessage(IndexingContext context)
    {
        if (context.Failures.Count == 0)
        {
            return null;
        }

        var message = $"Some assemblies could not be decompiled and were skipped: {string.Join("; ", context.Failures)}";
        return context.SkippedTypes > 0
            ? $"{message} ({context.SkippedTypes} types skipped during decompilation)"
            : message;
    }

    private sealed class IndexingContext(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        MemberDecompiler decompiler,
        string? generation,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        public Microsoft.Data.Sqlite.SqliteConnection Connection => connection;
        public MemberDecompiler Decompiler => decompiler;
        public string? Generation => generation;
        public Stopwatch Stopwatch => stopwatch;
        public CancellationToken CancellationToken => cancellationToken;
        public int Indexed;
        public int SkippedTypes;
        public List<string> Failures { get; } = [];
    }

    private bool TryIndexAssembly(IndexingContext context, string assembly)
    {
        var name = Path.GetFileNameWithoutExtension(assembly);
        var stamp = MemberDecompiler.Stamp(assembly);
        var doneKey = DoneKeyPrefix + name;

        // 上一輪被中斷（行程重啟）時已經做完的組件直接沿用：反編譯 Assembly-CSharp
        // 是分鐘級的工作，沒有理由因為 firstpass 之後死掉就整個重來。
        if (IndexMetaRepository.Get(context.Connection, doneKey) == stamp)
        {
            context.Indexed += (int)SourceFileRepository.CountAssembly(context.Connection, name);
            Report(new SourceIndexProgress(true, false, context.Indexed, context.Stopwatch.ElapsedMilliseconds, null));
            return true;
        }

        // 反編譯在交易之外做、寫入用短交易分批：一個組件一個交易的話，
        // 寫鎖會被握住好幾分鐘，這段期間 Mod 的索引寫入會在 busy_timeout（5 秒）
        // 之後以 SQLITE_BUSY 失敗——而文件建議的流程正是 rebuild_index 之後
        // 馬上 search_source(package_id)。分批也讓中途失敗時已寫入的檔案得以保留。
        var batch = new List<(string Path, string Text)>(BatchSize);

        // F12：無法載入的組件不可標記完成，否則壞 DLL 被永久當成成功快取。
        // 只要 onUnavailable 被觸發就不寫 done stamp——不論有無部分寫入，
        // 部分成功的快取仍可能缺檔，下次重試才是安全選項。
        string? assemblyUnavailable = null;
        var localSkipped = 0;
        var superseded = false;

        // 使用串流回呼逐型別分批寫入，避免整顆 Assembly-CSharp 同時留在記憶體裡。
        context.Decompiler.DecompileAll(
            assembly,
            onType: (path, text) =>
            {
                if (superseded)
                {
                    return;
                }

                batch.Add((path, text));

                if (batch.Count >= BatchSize)
                {
                    var written = WriteIfCurrent(context.Connection, context.Generation, name, batch);

                    if (written < 0)
                    {
                        superseded = true;
                        batch.Clear();
                        return;
                    }

                    context.Indexed += written;
                    Report(new SourceIndexProgress(true, false, context.Indexed, context.Stopwatch.ElapsedMilliseconds, null));
                }
            },
            onUnavailable: reason => assemblyUnavailable ??= reason,
            onTypeSkipped: _ => localSkipped++,
            cancellationToken: context.CancellationToken);

        context.SkippedTypes += localSkipped;

        if (superseded)
        {
            return false;
        }

        var tail = WriteIfCurrent(context.Connection, context.Generation, name, batch);

        if (tail < 0)
        {
            return false;
        }

        context.Indexed += tail;

        if (assemblyUnavailable is not null)
        {
            // 失敗組件不寫完成 stamp，下次仍會重試；累積原因供結尾回報部分完成。
            context.Failures.Add($"{name}: {assemblyUnavailable}");
            return true;
        }

        return CommitIfCurrent(context.Connection, context.Generation, c => IndexMetaRepository.Set(c, doneKey, stamp));
    }

    /// <summary>每個交易寫入的邊數。Assembly-CSharp 有數十萬條邊，一個交易包完會握住寫鎖好幾秒。</summary>
    private const int EdgeBatchSize = 20_000;

    /// <summary>
    /// 建立遊戲組件的 C# 關係圖。與反編譯共用世代檢查與完成 stamp 的機制：
    /// 組件沒變就跳過，重建發生時放棄寫入。回傳 false 代表被另一個行程的重建取代。
    /// 個別組件讀不了只記進 graph_index_error，不中斷後面的反編譯；graph_indexed 仍標 true——
    /// 它代表「這一階段跑完了」，其餘組件的邊照常可查，失敗的組件沒寫完成 stamp，下一輪會重試。
    /// </summary>
    private static bool TryIndexGraph(IndexingContext context, IReadOnlyList<string> assemblies)
    {
        var failures = new List<string>();

        foreach (var assembly in assemblies)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            var name = Path.GetFileNameWithoutExtension(assembly);
            var stamp = MemberDecompiler.Stamp(assembly);
            var doneKey = CodeEdgeRepository.DoneKeyPrefix + name;

            if (IndexMetaRepository.Get(context.Connection, doneKey) == stamp)
            {
                continue;
            }

            IReadOnlyCollection<CodeEdge> edges;

            try
            {
                edges = IlEdgeReader.Read(assembly);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failures.Add($"{name}: {e.Message}");
                continue;
            }

            var batches = edges.Chunk(EdgeBatchSize).ToList();

            // 先清掉這個組件上一輪寫了一半的邊；完成 stamp 跟最後一批一起提交。
            if (!CommitIfCurrent(context.Connection, context.Generation, c => CodeEdgeRepository.DeleteAssembly(c, name)))
            {
                return false;
            }

            for (var i = 0; i < batches.Count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                var batch = batches[i];
                var last = i == batches.Count - 1;

                if (!CommitIfCurrent(context.Connection, context.Generation, c =>
                {
                    CodeEdgeRepository.Insert(c, name, batch);

                    if (last)
                    {
                        IndexMetaRepository.Set(c, doneKey, stamp);
                    }
                }))
                {
                    return false;
                }
            }

            if (batches.Count == 0 && !CommitIfCurrent(context.Connection, context.Generation, c => IndexMetaRepository.Set(c, doneKey, stamp)))
            {
                return false;
            }
        }

        var error = failures.Count == 0 ? null : $"Some assemblies could not be read for the code graph: {string.Join("; ", failures)}";

        return CommitIfCurrent(context.Connection, context.Generation, c =>
        {
            IndexMetaRepository.Set(c, CodeEdgeRepository.IndexedKey, "true");
            IndexMetaRepository.Set(c, CodeEdgeRepository.ErrorKey, error ?? string.Empty);
        });
    }

    private static int WriteIfCurrent(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string? generation,
        string assembly,
        List<(string Path, string Text)> batch)
    {
        if (batch.Count == 0)
        {
            return 0;
        }

        var written = batch.Count;
        var committed = CommitIfCurrent(connection, generation, c => SourceFileRepository.InsertBatch(c, assembly, batch));

        batch.Clear();
        return committed ? written : -1;
    }

    /// <summary>
    /// 把失敗原因寫進 index_meta。僅在世代未變更時寫入，避免舊世代失敗污染新重建的索引。
    /// </summary>
    private void PersistError(string? generation, string message)
    {
        try
        {
            using var connection = database.Open();

            if (generation is null)
            {
                IndexMetaRepository.Set(connection, SourceIndexErrorKey, message);
            }
            else
            {
                CommitIfCurrent(connection, generation, c => IndexMetaRepository.Set(c, SourceIndexErrorKey, message));
            }
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            // 連錯誤都寫不進去（資料庫本身壞了）時，_progress 至少還在。
        }
    }

    /// <summary>
    /// 期間另一個行程重建了第一層：這一輪的成果已被清掉，不寫任何完成標記，
    /// 也不寫進 source_index_error——那不是失敗，重建方會自己重跑第三層。
    /// </summary>
    private SourceIndexProgress Superseded(Stopwatch stopwatch, int indexed)
    {
        stopwatch.Stop();
        return Report(new SourceIndexProgress(false, false, indexed, stopwatch.ElapsedMilliseconds,
            "superseded: the index was rebuilt by another session while the source index was running"));
    }

    private SourceIndexProgress Report(SourceIndexProgress progress)
    {
        lock (_gate)
        {
            _progress = progress;
            return progress;
        }
    }
}
