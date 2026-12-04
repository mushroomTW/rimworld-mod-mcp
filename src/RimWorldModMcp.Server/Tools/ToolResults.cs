using System.Text.Json.Serialization;

namespace RimWorldModMcp.Server.Tools;

// MCP 工具的回傳一律用具名 record，而不是裸的陣列。
// 具名型別才能產生有意義的 outputSchema，也才有地方放 total_matched／truncated
// 這類讓呼叫端知道「有沒有被截斷」的欄位。
//
// 所有欄位名以 JsonPropertyName 明確標成 snake_case，不依賴序列化器的命名策略——
// schema 與實際輸出必須一致，這是工具契約的一部分。

/// <summary>Detected RimWorld paths.</summary>
public sealed record RimWorldStatusResult
{
    [JsonPropertyName("detected")]
    public required bool Detected { get; init; }

    [JsonPropertyName("install_root")]
    public string? InstallRoot { get; init; }

    /// <summary>Set when an older, unsupported RimWorld is installed (this tool supports 1.7 only). Omitted otherwise.</summary>
    [JsonPropertyName("unsupported")]
    public string? Unsupported { get; init; }

    [JsonPropertyName("mods_dir")]
    public string? ModsDir { get; init; }

    [JsonPropertyName("workshop_dir")]
    public string? WorkshopDir { get; init; }

    [JsonPropertyName("player_log")]
    public string? PlayerLog { get; init; }

    [JsonPropertyName("bridge_port")]
    public required int BridgePort { get; init; }

    [JsonPropertyName("index")]
    public required IndexStatusPayload Index { get; init; }
}

/// <summary>Index status.</summary>
public sealed record IndexStatusPayload
{
    [JsonPropertyName("fresh")]
    public required bool Fresh { get; init; }

    /// <summary>
    /// Whether the database itself passes a corruption check. False with busy=false means every
    /// query tool call resets and rebuilds it automatically. False with busy=true only means
    /// another writer holds the lock — retry shortly instead.
    /// </summary>
    [JsonPropertyName("healthy")]
    public required bool Healthy { get; init; }

    /// <summary>
    /// True when another writer holds the index database lock, so health could not be determined.
    /// Not a corruption: retry shortly rather than rebuilding.
    /// </summary>
    [JsonPropertyName("busy")]
    public required bool Busy { get; init; }

    [JsonPropertyName("def_count")]
    public required long DefCount { get; init; }

    [JsonPropertyName("symbol_count")]
    public required long SymbolCount { get; init; }

    /// <summary>
    /// Whether the decompiled source is fully indexed.
    /// When false, search_source has nothing to search yet — that layer builds in the background.
    /// </summary>
    [JsonPropertyName("source_indexed")]
    public required bool SourceIndexed { get; init; }

    /// <summary>Why source_indexed is false: still running, failed with error, or never started (neither).</summary>
    [JsonPropertyName("source_index")]
    public required SourceIndexPayload SourceIndex { get; init; }

    /// <summary>
    /// Whether the game's C# code graph (find_code_relations) is built. It builds first in the same
    /// background job as the source index, usually within seconds.
    /// </summary>
    [JsonPropertyName("graph_indexed")]
    public required bool GraphIndexed { get; init; }

    /// <summary>Why the code graph could not be built.</summary>
    [JsonPropertyName("graph_error")]
    public string? GraphError { get; init; }
}

/// <summary>Progress of the background source index.</summary>
public sealed record SourceIndexPayload
{
    [JsonPropertyName("running")]
    public required bool Running { get; init; }

    [JsonPropertyName("indexed_files")]
    public required int IndexedFiles { get; init; }

    /// <summary>Last failure reason; retried automatically once per server start.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>Def search result.</summary>
public sealed record SearchDefsResult
{
    [JsonPropertyName("results")]
    public required IReadOnlyList<DefSummary> Results { get; init; }

    [JsonPropertyName("count")]
    public required int Count { get; init; }

    /// <summary>Whether the hit count reached the limit (more may exist).</summary>
    [JsonPropertyName("limit_reached")]
    public required bool LimitReached { get; init; }
}

/// <summary>Summary of a single Def.</summary>
public sealed record DefSummary
{
    [JsonPropertyName("def_name")]
    public string? DefName { get; init; }

    [JsonPropertyName("def_type")]
    public required string DefType { get; init; }

    [JsonPropertyName("label")]
    public string? Label { get; init; }

    /// <summary>Omitted when empty. search_defs truncates it; read_def returns it in full.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>Relative to the Data directory; the first segment is the content pack (Core, Royalty, ...).</summary>
    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    /// <summary>Only present (true) for abstract Defs.</summary>
    [JsonPropertyName("abstract")]
    public bool? Abstract { get; init; }

    /// <summary>Inheritance anchor name of an abstract Def.</summary>
    [JsonPropertyName("inherit_name")]
    public string? InheritName { get; init; }

    [JsonPropertyName("parent_name")]
    public string? ParentName { get; init; }

    [JsonPropertyName("xml")]
    public string? Xml { get; init; }

    [JsonPropertyName("xml_truncated")]
    public bool? XmlTruncated { get; init; }
}

/// <summary>Full Def definition.</summary>
public sealed record ReadDefResult
{
    [JsonPropertyName("results")]
    public required IReadOnlyList<DefSummary> Results { get; init; }

    [JsonPropertyName("count")]
    public required int Count { get; init; }
}

/// <summary>Symbol lookup result.</summary>
public sealed record ReadSymbolResult
{
    [JsonPropertyName("results")]
    public required IReadOnlyList<SymbolSummary> Results { get; init; }

    [JsonPropertyName("count")]
    public required int Count { get; init; }

    /// <summary>Only when count is 0: symbols whose short name shares a word with the query.</summary>
    [JsonPropertyName("suggestions")]
    public IReadOnlyList<string>? Suggestions { get; init; }

    /// <summary>
    /// Results are exact name matches only whenever any exist; this is how many looser
    /// (substring) matches were left out. Absent when results are already substring matches.
    /// </summary>
    [JsonPropertyName("partial_count")]
    public int? PartialCount { get; init; }
}

/// <summary>
/// A symbol as listed by browse tools: enough to pick one and read it, nothing more.
/// Kind is not listed separately: a type's signature starts with it (class, struct, interface, enum, delegate),
/// and a member's shape shows it (parentheses for methods and constructors, { get; } for properties, event for events).
/// </summary>
public sealed record SymbolBrief
{
    /// <summary>Members only: name relative to the listed parent. Omitted for types, whose signature carries the full name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Only present when the result's rows span several assemblies; otherwise see the result-level assembly.</summary>
    [JsonPropertyName("assembly")]
    public string? Assembly { get; init; }

    [JsonPropertyName("signature")]
    public required string Signature { get; init; }
}

/// <summary>A single symbol.</summary>
public sealed record SymbolSummary
{
    [JsonPropertyName("fqn")]
    public required string Fqn { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("assembly")]
    public required string Assembly { get; init; }

    [JsonPropertyName("parent_fqn")]
    public string? ParentFqn { get; init; }

    /// <summary>Real type signature composed from IL metadata.</summary>
    [JsonPropertyName("signature")]
    public required string Signature { get; init; }

    /// <summary>Full base-type chain, nearest first. Omitted when empty.</summary>
    [JsonPropertyName("base_chain")]
    public IReadOnlyList<string>? BaseChain { get; init; }

    /// <summary>Omitted when empty.</summary>
    [JsonPropertyName("interfaces")]
    public IReadOnlyList<string>? Interfaces { get; init; }

    [JsonPropertyName("accessibility")]
    public required string Accessibility { get; init; }

    [JsonPropertyName("is_static")]
    public required bool IsStatic { get; init; }

    /// <summary>Decompiled source. Only populated on request.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; init; }

    [JsonPropertyName("body_truncated")]
    public bool? BodyTruncated { get; init; }

    /// <summary>Why <c>body</c> is missing although it was requested. Omitted otherwise.</summary>
    [JsonPropertyName("body_note")]
    public string? BodyNote { get; init; }
}

/// <summary>Symbol browse result.</summary>
public sealed record ListSymbolsResult
{
    [JsonPropertyName("parent")]
    public required string Parent { get; init; }

    /// <summary>The assembly shared by every row; null when rows span several assemblies (each row then carries its own).</summary>
    [JsonPropertyName("assembly")]
    public string? Assembly { get; init; }

    [JsonPropertyName("results")]
    public required IReadOnlyList<SymbolBrief> Results { get; init; }

    [JsonPropertyName("count")]
    public required int Count { get; init; }

    [JsonPropertyName("limit_reached")]
    public required bool LimitReached { get; init; }

    /// <summary>When parent is a namespace, its immediate child namespaces. Omitted when empty.</summary>
    [JsonPropertyName("child_namespaces")]
    public IReadOnlyList<string>? ChildNamespaces { get; init; }
}

/// <summary>One excerpt of a decompiled file.</summary>
public sealed record ReadSourceFileResult
{
    [JsonPropertyName("assembly")]
    public required string Assembly { get; init; }

    [JsonPropertyName("file")]
    public required string File { get; init; }

    [JsonPropertyName("text")]
    public required string Text { get; init; }

    [JsonPropertyName("start_line")]
    public required int StartLine { get; init; }

    /// <summary>Last complete line in the excerpt; the next page starts at end_line + 1.</summary>
    [JsonPropertyName("end_line")]
    public required int EndLine { get; init; }

    [JsonPropertyName("total_lines")]
    public required int TotalLines { get; init; }

    [JsonPropertyName("truncated")]
    public required bool Truncated { get; init; }
}

/// <summary>Source search result.</summary>
public sealed record SearchSourceResult
{
    /// <summary>The assembly shared by every hit; null when hits span several assemblies (each file group then carries its own).</summary>
    [JsonPropertyName("assembly")]
    public string? Assembly { get; init; }

    /// <summary>Hits grouped by file, in search order.</summary>
    [JsonPropertyName("results")]
    public required IReadOnlyList<SourceFileMatches> Results { get; init; }

    /// <summary>Total matching lines across all files.</summary>
    [JsonPropertyName("count")]
    public required int Count { get; init; }

    [JsonPropertyName("limit_reached")]
    public required bool LimitReached { get; init; }

    /// <summary>False while the source index is still building; results are then necessarily incomplete.</summary>
    [JsonPropertyName("source_indexed")]
    public required bool SourceIndexed { get; init; }

    /// <summary>True when indexing is running in the background; retry in a while.</summary>
    [JsonPropertyName("indexing")]
    public required bool Indexing { get; init; }

    /// <summary>Why the last indexing attempt failed. Retried automatically once the mod's DLLs change.</summary>
    [JsonPropertyName("index_error")]
    public string? IndexError { get; init; }

    /// <summary>
    /// True when the search hit its time budget with candidate files still unscanned, so the
    /// result is incomplete — count and limit_reached do not describe the whole corpus.
    /// Narrow the search (file_pattern, or a more specific pattern) and run it again.
    /// </summary>
    [JsonPropertyName("budget_exceeded")]
    public required bool BudgetExceeded { get; init; }

    /// <summary>Why the result is incomplete (null when complete). time_budget: time ran out with candidates left — narrow file_pattern/pattern/limit and run again. candidate_bytes: candidate size budget ran out — split the corpus with file_pattern and query in parts.</summary>
    [JsonPropertyName("incomplete_reason")]
    public string? IncompleteReason { get; init; }
}

/// <summary>Matching lines in one source file.</summary>
public sealed record SourceFileMatches
{
    /// <summary>Only present when the result-level assembly is null (hits span several assemblies).</summary>
    [JsonPropertyName("assembly")]
    public string? Assembly { get; init; }

    [JsonPropertyName("file")]
    public required string File { get; init; }

    [JsonPropertyName("hits")]
    public required IReadOnlyList<SourceLine> Hits { get; init; }
}

/// <summary>One matching line in source.</summary>
public sealed record SourceLine
{
    [JsonPropertyName("line")]
    public required int Line { get; init; }

    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

/// <summary>Def reference lookup result.</summary>
public sealed record FindDefUsagesResult
{
    [JsonPropertyName("def_name")]
    public required string DefName { get; init; }

    /// <summary>The mod searched; absent when searching the game.</summary>
    [JsonPropertyName("package_id")]
    public string? PackageId { get; init; }

    /// <summary>The assembly shared by every C# file group; omitted when C# hits span several assemblies (each C# group then carries its own) or when there are no C# hits.</summary>
    [JsonPropertyName("assembly")]
    public string? Assembly { get; init; }

    /// <summary>References grouped by file.</summary>
    [JsonPropertyName("results")]
    public required IReadOnlyList<DefUsageFile> Results { get; init; }

    /// <summary>Total references across all files.</summary>
    [JsonPropertyName("count")]
    public required int Count { get; init; }

    /// <summary>True when at least one queried kind reached the per-kind limit.</summary>
    [JsonPropertyName("limit_reached")]
    public bool LimitReached { get; init; }

    /// <summary>C# part only: whether the decompiled source index is complete. Absent when C# was not searched.</summary>
    [JsonPropertyName("source_indexed")]
    public bool? SourceIndexed { get; init; }

    /// <summary>C# part only: true while the source index is still building, so C# usages may be missing; retry later.</summary>
    [JsonPropertyName("indexing")]
    public bool? Indexing { get; init; }

    /// <summary>C# part only: why the source index failed.</summary>
    [JsonPropertyName("index_error")]
    public string? IndexError { get; init; }

    /// <summary>C# part only: set when the search stopped early, so C# usages may be incomplete.</summary>
    [JsonPropertyName("incomplete_reason")]
    public string? IncompleteReason { get; init; }
}

/// <summary>References to a Def within one file.</summary>
public sealed record DefUsageFile
{
    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    /// <summary>def_xml or csharp.</summary>
    [JsonPropertyName("source_kind")]
    public required string SourceKind { get; init; }

    /// <summary>Assembly key of a decompiled C# file; omitted when hoisted to result-level assembly.</summary>
    [JsonPropertyName("assembly")]
    public string? Assembly { get; init; }

    [JsonPropertyName("hits")]
    public required IReadOnlyList<DefUsageHit> Hits { get; init; }
}

/// <summary>One place a Def is referenced.</summary>
public sealed record DefUsageHit
{
    [JsonPropertyName("line")]
    public required int Line { get; init; }

    /// <summary>Context where the reference appears, e.g. ThingDef/costList/Steel, RimWorld.ThingDefOf.Steel, or the C# line.</summary>
    [JsonPropertyName("context")]
    public string? Context { get; init; }

    /// <summary>Only present as heuristic (string-match guess); absent means exact (structured source).</summary>
    [JsonPropertyName("confidence")]
    public string? Confidence { get; init; }
}

/// <summary>Code graph query result.</summary>
public sealed record FindCodeRelationsResult
{
    /// <summary>The resolved graph node (full name without generic arguments; overloads share one node). Absent when the name was unknown or ambiguous.</summary>
    [JsonPropertyName("symbol")]
    public string? Symbol { get; init; }

    [JsonPropertyName("relation")]
    public required string Relation { get; init; }

    /// <summary>The mod whose results are listed; absent for the game.</summary>
    [JsonPropertyName("package_id")]
    public string? PackageId { get; init; }

    /// <summary>The assembly shared by every result; omitted when results span several (each then carries its own).</summary>
    [JsonPropertyName("assembly")]
    public string? Assembly { get; init; }

    [JsonPropertyName("results")]
    public required IReadOnlyList<RelationEntry> Results { get; init; }

    /// <summary>Results on this page.</summary>
    [JsonPropertyName("count")]
    public required int Count { get; init; }

    /// <summary>Results across all pages.</summary>
    [JsonPropertyName("total")]
    public required int Total { get; init; }

    /// <summary>True when more results follow; call again with offset = offset + count.</summary>
    [JsonPropertyName("limit_reached")]
    public bool LimitReached { get; init; }

    /// <summary>True when the traversal stopped at the node cap; lower depth or add namespace.</summary>
    [JsonPropertyName("node_cap_reached")]
    public bool? NodeCapReached { get; init; }

    /// <summary>Unknown or ambiguous symbol: full names to retry with.</summary>
    [JsonPropertyName("candidates")]
    public IReadOnlyList<string>? Candidates { get; init; }

    /// <summary>Game only: false while the code graph is not built yet (results are then empty).</summary>
    [JsonPropertyName("graph_indexed")]
    public bool? GraphIndexed { get; init; }

    /// <summary>True while the graph (game) or the mod index is still building; retry shortly.</summary>
    [JsonPropertyName("indexing")]
    public bool? Indexing { get; init; }

    /// <summary>Why indexing failed; with results present, the assemblies whose edges are missing.</summary>
    [JsonPropertyName("index_error")]
    public string? IndexError { get; init; }
}

/// <summary>One related member or type.</summary>
public sealed record RelationEntry
{
    [JsonPropertyName("fqn")]
    public required string Fqn { get; init; }

    /// <summary>Edge kind: call, newobj, field_read, field_write, ldftn, extends, implements, overrides.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>Hops from the queried symbol; omitted for direct (1).</summary>
    [JsonPropertyName("depth")]
    public int? Depth { get; init; }

    /// <summary>The node this one connects through; omitted when it is the queried symbol.</summary>
    [JsonPropertyName("via")]
    public string? Via { get; init; }

    /// <summary>True when it calls a base or interface member the symbol overrides (virtual dispatch may reach the symbol).</summary>
    [JsonPropertyName("via_base")]
    public bool? ViaBase { get; init; }

    [JsonPropertyName("assembly")]
    public string? Assembly { get; init; }
}

/// <summary>Def XML to C# class binding result.</summary>
public sealed record FindClassBindingsResult
{
    /// <summary>The queried class resolved to a game type; absent when unresolved (e.g. a mod class) or when querying by def_name.</summary>
    [JsonPropertyName("class_fqn")]
    public string? ClassFqn { get; init; }

    [JsonPropertyName("package_id")]
    public string? PackageId { get; init; }

    [JsonPropertyName("results")]
    public required IReadOnlyList<ClassBindingEntry> Results { get; init; }

    [JsonPropertyName("count")]
    public required int Count { get; init; }

    [JsonPropertyName("total")]
    public required int Total { get; init; }

    /// <summary>True when more results follow; call again with offset = offset + count.</summary>
    [JsonPropertyName("limit_reached")]
    public bool LimitReached { get; init; }

    /// <summary>True when inheritance expansion stopped at the descendant cap.</summary>
    [JsonPropertyName("cap_reached")]
    public bool? CapReached { get; init; }

    /// <summary>Nothing found: similar names to retry with.</summary>
    [JsonPropertyName("suggestions")]
    public IReadOnlyList<string>? Suggestions { get; init; }
}

/// <summary>One place a Def binds a C# class.</summary>
public sealed record ClassBindingEntry
{
    /// <summary>defName, or the Name attribute of an abstract Def.</summary>
    [JsonPropertyName("def")]
    public required string Def { get; init; }

    [JsonPropertyName("def_type")]
    public required string DefType { get; init; }

    [JsonPropertyName("file_path")]
    public required string FilePath { get; init; }

    /// <summary>Element path inside the Def, e.g. thingClass, comps/li@Class, inspectorTabs/li.</summary>
    [JsonPropertyName("field")]
    public required string Field { get; init; }

    /// <summary>The class name as written in XML.</summary>
    [JsonPropertyName("class_name")]
    public required string ClassName { get; init; }

    /// <summary>Resolved game type; omitted when unresolved or equal to class_name.</summary>
    [JsonPropertyName("class_fqn")]
    public string? ClassFqn { get; init; }

    /// <summary>Line in file_path; omitted when inherited (read the ancestor Def instead).</summary>
    [JsonPropertyName("line")]
    public int? Line { get; init; }

    /// <summary>The ancestor Def (via ParentName) this binding is inherited from; omitted when the Def writes it itself.</summary>
    [JsonPropertyName("inherited_from")]
    public string? InheritedFrom { get; init; }
}
