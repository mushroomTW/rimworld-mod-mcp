using System.Xml;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using RimWorldModMcp.Indexing.Model;

namespace RimWorldModMcp.Indexing.Semantics;

/// <summary>合併 ParentName 繼承後的一筆綁定。<paramref name="Level"/> 是它來自繼承鏈的第幾層（0 = 最上層祖先）。</summary>
public sealed record InheritedBinding(DefClassBinding Binding, int Level);

/// <summary>
/// Def XML → C# 類別的綁定：thingClass、comps/li@Class、inspectorTabs/li 這類寫法。
///
/// <para>
/// 這是 XML 與 C# 之間最主要的連結，文字搜尋只能找到「寫了這個字串的那一行」，
/// 看不出繼承：Gun_Revolver 自己沒寫 thingClass，它的類別是從 BaseGun 繼承來的。
/// </para>
/// </summary>
public static class DefClassBindingAnalyzer
{
    /// <summary>
    /// RimWorld 解析 XML 類別短名時會試的命名空間（Verse.GenTypes.IgnoredNamespaceNames）。
    /// </summary>
    private static readonly string[] ImplicitNamespaces =
    [
        "RimWorld", "Verse", "LudeonTK", "Verse.AI", "Verse.AI.Group", "Verse.Sound", "Verse.Grammar",
        "RimWorld.Planet", "RimWorld.BaseGen", "RimWorld.QuestGen", "RimWorld.SketchGen", "System",
    ];

    /// <summary>收集一個 Def 節點自己寫的類別綁定（不含繼承）。</summary>
    public static List<DefClassBinding> Collect(XElement def)
    {
        var bindings = new List<DefClassBinding>();

        // 路徑只在確定是候選時才組：同步重建會對兩萬個 Def 的每個元素跑這段。
        foreach (var element in def.Descendants())
        {
            if (element.Attribute("Class")?.Value.Trim() is { } attributeClass && IsTypeName(attributeClass))
            {
                bindings.Add(new DefClassBinding(ElementPath(def, element) + "@Class", attributeClass, Line(element)));
            }

            if (element.HasElements)
            {
                continue;
            }

            var name = element.Name.LocalName;

            if (name.EndsWith("Class", StringComparison.Ordinal) || name.EndsWith("Type", StringComparison.Ordinal) || name == "li")
            {
                var text = element.Value.Trim();

                if (IsTypeName(text))
                {
                    bindings.Add(new DefClassBinding(ElementPath(def, element), text, Line(element)));
                }
            }
        }

        return bindings;
    }

    /// <summary>欄位本身就是類別（Class 屬性或 xxxClass 標籤），解析不到也算綁定。</summary>
    public static bool IsExplicitClassField(string field) => field.EndsWith("Class", StringComparison.Ordinal);

    /// <summary>
    /// 沿繼承鏈（最上層祖先在前、Def 自己在最後）合併出有效綁定，規則照 RimWorld 的 XML 繼承：
    /// 一般欄位子層覆蓋父層；li 清單項目聯集；子層標了 Inherit="False" 的元素整段不繼承。
    /// </summary>
    public static List<InheritedBinding> Merge(IReadOnlyList<XElement> chain)
    {
        var effective = new List<InheritedBinding>();

        for (var level = 0; level < chain.Count; level++)
        {
            var node = chain[level];
            var own = Collect(node);
            var resets = node.Descendants()
                .Where(e => string.Equals(e.Attribute("Inherit")?.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase))
                .Select(e => ElementPath(node, e))
                .ToList();
            var overridden = own.Where(b => !IsListField(b.Field)).Select(b => b.Field).ToHashSet(StringComparer.Ordinal);

            effective.RemoveAll(b => overridden.Contains(b.Binding.Field) || resets.Exists(r => IsUnder(b.Binding.Field, r)));
            effective.AddRange(own.Select(b => new InheritedBinding(b, level)));
        }

        return effective;
    }

    /// <summary>
    /// 把 def_class_binding 的類名解析成遊戲的 symbol.fqn，並移除解析不到的非類別欄位
    /// （li、xxxType 只是「可能是類別」，多數其實是 Def 名稱或列舉值）。
    /// </summary>
    public static void ResolveStored(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE def_class_binding SET class_fqn = ({ResolveSql("def_class_binding.class_name")});
            DELETE FROM def_class_binding WHERE class_fqn IS NULL AND field NOT LIKE '%Class';
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>解析單一類名；與 <see cref="ResolveStored"/> 同規則。</summary>
    public static string? Resolve(SqliteConnection connection, string className)
    {
        using var command = connection.CreateCommand();
        command.CommandText = ResolveSql("$name") + ";";
        command.Parameters.AddWithValue("$name", className);
        return command.ExecuteScalar() as string;
    }

    private static string ResolveSql(string name) => $"""
        SELECT s.fqn FROM symbol s
        WHERE s.kind IN ('Class', 'Struct', 'Interface')
          AND s.assembly NOT LIKE 'mod:%'
          AND (s.fqn = {name}
               OR (s.short_name = {name} AND s.parent_fqn IN ({string.Join(", ", ImplicitNamespaces.Select(n => $"'{n}'"))})))
        ORDER BY s.fqn = {name} DESC, s.fqn
        LIMIT 1
        """;

    private static bool IsListField(string field) => field.Split('/').Any(segment => segment == "li" || segment.StartsWith("li@", StringComparison.Ordinal));

    private static bool IsUnder(string field, string prefix)
        => field == prefix
            || field.StartsWith(prefix + "/", StringComparison.Ordinal)
            || field.StartsWith(prefix + "@", StringComparison.Ordinal);

    /// <summary>從 Def 往下的元素路徑，不含 Def 自己。</summary>
    private static string ElementPath(XElement def, XElement element)
        => string.Join('/', element.AncestorsAndSelf().TakeWhile(e => e != def).Reverse().Select(e => e.Name.LocalName));

    /// <summary>形狀像 C# 型別名：識別字，可含命名空間的點與巢狀的 +。</summary>
    private static bool IsTypeName(string value)
    {
        if (value.Length is 0 or > 200 || !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '+'))
            {
                return false;
            }
        }

        return true;
    }

    private static int Line(XElement element)
        => element is IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : 0;
}
