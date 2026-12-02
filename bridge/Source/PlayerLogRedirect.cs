using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using Verse;

namespace RimWorldModMcp.Bridge
{
    /// <summary>
    /// 把本遊戲行程的 log 從共用的 Player.log 換到測試場次存檔目錄底下的 Player.log。
    ///
    /// <para>
    /// Windows 上 Waylith 的 log 位置寫死在 LocalLow，沒有參數可改；同時開多個測試場次時，
    /// 後開的遊戲會清空共用檔再從頭寫，前一場的內容就被覆蓋。這裡在 Bridge 載入時（Mod 能做事的
    /// 最早時機）接管 FileLog 的 writer：先把共用檔目前的內容原樣複製到專屬檔，之後的 log 都寫進專屬檔。
    /// MCP server 在專屬檔出現之前不會啟動下一場，所以複製當下的共用檔只含本行程的內容。
    /// </para>
    /// <para>
    /// 專屬檔以附加模式開啟：遊戲自己重開（例如切換語言）時，新行程的 log 接在舊內容後面，
    /// server 端照原本的讀取位置繼續讀。
    /// </para>
    /// </summary>
    internal static class PlayerLogRedirect
    {
        /// <summary>
        /// 嘗試換檔，失敗時回傳原因。檔名要與 server 端 PlayerLogTailer.RedirectedLogPath 一致。
        /// 依賴 Waylith.Logging.FileLog 的私有欄位，遊戲更新改名時會失敗而不影響遊戲。
        /// </summary>
        internal static string? TryRedirect()
        {
            try
            {
                var type = Type.GetType("Waylith.Logging.FileLog, Waylith");
                if (type == null) return "Waylith.Logging.FileLog not found.";

                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
                var gate = type.GetField("_lock", flags)?.GetValue(null) as Lock;
                var writerField = type.GetField("_writer", flags);
                var pathField = type.GetField("_path", flags);
                if (gate == null || writerField == null || pathField == null) return "FileLog fields not found.";

                var target = Path.Combine(GenFilePaths.SaveDataFolderPath, "Player.log");

                gate.Enter();
                try
                {
                    if (!(writerField.GetValue(null) is StreamWriter oldWriter)) return "FileLog is not writing a file.";

                    var oldPath = pathField.GetValue(null) as string;
                    oldWriter.Flush();

                    // 防同檔自我附加：若 oldPath 與 target 指向同一個檔案，跳過換檔以免 CopyTo 無限膨脹寫爆磁碟。
                    if (oldPath != null && PathsEqual(oldPath, target))
                    {
                        return null;
                    }

                    var stream = new FileStream(target, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    try
                    {
                        // 原樣複製位元組：server 端從共用檔已讀到的位元組位置接著讀專屬檔，解碼再編碼會讓位置對不上。
                        if (oldPath != null && File.Exists(oldPath))
                        {
                            using (var source = new FileStream(oldPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            {
                                source.CopyTo(stream);
                            }
                        }

                        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = oldWriter.AutoFlush };
                        writer.Flush();
                        writerField.SetValue(null, writer);
                        pathField.SetValue(null, target);
                    }
                    catch
                    {
                        stream.Dispose();
                        throw;
                    }

                    // 已經成功切換 writer 與 path，釋放舊 writer 失敗不應誤報換檔失敗。
                    try
                    {
                        oldWriter.Dispose();
                    }
                    catch
                    {
                        // 忽略舊 writer 關閉過程中的非關鍵例外。
                    }

                    return null;
                }
                finally
                {
                    gate.Exit();
                }
            }
            catch (Exception e)
            {
                return e.GetType().Name + ": " + e.Message;
            }
        }

        private static bool PathsEqual(string left, string right)
        {
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                comparison);
        }
    }
}
