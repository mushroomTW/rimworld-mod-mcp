using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Diagnostics;

namespace RimWorldModMcp.Diagnostics.Tests;

/// <summary>多場次並行時各場狀態的分隔：場次目錄、token 對應與 Player.log 換檔。</summary>
public sealed class TestSessionRegistryTests : IDisposable
{
    private const string RunId = "1700000000-0123abcd";

    private readonly string _root;
    private readonly StoreDirectories _store;
    private readonly TestSessionRegistry _registry;

    public TestSessionRegistryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "rwmm-registry-" + Guid.NewGuid().ToString("n")[..12]);
        _store = new StoreDirectories(Path.Combine(_root, "data"), Path.Combine(_root, "cache"));
        _registry = new TestSessionRegistry(_store);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>run_id 也來自工具參數，會被拼進路徑：格式不對的一律拒絕，不能用來跳出場次目錄。</summary>
    [TestCase("..")]
    [TestCase("..\\..\\data")]
    [TestCase("1700000000-0123abcd/../x")]
    [TestCase("run-1")]
    [TestCase("")]
    public void MalformedRunIdsAreRejected(string runId)
    {
        Assert.False(TestSessionRegistry.IsValidRunId(runId));
        Assert.False(_registry.Exists(runId));
        Assert.Throws<ArgumentException>(() => _registry.Sessions(runId));
    }

    [Test]
    public void EachSessionHasItsOwnFiles()
    {
        const string other = "1700000001-89abcdef";
        _registry.Diagnostics(RunId).Add("error", "a", "a", "bridge", RunId);
        _registry.Diagnostics(other).Add("error", "b", "b", "bridge", other);

        Assert.Equal("a", Assert.Single(_registry.Diagnostics(RunId).Read()).Text);
        Assert.Equal("b", Assert.Single(_registry.Diagnostics(other).Read()).Text);
        Assert.Equal(1, _registry.Diagnostics(RunId).Totals.Error);
    }

    [Test]
    public void TokenIdentifiesItsSession()
    {
        File.WriteAllText(_registry.BridgeTokenFile(RunId), "token-a");
        File.WriteAllText(_registry.BridgeTokenFile("1700000001-89abcdef"), "token-b");

        Assert.Equal(RunId, _registry.FindRunByToken("token-a"));
        Assert.Equal("1700000001-89abcdef", _registry.FindRunByToken("token-b"));
        Assert.Null(_registry.FindRunByToken("token-c"));
        Assert.Null(_registry.FindRunByToken(""));
    }

    /// <summary>停止後保留一段時間讓 agent 讀診斷；過期才清，還在跑的或留有連結的不清。</summary>
    [Test]
    public void PruneRemovesOnlyExpiredStoppedSessions()
    {
        const string running = "1700000001-89abcdef";
        const string leftover = "1700000002-89abcdef";
        _registry.Sessions(RunId).Write(new TestSession { State = "stopped", RunId = RunId });
        _registry.Sessions(running).Write(new TestSession { State = "running", RunId = running });
        _registry.Sessions(leftover).Write(new TestSession { State = "stopped", RunId = leftover, Links = [new TestLink("l", "t")] });

        _registry.PruneStopped(TimeSpan.FromHours(1));
        Assert.Equal(3, _registry.ReadAll().Count);

        _registry.PruneStopped(TimeSpan.FromSeconds(-1));

        Assert.Equal([running, leftover], _registry.ReadAll().Select(s => s.RunId!).Order().ToArray());
    }

    /// <summary>Bridge 換檔前讀共用的 Player.log。</summary>
    [Test]
    public void SharedLogIsReadUntilTheBridgeRedirects()
    {
        var saveData = Directory.CreateDirectory(Path.Combine(_root, "save")).FullName;
        var session = new TestSession { State = "running", RunId = RunId, SaveData = saveData, PlayerLog = Path.Combine(_root, "Player.log") };

        Assert.Equal(session.PlayerLog, PlayerLogTailer.WithEffectiveLog(session, []).PlayerLog);
    }

    /// <summary>
    /// 換檔後讀專屬檔，並從共用檔已讀到的位置接著讀：專屬檔開頭就是共用檔同一段位元組，
    /// 從頭讀會把換檔前的診斷再記一次，次數加倍。
    /// </summary>
    [Test]
    public void RedirectedLogContinuesFromTheSharedLogOffset()
    {
        var saveData = Directory.CreateDirectory(Path.Combine(_root, "save")).FullName;
        var shared = Path.Combine(_root, "Player.log");
        var redirected = PlayerLogTailer.RedirectedLogPath(saveData);
        File.WriteAllText(redirected, "copied\n");
        var session = new TestSession { State = "running", RunId = RunId, SaveData = saveData, PlayerLog = shared };
        var offsets = new Dictionary<string, long> { [shared] = 7 };

        var effective = PlayerLogTailer.WithEffectiveLog(session, offsets);

        Assert.Equal(redirected, effective.PlayerLog);
        Assert.Equal(7, offsets[redirected]);

        // 之後的輪詢沿用專屬檔自己的位置，不再被共用檔的位置覆蓋。
        offsets[redirected] = 20;
        PlayerLogTailer.WithEffectiveLog(session, offsets);
        Assert.Equal(20, offsets[redirected]);
    }
}
