using System.Text;

namespace RimWorldModMcp.Indexing.Metadata;

/// <summary>
/// 關係圖的節點鍵：去掉泛型參數與 arity 標記的完整名稱（Verse.ThingOwner.TryAdd）。
///
/// <para>
/// IL 裡跨組件的引用只有名稱與 arity，拿不到定義端的泛型參數名，組不出
/// symbol.fqn 那種 Verse.ThingOwner＜T＞ 的形式；兩邊都正規化成無泛型的鍵才比得起來。
/// 代價是 Foo 與 Foo＜T＞ 會撞同一個鍵、多載方法合成一個節點——對「誰呼叫它」
/// 這類問題，名稱層級的精度已經夠用。
/// </para>
/// </summary>
public static class GraphKeys
{
    /// <summary>把 symbol.fqn 轉成圖鍵：拿掉所有角括號群組（含巢狀）。</summary>
    public static string FromSymbol(string fqn)
    {
        if (!fqn.Contains('<'))
        {
            return fqn;
        }

        var builder = new StringBuilder(fqn.Length);
        var depth = 0;

        foreach (var c in fqn)
        {
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (depth == 0)
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>把 metadata 的型別全名（Ns.Outer`1+Inner）轉成圖鍵：逐層去掉 arity。</summary>
    internal static string FromMetadataTypeName(string fullName)
    {
        if (!fullName.Contains('`'))
        {
            return fullName;
        }

        return string.Join('+', fullName.Split('+').Select(segment => MetadataNames.SplitArity(segment).Name));
    }
}
