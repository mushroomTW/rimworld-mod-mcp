namespace RimWorldModMcp.Core.Paths;

/// <summary>
/// 本工具自己的狀態與快取目錄。
///
/// <para>
/// Python 版用 platformdirs，在 Windows 會產生雙層的
/// %LOCALAPPDATA%\RimWorldMcp\RimWorldMcp\Cache。C# 版改用 .NET 的自然佈局：
/// %LOCALAPPDATA%\RimWorldModMcp\ 單層，快取放 Cache\ 子目錄。
/// </para>
/// <para>
/// 目錄一律 lazy 建立——光是建構這個物件不得產生檔案系統副作用，
/// 否則單純 import／載入組件就會在使用者磁碟上留下目錄。
/// </para>
/// </summary>
public sealed class StoreDirectories
{
    public const string AppName = "RimWorldModMcp";

    private readonly string _dataRoot;
    private readonly string _cacheRoot;

    public StoreDirectories()
        : this(DefaultDataRoot(), DefaultCacheRoot())
    {
    }

    /// <summary>測試用：把狀態與快取導向暫時目錄。</summary>
    public StoreDirectories(string dataRoot, string cacheRoot)
    {
        _dataRoot = dataRoot;
        _cacheRoot = cacheRoot;
    }

    /// <summary>狀態根目錄（鎖、測試狀態、診斷）。</summary>
    public string DataHome => EnsureExists(_dataRoot);

    /// <summary>快取根目錄（索引資料庫、反編譯結果）。</summary>
    public string CacheHome => EnsureExists(_cacheRoot);

    public string LocksDirectory => Path.Combine(DataHome, "locks");

    public string TestStatusFile => Path.Combine(DataHome, "test-status.json");

    public string DaemonFile => Path.Combine(DataHome, "daemon.json");

    public string DiagnosticsFile => Path.Combine(DataHome, "diagnostics.json");

    /// <summary>
    /// 整個場次的錯誤／警告**累計**筆數。
    ///
    /// <para>
    /// 與 <see cref="DiagnosticsFile"/> 分開存是必要的：那裡有容量上限（200 筆），
    /// crash loop 會在幾秒內塞滿並淘汰。直接數保留中的紀錄，會讓輪詢中的 agent
    /// 看到 error_count 由 500 掉回 180、甚至掉到 0——而它會據此下
    /// 「測試無錯誤」的結論。
    /// </para>
    /// </summary>
    public string DiagnosticTotalsFile => Path.Combine(DataHome, "diagnostics-totals.json");

    /// <summary>Bridge 最後一次回報的遊戲狀態；每次只保留最新一份。</summary>
    public string GameStateFile => Path.Combine(DataHome, "game-state.json");

    public string BridgeTokenFile => Path.Combine(DataHome, "bridge-token");

    public string TestSaveDataDirectory => Path.Combine(DataHome, "test-savedata");

    /// <summary>各測試場次的狀態目錄，一個 run_id 一個子目錄。</summary>
    public string SessionsDirectory => Path.Combine(DataHome, "sessions");

    /// <summary>各測試場次的狀態目錄（不建立目錄，供唯讀查詢使用）。</summary>
    public string SessionsDirectoryPath => Path.Combine(_dataRoot, "sessions");

    /// <summary>
    /// 某個場次專屬的目錄配置：DataHome 換成 sessions/&lt;runId&gt;，
    /// 於是場次狀態、診斷、遊戲狀態與 bridge token 各場分開，
    /// 而那些 store 不必知道有多個場次。
    /// </summary>
    public StoreDirectories ForSession(string runId)
    {
        if (!Platform.PathText.IsSafePathSegment(runId))
        {
            throw new ArgumentException($"Invalid session run_id: {runId}", nameof(runId));
        }

        return new(Path.Combine(_dataRoot, "sessions", runId), _cacheRoot);
    }

    public string IndexDirectory => Path.Combine(CacheHome, "index");

    public string IndexDatabaseFile => Path.Combine(IndexDirectory, "index.sqlite3");

    private static string DefaultDataRoot() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName)
        : Path.Combine(UnixHome(".local", "share"), AppName);

    private static string DefaultCacheRoot() => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName, "Cache")
        : Path.Combine(UnixHome(".cache"), AppName);

    private static string UnixHome(params string[] fallbackSegments)
    {
        // macOS 走 Application Support / Caches，Linux 尊重 XDG 環境變數。
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return fallbackSegments[0] == ".cache"
                ? Path.Combine(home, "Library", "Caches")
                : Path.Combine(home, "Library", "Application Support");
        }

        var xdg = fallbackSegments[0] == ".cache"
            ? Environment.GetEnvironmentVariable("XDG_CACHE_HOME")
            : Environment.GetEnvironmentVariable("XDG_DATA_HOME");

        if (!string.IsNullOrWhiteSpace(xdg) && Path.IsPathFullyQualified(xdg))
        {
            return xdg;
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine([profile, .. fallbackSegments]);
    }

    private static string EnsureExists(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}
