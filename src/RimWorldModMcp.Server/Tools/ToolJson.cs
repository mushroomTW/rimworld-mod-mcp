using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace RimWorldModMcp.Server.Tools;

/// <summary>工具參數與回傳值的序列化設定。</summary>
internal static class ToolJson
{
    /// <summary>
    /// 預設 encoder 會把 &lt; &gt; " 與所有非 ASCII 字元跳脫成 \uXXXX，XML 與原始碼的回傳因此膨脹三到四成；
    /// 這裡的輸出只走 stdio 給 MCP client，不會嵌進 HTML，不需要那層防護。
    /// DefaultIgnoreCondition 一律省略 null 欄位，避免高頻回傳陣列每筆重複送出 "xxx":null。
    /// </summary>
    public static JsonSerializerOptions Options { get; } = new(McpJsonUtilities.DefaultOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>空集合轉 null，讓序列化層省略空的選填陣列欄位。</summary>
    public static IReadOnlyList<string>? NonEmpty(IReadOnlyList<string> list)
        => list.Count > 0 ? list : null;
}
