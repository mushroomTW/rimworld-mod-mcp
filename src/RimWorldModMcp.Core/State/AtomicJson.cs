using System.Text.Json;

namespace RimWorldModMcp.Core;

/// <summary>
/// 狀態檔的原子寫入。
///
/// <para>
/// Python 版是直接覆寫，寫到一半崩潰會留下半截 JSON，讀取端只能靜默退回空值——
/// 診斷或工作區登記就這樣無聲消失。這裡改成「先寫暫存檔再置換」，
/// 讀取端看到的永遠是完整的舊版或完整的新版。
/// </para>
/// </summary>
public static class AtomicJson
{
    /// <summary>
    /// 將物件以不可部分寫入（原子替換）的方式序列化並寫入檔案。
    /// </summary>
    /// <typeparam name="T">要序列化的物件型別。</typeparam>
    /// <param name="path">目標檔案路徑。</param>
    /// <param name="value">要寫入的物件值。</param>
    /// <param name="options">JSON 序列化選項，為 null 時使用預設值。</param>
    /// <param name="durable">
    /// 是否先 fsync 再置換。false 時仍保證讀端只看到完整的舊版或新版（行程崩潰也一樣），
    /// 只是斷電可能丟掉最後一次寫入——給每秒寫好幾次的暫態檔（診斷、遊戲狀態）用。
    /// </param>
    public static void Write<T>(string path, T value, JsonSerializerOptions? options = null, bool durable = true)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 暫存檔放在同一個目錄，確保置換發生在同一個磁碟區上（跨磁碟區的 move 不是原子的）。
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("n")[..8];

        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, options);
                stream.Flush(flushToDisk: durable);
            }

            MoveWithRetry(temporary, path);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 清理失敗不應遮蔽原本的錯誤。
            }

            throw;
        }
    }

    private const int MaxTransientRetries = 5;
    private const int TransientRetryDelayMs = 15;

    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 0; attempt < MaxTransientRetries; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception e) when (attempt < MaxTransientRetries - 1 && e is IOException or UnauthorizedAccessException)
            {
                // Windows 上另一行程正在讀檔時 MoveFileExW 會短暫失敗；短暫重試即可收斂。
                Thread.Sleep(TransientRetryDelayMs);
            }
        }
    }

    /// <summary>
    /// 安全讀取狀態檔；若檔案不存在、正在被寫入鎖定、或內容破損時回傳預設值（null）。
    /// </summary>
    public static T? Read<T>(string path, JsonSerializerOptions? options = null)
    {
        for (var attempt = 0; attempt < MaxTransientRetries; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return default;
                }

                // 允許與寫入置換並行（FileShare.Delete 降低 Windows 上 File.Move 衝突機率）。
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<T>(stream, options);
            }
            catch (JsonException)
            {
                return default;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == MaxTransientRetries - 1)
                {
                    return default;
                }

                Thread.Sleep(TransientRetryDelayMs);
            }
        }

        return default;
    }
}
