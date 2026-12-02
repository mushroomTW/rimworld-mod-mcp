using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RimWorldModMcp.Diagnostics;

/// <summary>
/// 接收遊戲內 Bridge 送來的診斷。
///
/// <para>
/// 協定是 NDJSON over TCP，只綁 127.0.0.1。每一行必須帶正確的 token，
/// 那個 token 是每次測試場次隨機產生、透過環境變數注入遊戲的。
/// </para>
/// <para>
/// 多個場次可以同時進行，daemon 由它們共用：token 同時用來認出連線屬於哪個場次，
/// 診斷與遊戲狀態寫進該場次自己的目錄。
/// </para>
/// </summary>
public sealed class DaemonListener(
    int bridgePort,
    TestSessionRegistry registry,
    DaemonRecordStore records,
    TimeSpan? readTimeout = null)
{
    /// <summary>一條連線綁定的場次：第一行通過驗證時決定，之後每行都必須帶同一個 token。</summary>
    internal sealed record SessionBinding(string Token, string RunId, DiagnosticStore Diagnostics, GameStateStore GameState);

    /// <summary>只接受這些訊息類型，其餘一律丟棄。</summary>
    private static readonly HashSet<string> AcceptedTypes = new(StringComparer.Ordinal)
    {
        "error", "warning", "diagnostic", "loaded_mods", "performance",
    };

    /// <summary>遊戲狀態不是診斷：不去重、不累計，只覆蓋成最新一份。</summary>
    private const string GameStateType = "game_state";

    /// <summary>open_windows 的筆數上限；Bridge 端也截，這裡再守一次。</summary>
    private const int MaxOpenWindows = 8;

    /// <summary>
    /// 單行 payload 的位元組上限。沒有上限的話，任何本機程序（token 驗證
    /// 發生在解析之後）送一條不含換行的超長資料就能把 daemon 撐爆記憶體。
    /// </summary>
    private const int MaxLineBytes = 256 * 1024;

    /// <summary>同時處理的連線數上限；超過時立即拒收，避免無上限堆積 socket handle。</summary>
    private const int MaxConcurrentConnections = 32;

    /// <summary>尚未通過 token 驗證的連線容忍時間，避免未驗證連線長期佔用連線額度。</summary>
    private static readonly TimeSpan MaxAuthTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 單一連線的閒置逾時。開著不送資料的連線不能永久佔住資源。
    /// 可注入是為了讓測試在秒級內驗證逾時行為，正式環境用預設值。
    /// </summary>
    private readonly TimeSpan _readTimeout = readTimeout ?? TimeSpan.FromMinutes(2);

    /// <summary>
    /// 啟動並執行 daemon 直到取消。
    ///
    /// <para>
    /// 先 bind 再寫自述檔：綁定成功才代表這個埠真的是我們的。
    /// 反過來寫的話，另一個程序佔著埠時我們仍會留下自述檔，
    /// 讓後續的判斷誤以為埠是自己人佔的。
    /// </para>
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // 日誌監看必須獨立於 TCP 綁定：埠被佔用時仍要收集 Player.log，
        // 否則 Bridge 與 Player.log 診斷會同時遺失（F02）。
        using var tailingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tailing = SuperviseTailersAsync(tailingCts.Token);

        TcpListener? listener = null;
        using var throttle = new SemaphoreSlim(MaxConcurrentConnections, MaxConcurrentConnections);

        try
        {
            listener = new TcpListener(IPAddress.Loopback, bridgePort);

            try
            {
                listener.Start();
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                // 埠被其他程式佔用或受 Windows 系統保留區段限制：進入僅日誌模式，Bridge 不可用但 Player.log 仍 tail。
                // 自述檔照寫，Bootstrapper 才能認出這是自己人並回報降級狀態，而不是誤報 unavailable。
                var reason = e.SocketErrorCode == SocketError.AccessDenied
                    ? $"Port {bridgePort} is blocked or reserved by the OS (AccessDenied); the Bridge cannot report diagnostics. Player.log tailing remains active."
                    : $"Port {bridgePort} is held by a non-service process; the Bridge cannot report diagnostics. Player.log tailing remains active.";

                records.Write(new DaemonRecord
                {
                    Pid = Environment.ProcessId,
                    Port = bridgePort,
                    StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    StartTimeUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(),
                    Mode = DaemonRecord.ModeLogOnly,
                    Reason = reason,
                });

                await tailing;
                return;
            }

            records.Write(new DaemonRecord
            {
                Pid = Environment.ProcessId,
                Port = bridgePort,
                StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                StartTimeUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(),
                Mode = DaemonRecord.ModeFull,
            });

            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;

                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // 超過同時連線上限時立即拒收關閉，避免無上限堆積 socket 與 async state machine。
                if (!await throttle.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
                {
                    client.Dispose();
                    continue;
                }

                // 每個連線各自處理，一個壞掉的連線不影響其他連線。
                _ = HandleAsync(client, throttle, cancellationToken);
            }

            await tailing;
        }
        finally
        {
            listener?.Stop();
            await tailingCts.CancelAsync().ConfigureAwait(false);

            try
            {
                await tailing.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 關閉時取消監督迴圈屬正常路徑。
            }

            records.ClearIfOwnedBy(Environment.ProcessId);
        }
    }

    private async Task HandleAsync(TcpClient client, SemaphoreSlim throttle, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                // 連線與遊戲行程同生共死，一條連線只屬於一個場次：第一行通過驗證時
                // 依 token 找出場次並綁定，之後不再逐行查目錄——錯誤風暴時那是每行一次磁碟讀取。
                SessionBinding? binding = null;
                var authTimeout = _readTimeout < MaxAuthTimeout ? _readTimeout : MaxAuthTimeout;

                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(authTimeout);

                await foreach (var line in ReadLinesAsync(client.GetStream(), timeoutSource.Token).ConfigureAwait(false))
                {
                    // 處理期間暫停計時：寫診斷檔在負載下可能很慢，算進閒置的話
                    // 計時會在處理途中到期，下一次讀取直接被取消而切斷連線。
                    timeoutSource.CancelAfter(Timeout.InfiniteTimeSpan);
                    binding = Accept(line, binding);

                    // 首行未通過驗證（無效 JSON 或無效 token）立即斷線，防止未驗證連線無限續命佔用名額。
                    if (binding is null)
                    {
                        break;
                    }

                    // 逾時是「閒置」逾時：每收到一行已驗證資料就重新計時。
                    timeoutSource.CancelAfter(_readTimeout);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // 連線中斷是常態（遊戲關閉、寫到一半退出），閒置逾時也走這裡。
            }
            catch
            {
                // fire-and-forget 的例外沒有人 await——任何非預期例外都不能
                // 往外拋，否則變成 unobserved task exception 被靜默丟棄。
            }
            finally
            {
                try
                {
                    throttle.Release();
                }
                catch (ObjectDisposedException)
                {
                    // daemon 正在關閉，throttle 已隨 RunAsync 釋放。
                }
            }
        }
    }

    /// <summary>
    /// 逐行讀取，行長超過 <see cref="MaxLineBytes"/> 時丟棄該連線的剩餘資料。
    /// 不能用 StreamReader.ReadLineAsync——它沒有長度上限，會把整條超長行
    /// 累積在記憶體裡。
    /// </summary>
    private static async IAsyncEnumerable<string> ReadLinesAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var line = new MemoryStream();
        var oversized = false;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

            if (read == 0)
            {
                if (TryFlushRemainingLine(line, oversized) is { } tail)
                {
                    yield return tail;
                }

                break;
            }

            var start = 0;

            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\n')
                {
                    continue;
                }

                var completedLine = await TryCompleteLineAsync(
                    line,
                    buffer.AsMemory(start, i - start),
                    oversized,
                    cancellationToken).ConfigureAwait(false);

                if (completedLine is not null)
                {
                    yield return completedLine;
                }

                line.SetLength(0);
                oversized = false;
                start = i + 1;
            }

            oversized = await AppendTrailingChunkAsync(
                line, buffer.AsMemory(start, read - start), oversized, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string? TryFlushRemainingLine(MemoryStream line, bool oversized)
        => !oversized && line.Length > 0
            ? Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r')
            : null;

    private static async ValueTask<string?> TryCompleteLineAsync(
        MemoryStream line,
        ReadOnlyMemory<byte> chunk,
        bool oversized,
        CancellationToken cancellationToken)
    {
        if (oversized || line.Length + chunk.Length > MaxLineBytes)
        {
            return null;
        }

        await line.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
    }

    private static async ValueTask<bool> AppendTrailingChunkAsync(
        MemoryStream line,
        ReadOnlyMemory<byte> chunk,
        bool oversized,
        CancellationToken cancellationToken)
    {
        if (oversized)
        {
            return true;
        }

        if (line.Length + chunk.Length > MaxLineBytes)
        {
            // 超長行整行作廢，直到下一個換行為止。
            line.SetLength(0);
            return true;
        }

        await line.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// 驗證並收下一行 NDJSON，回傳連線綁定的場次（尚未綁定或 token 已撤銷時為 null）。
    /// </summary>
    internal SessionBinding? Accept(string line, SessionBinding? binding)
    {
        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            // 單一壞行不該拖垮整條連線。
            return binding;
        }

        using (document)
        {
            var payload = document.RootElement;

            if (payload.ValueKind != JsonValueKind.Object
                || !payload.TryGetProperty("token", out var tokenElement)
                || tokenElement.ValueKind != JsonValueKind.String
                || tokenElement.GetString() is not { } token)
            {
                return binding;
            }

            if (binding is null)
            {
                // 沒有任何場次持有這個 token（場次已停止、或根本不是我們發的）就拒收。
                if (registry.FindRunByToken(token) is not { } runId)
                {
                    return null;
                }

                binding = new SessionBinding(token, runId, registry.Diagnostics(runId), registry.GameState(runId));
            }
            else if (!File.Exists(registry.BridgeTokenFilePath(binding.RunId)))
            {
                // 場次已停止（bridge-token 已被刪除）：終止綁定，防止舊連線持續注入或復活已刪場次目錄。
                return null;
            }
            else if (!TokenEquals(token, binding.Token))
            {
                return binding;
            }

            if (!payload.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || type.GetString() is not { } typeText)
            {
                return binding;
            }

            if (typeText == GameStateType)
            {
                HandleGameState(payload, binding);
                return binding;
            }

            HandleDiagnostic(payload, typeText, binding);
            return binding;
        }
    }

    private static void HandleGameState(JsonElement payload, SessionBinding binding)
    {
        try
        {
            binding.GameState.Write(ToGameState(payload, binding.RunId));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Windows 上 server 正在讀這個檔時置換會失敗。丟掉這一筆就好——
            // 下一筆一秒內就到；讓例外逸出會被當成連線死亡而切斷整條 Bridge 連線。
        }
    }

    private static void HandleDiagnostic(JsonElement payload, string typeText, SessionBinding binding)
    {
        if (!AcceptedTypes.Contains(typeText))
        {
            return;
        }

        var firstLine = payload.TryGetProperty("first_line", out var first) && first.ValueKind == JsonValueKind.String
            ? first.GetString() ?? string.Empty
            : string.Empty;

        var text = payload.TryGetProperty("text", out var body) && body.ValueKind == JsonValueKind.String
            ? body.GetString() ?? string.Empty
            : string.Empty;

        // 只取需要的欄位——token 到此為止，不會進入儲存或回應。
        try
        {
            binding.Diagnostics.Add(typeText, firstLine, text, "bridge", binding.RunId);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Windows 上與 MCP server 並發讀寫置換衝突時略過單筆，避免中斷整條 Bridge TCP 長連線。
        }
    }

    /// <summary>每個欄位各自容錯：Bridge 版本較舊而少送某個欄位時，其餘欄位仍然可用。</summary>
    private static GameStateRecord ToGameState(JsonElement payload, string? runId) => new()
    {
        ProgramState = ReadString(payload, "program_state") ?? "Unknown",
        MapLoaded = ReadBool(payload, "map_loaded"),
        Tick = ReadInt(payload, "tick"),
        Paused = ReadBool(payload, "paused"),
        TimeSpeed = ReadString(payload, "time_speed"),
        Loading = ReadBool(payload, "loading"),
        OpenWindows = ReadStrings(payload, "open_windows"),
        Colonists = ReadInt(payload, "colonists"),
        GameVersion = ReadString(payload, "game_version"),
        UptimeMs = payload.TryGetProperty("uptime_ms", out var uptime) && uptime.ValueKind == JsonValueKind.Number && uptime.TryGetInt64(out var ms) ? ms : 0,
        RunId = runId,
        At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    private static string? ReadString(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ReadBool(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    // TryGetInt32 在非數字節點上會拋而不是回 false，所以先檢查 ValueKind。
    private static int ReadInt(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;

    private static IReadOnlyList<string> ReadStrings(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Take(MaxOpenWindows)]
            : [];

    /// <summary>
    /// 固定時間比較，避免以回應時間逐位元組推測 token。
    ///
    /// <para>
    /// 實務上難以利用（只綁 loopback、token 是 192 位元隨機），但這是驗證程式碼，
    /// 用正確的原語成本為零。長度不同時 <see cref="CryptographicOperations.FixedTimeEquals"/>
    /// 直接回 false——長度本身不是秘密。
    /// </para>
    /// </summary>
    private static bool TokenEquals(string provided, string expected)
        => CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided),
            Encoding.UTF8.GetBytes(expected));

    /// <summary>
    /// 每個進行中的場次各跑一個 Player.log 監看器：讀取位置、檔案身分與續行狀態都是場次自己的。
    /// 場次停止（或目錄被清掉）就收掉它的監看器。
    /// </summary>
    private async Task SuperviseTailersAsync(CancellationToken cancellationToken)
    {
        var tailers = new Dictionary<string, (CancellationTokenSource Cancel, Task Task)>(StringComparer.Ordinal);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

        try
        {
            do
            {
                var active = registry.ReadAll()
                    .Where(s => s.State is "starting" or "running")
                    .Select(s => s.RunId!)
                    .ToHashSet(StringComparer.Ordinal);

                // 若某場次的監看任務意外結束（例如非預期 I/O 例外），收掉後重啟。
                foreach (var runId in tailers.Where(kv => active.Contains(kv.Key) && kv.Value.Task.IsCompleted).Select(kv => kv.Key).ToList())
                {
                    await StopTailerAsync(tailers[runId]).ConfigureAwait(false);
                    tailers.Remove(runId);
                }

                foreach (var runId in active.Where(id => !tailers.ContainsKey(id)))
                {
                    var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var tailer = new PlayerLogTailer(registry.Sessions(runId), registry.Diagnostics(runId));
                    tailers[runId] = (cancel, tailer.RunAsync(cancel.Token));
                }

                foreach (var runId in tailers.Keys.Where(id => !active.Contains(id)).ToList())
                {
                    await StopTailerAsync(tailers[runId]).ConfigureAwait(false);
                    tailers.Remove(runId);
                }
            }
            while (await WaitAsync(timer, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            foreach (var entry in tailers.Values)
            {
                await StopTailerAsync(entry).ConfigureAwait(false);
            }
        }
    }

    private static async Task StopTailerAsync((CancellationTokenSource Cancel, Task Task) entry)
    {
        try
        {
            await entry.Cancel.CancelAsync().ConfigureAwait(false);
            await entry.Task.ConfigureAwait(false);
        }
        catch
        {
            // 單一場次監看器結束時的例外（含取消、I/O、權限）絕不可拖垮其他場次的監督迴圈。
        }
        finally
        {
            entry.Cancel.Dispose();
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
