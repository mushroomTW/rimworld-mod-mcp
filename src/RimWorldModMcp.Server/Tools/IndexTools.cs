using System.ComponentModel;
using ModelContextProtocol.Server;
using RimWorldModMcp.Core.Mods;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Core.Platform;
using RimWorldModMcp.Indexing.Decompilation;
using RimWorldModMcp.Indexing.Pipeline;
using RimWorldModMcp.Indexing.Query;
using RimWorldModMcp.Indexing.Semantics;
using RimWorldModMcp.Indexing.Storage;

namespace RimWorldModMcp.Server.Tools;

// 參數名刻意寫成 snake_case：MCP SDK 由 C# 參數名推導 inputSchema，
// 而工具契約規定所有欄位一律 snake_case。這是零風險的作法——
// 不依賴序列化器的命名策略是否套用到參數上。
#pragma warning disable IDE1006 // 命名樣式

/// <summary>Tools for researching RimWorld Defs and the C# API.</summary>
[McpServerToolType]
#pragma warning disable S107 // DI 建構子注入多個索引與查詢服務
public sealed class IndexTools(
    RimWorldLocator locator,
    IndexDatabase database,
    IndexBuilder builder,
    SourceIndexer sourceIndexer,
    MemberDecompiler decompiler,
    ModCatalog catalog,
    ModInspectionService inspection,
    IndexAutoRebuild autoRebuild)
#pragma warning restore S107
{
    /// <summary>
    /// 查詢工具共用的外框：先確認索引可用（必要時自動重建）；查詢途中撞上損毀時，
    /// 讓下一次呼叫立刻重新檢查並重建，不必等滿檢查間隔。
    /// </summary>
    private T Query<T>(Func<T> action) => ToolGuard.Run(() =>
    {
        autoRebuild.EnsureReady();

        try
        {
            return action();
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (SqliteCorruption.IsCorrupt(e))
        {
            autoRebuild.Invalidate();
            throw;
        }
    });

    [McpServerTool(Name = "rimworld_status", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Call first: RimWorld install and index status. If unsupported is set, tell user this server supports RimWorld 1.7 only and ask to update; if detected=false, ask to set RIMWORLD_MOD_MCP_GAME_PATH; if index.busy=true, retry shortly. Stale/corrupt indexes auto-rebuild on next query.")]
    public RimWorldStatusResult RimWorldStatus(CancellationToken cancellationToken = default) => ToolGuard.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var paths = locator.Detect();
        var status = builder.Status();

        return new RimWorldStatusResult
        {
            Detected = paths.HasManagedAndData,
            InstallRoot = paths.InstallRoot,
            Unsupported = paths.UnsupportedMessage,
            ModsDir = paths.ModsDir,
            WorkshopDir = paths.WorkshopDir,
            PlayerLog = paths.PlayerLog,
            BridgePort = locator.BridgePort(),
            Index = new IndexStatusPayload
            {
                Fresh = status.Fresh,
                Healthy = status.Healthy,
                Busy = status.Busy,
                DefCount = status.DefCount,
                SymbolCount = status.SymbolCount,
                SourceIndexed = status.SourceIndexed,
                SourceIndex = new SourceIndexPayload
                {
                    Running = status.SourceIndex.Running,
                    IndexedFiles = status.SourceIndex.IndexedFiles,
                    Error = status.SourceIndex.Error,
                },
                GraphIndexed = status.GraphIndexed,
                GraphError = status.GraphError,
            },
        };
    });

    [McpServerTool(Name = "search_defs", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Search Core/DLC Defs by name, label, or description (summaries; use read_def for full XML). Mod Defs are unindexed; read from mod path.")]
    public SearchDefsResult SearchDefs(
        [Description("Search term; trailing * for prefix (e.g. Gun*).")]
        string query,
        [Description("Def type filter (e.g. ThingDef).")]
        string? def_type = null,
        [Description("Max results (1-200).")]
        int limit = 25,
        [Description("Include truncated XML.")]
        bool include_xml = false,
        CancellationToken cancellationToken = default) => Query(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = database.Open();
        var hits = DefRepository.Search(connection, query, def_type, limit, include_xml);
        var effectiveLimit = Math.Clamp(limit, 1, 200);

        return new SearchDefsResult
        {
            Results = [.. hits.Select(h => ToSummary(h, SearchDescriptionChars))],
            Count = hits.Count,
            LimitReached = hits.Count >= effectiveLimit,
        };
    });

    [McpServerTool(Name = "read_def", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read the full XML of a single Def.")]
    public ReadDefResult ReadDef(
        [Description("defName or abstract Def Name attribute.")]
        string def_name,
        [Description("Def type filter.")]
        string? def_type = null,
        [Description("Max XML bytes (1024-262144).")]
        int max_bytes = 65536,
        CancellationToken cancellationToken = default) => Query(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = database.Open();
        var hits = DefRepository.Read(connection, def_name, def_type, max_bytes);

        return new ReadDefResult
        {
            Results = [.. hits.Select(h => ToSummary(h, int.MaxValue))],
            Count = hits.Count,
        };
    });

    [McpServerTool(Name = "read_symbol", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Look up a game or indexed-mod C# symbol (signature, base chain, interfaces, optional decompiled body). Prefers exact name matches over substring; zero hits return suggestions. Use read_source_file for whole files.")]
    public ReadSymbolResult ReadSymbol(
        [Description("Short/full name or substring (e.g. ThingDef, Verse.ThingDef).")]
        string name,
        [Description("Include decompiled source.")]
        bool include_body = false,
        [Description("Max body bytes (256-262144).")]
        int max_bytes = 4096,
        [Description("Max results (1-100).")]
        int limit = 10,
        [Description("Assembly key substring (e.g. Assembly-CSharp, mod:<pkg>, 1.7/).")]
        string? assembly = null,
        CancellationToken cancellationToken = default) => Query(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        using var connection = database.Open();
        var assemblyLike = AssemblyLike(assembly);
        var hits = SymbolRepository.Read(connection, name, limit, assemblyLike);

        if (hits.Count == 0)
        {
            // 空清單對 LLM 呼叫端毫無資訊：它分不出是名字記錯、改名了還是索引沒建。
            return new ReadSymbolResult { Results = [], Count = 0, Suggestions = SymbolRepository.Suggest(connection, name, 5) };
        }

        // 精確命中時才有「被略過的模糊命中」可言；模糊命中本身就是全部了。
        var isExact = string.Equals(hits[0].Fqn, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(hits[0].ShortName, name, StringComparison.OrdinalIgnoreCase);
        int? partialCount = isExact ? SymbolRepository.CountPartial(connection, name, assemblyLike) : null;

        if (!include_body)
        {
            return new ReadSymbolResult { Results = [.. hits.Select(ToSummary)], Count = hits.Count, PartialCount = partialCount };
        }

        var managed = locator.Detect().ManagedDir;
        var results = AttachBodies(hits, managed, max_bytes);

        return new ReadSymbolResult { Results = results, Count = results.Count, PartialCount = partialCount };
    });

    /// <summary>單次 read_symbol(include_body=true) 所有命中的總反編譯位元組上限，避免 limit=100 × 256KB 產出 25 MB 回應。</summary>
    private const int MaxTotalBodyBytes = 512 * 1024;

    private List<SymbolSummary> AttachBodies(List<SymbolHit> hits, string? managed, int maxBytes)
    {
        var results = new List<SymbolSummary>(hits.Count);
        var perHitLimit = Math.Clamp(maxBytes, 256, 262144);
        var totalBodyBytes = 0;

        foreach (var hit in hits)
        {
            results.Add(AttachSingleBody(hit, managed, perHitLimit, ref totalBodyBytes));
        }

        return results;
    }

    private SymbolSummary AttachSingleBody(SymbolHit hit, string? managed, int perHitLimit, ref int totalBodyBytes)
    {
        if (totalBodyBytes >= MaxTotalBodyBytes)
        {
            return ToSummary(hit) with
            {
                BodyNote = "Response body budget reached; narrow the query or read remaining symbols individually.",
            };
        }

        // 優先用索引裡記錄的實際組件路徑——Mod 組件的 assembly 欄位是
        // mod:pkg:<DLL 相對路徑> 形式的索引鍵，拼 Managed\<key>.dll 出來的
        // 根本不是合法路徑。
        var assemblyPath = hit.AssemblyPath
            ?? (managed is not null ? Path.Combine(managed, hit.Assembly + ".dll") : null);

        if (assemblyPath is null || !File.Exists(assemblyPath))
        {
            return ToSummary(hit);
        }

        var source = decompiler.DecompileMember(assemblyPath, hit.MetadataToken);
        if (source is null)
        {
            // 沿用原行為：反編譯失敗不附 body。
            return ToSummary(hit);
        }

        if (!BodyMatchesSymbol(source, hit))
        {
            // 組件在索引建立後被更新時，索引記的 metadata token 會對到別的成員；
            // 與其回傳相鄰成員的程式碼誤導呼叫端，不如明講索引過期。
            // 遊戲組件由自動重建處理（讓下一次查詢立刻重新檢查）；Mod 組件只有 search_source 會重新索引。
            if (!hit.Assembly.StartsWith("mod:", StringComparison.Ordinal))
            {
                autoRebuild.Invalidate();
            }

            return ToSummary(hit) with { BodyNote = StaleBodyNote(hit.Assembly) };
        }

        var remaining = Math.Max(256, MaxTotalBodyBytes - totalBodyBytes);
        var body = Utf8Text.Truncate(source, Math.Min(perHitLimit, remaining), out var wasTruncated);
        totalBodyBytes += System.Text.Encoding.UTF8.GetByteCount(body);
        return ToSummary(hit) with { Body = body, BodyTruncated = wasTruncated };
    }

    /// <summary>反編譯結果與索引對不上時的提示。Mod 組件鍵是 mod:＜packageId＞:＜DLL 相對路徑＞。</summary>
    internal static string StaleBodyNote(string assembly)
    {
        const string Mismatch = "Decompiled member does not match the indexed symbol; the index is stale";

        if (assembly.StartsWith("mod:", StringComparison.Ordinal))
        {
            var packageId = assembly.Split(':')[1];
            return $"{Mismatch}. Call search_source with package_id={packageId} to re-index the mod, then retry.";
        }

        return $"{Mismatch} and is rebuilt automatically on the next call, so retry.";
    }

    /// <summary>
    /// 反編譯結果是否仍是索引記的那個成員：原始碼中必須出現符號的識別字。
    /// 索引子（Item）、運算子（op_*）與顯式介面實作的名稱在反編譯輸出中會改寫，不做檢查。
    /// </summary>
    internal static bool BodyMatchesSymbol(string source, SymbolHit hit)
    {
        var name = hit.ShortName;
        var generic = name.IndexOf('<');
        if (generic >= 0)
        {
            name = name[..generic];
        }

        name = name[(name.LastIndexOf('.') + 1)..];

        if (name.Length == 0
            || name.StartsWith("op_", StringComparison.Ordinal)
            || (hit.Kind == "Property" && name == "Item")
            || (hit.Kind == "Method" && name == "Finalize"))
        {
            return true;
        }

        return source.Contains(name, StringComparison.Ordinal);
    }

    [McpServerTool(Name = "list_symbols", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Browse symbol tree: namespace -> types and child namespaces; type -> members and nested types. Empty parent + assembly=mod:<pkg> lists mod namespaces.")]
    public ListSymbolsResult ListSymbols(
        [Description("Namespace (Verse.AI), type FQN (Verse.ThingDef), or \"\" for root namespaces.")]
        string parent = "",
        [Description("Kind filter: Class, Struct, Interface, Enum, Delegate, Method, Constructor, Property, Field, Event.")]
        string? kind = null,
        [Description("Assembly key substring (e.g. mod:<pkg>, 1.7/).")]
        string? assembly = null,
        [Description("Max results (1-500).")]
        int limit = 100,
        CancellationToken cancellationToken = default) => Query(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? kindName = null;

            // 要在 ToolGuard 之內：拋在外面的 ArgumentException 到呼叫端只剩「An error occurred」。
            if (!string.IsNullOrEmpty(kind))
            {
                if (!Enum.TryParse<RimWorldModMcp.Indexing.Model.SymbolKind>(kind, ignoreCase: true, out var parsed))
                {
                    throw new ArgumentException($"Unknown symbol kind: {kind}");
                }

                kindName = parsed.ToString();
            }

            using var connection = database.Open();
            var assemblyLike = AssemblyLike(assembly);

            // 大小寫不分地解析成索引裡的正式名稱（verse.ai → Verse.AI），之後一律用正式名稱。
            var resolved = SymbolRepository.ResolveParent(connection, parent, assemblyLike);

            if (resolved is null)
            {
                // 「型別不存在」和「型別沒有成員」都回空清單的話，呼叫端只能瞎猜。
                var suggestions = SymbolRepository.Suggest(connection, parent, 5);
                var hint = suggestions.Count > 0 ? $" Similar: {string.Join(", ", suggestions)}." : string.Empty;
                throw new KeyNotFoundException($"Parent not found: {parent}.{hint}");
            }

            var hits = SymbolRepository.Children(connection, resolved, kindName, assemblyLike, limit);
            var (sharedAssembly, rows) = ToBriefs(hits, h => RelativeName(h, resolved));

            return new ListSymbolsResult
            {
                Parent = resolved,
                Assembly = sharedAssembly,
                Results = rows,
                Count = hits.Count,
                LimitReached = hits.Count >= Math.Clamp(limit, 1, 500),
                ChildNamespaces = ToolJson.NonEmpty(SymbolRepository.ChildNamespaces(connection, resolved, assemblyLike)),
            };
        });

    [McpServerTool(Name = "read_source_file", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read a decompiled source file (game or mod) by assembly and file from search_source/list_symbols. If truncated=true, continue at start_line = end_line + 1.")]
    public ReadSourceFileResult ReadSourceFile(
        [Description("Exact assembly key from search (e.g. Assembly-CSharp, mod:<pkg>:<dll>).")]
        string assembly,
        [Description("Exact file path from search (e.g. Verse/ThingDef.cs).")]
        string file,
        [Description("1-based start line.")]
        int start_line = 1,
        [Description("Max bytes (1024-262144).")]
        int max_bytes = 16384,
        CancellationToken cancellationToken = default) => Query(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = database.Open();
        var text = SourceFileRepository.Read(connection, assembly, file)
            ?? throw new FileNotFoundException($"File not in the index: {assembly} / {file}");

        var excerpt = SourceExcerpt.Take(text, start_line, Math.Clamp(max_bytes, 1024, 262144));

        return new ReadSourceFileResult
        {
            Assembly = assembly,
            File = file,
            Text = excerpt.Text,
            StartLine = excerpt.StartLine,
            EndLine = excerpt.EndLine,
            TotalLines = excerpt.TotalLines,
            Truncated = excerpt.Truncated,
        };
    });

    /// <summary>把使用者給的組件鍵片段變成 LIKE 子字串樣式；沒給就不過濾。</summary>
    private static string? AssemblyLike(string? assembly)
        => string.IsNullOrEmpty(assembly) ? null : $"%{FtsQuery.LikeLiteral(assembly)}%";

    // Mod 搜尋按需寫入索引並清除過期組件；快取有效時重複搜尋不再觸發索引。
    [McpServerTool(Name = "search_source", UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Regex search over decompiled source (game by default, or one mod via package_id). Simple literals are fastest. If indexing=true, retry shortly; if budget_exceeded=true, narrow with file_pattern and retry. Use read_source_file for full context.")]
    public SearchSourceResult SearchSource(
        [Description(".NET regex (case-insensitive).")]
        string pattern,
        [Description("Installed mod packageId to search instead of game (triggers background decompile on first use).")]
        string? package_id = null,
        [Description("Game only: file glob (e.g. RimWorld/*.cs).")]
        string? file_pattern = null,
        [Description("Mod only: assembly key substring (e.g. 1.7/).")]
        string? assembly = null,
        [Description("Max results (1-800).")]
        int limit = 50,
        CancellationToken cancellationToken = default) => Query(() =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        var effectiveLimit = Math.Clamp(limit, 1, 800);
        var modSearch = !string.IsNullOrWhiteSpace(package_id);

        // 「已知但在此模式無效」的參數不能靜默吞掉：呼叫端會以為結果已經過濾。
        if (modSearch && !string.IsNullOrEmpty(file_pattern))
        {
            throw new ArgumentException("file_pattern only applies to game searches; omit it when package_id is set.");
        }

        if (!modSearch && !string.IsNullOrEmpty(assembly))
        {
            throw new ArgumentException("assembly only applies to mod searches; set package_id as well.");
        }

        if (modSearch)
        {
            var mod = catalog.Find(package_id!);
            var result = inspection.TrySearchSource(mod.PackageId, mod.Path, pattern, limit, assembly);
            var (modAssembly, modFiles) = GroupByFile(result.Hits);

            return new SearchSourceResult
            {
                Assembly = modAssembly,
                Results = modFiles,
                Count = result.Hits.Count,
                LimitReached = result.Hits.Count >= effectiveLimit,
                SourceIndexed = result.SourceIndexed,
                Indexing = result.Indexing,
                IndexError = result.Error,
                BudgetExceeded = result.BudgetExceeded,
                IncompleteReason = result.IncompleteReason,
            };
        }

        using var connection = database.Open();
        var search = SourceQueryService.Search(connection, pattern, file_pattern, limit, cancellationToken: cancellationToken);
        var progress = sourceIndexer.Progress;
        var (sharedAssembly, files) = GroupByFile(search.Hits);

        return new SearchSourceResult
        {
            Assembly = sharedAssembly,
            Results = files,
            Count = search.Hits.Count,
            LimitReached = search.Hits.Count >= effectiveLimit,
            SourceIndexed = IndexMetaRepository.Get(connection, "source_indexed") == "true",
            Indexing = progress.Running,
            IndexError = progress.Error,
            BudgetExceeded = search.BudgetExceeded,
            IncompleteReason = search.IncompleteReason,
        };
    });

    /// <summary>
    /// 命中依檔案分組，組件全部相同時提到結果層（同 <see cref="ToBriefs"/>）。
    /// 50 筆命中逐列重複 "Assembly-CSharp" 與檔案路徑，佔了回傳的三到四成。
    /// </summary>
    private static (string? Shared, IReadOnlyList<SourceFileMatches> Files) GroupByFile(IReadOnlyList<SourceHit> hits)
    {
        var shared = hits.Count > 0 && hits.All(h => h.Assembly == hits[0].Assembly) ? hits[0].Assembly : null;

        return (shared, [.. hits.GroupBy(h => (h.Assembly, h.File)).Select(g => new SourceFileMatches
        {
            Assembly = shared is null ? g.Key.Assembly : null,
            File = g.Key.File,
            Hits = [.. g.Select(h => new SourceLine { Line = h.Line, Text = h.Text })],
        })]);
    }

    private const string SourceKindDefXml = "def_xml";
    private const string SourceKindCSharp = "csharp";

    // 指定 Mod 時與 search_source 相同：首次查詢會在背景反編譯並寫入索引。
    [McpServerTool(Name = "find_def_usages", UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Find Def references in game (default) or one mod (package_id): Def XML (def_xml) and C# XxxDefOf.<defName> (csharp). If indexing=true, C# index is still building; retry.")]
    public FindDefUsagesResult FindDefUsages(
        [Description("Case-sensitive defName.")]
        string def_name,
        [Description("Mod packageId to search instead of game (XML scanned on demand; C# decompiles in background).")]
        string? package_id = null,
        [Description("Filter: def_xml or csharp.")]
        string? source_kind = null,
        [Description("Max results per kind (1-500).")]
        int limit = 100,
        CancellationToken cancellationToken = default) => Query(() =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(def_name);

        var kind = ToolGuard.OneOf(source_kind, nameof(source_kind), SourceKindDefXml, SourceKindCSharp);
        var effectiveLimit = Math.Clamp(limit, 1, 500);
        var mod = string.IsNullOrWhiteSpace(package_id) ? null : catalog.Find(package_id);
        var usages = new List<(string FilePath, string SourceKind, string? Assembly, DefUsageHit Hit)>();
        var limitReached = CollectStoredOrModDefUsages(def_name, mod, kind, effectiveLimit, usages);

        CodeSearchStatus? code = null;

        if (kind is null or SourceKindCSharp)
        {
            var (csLimitReached, csStatus) = CollectCSharpDefUsages(def_name, mod, effectiveLimit, usages, cancellationToken);
            limitReached |= csLimitReached;
            code = csStatus;
        }

        var csharpAssemblies = usages.Where(u => u.Assembly is not null).Select(u => u.Assembly!).Distinct().ToList();
        var sharedAssembly = csharpAssemblies.Count == 1 ? csharpAssemblies[0] : null;

        return new FindDefUsagesResult
        {
            DefName = def_name,
            PackageId = mod?.PackageId,
            Assembly = sharedAssembly,
            // 一個 Def 常在同一檔案被引用十幾次；逐列重複檔案路徑佔了一半篇幅。
            Results = [.. usages.GroupBy(u => (u.FilePath, u.SourceKind, u.Assembly)).Select(g => new DefUsageFile
            {
                FilePath = g.Key.FilePath,
                SourceKind = g.Key.SourceKind,
                Assembly = sharedAssembly is null ? g.Key.Assembly : null,
                Hits = [.. g.Select(u => u.Hit)],
            })],
            Count = usages.Count,
            LimitReached = limitReached,
            SourceIndexed = code?.SourceIndexed,
            Indexing = code?.Indexing,
            IndexError = code?.Error,
            IncompleteReason = code?.IncompleteReason,
        };
    });

    private bool CollectStoredOrModDefUsages(
        string defName,
        ModInfo? mod,
        string? kind,
        int effectiveLimit,
        List<(string FilePath, string SourceKind, string? Assembly, DefUsageHit Hit)> usages)
    {
        if (mod is null)
        {
            return CollectGameDefUsages(defName, kind, effectiveLimit, usages);
        }

        if (kind is not (null or SourceKindDefXml))
        {
            return false;
        }

        var modXml = DefReferenceAnalyzer.FindInModXml(mod.Path, defName, effectiveLimit);
        usages.AddRange(modXml.Select(c => (
            c.FilePath,
            SourceKindDefXml,
            (string?)null,
            new DefUsageHit { Line = c.Line, Context = c.Context })));
        return modXml.Count >= effectiveLimit;
    }

    private bool CollectGameDefUsages(
        string defName,
        string? kind,
        int effectiveLimit,
        List<(string FilePath, string SourceKind, string? Assembly, DefUsageHit Hit)> usages)
    {
        // 遊戲本體：索引裡的 XML 交叉引用與 DefOf 欄位宣告（存成 game_source）。
        using var connection = database.Open();
        var limitReached = false;

        if (kind is null or SourceKindDefXml)
        {
            limitReached |= AppendStoredDefUsages(connection, defName, SourceKindDefXml, SourceKindDefXml, effectiveLimit, usages);
        }

        if (kind is null or SourceKindCSharp)
        {
            limitReached |= AppendStoredDefUsages(connection, defName, "game_source", SourceKindCSharp, effectiveLimit, usages);
        }

        return limitReached;
    }

    private static bool AppendStoredDefUsages(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string defName,
        string storedKind,
        string outputKind,
        int effectiveLimit,
        List<(string FilePath, string SourceKind, string? Assembly, DefUsageHit Hit)> usages)
    {
        var stored = DefReferenceRepository.Find(connection, defName, storedKind, effectiveLimit);
        usages.AddRange(stored.Select(u => (
            u.FilePath,
            outputKind,
            (string?)null,
            new DefUsageHit { Line = u.Line, Context = u.Context, Confidence = u.Confidence == "exact" ? null : u.Confidence })));
        return stored.Count >= effectiveLimit;
    }

    private (bool LimitReached, CodeSearchStatus Code) CollectCSharpDefUsages(
        string defName,
        ModInfo? mod,
        int effectiveLimit,
        List<(string FilePath, string SourceKind, string? Assembly, DefUsageHit Hit)> usages,
        CancellationToken cancellationToken)
    {
        var pattern = DefReferenceAnalyzer.DefOfUsagePattern(defName);
        IReadOnlyList<SourceHit> hits;
        CodeSearchStatus code;

        if (mod is not null)
        {
            var result = inspection.TrySearchSource(mod.PackageId, mod.Path, pattern, effectiveLimit);
            hits = result.Hits;
            code = new CodeSearchStatus(result.SourceIndexed, result.Indexing, result.Error, result.IncompleteReason);
        }
        else
        {
            using var connection = database.Open();
            var search = SourceQueryService.Search(connection, pattern, null, effectiveLimit, cancellationToken: cancellationToken);
            var progress = sourceIndexer.Progress;
            hits = search.Hits;
            code = new CodeSearchStatus(
                IndexMetaRepository.Get(connection, "source_indexed") == "true",
                progress.Running,
                progress.Error,
                search.IncompleteReason);
        }

        // 原始碼搜尋不分大小寫；C# 的 DefOf 欄位名區分大小寫，這裡再精確比對一次。
        // 被截斷的長行看不到完整內容，比對不了，就保留 regex 的命中。
        usages.AddRange(hits
            .Where(h => h.Text.Length >= SourceQueryService.MaxLineLength || DefReferenceAnalyzer.IsDefOfUsage(h.Text, defName))
            .Select(h => (h.File, SourceKindCSharp, (string?)h.Assembly, new DefUsageHit { Line = h.Line, Context = h.Text.Trim() })));

        return (hits.Count >= effectiveLimit, code);
    }

    // 指定 Mod 時與 search_source 相同：首次查詢會在背景索引該 Mod（含關係圖）。
    [McpServerTool(Name = "find_code_relations", UseStructuredContent = true, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("C# code graph from IL: callers (incl. calls through overridden base/interface members, via_base), callees, subtypes (transitive with depth), overrides (incl. interface implementations). Game by default; package_id lists one mod's results (triggers background indexing). Ambiguous names return candidates. If indexing=true, retry shortly.")]
    public FindCodeRelationsResult FindCodeRelations(
        [Description("Type or member, short or full name (e.g. Verse.Pawn.TickInterval, ThingComp).")]
        string symbol,
        [Description("callers | callees | subtypes | overrides.")]
        string relation,
        [Description("Hops to expand (1-10); callers/callees/subtypes only.")]
        int depth = 1,
        [Description("Keep results whose full name starts with this (e.g. RimWorld.).")]
        string? @namespace = null,
        [Description("Installed mod packageId: list that mod's results (game edges are still traversed).")]
        string? package_id = null,
        [Description("Results to skip (paging).")]
        int offset = 0,
        [Description("Max results (1-500).")]
        int limit = 100,
        CancellationToken cancellationToken = default) => Query(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(relation);

        var kind = ToolGuard.OneOf(relation, nameof(relation),
            RelationKinds.Callers, RelationKinds.Callees, RelationKinds.Subtypes, RelationKinds.Overrides)!;
        var mod = string.IsNullOrWhiteSpace(package_id) ? null : catalog.Find(package_id);

        using var connection = database.Open();

        if (mod is not null)
        {
            var state = inspection.EnsureIndexed(mod.PackageId, mod.Path);

            if (!state.Indexed)
            {
                return new FindCodeRelationsResult
                {
                    Relation = kind, PackageId = mod.PackageId, Results = [], Count = 0, Total = 0,
                    Indexing = state.Indexing, IndexError = state.Error,
                };
            }
        }

        // Mod 的查詢也要走遊戲本體的邊（基底型別、中間層子類別、基底宣告），遊戲的圖沒建好時結果會不完整。
        var graphError = IndexMetaRepository.Get(connection, CodeEdgeRepository.ErrorKey) is { Length: > 0 } stored ? stored : null;

        if (IndexMetaRepository.Get(connection, CodeEdgeRepository.IndexedKey) != "true")
        {
            return new FindCodeRelationsResult
            {
                Relation = kind, PackageId = mod?.PackageId, Results = [], Count = 0, Total = 0, GraphIndexed = false,
                Indexing = sourceIndexer.Progress.Running,
                IndexError = graphError ?? sourceIndexer.Progress.Error,
            };
        }

        var modPrefix = mod is null ? null : $"mod:{mod.PackageId}:";
        var result = RelationQueryService.Find(connection, symbol, kind, depth, @namespace, modPrefix);
        var page = result.Nodes.Skip(Math.Max(offset, 0)).Take(Math.Clamp(limit, 1, 500)).ToList();
        var shared = page.Count > 0 && page.TrueForAll(n => n.Assembly == page[0].Assembly) ? page[0].Assembly : null;

        return new FindCodeRelationsResult
        {
            Symbol = result.Symbol,
            Relation = kind,
            PackageId = mod?.PackageId,
            Assembly = shared,
            Results = [.. page.Select(n => new RelationEntry
            {
                Fqn = n.Fqn,
                Kind = n.Kind,
                Depth = n.Depth > 1 ? n.Depth : null,
                Via = n.Via == result.Symbol ? null : n.Via,
                ViaBase = n.ViaBase ? true : null,
                Assembly = shared is null ? n.Assembly : null,
            })],
            Count = page.Count,
            Total = result.Total,
            LimitReached = Math.Max(offset, 0) + page.Count < result.Total,
            NodeCapReached = result.NodeCapReached ? true : null,
            Candidates = result.Candidates.Count > 0 ? result.Candidates : null,
            // 建圖時讀不了的組件：它們的邊不在結果裡，讓呼叫端知道結果可能不完整。
            IndexError = graphError,
        };
    });

    // 指定 Mod 時直接掃該 Mod 的 Defs XML（不寫入索引）。
    [McpServerTool(Name = "find_class_bindings", UseStructuredContent = true, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Def XML <-> C# class links (thingClass, comps/li Class=, inspectorTabs/li...), following ParentName inheritance. Give class_name to list Defs using a class, or def_name to list a Def's effective classes. package_id scans one mod's Defs instead (own bindings only, no inheritance).")]
    public FindClassBindingsResult FindClassBindings(
        [Description("C# class, short or full name (e.g. CompProperties_Refuelable).")]
        string? class_name = null,
        [Description("defName (or Name of an abstract Def).")]
        string? def_name = null,
        [Description("Installed mod packageId to scan instead of the game.")]
        string? package_id = null,
        [Description("Include bindings inherited through ParentName (game only).")]
        bool include_inherited = true,
        [Description("Results to skip (paging).")]
        int offset = 0,
        [Description("Max results (1-500).")]
        int limit = 100,
        CancellationToken cancellationToken = default) => Query(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 空白字串視同沒給：client 常把沒用到的參數送成 ""。
        var className = string.IsNullOrWhiteSpace(class_name) ? null : class_name.Trim();
        var defName = string.IsNullOrWhiteSpace(def_name) ? null : def_name.Trim();

        if ((className is null) == (defName is null))
        {
            throw new ArgumentException("Give exactly one of class_name or def_name.");
        }

        var effectiveLimit = Math.Clamp(limit, 1, 500);
        var skip = Math.Max(offset, 0);
        var mod = string.IsNullOrWhiteSpace(package_id) ? null : catalog.Find(package_id);
        ClassBindingResult result;

        if (mod is not null)
        {
            // Mod 的 XML 沒入庫，掃描時就只取需要的筆數（多取一筆判斷是否還有下一頁）。
            using var connection = database.Open();
            var rows = className is not null
                ? ClassBindingQueryService.DefsUsingClassInMod(mod.Path, className, skip + effectiveLimit + 1)
                : ClassBindingQueryService.ClassesOfDefInMod(connection, mod.Path, defName!);
            result = new ClassBindingResult(null, rows, false, []);
        }
        else
        {
            using var connection = database.Open();
            result = className is not null
                ? ClassBindingQueryService.DefsUsingClass(connection, className, include_inherited)
                : ClassBindingQueryService.ClassesOfDef(connection, defName!, include_inherited);
        }

        var page = result.Rows.Skip(skip).Take(effectiveLimit).ToList();

        return new FindClassBindingsResult
        {
            ClassFqn = result.ClassFqn,
            PackageId = mod?.PackageId,
            Results = [.. page.Select(r => new ClassBindingEntry
            {
                Def = r.Def,
                DefType = r.DefType,
                FilePath = r.FilePath,
                Field = r.Field,
                ClassName = r.ClassName,
                ClassFqn = r.ClassFqn == r.ClassName ? null : r.ClassFqn,
                Line = r.Line,
                InheritedFrom = r.InheritedFrom,
            })],
            Count = page.Count,
            Total = result.Rows.Count,
            LimitReached = skip + page.Count < result.Rows.Count,
            CapReached = result.CapReached ? true : null,
            Suggestions = result.Candidates.Count > 0 ? result.Candidates : null,
        };
    });

    /// <summary>find_def_usages 的 C# 部分：原始碼索引的狀態，讓呼叫端分得出「沒有引用」與「還沒建好」。</summary>
    private sealed record CodeSearchStatus(bool SourceIndexed, bool Indexing, string? Error, string? IncompleteReason);

    /// <summary>
    /// search_defs 的描述字元上限。ThingDef 的描述動輒兩三百字，25 筆清單裡大半 token 都花在這；
    /// 80 字足以辨認是哪個 Def，要細節就 read_def。
    /// </summary>
    private const int SearchDescriptionChars = 80;

    private static string? FormatDescription(string description, int maxChars)
    {
        if (description.Length == 0)
        {
            return null;
        }

        if (description.Length > maxChars)
        {
            return description[..maxChars] + "…";
        }

        return description;
    }

    private static DefSummary ToSummary(RimWorldModMcp.Indexing.Model.DefHit hit, int descriptionChars) => new()
    {
        DefName = hit.DefName,
        DefType = hit.DefType,
        Label = hit.Label.Length > 0 ? hit.Label : null,
        Description = FormatDescription(hit.Description, descriptionChars),
        FilePath = hit.FilePath,
        Abstract = hit.Abstract ? true : null,
        InheritName = hit.InheritName,
        ParentName = hit.ParentName,
        Xml = hit.Xml,
        XmlTruncated = hit.XmlTruncated,
    };

    private static SymbolSummary ToSummary(SymbolHit hit) => new()
    {
        Fqn = hit.Fqn,
        Kind = hit.Kind,
        Assembly = hit.Assembly,
        ParentFqn = hit.ParentFqn,
        Signature = hit.Signature,
        BaseChain = hit.BaseChain.Count > 0 ? hit.BaseChain : null,
        Interfaces = hit.Interfaces.Count > 0 ? hit.Interfaces : null,
        Accessibility = hit.Accessibility,
        IsStatic = hit.IsStatic,
    };

    /// <summary>
    /// 瀏覽列表的組件欄位：所有列同一組件就提到結果層、列上省略；
    /// 混雜時（多版本 Mod）結果層為 null、各列自帶。100 列重複同一個 "Assembly-CSharp" 純屬浪費。
    /// 型別的 signature 已含 kind 與完整名稱，只留 signature；成員保留 name，kind 一律不列。
    /// </summary>
    private static (string? Shared, IReadOnlyList<SymbolBrief> Rows) ToBriefs(List<SymbolHit> hits, Func<SymbolHit, string> name)
    {
        var shared = hits.Count > 0 && hits.TrueForAll(h => h.Assembly == hits[0].Assembly) ? hits[0].Assembly : null;

        return (shared, [.. hits.Select(h => new SymbolBrief
        {
            Name = RimWorldModMcp.Indexing.Model.SymbolKinds.IsType(h.Kind) ? null : name(h),
            Assembly = shared is null ? h.Assembly : null,
            Signature = h.Signature,
        })]);
    }

    /// <summary>
    /// 去掉 parent 前綴。巢狀型別的 fqn 是 Outer+Inner，保留 "+Inner"：
    /// 呼叫端把 parent 與 name 用 "." 接回去就會得到不存在的 Outer.Inner。
    /// </summary>
    private static string RelativeName(SymbolHit hit, string parent)
    {
        if (parent.Length == 0 || hit.Fqn.Length <= parent.Length || !hit.Fqn.StartsWith(parent, StringComparison.Ordinal))
        {
            return hit.Fqn;
        }

        return hit.Fqn[parent.Length] switch
        {
            '.' => hit.Fqn[(parent.Length + 1)..],
            '+' => hit.Fqn[parent.Length..],
            _ => hit.Fqn,
        };
    }
}
