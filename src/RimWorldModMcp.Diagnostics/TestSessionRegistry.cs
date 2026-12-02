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
    [GeneratedRegex("^[0-9]{1,20}-[0-9a-f]{8}$")]
    private static partial Regex RunIdPattern();

    public static bool IsValidRunId(string? runId) => runId is not null && RunIdPattern().IsMatch(runId);

    /// <summary>場次目錄是否存在。查詢前先檢查：直接取 store 路徑會順手建出目錄。</summary>
    public bool Exists(string runId) => IsValidRunId(runId) && Directory.Exists(Path.Combine(store.SessionsDirectory, runId));

    public TestSessionStore Sessions(string runId) => new(Scoped(runId));

    public DiagnosticStore Diagnostics(string runId) => new(Scoped(runId));

    public GameStateStore GameState(string runId) => new(Scoped(runId));

    public string BridgeTokenFile(string runId) => Scoped(runId).BridgeTokenFile;

    /// <summary>所有留有狀態的場次（含已停止、尚未清掉的）。</summary>
    public IReadOnlyList<TestSession> ReadAll()
    {
        var result = new List<TestSession>();

        foreach (var runId in RunIds())
        {
            var session = Sessions(runId).Read();

            if (session.RunId is not null)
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
                expected = File.ReadAllText(BridgeTokenFile(runId)).Trim();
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
            var sessions = Sessions(runId);
            var session = sessions.Read();

            if (session.State == "stopped" && session.Links.Count == 0 && sessions.LastWriteUtc < cutoff)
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
            Directory.Delete(Path.Combine(store.SessionsDirectory, Checked(runId)), recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // daemon 可能正在讀它的檔案；留到下次清理。
        }
    }

    private IEnumerable<string> RunIds()
    {
        var root = Path.Combine(store.DataHome, "sessions");

        if (!Directory.Exists(root))
        {
            return [];
        }

        return Directory.GetDirectories(root)
            .Select(Path.GetFileName)
            .Where(IsValidRunId)
            .Select(name => name!);
    }

    private StoreDirectories Scoped(string runId) => store.ForSession(Checked(runId));

    private static string Checked(string runId) => IsValidRunId(runId)
        ? runId
        : throw new ArgumentException($"Invalid run_id: {runId}", nameof(runId));
}
