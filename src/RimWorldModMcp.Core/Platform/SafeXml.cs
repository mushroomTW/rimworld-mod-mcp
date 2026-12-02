using System.Xml;
using System.Xml.Linq;

namespace RimWorldModMcp.Core.Platform;

/// <summary>
/// 停用 DTD 與外部實體解析的安全 XML 載入工具，供讀取不受信任的 Mod XML 與 Def XML 共用。
/// </summary>
public static class SafeXml
{
    public static XmlReaderSettings CreateReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    public static XDocument Load(string path, LoadOptions options = LoadOptions.None)
    {
        using var reader = XmlReader.Create(path, CreateReaderSettings());
        return XDocument.Load(reader, options);
    }

    public static XDocument Parse(string text, LoadOptions options = LoadOptions.None)
    {
        using var stringReader = new StringReader(text);
        using var reader = XmlReader.Create(stringReader, CreateReaderSettings());
        return XDocument.Load(reader, options);
    }
}
