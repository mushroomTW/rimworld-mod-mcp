using System.Text.Json;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Diagnostics;

namespace RimWorldModMcp.Diagnostics.Tests;

/// <summary>NDJSON 接收路徑的驗證行為。</summary>
public sealed class DaemonListenerTests : IDisposable
{
    private const string Token = "the-real-token";
    private const string RunId = "1700000000-0123abcd";

    private readonly string _root;
    private readonly StoreDirectories _store;
    private readonly TestSessionRegistry _registry;
    private readonly DiagnosticStore _diagnostics;
    private readonly DaemonListener _listener;

    public DaemonListenerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "rwmm-daemon-" + Guid.NewGuid().ToString("n")[..12]);
        _store = new StoreDirectories(Path.Combine(_root, "data"), Path.Combine(_root, "cache"));
        _registry = new TestSessionRegistry(_store);

        // 進行中的場次持有 token：daemon 靠它認出連線屬於哪個場次。
        File.WriteAllText(_registry.BridgeTokenFile(RunId), Token);
        _diagnostics = _registry.Diagnostics(RunId);
        _listener = new DaemonListener(RimWorldLocator.DefaultBridgePort, _registry, new DaemonRecordStore(_store));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string Line(string type, string token, string text)
        => DiagnosticPayloadJson(type, token, "first", text);

    private static string DiagnosticPayloadJson(string type, string token, string firstLine, string text)
        => JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = type,
            ["token"] = token,
            ["first_line"] = firstLine,
            ["text"] = text,
        });

    [Test]
    public void ValidLineIsAccepted()
    {
        _listener.Accept(Line("error", Token, "NullReferenceException"), null);

        var records = _diagnostics.Read();
        Assert.Single(records);
        Assert.Equal("error", records[0].Type);
        Assert.Equal("bridge", records[0].Source);
    }

    /// <summary>
    /// token 不符的訊息一律丟棄。這是唯一的驗證機制——
    /// 沒有它，本機任何程序都能往這個埠灌假診斷。
    /// </summary>
    [Test]
    public void WrongTokenIsRejected()
    {
        _listener.Accept(Line("error", "forged-token", "boom"), null);

        Assert.Empty(_diagnostics.Read());
    }

    /// <summary>沒有進行中的場次（沒有 token）時一律拒收。</summary>
    [Test]
    public void MissingExpectedTokenRejectsEverything()
    {
        File.Delete(_registry.BridgeTokenFile(RunId));

        Assert.Null(_listener.Accept(Line("error", Token, "boom"), null));
        Assert.Empty(_diagnostics.Read());
    }

    /// <summary>同時進行的場次各自收自己的診斷：連線依第一行的 token 綁定場次。</summary>
    [Test]
    public void EachTokenFeedsItsOwnSession()
    {
        const string otherRun = "1700000001-89abcdef";
        File.WriteAllText(_registry.BridgeTokenFile(otherRun), "other-token");

        var first = _listener.Accept(Line("error", Token, "from first"), null);
        var second = _listener.Accept(Line("error", "other-token", "from second"), null);

        Assert.Equal(RunId, first!.RunId);
        Assert.Equal(otherRun, second!.RunId);
        Assert.Equal("from first", Assert.Single(_diagnostics.Read()).Text);
        Assert.Equal("from second", Assert.Single(_registry.Diagnostics(otherRun).Read()).Text);
    }

    /// <summary>綁定後的連線改送別場的 token 一律丟棄，不能借一條連線寫進另一個場次。</summary>
    [Test]
    public void BoundConnectionRejectsAnotherSessionsToken()
    {
        const string otherRun = "1700000001-89abcdef";
        File.WriteAllText(_registry.BridgeTokenFile(otherRun), "other-token");

        var binding = _listener.Accept(Line("error", Token, "first"), null);
        binding = _listener.Accept(Line("error", "other-token", "smuggled"), binding);

        Assert.Equal(RunId, binding!.RunId);
        Assert.Empty(_registry.Diagnostics(otherRun).Read());
    }

    [Test]
    public void UnknownTypeIsIgnored()
    {
        _listener.Accept(Line("shutdown_computer", Token, "nope"), null);

        Assert.Empty(_diagnostics.Read());
    }

    /// <summary>單一壞行不該拖垮整條連線，也不該讓 daemon 掛掉。</summary>
    [TestCase("not json at all")]
    [TestCase("[1,2,3]")]
    [TestCase("\"just a string\"")]
    [TestCase("")]
    [TestCase("{}")]
    public void MalformedLinesAreIgnoredWithoutThrowing(string line)
    {
        _listener.Accept(line, null);

        Assert.Empty(_diagnostics.Read());
    }

    /// <summary>
    /// 收下的診斷絕對不能含有 token。
    ///
    /// <para>
    /// Python 版把整個訊息（含 token）原封不動存進 diagnostics.json，
    /// 並經 MCP 工具回傳給客戶端——Bridge token 就這樣外洩到磁碟與對話裡。
    /// </para>
    /// </summary>
    [Test]
    public void TokenNeverReachesStorage()
    {
        _listener.Accept(Line("error", Token, "something failed"), null);

        var raw = File.ReadAllText(_store.ForSession(RunId).DiagnosticsFile);

        Assert.DoesNotContain(Token, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("token", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Test]
    public void RepeatedDiagnosticsAreDeduplicatedAndCounted()
    {
        for (var i = 0; i < 5; i++)
        {
            _listener.Accept(Line("error", Token, "same failure\n  at Verse.Thing.Tick()"), null);
        }

        var records = _diagnostics.Read();

        Assert.Single(records);
        Assert.Equal(5, records[0].Count);
    }

    /// <summary>
    /// 同一個例外在不同前後文出現時，靠堆疊行辨識成同一筆。
    /// 這是去重能真的發揮作用的關鍵——每 tick 拋一次的例外前文都不一樣。
    /// </summary>
    [Test]
    public void SameStackIsTreatedAsOneDiagnostic()
    {
        _listener.Accept(Line("error", Token, "tick 100 failed\n  at Verse.Thing.Tick()"), null);
        _listener.Accept(Line("error", Token, "tick 250 failed\n  at Verse.Thing.Tick()"), null);

        var records = _diagnostics.Read();

        Assert.Single(records);
        Assert.Equal(2, records[0].Count);
    }

    [Test]
    public void DifferentTypesAreSeparateDiagnostics()
    {
        _listener.Accept(Line("error", Token, "same text"), null);
        _listener.Accept(Line("warning", Token, "same text"), null);

        Assert.Equal(2, _diagnostics.Read().Count);
    }

    [Test]
    public void StorageIsCappedAtTwoHundred()
    {
        for (var i = 0; i < 250; i++)
        {
            _listener.Accept(Line("error", Token, $"failure number {i}"), null);
        }

        Assert.Equal(200, _diagnostics.Read().Count);
    }

    [Test]
    public void ControlCharactersSurviveTheRoundTrip()
    {
        var text = "tab\there\nandcontrol";
        _listener.Accept(Line("error", Token, text), null);

        Assert.Equal(text, _diagnostics.Read()[0].Text);
    }

    /// <summary>
    /// F02：埠被佔用時 daemon 不可同時失去 Bridge 與 Player.log 診斷。
    /// 日誌監看必須獨立於 TCP 綁定運作：進入僅日誌模式並寫自述檔，
    /// 呼叫端才知道 Player.log 仍可用（而不是拿到空診斷誤判無錯誤）。
    /// </summary>
    [Test]
    public async Task PortConflictStillTailsThePlayerLog()
    {
        using var occupier = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        occupier.Start();
        var port = ((System.Net.IPEndPoint)occupier.LocalEndpoint).Port;

        Directory.CreateDirectory(_root);
        var log = Path.Combine(_root, "Player.log");
        File.WriteAllText(log, "2026-10-13 01:29:00.100 ERROR [Verse] fallback check\n");

        _registry.Sessions(RunId).Write(new TestSession
        {
            State = "running",
            RunId = RunId,
            PlayerLog = log,
            LogOffset = 0,
            BridgePort = port,
        });

        var listener = new DaemonListener(port, _registry, new DaemonRecordStore(_store));

        using var cancellation = new CancellationTokenSource();
        var running = listener.RunAsync(cancellation.Token);

        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            var found = false;

            while (DateTime.UtcNow < deadline)
            {
                if (_diagnostics.Read().Any(r => r.Text.Contains("fallback check", StringComparison.Ordinal)))
                {
                    found = true;
                    break;
                }

                await Task.Delay(100);
            }

            Assert.True(found, "Player.log tailing did not produce diagnostics in log-only mode.");
            Assert.Contains(
                _diagnostics.Read(),
                r => r.Text.Contains("fallback check", StringComparison.Ordinal));

            var record = new DaemonRecordStore(_store).Read();
            Assert.NotNull(record);
            Assert.Equal(DaemonRecord.ModeLogOnly, record.Mode);
        }
        finally
        {
            cancellation.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }
}
