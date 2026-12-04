using Microsoft.Data.Sqlite;

namespace RimWorldModMcp.Indexing.Storage;

/// <summary>索引資料庫的結構定義。</summary>
public static class IndexSchema
{
    /// <summary>
    /// 結構版本。與資料庫裡的 user_version 不符時整個丟掉重建——
    /// 索引全部是衍生資料，重建不會損失任何使用者內容，所以不需要 migration 機制。
    /// </summary>
    public const int Version = 4;

    private const string Ddl = """
        CREATE TABLE IF NOT EXISTS def (
          id           INTEGER PRIMARY KEY,
          pack         TEXT NOT NULL,
          def_type     TEXT NOT NULL,
          def_name     TEXT,
          inherit_name TEXT,
          parent_name  TEXT,
          abstract     INTEGER NOT NULL,
          label        TEXT NOT NULL,
          description  TEXT NOT NULL,
          file_path    TEXT NOT NULL,
          xml          TEXT NOT NULL
        );

        -- external content 表：本身不存原文，查詢時回讀 def。
        -- 因此清空必須用 'rebuild' 指令或先刪 def_fts 再刪 def，順序反了會留下孤兒索引項。
        -- 這個不變式由 DefRepository 封裝，呼叫端拿不到 raw SQL。
        CREATE VIRTUAL TABLE IF NOT EXISTS def_fts
          USING fts5(def_name, label, description, content='def', content_rowid='id');

        CREATE INDEX IF NOT EXISTS idx_def_name ON def(def_name);
        -- 抽象 Def 的引用（ParentName）要靠 inherit_name 收斂，見 DefReferenceRepository.ResolveCandidates。
        CREATE INDEX IF NOT EXISTS idx_def_inherit ON def(inherit_name);
        CREATE INDEX IF NOT EXISTS idx_def_type ON def(def_type);
        -- 往下找繼承某個抽象 Def 的子 Def（find_class_bindings 的繼承展開）。
        CREATE INDEX IF NOT EXISTS idx_def_parent ON def(parent_name);

        -- Def XML 指向的 C# 類別（thingClass、comps/li@Class…）。只存 Def 自己寫的，
        -- ParentName 繼承在查詢時沿 def.xml 展開——清單重設（Inherit="False"）等規則
        -- 要看完整 XML 才判斷得了。
        CREATE TABLE IF NOT EXISTS def_class_binding (
          def_id     INTEGER NOT NULL,
          -- 元素路徑，例如 'thingClass'、'comps/li@Class'
          field      TEXT NOT NULL,
          -- XML 原文
          class_name TEXT NOT NULL,
          -- 解析到的 symbol.fqn；解析不到（Mod 類別、拼錯）為 NULL
          class_fqn  TEXT,
          line       INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_binding_def ON def_class_binding(def_id);
        CREATE INDEX IF NOT EXISTS idx_binding_fqn ON def_class_binding(class_fqn);
        CREATE INDEX IF NOT EXISTS idx_binding_name ON def_class_binding(class_name);

        CREATE TABLE IF NOT EXISTS symbol (
          id             INTEGER PRIMARY KEY,
          assembly       TEXT NOT NULL,
          -- 組件檔案的實際路徑。Mod 組件的 assembly 是 mod:pkg:<DLL 相對路徑> 形式的
          -- 索引鍵，拼不回檔案位置；反編譯入口需要真實路徑。
          assembly_path  TEXT,
          fqn            TEXT NOT NULL,
          short_name     TEXT NOT NULL,
          kind           TEXT NOT NULL,
          parent_fqn     TEXT,
          -- 反編譯單一成員的入口。舊版靠 (file_path, start_line) 定位，
          -- 改讀 metadata 之後定位基準換成 token。
          metadata_token INTEGER NOT NULL,
          signature      TEXT NOT NULL,
          base_chain     TEXT,
          interfaces     TEXT,
          accessibility  TEXT NOT NULL,
          is_static      INTEGER NOT NULL,
          -- metadata_token 在單一組件內已唯一。把 fqn 也放進鍵反而會讓
          -- 「同 token 但 fqn 算錯」的兩筆都寫得進去，遮蔽 bug 而非防止重複。
          UNIQUE(assembly, metadata_token)
        );

        CREATE INDEX IF NOT EXISTS idx_symbol_fqn ON symbol(fqn);
        CREATE INDEX IF NOT EXISTS idx_symbol_short ON symbol(short_name);
        CREATE INDEX IF NOT EXISTS idx_symbol_parent ON symbol(parent_fqn);
        -- 符號查詢走精確比對與 LIKE，不用全文索引：舊版的 symbol_fts 從未被查詢過，
        -- 卻在每次 rebuild_index 與每次 inspect_installed_mod 對全庫十萬列重建一次。

        -- 反編譯後的原始碼存在資料庫裡，不落地成上萬個檔案。
        CREATE TABLE IF NOT EXISTS source_file (
          id       INTEGER PRIMARY KEY,
          assembly TEXT NOT NULL,
          path     TEXT NOT NULL,
          text     TEXT NOT NULL,
          UNIQUE(assembly, path)
        );

        -- trigram tokenizer：search_source 是 regex 搜尋，候選階段必須能用「識別字的
        -- 子字串」找檔案（Pistol 要找得到 Autopistol）。預設的 unicode61 以整個識別字為
        -- token，子字串一律零候選，regex 根本沒機會跑——那是靜默的 false negative。
        -- 代價是索引比 unicode61 大數倍（約為原文的 2~3 倍）。
        CREATE VIRTUAL TABLE IF NOT EXISTS source_fts
          USING fts5(path, text, content='source_file', content_rowid='id', tokenize='trigram');

        CREATE TABLE IF NOT EXISTS def_reference (
          def_name    TEXT NOT NULL,
          file_path   TEXT NOT NULL,
          line        INTEGER NOT NULL,
          -- 'def_xml' | 'game_source'
          source_kind TEXT NOT NULL,
          -- 命中的語境，例如 '<costList><Steel>' 或 'RimWorld.ThingDefOf.Steel'
          context     TEXT,
          -- 'exact'（語意解析）| 'heuristic'（字串比對）
          confidence  TEXT NOT NULL,
          PRIMARY KEY(def_name, file_path, line, source_kind)
        );

        -- C# 關係圖的節點名稱：去掉泛型參數的「圖鍵」（Verse.ThingOwner.TryAdd）。
        -- 跨組件的引用只知道名稱與 arity，查詢時把 symbol.fqn 用同樣規則正規化後比對。
        -- 邊只存整數 id：遊戲本體約 56 萬條邊，名稱直接存在邊上（含兩個索引各一份）會多出 200 MB 以上。
        CREATE TABLE IF NOT EXISTS graph_node (
          id   INTEGER PRIMARY KEY,
          name TEXT NOT NULL UNIQUE
        );

        -- C# 關係圖的邊，由 IL 擷取（見 IlEdgeReader）。每個（來源, 種類, 目標）只存一列。
        CREATE TABLE IF NOT EXISTS code_edge (
          -- 來源組件鍵（遊戲檔名或 mod:<pkg>:<path>），刪 Mod 時用
          assembly TEXT NOT NULL,
          src      INTEGER NOT NULL,
          -- call | newobj | field_read | field_write | ldftn | extends | implements | overrides
          kind     TEXT NOT NULL,
          dst      INTEGER NOT NULL,
          PRIMARY KEY (assembly, src, kind, dst)
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_edge_dst ON code_edge(dst, kind);
        CREATE INDEX IF NOT EXISTS idx_edge_src ON code_edge(src, kind);

        -- 索引建立當下的來源指紋與統計，取代舊版另外存的 meta.json。
        CREATE TABLE IF NOT EXISTS index_meta (
          key   TEXT PRIMARY KEY,
          value TEXT NOT NULL
        );
        """;

    internal static void Apply(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = Ddl;
        command.ExecuteNonQuery();
    }
}
