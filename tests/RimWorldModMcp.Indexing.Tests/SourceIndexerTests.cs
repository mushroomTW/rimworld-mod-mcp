using Microsoft.Data.Sqlite;
using RimWorldModMcp.Core.Locking;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Core.Platform;
using RimWorldModMcp.Indexing.Pipeline;
using RimWorldModMcp.Indexing.Storage;

namespace RimWorldModMcp.Indexing.Tests;

/// <summary>
/// 使用 .deps.json 宣告的合成遊戲組件驗證原始碼索引與續跑行為。
/// </summary>
// 兩個類別都改寫行程共用的 RIMWORLD_MOD_MCP_GAME_PATH，不能平行跑。
[NonParallelizable]
public sealed class SourceIndexerTests : IDisposable
{
    private readonly string _root;
    private readonly string? _previousGamePath;
    private readonly StoreDirectories _store;
    private readonly IndexDatabase _database;
    private readonly SourceIndexer _indexer;

    public SourceIndexerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "rwmm-source-indexer-" + Guid.NewGuid().ToString("n")[..12]);
        _previousGamePath = Environment.GetEnvironmentVariable("RIMWORLD_MOD_MCP_GAME_PATH");

        var install = Path.Combine(_root, "RimWorld");
        var managed = Path.Combine(install, ManagedRelativePath());
        Directory.CreateDirectory(Path.Combine(install, "Data", "Core", "Defs"));

        SyntheticAssembly.Emit("namespace Verse { public class Thing { public void Tick() { } } }", "Assembly-CSharp", managed);
        SyntheticAssembly.Emit("namespace LudeonTK { public class Early { public void Boot() { } } }", "Assembly-CSharp-firstpass", managed);
        SyntheticAssembly.Emit("namespace Waylith { public class TextureLoader { public void Load() { } } }", "Waylith", managed);
        GameAssemblyManifest.Write(managed, "Assembly-CSharp.dll", "Assembly-CSharp-firstpass.dll", "Waylith.dll");

        Environment.SetEnvironmentVariable("RIMWORLD_MOD_MCP_GAME_PATH", install);

        _store = new StoreDirectories(Path.Combine(_root, "data"), Path.Combine(_root, "cache"));
        _database = new IndexDatabase(_store);
        _indexer = new SourceIndexer(_database, new RimWorldLocator());
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("RIMWORLD_MOD_MCP_GAME_PATH", _previousGamePath);
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>1.7 的受控組件在安裝根目錄（macOS 在 app bundle 的 Contents/MacOS）。</summary>
    private static string ManagedRelativePath() => OperatingSystem.IsMacOS()
        ? Path.Combine("RimWorld.app", "Contents", "MacOS")
        : "";

    [Test]
    public void RunIndexesEveryGameAssemblyAndMarksThemDone()
    {
        var progress = _indexer.Run();

        Assert.True(progress.Completed, progress.Error);
        Assert.Equal(3, progress.FilesIndexed);

        using var connection = _database.Open();
        Assert.Equal("true", IndexMetaRepository.Get(connection, "source_indexed"));
        Assert.NotNull(IndexMetaRepository.Get(connection, SourceIndexer.DoneKeyPrefix + "Assembly-CSharp"));
        Assert.NotNull(IndexMetaRepository.Get(connection, SourceIndexer.DoneKeyPrefix + "Assembly-CSharp-firstpass"));
        Assert.NotNull(IndexMetaRepository.Get(connection, SourceIndexer.DoneKeyPrefix + "Waylith"));
        Assert.Equal(1L, SourceFileRepository.CountAssembly(connection, "Waylith"));
    }

    /// <summary>
    /// 模擬被中斷：firstpass 已做完（有 done 標記），Assembly-CSharp 沒有。
    /// 續跑必須跳過 firstpass（它的內容原封不動）、只重做 Assembly-CSharp。
    /// </summary>
    [Test]
    public void ResumeSkipsAssembliesThatWereAlreadyFinished()
    {
        _indexer.Run();

        using (var connection = _database.Open())
        {
            // 把 firstpass 的內容改成一個「哨兵」：若續跑重做了它，哨兵就會被覆蓋。
            SourceFileRepository.Insert(connection, "Assembly-CSharp-firstpass", "LudeonTK/Early.cs", "// sentinel");

            // 第一層索引存在（rebuild_index 跑過）是續跑的前提之一。
            IndexMetaRepository.Set(connection, "fingerprint", "abc");

            using var interrupt = connection.CreateCommand();
            interrupt.CommandText = """
                UPDATE index_meta SET value = 'false' WHERE key = 'source_indexed';
                DELETE FROM index_meta WHERE key = $done;
                DELETE FROM source_file WHERE assembly = 'Assembly-CSharp';
                """;
            interrupt.Parameters.AddWithValue("$done", SourceIndexer.DoneKeyPrefix + "Assembly-CSharp");
            interrupt.ExecuteNonQuery();
        }

        var progress = _indexer.Run();

        Assert.True(progress.Completed, progress.Error);
        Assert.Equal(3, progress.FilesIndexed);

        using var check = _database.Open();
        Assert.Equal("// sentinel", SourceFileRepository.Read(check, "Assembly-CSharp-firstpass", "LudeonTK/Early.cs"));
        Assert.Contains("class Thing", SourceFileRepository.Read(check, "Assembly-CSharp", "Verse/Thing.cs"));
    }

    /// <summary>rebuild_index 清空 source_file 時，done 標記必須一起消失，否則續跑會跳過空掉的組件。</summary>
    [Test]
    public void ClearingSourceFilesForgetsTheDoneMarkers()
    {
        _indexer.Run();

        using var connection = _database.Open();
        SourceFileRepository.Clear(connection);

        Assert.Null(IndexMetaRepository.Get(connection, SourceIndexer.DoneKeyPrefix + "Assembly-CSharp"));
        Assert.Null(IndexMetaRepository.Get(connection, SourceIndexer.DoneKeyPrefix + "Assembly-CSharp-firstpass"));
        Assert.Null(IndexMetaRepository.Get(connection, SourceIndexer.DoneKeyPrefix + "Waylith"));
    }

    /// <summary>
    /// F12：遊戲 DLL 無法反編譯時，來源索引不可標記完成。
    /// 舊實作在 DecompileAll 回空集合後照常寫 done 與 source_indexed=true，
    /// 壞掉的 DLL 被永久當成成功快取。
    /// </summary>
    [Test]
    public void UnloadableGameAssemblyIsNotMarkedDone()
    {
        var managed = Path.Combine(_root, "RimWorld", ManagedRelativePath());
        File.WriteAllBytes(
            Path.Combine(managed, "Assembly-CSharp.dll"),
            "this is not a .NET assembly"u8.ToArray());

        var progress = _indexer.Run();

        Assert.False(progress.Completed);
        Assert.NotNull(progress.Error);
        Assert.Contains("Assembly-CSharp", progress.Error, StringComparison.Ordinal);

        using var connection = _database.Open();
        Assert.NotEqual("true", IndexMetaRepository.Get(connection, "source_indexed"));
        Assert.Null(IndexMetaRepository.Get(connection, SourceIndexer.DoneKeyPrefix + "Assembly-CSharp"));
        // 型別層級略過數一律可觀察（成功時為 0）。
        Assert.NotNull(IndexMetaRepository.Get(connection, "source_skipped_types"));

        // 關係圖階段仍算跑完（其餘組件的邊照常可查），但失敗原因要看得到，
        // 壞掉的組件也不寫完成 stamp，下一輪會重試。
        Assert.Equal("true", IndexMetaRepository.Get(connection, CodeEdgeRepository.IndexedKey));
        Assert.Contains("Assembly-CSharp", IndexMetaRepository.Get(connection, CodeEdgeRepository.ErrorKey), StringComparison.Ordinal);
        Assert.Null(IndexMetaRepository.Get(connection, CodeEdgeRepository.DoneKeyPrefix + "Assembly-CSharp"));
    }

    /// <summary>把 Assembly-CSharp 換成有呼叫與繼承關係的版本，關係圖才有邊可驗。</summary>
    private void EmitGameWithEdges()
    {
        var managed = Path.Combine(_root, "RimWorld", ManagedRelativePath());
        SyntheticAssembly.Emit(
            "namespace Verse { public class Thing { public void Tick() { Helper(); } void Helper() { } } public class Pawn : Thing { } }",
            "Assembly-CSharp",
            managed);
    }

    private static List<EdgeRow> GameEdges(SqliteConnection connection)
        => CodeEdgeRepository.BySource(connection, ["Verse.Thing.Tick", "Verse.Pawn"], [Metadata.EdgeKinds.Call, Metadata.EdgeKinds.Extends]);

    [Test]
    public void RunBuildsTheCodeGraphAndMarksItIndexed()
    {
        EmitGameWithEdges();

        var progress = _indexer.Run();

        Assert.True(progress.Completed, progress.Error);

        using var connection = _database.Open();
        Assert.Equal("true", IndexMetaRepository.Get(connection, CodeEdgeRepository.IndexedKey));
        Assert.NotNull(IndexMetaRepository.Get(connection, CodeEdgeRepository.DoneKeyPrefix + "Assembly-CSharp"));
        Assert.Contains(new EdgeRow("Assembly-CSharp", "Verse.Thing.Tick", "call", "Verse.Thing.Helper"), GameEdges(connection));
        Assert.Contains(new EdgeRow("Assembly-CSharp", "Verse.Pawn", "extends", "Verse.Thing"), GameEdges(connection));
    }

    /// <summary>組件 stamp 沒變就不重讀 IL：續跑時已完成的組件原封不動。</summary>
    [Test]
    public void GraphSkipsAssembliesThatWereAlreadyFinished()
    {
        EmitGameWithEdges();
        _indexer.Run();

        using (var connection = _database.Open())
        {
            CodeEdgeRepository.DeleteAssembly(connection, "Assembly-CSharp");
            IndexMetaRepository.Set(connection, CodeEdgeRepository.IndexedKey, "false");
        }

        _indexer.Run();

        using (var connection = _database.Open())
        {
            Assert.Equal("true", IndexMetaRepository.Get(connection, CodeEdgeRepository.IndexedKey));
            Assert.Empty(GameEdges(connection));

            // 拿掉完成標記才會重建。
            using var forget = connection.CreateCommand();
            forget.CommandText = "DELETE FROM index_meta WHERE key = $key;";
            forget.Parameters.AddWithValue("$key", CodeEdgeRepository.DoneKeyPrefix + "Assembly-CSharp");
            forget.ExecuteNonQuery();
        }

        _indexer.Run();

        using var check = _database.Open();
        Assert.Equal(2, GameEdges(check).Count);
    }

    /// <summary>重建第一層時清空所有邊與建邊進度，背景任務才會重建關係圖。</summary>
    [Test]
    public void ClearAllForgetsTheCodeGraph()
    {
        EmitGameWithEdges();
        _indexer.Run();

        using var connection = _database.Open();
        IndexBuilder.ClearAll(connection);

        Assert.Equal(0L, CodeEdgeRepository.Count(connection));
        Assert.Null(IndexMetaRepository.Get(connection, CodeEdgeRepository.IndexedKey));
        Assert.Null(IndexMetaRepository.Get(connection, CodeEdgeRepository.DoneKeyPrefix + "Assembly-CSharp"));
    }

    /// <summary>
    /// 另一個行程的 rebuild_index 會換掉建置世代並清空 source_file。本行程的背景索引
    /// 不受那邊的 Cancel 管，若照樣寫入完成標記，只寫了一部分的表會被標成 source_indexed=true。
    /// </summary>
    [Test]
    public void CommitIsRefusedAfterTheGenerationChanged()
    {
        using var connection = _database.Open();
        IndexMetaRepository.Set(connection, SourceIndexer.GenerationKey, "g1");

        Assert.True(SourceIndexer.CommitIfCurrent(connection, "g1", c => IndexMetaRepository.Set(c, "probe", "first")));

        IndexMetaRepository.Set(connection, SourceIndexer.GenerationKey, "g2");

        Assert.False(SourceIndexer.CommitIfCurrent(connection, "g1", c => IndexMetaRepository.Set(c, "probe", "second")));
        Assert.Equal("first", IndexMetaRepository.Get(connection, "probe"));
    }

    /// <summary>
    /// 同一台機器常開著好幾個 server：另一個行程正持有原始碼索引鎖時，
    /// 背景索引直接收手、不記成錯誤，也不重複反編譯。
    /// </summary>
    [Test]
    public async Task BackgroundIndexYieldsWhileAnotherProcessHoldsTheLock()
    {
        var locks = new CriticalSectionLock(_store, new AlwaysAliveProcessHost());
        var indexer = new SourceIndexer(_database, new RimWorldLocator(), locks);

        using (locks.Hold(SourceIndexer.LockName))
        {
            indexer.StartInBackground();

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (indexer.Progress.Running && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }
        }

        Assert.False(indexer.Progress.Running);
        Assert.Null(indexer.Progress.Error);

        using var connection = _database.Open();
        Assert.Equal(0L, SourceFileRepository.CountGame(connection));
    }

    private sealed class AlwaysAliveProcessHost : IProcessHost
    {
        public bool IsAlive(int processId) => true;

        public bool Terminate(int processId, DateTime? expectedStartUtc = null) => true;

        public DateTime? StartTimeUtc(int processId) => DateTime.UtcNow;
    }
}
