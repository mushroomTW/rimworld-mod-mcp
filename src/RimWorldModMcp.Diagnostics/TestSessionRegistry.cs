using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RimWorldModMcp.Core.Paths;

namespace RimWorldModMcp.Diagnostics;

/// <summary>
/// 所有測試場次的目錄：sessions/&lt;run_id&gt;/ 底下放該場次的狀態、診斷、遊戲狀態與 bridge token。
///
/// <para>
/// 多個場次可以同時進行（不同 MCP 行程，或同一行程裡的多個 agent），
/// 所以每份狀態都必須以 run_id 分開，任何一場都不能覆寫或清掉別場的資料。
/// </para>
/// </summary>
public sealed partial class TestSessionRegistry(StoreDirectories store)
{
    /// <summary>run_id 的格式（見 TestCycleService.Start）。run_id 也來自工具參數，必須驗證後才能拼進路徑。</summary>
    [GeneratedRegex(@"\A[0-9]{1,20}-[0-9a-f]{8}\z")]
    private static partial Regex RunIdPattern();

    public static bool IsValidRunId(string? runId) => runId is not null && RunIdPattern().IsMatch(runId);

    /// <summary>場次目錄是否存在。查詢前先檢查：直接取 store 路徑會順手建出目錄。</summary>
    public bool Exists(string runId) => IsValidRunId(runId) && Directory.Exists(Path.Combine(store.SessionsDirectoryPath, runId));

    public TestSessionStore Sessions(string runId) => new(Scoped(runId));

    public DiagnosticStore Diagnostics(string runId) => new(Scoped(runId));

    public GameStateStore GameState(string runId) => new(Scoped(runId));

    public string BridgeTokenFile(string runId) => Scoped(runId).BridgeTokenFile;

    /// <summary>回傳 token 檔路徑但不建立目錄，供唯讀驗證使用。</summary>
    public string BridgeTokenFilePath(string runId) => Path.Combine(store.SessionsDirectoryPath, Checked(runId), "bridge-token");

    /// <summary>所有留有狀態的場次（含已停止、尚未清掉的）。讀取路徑不建立目錄，避免並發刪除時復活空目錄。</summary>
    public IReadOnlyList<TestSession> ReadAll()
    {
        var result = new List<TestSession>();

        foreach (var runId in RunIds())
        {
            var statusFile = Path.Combine(store.SessionsDirectoryPath, runId, "test-status.json");
            var session = Core.AtomicJson.Read<TestSession>(statusFile);

            if (session?.RunId is not null)
            {
                result.Add(session);
            }
        }

        return result;
    }

    /// <summary>找出 token 屬於哪個場次；token 只在場次進行中存在。</summary>
    public string? FindRunByToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var provided = Encoding.UTF8.GetBytes(token);

        foreach (var runId in RunIds())
        {
            string expected;

            try
            {
                var tokenFile = Path.Combine(store.SessionsDirectoryPath, runId, "bridge-token");
                if (!File.Exists(tokenFile))
                {
                    continue;
                }

                expected = File.ReadAllText(tokenFile).Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            // 固定時間比較，避免以回應時間逐位元組推測 token。
            if (expected.Length > 0 && CryptographicOperations.FixedTimeEquals(provided, Encoding.UTF8.GetBytes(expected)))
            {
                return runId;
            }
        }

        return null;
    }

    /// <summary>
    /// 清掉停止超過 <paramref name="age"/> 的場次目錄，避免無限累積。
    /// 停止後保留一段時間，是為了讓 agent 停止後仍讀得到診斷；還留有連結的不清，
    /// 否則那些殘留連結就沒有人追蹤了。
    /// </summary>
    public void PruneStopped(TimeSpan age)
    {
        var cutoff = DateTime.UtcNow - age;

        foreach (var runId in RunIds().ToList())
        {
            var statusFile = Path.Combine(store.SessionsDirectoryPath, runId, "test-status.json");
            var session = Core.AtomicJson.Read<TestSession>(statusFile);

            if (session is { State: "stopped", Links.Count: 0 }
                && File.Exists(statusFile)
                && File.GetLastWriteTimeUtc(statusFile) < cutoff)
            {
                Delete(runId);
            }
        }
    }

    /// <summary>刪除場次目錄。仍被佔用時略過，下次再清。</summary>
    public void Delete(string runId)
    {
        try
        {
            var path = Path.Combine(store.SessionsDirectoryPath, Checked(runId));
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // daemon 可能正在讀它的檔案；留到下次清理。
        }
    }

    private IEnumerable<string> RunIds()
    {
        var root = store.SessionsDirectoryPath;

        if (!Directory.Exists(root))
        {
            return [];
        }

        try
        {
            return Directory.GetDirectories(root)
                .Select(Path.GetFileName)
                .Where(IsValidRunId)
                .Select(name => name!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private StoreDirectories Scoped(string runId) => store.ForSession(Checked(runId));

    private static string Checked(string runId) => IsValidRunId(runId)
        ? runId
        : throw new ArgumentException($"Invalid run_id: {runId}", nameof(runId));
}
