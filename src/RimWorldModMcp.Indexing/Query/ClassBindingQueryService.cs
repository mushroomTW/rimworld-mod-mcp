using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using RimWorldModMcp.Indexing.Semantics;

namespace RimWorldModMcp.Indexing.Query;

/// <summary>
/// 一筆 Def→C# 類別綁定。<paramref name="InheritedFrom"/> 非 null 代表這個 Def 自己沒寫、
/// 是從該祖先 Def 繼承來的（此時沒有 <paramref name="Line"/>：那一行在祖先的檔案裡）。
/// </summary>
public sealed record ClassBindingRow(
    string Def,
    string DefType,
    string FilePath,
    string Field,
    string ClassName,
    string? ClassFqn,
    int? Line,
    string? InheritedFrom);

/// <summary>類別綁定查詢結果。<paramref name="Candidates"/> 在找不到 Def 或類別時給拼字建議。</summary>
public sealed record ClassBindingResult(string? ClassFqn, IReadOnlyList<ClassBindingRow> Rows, bool CapReached, IReadOnlyList<string> Candidates);

/// <summary>查 Def XML 與 C# 類別之間的綁定，含 ParentName 繼承展開。</summary>
public static class ClassBindingQueryService
{
    /// <summary>反查時最多檢查的子孫 Def 數。BaseThing 底下有數千個 Def，這裡只擋失控的查詢。</summary>
    public const int DescendantCap = 5000;

    private sealed record DefRow(long Id, string DefType, string? DefName, string? InheritName, string? ParentName, string FilePath, string Xml)
    {
        private XElement? _element;

        public string Label => DefName ?? InheritName ?? $"#{Id}";

        /// <summary>解析後的 XML。DefRow 在單次查詢內以 id 快取，祖先 Def 被許多子孫共用時只解析一次。</summary>
        public XElement Element => _element ??= XElement.Parse(Xml);
    }

    /// <summary>給 C# 類別：哪些遊戲 Def 用了它（<paramref name="includeInherited"/> 時含繼承而來的）。</summary>
    public static ClassBindingResult DefsUsingClass(SqliteConnection connection, string className, bool includeInherited)
    {
        var fqn = DefClassBindingAnalyzer.Resolve(connection, className);
        var cache = new Dictionary<long, DefRow?>();
        var rows = new List<ClassBindingRow>();
        var direct = new List<DefRow>();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT b.def_id, b.field, b.class_name, b.class_fqn, b.line
                FROM def_class_binding b
                WHERE b.class_fqn = $fqn OR b.class_name = $name
                ORDER BY b.def_id, b.line;
                """;
            command.Parameters.AddWithValue("$fqn", (object?)fqn ?? DBNull.Value);
            command.Parameters.AddWithValue("$name", className);

            using var reader = command.ExecuteReader();
            var hits = new List<(long DefId, string Field, string ClassName, string? ClassFqn, int Line)>();

            while (reader.Read())
            {
                hits.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4)));
            }

            reader.Close();

            foreach (var hit in hits)
            {
                var def = LoadDef(connection, cache, hit.DefId)!;
                rows.Add(new ClassBindingRow(def.Label, def.DefType, def.FilePath, hit.Field, hit.ClassName, hit.ClassFqn, hit.Line, null));

                if (!direct.Contains(def))
                {
                    direct.Add(def);
                }
            }
        }

        if (rows.Count == 0 && fqn is null)
        {
            return new ClassBindingResult(null, [], false, Storage.SymbolRepository.Suggest(connection, className, 10));
        }

        var capReached = false;

        if (includeInherited)
        {
            capReached = AppendInherited(connection, cache, direct, fqn, className, rows);
        }

        return new ClassBindingResult(fqn, rows, capReached, []);
    }

    /// <summary>
    /// 往下走繼承了直接命中 Def 的子孫，逐一用完整繼承鏈合併，確認綁定沒被子層覆蓋或重設才算。
    /// </summary>
    private static bool AppendInherited(
        SqliteConnection connection,
        Dictionary<long, DefRow?> cache,
        List<DefRow> direct,
        string? fqn,
        string className,
        List<ClassBindingRow> rows)
    {
        var seen = direct.Select(d => d.Id).ToHashSet();
        var frontier = direct.Where(d => d.InheritName is not null).ToList();
        // 子孫共用同一批祖先，類名解析的結果整次查詢共用，不必每個子孫重查一次 symbol 表。
        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);

        while (frontier.Count > 0)
        {
            var next = new List<DefRow>();

            foreach (var parent in frontier)
            {
                foreach (var child in Children(connection, cache, parent))
                {
                    if (!seen.Add(child.Id))
                    {
                        continue;
                    }

                    if (seen.Count > DescendantCap)
                    {
                        return true;
                    }

                    var chain = Chain(connection, cache, child);

                    foreach (var inherited in Effective(connection, chain, resolved))
                    {
                        if (inherited.InheritedFrom is not null
                            && (inherited.ClassName == className || (fqn is not null && inherited.ClassFqn == fqn)))
                        {
                            rows.Add(inherited);
                        }
                    }

                    if (child.InheritName is not null)
                    {
                        next.Add(child);
                    }
                }
            }

            frontier = next;
        }

        return false;
    }

    /// <summary>給 Def：它最終生效的 C# 類別（<paramref name="includeInherited"/> 時含從 ParentName 繼承來的）。</summary>
    public static ClassBindingResult ClassesOfDef(SqliteConnection connection, string defName, bool includeInherited)
    {
        var cache = new Dictionary<long, DefRow?>();
        var defs = new List<DefRow>();

        using (var command = connection.CreateCommand())
        {
            // 抽象 Def 沒有 defName，用 Name 屬性也查得到。
            command.CommandText = "SELECT id FROM def WHERE def_name = $name OR (def_name IS NULL AND inherit_name = $name) ORDER BY id;";
            command.Parameters.AddWithValue("$name", defName);

            using var reader = command.ExecuteReader();
            var ids = new List<long>();

            while (reader.Read())
            {
                ids.Add(reader.GetInt64(0));
            }

            reader.Close();
            defs.AddRange(ids.Select(id => LoadDef(connection, cache, id)!));
        }

        if (defs.Count == 0)
        {
            return new ClassBindingResult(null, [], false, DefNameSuggestions(connection, defName));
        }

        var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
        var rows = defs
            .SelectMany(def => Effective(connection, includeInherited ? Chain(connection, cache, def) : [def], resolved))
            .ToList();

        return new ClassBindingResult(null, rows, false, []);
    }

    /// <summary>
    /// 合併繼承鏈並轉成輸出列。非類別欄位（li、xxxType）解析不到型別就略過——
    /// 那多半是 Def 名稱或列舉值。
    /// </summary>
    private static IEnumerable<ClassBindingRow> Effective(SqliteConnection connection, IReadOnlyList<DefRow> chain, Dictionary<string, string?> resolved)
    {
        var target = chain[^1];
        var elements = chain.Select(d => d.Element).ToList();

        foreach (var (binding, level) in DefClassBindingAnalyzer.Merge(elements))
        {
            if (!resolved.TryGetValue(binding.ClassName, out var fqn))
            {
                fqn = DefClassBindingAnalyzer.Resolve(connection, binding.ClassName);
                resolved[binding.ClassName] = fqn;
            }

            if (fqn is null && !DefClassBindingAnalyzer.IsExplicitClassField(binding.Field))
            {
                continue;
            }

            var source = chain[level];
            yield return new ClassBindingRow(
                target.Label,
                target.DefType,
                target.FilePath,
                binding.Field,
                binding.ClassName,
                fqn,
                // 繼承來的綁定寫在祖先的檔案裡，行號對不上這個 Def 的 file_path，不給。
                source == target ? StoredLine(connection, source.Id, binding.Field, binding.ClassName) : null,
                source == target ? null : source.Label);
        }
    }

    /// <summary>最上層祖先在前、Def 自己在最後。父 Def 以 Name 對應 ParentName，同型別優先。</summary>
    private static List<DefRow> Chain(SqliteConnection connection, Dictionary<long, DefRow?> cache, DefRow def)
    {
        var chain = new List<DefRow> { def };
        var current = def;

        while (current.ParentName is not null && chain.Count < 32)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id FROM def WHERE inherit_name = $parent ORDER BY def_type = $type DESC, id LIMIT 1;";
            command.Parameters.AddWithValue("$parent", current.ParentName);
            command.Parameters.AddWithValue("$type", current.DefType);

            if (command.ExecuteScalar() is not long parentId || LoadDef(connection, cache, parentId) is not { } parent || chain.Contains(parent))
            {
                break;
            }

            chain.Insert(0, parent);
            current = parent;
        }

        return chain;
    }

    private static List<DefRow> Children(SqliteConnection connection, Dictionary<long, DefRow?> cache, DefRow parent)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM def WHERE parent_name = $name ORDER BY id;";
        command.Parameters.AddWithValue("$name", parent.InheritName);

        using var reader = command.ExecuteReader();
        var ids = new List<long>();

        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }

        reader.Close();
        return [.. ids.Select(id => LoadDef(connection, cache, id)).OfType<DefRow>()];
    }

    private static DefRow? LoadDef(SqliteConnection connection, Dictionary<long, DefRow?> cache, long id)
    {
        if (cache.TryGetValue(id, out var cached))
        {
            return cached;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, def_type, def_name, inherit_name, parent_name, file_path, xml FROM def WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);

        using var reader = command.ExecuteReader();
        DefRow? row = null;

        if (reader.Read())
        {
            row = new DefRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6));
        }

        cache[id] = row;
        return row;
    }

    private static int? StoredLine(SqliteConnection connection, long defId, string field, string className)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT line FROM def_class_binding WHERE def_id = $def AND field = $field AND class_name = $class LIMIT 1;";
        command.Parameters.AddWithValue("$def", defId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$class", className);
        return command.ExecuteScalar() is long line ? (int)line : null;
    }

    private static List<string> DefNameSuggestions(SqliteConnection connection, string defName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT def_name FROM def
            WHERE def_name LIKE $like ESCAPE '\'
            ORDER BY length(def_name), def_name
            LIMIT 10;
            """;
        command.Parameters.AddWithValue("$like", "%" + Storage.FtsQuery.LikeLiteral(defName) + "%");

        using var reader = command.ExecuteReader();
        var names = new List<string>();

        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>
    /// Mod 的 Def 沒有建索引：掃該 Mod 的 Defs/ XML，找自己寫了這個類別的 Def（不展開繼承）。
    /// 類名比對接受短名與完整名稱（RimWorld.CompProperties_Refuelable 與 CompProperties_Refuelable 都算）。
    /// </summary>
    public static IReadOnlyList<ClassBindingRow> DefsUsingClassInMod(string modPath, string className, int limit)
    {
        var shortName = className[(className.LastIndexOf('.') + 1)..];
        var rows = new List<ClassBindingRow>();

        foreach (var (relative, root) in ModDefsRoots(modPath, shortName))
        {
            foreach (var def in root.Elements())
            {
                foreach (var binding in DefClassBindingAnalyzer.Collect(def))
                {
                    if (rows.Count >= limit)
                    {
                        return rows;
                    }

                    var written = binding.ClassName;

                    if (written == className || written == shortName || written.EndsWith("." + shortName, StringComparison.Ordinal))
                    {
                        rows.Add(new ClassBindingRow(ModDefLabel(def), def.Name.LocalName, relative, binding.Field, written, null, binding.Line, null));
                    }
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// Mod 裡某個 Def 自己寫的類別綁定（不展開繼承：父 Def 可能在別的 Mod 或遊戲本體）。
    /// li、xxxType 與遊戲同規則只在像類別時才算：解析得到遊戲型別，或寫成帶命名空間的完整名稱
    /// （Mod 自己的類別多半這樣寫；Def 名稱與列舉值不會有點）。
    /// </summary>
    public static IReadOnlyList<ClassBindingRow> ClassesOfDefInMod(SqliteConnection connection, string modPath, string defName)
    {
        var rows = new List<ClassBindingRow>();

        foreach (var (relative, root) in ModDefsRoots(modPath, defName))
        {
            foreach (var def in root.Elements().Where(d => ModDefLabel(d) == defName))
            {
                foreach (var binding in DefClassBindingAnalyzer.Collect(def))
                {
                    var fqn = DefClassBindingAnalyzer.Resolve(connection, binding.ClassName);

                    if (fqn is not null || binding.ClassName.Contains('.') || DefClassBindingAnalyzer.IsExplicitClassField(binding.Field))
                    {
                        rows.Add(new ClassBindingRow(defName, def.Name.LocalName, relative, binding.Field, binding.ClassName, fqn, binding.Line, null));
                    }
                }
            }
        }

        return rows;
    }

    private static string ModDefLabel(XElement def)
        => def.Element("defName")?.Value.Trim() is { Length: > 0 } name ? name : def.Attribute("Name")?.Value.Trim() ?? def.Name.LocalName;

    /// <summary>Mod 目錄下路徑經過 Defs 資料夾、且含 <paramref name="mustContain"/> 字串的 Def 檔。</summary>
    private static IEnumerable<(string Relative, XElement Root)> ModDefsRoots(string modPath, string mustContain)
    {
        if (!Directory.Exists(modPath))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(modPath, "*.xml", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(modPath, file).Replace('\\', '/');

            if (!relative.Split('/').SkipLast(1).Contains("Defs", StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (DefReferenceAnalyzer.TryLoadDefsRoot(file, mustContain) is { } root)
            {
                yield return (relative, root);
            }
        }
    }
}
