using System.Text.Json;
using Microsoft.Data.Sqlite;
using RimWorldModMcp.Indexing.Metadata;

namespace RimWorldModMcp.Indexing.Storage;

/// <summary>code_edge 的一列。</summary>
public sealed record EdgeRow(string Assembly, string Source, string Kind, string Target);

/// <summary>code_edge 表（C# 關係圖）的唯一存取點。</summary>
public static class CodeEdgeRepository
{
    /// <summary>index_meta 鍵前綴：某個遊戲組件的邊已完整寫入，值是該 DLL 的 stamp。</summary>
    public const string DoneKeyPrefix = "graph_done:";

    /// <summary>index_meta 鍵：遊戲組件的建邊階段是否跑完（個別組件失敗時仍為 true，見 <see cref="ErrorKey"/>）。</summary>
    public const string IndexedKey = "graph_indexed";

    /// <summary>index_meta 鍵：讀不了的組件與原因；這些組件的邊不在圖裡。</summary>
    public const string ErrorKey = "graph_index_error";

    /// <summary>清空所有邊與建邊進度。</summary>
    public static void Clear(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM code_edge;
            DELETE FROM graph_node;
            DELETE FROM index_meta WHERE key LIKE 'graph\_%' ESCAPE '\';
            """;
        command.ExecuteNonQuery();
    }

    public static void DeleteAssembly(SqliteConnection connection, string assembly)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM code_edge WHERE assembly = $assembly;";
        command.Parameters.AddWithValue("$assembly", assembly);
        command.ExecuteNonQuery();
    }

    public static void DeleteWhereAssemblyLike(SqliteConnection connection, string assemblyLike)
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"DELETE FROM code_edge WHERE assembly LIKE $like ESCAPE '\';";
        command.Parameters.AddWithValue("$like", assemblyLike);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 批次寫入同一組件的邊。呼叫端負責開啟交易。
    /// 刪除組件時不回收 graph_node：孤兒名稱只佔幾 KB，重建第一層時整表清空。
    /// </summary>
    public static void Insert(SqliteConnection connection, string assembly, IEnumerable<CodeEdge> edges)
    {
        // DO UPDATE（而不是 DO NOTHING）才會在名稱已存在時也 RETURNING 它的 id。
        using var node = connection.CreateCommand();
        node.CommandText = """
            INSERT INTO graph_node (name) VALUES ($name)
            ON CONFLICT(name) DO UPDATE SET name = excluded.name
            RETURNING id;
            """;
        var name = node.CreateParameter("$name");
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);

        long Id(string value)
        {
            if (!ids.TryGetValue(value, out var id))
            {
                name.Value = value;
                id = (long)node.ExecuteScalar()!;
                ids[value] = id;
            }

            return id;
        }

        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO code_edge (assembly, src, kind, dst) VALUES ($assembly, $src, $kind, $dst)
            ON CONFLICT DO NOTHING;
            """;

        insert.Parameters.AddWithValue("$assembly", assembly);
        var source = insert.CreateParameter("$src");
        var kind = insert.CreateParameter("$kind");
        var target = insert.CreateParameter("$dst");

        foreach (var edge in edges)
        {
            source.Value = Id(edge.Source);
            kind.Value = edge.Kind;
            target.Value = Id(edge.Target);
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>指向 <paramref name="targets"/> 任一節點的邊。</summary>
    public static List<EdgeRow> ByTarget(SqliteConnection connection, IEnumerable<string> targets, IReadOnlyCollection<string> kinds)
        => Select(connection, "dst", targets, kinds);

    /// <summary>從 <paramref name="sources"/> 任一節點出發的邊。</summary>
    public static List<EdgeRow> BySource(SqliteConnection connection, IEnumerable<string> sources, IReadOnlyCollection<string> kinds)
        => Select(connection, "src", sources, kinds);

    private static List<EdgeRow> Select(SqliteConnection connection, string column, IEnumerable<string> nodes, IReadOnlyCollection<string> kinds)
    {
        var rows = new List<EdgeRow>();

        // 節點清單以 JSON 陣列傳入：一個參數就好，不必依清單長度組 SQL 或分批。
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT e.assembly, s.name, e.kind, d.name
            FROM code_edge e
            JOIN graph_node s ON s.id = e.src
            JOIN graph_node d ON d.id = e.dst
            WHERE e.{column} IN (SELECT id FROM graph_node WHERE name IN (SELECT value FROM json_each($nodes)))
              AND e.kind IN (SELECT value FROM json_each($kinds));
            """;
        command.Parameters.AddWithValue("$nodes", JsonSerializer.Serialize(nodes));
        command.Parameters.AddWithValue("$kinds", JsonSerializer.Serialize(kinds));

        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            rows.Add(new EdgeRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        return rows;
    }

    public static long Count(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM code_edge;";
        return (long)command.ExecuteScalar()!;
    }
}
