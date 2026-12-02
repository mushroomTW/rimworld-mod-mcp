using System.Diagnostics;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Core.Platform;

namespace RimWorldModMcp.Diagnostics;

/// <summary>
/// 確保診斷 daemon 正在執行。
///
/// <para>
/// 不做「先探測埠再啟動」。那個作法在探測與啟動之間有空窗，兩個並行的測試
/// 場次會各自判定埠是空的而各起一個 daemon，其中一個 bind 失敗後靜默死掉。
/// 這裡讓作業系統的 bind 當唯一的仲裁者：直接啟動子行程，由它自己去綁；
/// 綁成功才寫自述檔。父行程只等自述檔出現或子行程結束。
/// </para>
/// </summary>
public sealed class DaemonBootstrapper(
    RimWorldLocator locator,
    IProcessHost processes,
    DaemonRecordStore records)
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);

    /// <summary>確保 daemon 可用，回傳它的狀態與（若由本次啟動）行程 ID。</summary>
    public (DaemonState State, int? OwnedPid) Ensure()
    {
        var port = locator.BridgePort();
        var reused = TryReuseExisting(port);
        if (reused is not null)
        {
            return reused.Value;
        }

        using var process = Spawn();

        if (process is null)
        {
            return (Unavailable(port, "Could not start the diagnostics daemon subprocess."), null);
        }

        var elapsed = Stopwatch.StartNew();

        while (elapsed.Elapsed < StartupTimeout)
        {
            if (process.HasExited)
            {
                // 子行程在寫自述檔前就退出：Bridge 與 Player.log 皆不可用，不可宣稱有備援。
                // （埠被佔用不會走到這裡——daemon 會降級成 log_only 並照樣寫自述檔。）
                return (Unavailable(port, $"Diagnostics daemon failed to start (exit code {process.ExitCode})."), null);
            }

            var record = records.Read();

            // 自述檔在 bind 成功（或進入 log_only 降級）之後才寫，所以看到它就代表是我們的 daemon。
            if (record is not null && record.Pid == process.Id && record.Port == port)
            {
                var startedReason = record.Mode == DaemonRecord.ModeLogOnly
                    ? record.Reason ?? $"Port {port} is held by a non-service process; the Bridge cannot report diagnostics. Player.log tailing remains active."
                    : null;

                return (new DaemonState
                {
                    State = "started",
                    Port = port,
                    OwnerPid = process.Id,
                    Reason = startedReason,
                }, process.Id);
            }

            Thread.Sleep(100);
        }

        // 逾時的子行程必須殺掉：它可能在第 11 秒才 bind 成功並佔住埠，
        // 而此時已經沒有任何人記得它的 PID，stop_test 永遠不會清它。
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 行程剛好自己退出了，或無權終止。
        }

        return (Unavailable(port, $"Diagnostics daemon did not report ready within {StartupTimeout.TotalSeconds} seconds."), null);
    }

    private (DaemonState State, int? OwnedPid)? TryReuseExisting(int port)
    {
        var existing = records.Read();

        // 已經有一個活著的、綁在同一個埠上的 daemon：直接沿用。
        // OwnedPid 回傳 null——不是我們啟動的，停止測試時不可以殺它。
        //
        // 啟動時間也要對得上：只比 PID 的話，作業系統重用 PID 時會把一個
        // 不相干的程序認作自家 daemon，遊戲的診斷從此石沉大海而狀態顯示正常。
        if (existing is not null
            && existing.Port == port
            && processes.IsAlive(existing.Pid)
            && StartTimeMatches(existing))
        {
            // 沿用既有 daemon：若它是 log_only 降級模式，把實際可用來源如實回報。
            var reusedReason = existing.Mode == DaemonRecord.ModeLogOnly
                ? existing.Reason ?? $"Port {port} is held by a non-service process; the Bridge cannot report diagnostics. Player.log tailing remains active."
                : null;

            return (new DaemonState
            {
                State = "reused",
                Port = port,
                OwnerPid = existing.Pid,
                Reason = reusedReason,
            }, null);
        }

        return null;
    }

    /// <summary>自述檔記錄的啟動時間與實際程序是否吻合（容忍一秒的檔案往返精度差）。</summary>
    private bool StartTimeMatches(DaemonRecord record)
        => StartTimesMatch(record.StartTimeUtc, processes.StartTimeUtc(record.Pid));

    /// <summary>
    /// 比對記錄的啟動時間與實際程序啟動時間（容忍一秒的往返精度差）。
    /// 舊格式未記啟動時間時退回只比 PID；明確記有啟動時間但讀不到實際時間（如被高權限程序重用）時視為不吻合。
    /// </summary>
    internal static bool StartTimesMatch(DateTime? recorded, DateTime? actual)
        => recorded is null
           || (actual is not null && Math.Abs((recorded.Value - actual.Value).TotalSeconds) <= 1);

    private static DaemonState Unavailable(int port, string reason) => new()
    {
        State = "unavailable",
        Port = port,
        Reason = reason,
    };

    /// <summary>
    /// 啟動自己的另一個實例並帶上 daemon 子指令。
    /// 要同時處理兩種宿主：以 dotnet tool 安裝時 ProcessPath 是原生的 apphost，
    /// 用 dotnet run 時則是 dotnet 本體，後者需要額外把組件路徑當第一個參數。
    /// </summary>
    private static Process? Spawn()
    {
        var executable = Environment.ProcessPath;

        if (executable is null)
        {
            return null;
        }

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "RimWorldModMcp.Server.dll"));
        }

        startInfo.ArgumentList.Add("daemon");

        try
        {
            // 隔開標準輸出入：避免長駐 daemon 繼承 MCP server 的 stdio 管線，造成 client 關閉卡死或 JSON-RPC 污染。
            return GameLauncher.StartDetached(startInfo);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}
