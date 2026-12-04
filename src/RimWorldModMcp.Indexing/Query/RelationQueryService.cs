using Microsoft.Data.Sqlite;
using RimWorldModMcp.Indexing.Metadata;
using RimWorldModMcp.Indexing.Model;
using RimWorldModMcp.Indexing.Storage;

namespace RimWorldModMcp.Indexing.Query;

/// <summary>find_code_relations 支援的關係。</summary>
public static class RelationKinds
{
    public const string Callers = "callers";
    public const string Callees = "callees";
    public const string Subtypes = "subtypes";
    public const string Overrides = "overrides";
}

/// <summary>
/// 關係圖上找到的一個節點。<paramref name="Via"/> 是把它連進來的那個節點（第 1 層就是查詢目標本身）；
/// <paramref name="ViaBase"/> 為 true 代表它呼叫的是目標覆寫的基底成員（動態分派可能進到目標）。
/// </summary>
public sealed record RelationNode(string Fqn, string Assembly, string Kind, int Depth, string Via, bool ViaBase);

/// <summary>關係查詢結果。<paramref name="Candidates"/> 非空代表名稱有歧義或查無此符號，需要換更精確的名稱。</summary>
public sealed record RelationResult(
    string? Symbol,
    IReadOnlyList<RelationNode> Nodes,
    int Total,
    bool NodeCapReached,
    IReadOnlyList<string> Candidates);

/// <summary>
/// 在 code_edge 上做廣度優先展開。每一層只下一句 <c>WHERE x IN (...)</c>，
/// 遞迴、去重與排序都在 C# 做，保持 SQL 簡單。
/// </summary>
public static class RelationQueryService
{
    /// <summary>單次查詢最多展開的節點數。ThingComp 的遞移子類別約四百個，這個上限只擋失控的查詢。</summary>
    public const int NodeCap = 5000;

    private static readonly string[] CallerKinds = [EdgeKinds.Call, EdgeKinds.FieldRead, EdgeKinds.FieldWrite, EdgeKinds.Ldftn];
    private static readonly string[] CalleeKinds = [EdgeKinds.Call, EdgeKinds.NewObj, EdgeKinds.FieldRead, EdgeKinds.FieldWrite, EdgeKinds.Ldftn];
    private static readonly string[] TypeEdgeKinds = [EdgeKinds.Extends, EdgeKinds.Implements];

    /// <param name="modAssemblyPrefix">
    /// null：只看遊戲本體。給 mod:＜pkg＞: 前綴時，展開時遊戲本體與該 Mod 的邊都走，
    /// 但結果只留該 Mod 的節點（「這個 Mod 裡誰呼叫 Pawn.Kill」）。
    /// </param>
    public static RelationResult Find(
        SqliteConnection connection,
        string symbol,
        string relation,
        int depth,
        string? namespacePrefix,
        string? modAssemblyPrefix)
    {
        var hits = SymbolRepository.Read(connection, symbol, 20);
        var exact = hits.Where(h => string.Equals(h.Fqn, symbol, StringComparison.Ordinal)).ToList();

        // Read 查不到精確名稱時會退回子字串比對；那些只能當建議，不能直接拿來回答，
        // 否則 TickRare 打錯也會悄悄回 TickRareInterval 的結果。
        var named = exact.Count > 0 ? exact : hits.Where(h => NameMatches(h, symbol)).ToList();
        var keys = named.Select(h => (Key: GraphKeys.FromSymbol(h.Fqn), IsType: SymbolKinds.IsType(h.Kind)))
            .Distinct()
            .ToList();

        // 建構子的短名就是型別名（Verse.ThingComp.ThingComp），用短名查型別時兩者都會命中；
        // 同時命中時取型別本身，否則最常見的「ThingComp」反而被當成歧義。
        keys = [.. keys.Where(k => !keys.Exists(t => t.IsType && k.Key == t.Key + "." + t.Key[(t.Key.LastIndexOf('.') + 1)..]))];

        if (keys.Count != 1)
        {
            // 查不到給拼字建議；多個同名（Tick 之類）就列出候選，讓呼叫端用完整名稱再查一次。
            List<string> candidates = keys.Count > 0
                ? [.. keys.Select(k => k.Key).Take(20)]
                : hits.Count > 0
                    ? [.. hits.Select(h => GraphKeys.FromSymbol(h.Fqn)).Distinct(StringComparer.Ordinal).Take(20)]
                    : SymbolRepository.Suggest(connection, symbol, 10);
            return new RelationResult(null, [], 0, false, candidates);
        }

        var (key, isType) = keys[0];
        bool InTraversal(string assembly) => !assembly.StartsWith("mod:", StringComparison.Ordinal)
            || (modAssemblyPrefix is not null && assembly.StartsWith(modAssemblyPrefix, StringComparison.Ordinal));

        if (isType && relation == RelationKinds.Callees)
        {
            throw new ArgumentException("callees needs a method, property, or field; for a type, use callers (who constructs it) or subtypes.");
        }

        var maxDepth = Math.Clamp(depth, 1, 10);
        var walk = relation switch
        {
            RelationKinds.Callers => Callers(connection, key, isType, maxDepth, InTraversal),
            RelationKinds.Callees => Expand(connection, [key], maxDepth, forward: true, CalleeKinds, InTraversal),
            RelationKinds.Subtypes => Expand(connection, [key], maxDepth, forward: false, TypeEdgeKinds, InTraversal),
            RelationKinds.Overrides => Overriders(connection, key, isType, InTraversal),
            _ => throw new ArgumentException($"Unknown relation: {relation}"),
        };

        var nodes = walk.Nodes
            .Where(n => modAssemblyPrefix is null
                ? !n.Assembly.StartsWith("mod:", StringComparison.Ordinal)
                : n.Assembly.StartsWith(modAssemblyPrefix, StringComparison.Ordinal))
            .Where(n => string.IsNullOrEmpty(namespacePrefix) || n.Fqn.StartsWith(namespacePrefix, StringComparison.Ordinal))
            .OrderBy(n => n.Depth)
            .ThenBy(n => n.ViaBase)
            .ThenBy(n => n.Fqn, StringComparer.Ordinal)
            .ThenBy(n => n.Kind, StringComparer.Ordinal)
            .ToList();

        return new RelationResult(key, nodes, nodes.Count, walk.CapReached, []);
    }

    /// <summary>名稱是否真的指向這個符號：短名、完整名稱，或以「.」為界的名稱尾段（Pawn.Kill）。</summary>
    private static bool NameMatches(SymbolHit hit, string symbol)
    {
        var key = GraphKeys.FromSymbol(hit.Fqn);

        return string.Equals(hit.ShortName, symbol, StringComparison.OrdinalIgnoreCase)
            || string.Equals(hit.Fqn, symbol, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, symbol, StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("." + symbol, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Walk(List<RelationNode> Nodes, bool CapReached);

    /// <summary>
    /// 呼叫端，逐層往上。每一層的成員都連同動態分派可能經過的基底成員一起查（標 via_base），
    /// 因為 <c>need.NeedInterval()</c> 在 IL 裡指向的是 Need.NeedInterval，不是 Need_Food 的——
    /// 第 2 層以後的覆寫方法也一樣，只查第 1 層會漏掉經由覆寫方法的呼叫鏈。
    /// 型別的「呼叫端」是建立它的地方（newobj）。
    /// </summary>
    private static Walk Callers(SqliteConnection connection, string key, bool isType, int maxDepth, Func<string, bool> inTraversal)
    {
        var ancestors = new AncestorIndex(connection, inTraversal);
        var visited = new HashSet<string>(StringComparer.Ordinal) { key };
        var nodes = new List<RelationNode>();
        var frontier = new List<string> { key };
        var capReached = false;

        for (var level = 1; level <= maxDepth && frontier.Count > 0; level++)
        {
            var constructed = level == 1 && isType;
            var direct = frontier.ToHashSet(StringComparer.Ordinal);
            var targets = constructed ? direct : WithDispatchBases(connection, ancestors, frontier, inTraversal);
            var edges = CodeEdgeRepository.ByTarget(connection, targets, constructed ? [EdgeKinds.NewObj] : CallerKinds)
                .Where(e => inTraversal(e.Assembly));
            var next = new List<string>();

            foreach (var edge in edges)
            {
                var viaBase = !direct.Contains(edge.Target);

                // 覆寫方法裡的 base.X() 指向基底成員，但不會分派回自己，不算自己的呼叫端。
                if (viaBase && direct.Contains(edge.Source))
                {
                    continue;
                }

                nodes.Add(new RelationNode(edge.Source, edge.Assembly, edge.Kind, level, edge.Target, viaBase));

                if (visited.Add(edge.Source))
                {
                    next.Add(edge.Source);
                }
            }

            if (visited.Count >= NodeCap)
            {
                capReached = true;
                break;
            }

            frontier = next;
        }

        return new Walk(Dedupe(nodes), capReached);
    }

    /// <summary>
    /// 成員本身，加上呼叫時可能經由動態分派進到它的基底成員：
    /// 介面祖先的同名成員一律算（實作介面沒有 overrides 邊可查）；
    /// 類別祖先的同名成員只在它確實是 override 時才算——非虛擬或 new 遮蔽的同名成員不會分派過來。
    /// </summary>
    private static HashSet<string> WithDispatchBases(
        SqliteConnection connection, AncestorIndex ancestors, List<string> members, Func<string, bool> inTraversal)
    {
        var targets = new HashSet<string>(members, StringComparer.Ordinal);
        var overriding = CodeEdgeRepository.BySource(connection, members, [EdgeKinds.Overrides])
            .Where(e => inTraversal(e.Assembly))
            .Select(e => e.Source)
            .ToHashSet(StringComparer.Ordinal);
        var split = members
            .Select(m => (Member: m, Separator: m.LastIndexOf('.')))
            .Where(x => x.Separator > 0)
            .ToList();

        ancestors.Load(split.Select(x => x.Member[..x.Separator]));

        foreach (var (member, separator) in split)
        {
            var name = member[(separator + 1)..];
            var isOverride = overriding.Contains(member);

            foreach (var (type, isInterface) in ancestors.Of(member[..separator]))
            {
                if (isInterface || isOverride)
                {
                    targets.Add(type + "." + name);
                }
            }
        }

        return targets;
    }

    /// <summary>
    /// 型別往上的祖先（沿 extends／implements）。一層一次查詢、整批載入，
    /// 不必每個呼叫端各自跑一輪；同一次查詢內重複的型別只算一次。
    /// </summary>
    private sealed class AncestorIndex(SqliteConnection connection, Func<string, bool> inTraversal)
    {
        private readonly Dictionary<string, List<(string Type, bool IsInterface)>> _parents = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(string Type, bool IsInterface)>> _closures = new(StringComparer.Ordinal);

        public void Load(IEnumerable<string> types)
        {
            var frontier = types.Where(t => !_parents.ContainsKey(t)).Distinct(StringComparer.Ordinal).ToList();

            while (frontier.Count > 0 && _parents.Count < NodeCap)
            {
                foreach (var type in frontier)
                {
                    _parents[type] = [];
                }

                foreach (var edge in CodeEdgeRepository.BySource(connection, frontier, TypeEdgeKinds).Where(e => inTraversal(e.Assembly)))
                {
                    _parents[edge.Source].Add((edge.Target, edge.Kind == EdgeKinds.Implements));
                }

                frontier = [.. frontier
                    .SelectMany(t => _parents[t])
                    .Select(p => p.Type)
                    .Where(t => !_parents.ContainsKey(t))
                    .Distinct(StringComparer.Ordinal)];
            }
        }

        /// <summary>所有祖先（不含自己）；IsInterface 代表經由 implements 連上的介面。</summary>
        public List<(string Type, bool IsInterface)> Of(string type)
        {
            if (_closures.TryGetValue(type, out var cached))
            {
                return cached;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal) { type };
            var result = new List<(string Type, bool IsInterface)>();
            var stack = new Stack<string>([type]);

            while (stack.Count > 0)
            {
                foreach (var parent in _parents.GetValueOrDefault(stack.Pop()) ?? [])
                {
                    if (seen.Add(parent.Type))
                    {
                        result.Add(parent);
                        stack.Push(parent.Type);
                    }
                }
            }

            _closures[type] = result;
            return result;
        }
    }

    /// <summary>
    /// 覆寫這個方法的成員：先找宣告型別的所有子型別，再找從它們指向同名基底成員的 overrides 邊。
    /// 介面成員沒有 overrides 邊（實作是 NewSlot），改從符號表找直接實作該介面的型別上的同名成員。
    /// </summary>
    private static Walk Overriders(SqliteConnection connection, string key, bool isType, Func<string, bool> inTraversal)
    {
        if (isType)
        {
            throw new ArgumentException("overrides needs a virtual or abstract method; for a type, use subtypes.");
        }

        var separator = key.LastIndexOf('.');
        var declaring = key[..separator];
        var member = key[(separator + 1)..];
        var subtypes = Expand(connection, [declaring], 64, forward: false, TypeEdgeKinds, inTraversal);
        var candidates = subtypes.Nodes.Select(n => n.Fqn).Append(declaring).Select(t => t + "." + member).ToList();

        var nodes = CodeEdgeRepository.ByTarget(connection, candidates, [EdgeKinds.Overrides])
            .Where(e => inTraversal(e.Assembly))
            .Select(e => new RelationNode(e.Source, e.Assembly, e.Kind, 1, e.Target, false))
            .ToList();

        var implementers = subtypes.Nodes
            .Where(n => n.Kind == EdgeKinds.Implements)
            .Select(n => n.Fqn)
            .ToHashSet(StringComparer.Ordinal);

        if (implementers.Count > 0)
        {
            nodes.AddRange(Implementations(connection, implementers, member, key, inTraversal));
        }

        return new Walk(Dedupe(nodes), subtypes.CapReached);
    }

    /// <summary>直接實作介面的型別上，與介面成員同名的成員（隱含實作）。</summary>
    private static List<RelationNode> Implementations(
        SqliteConnection connection, IReadOnlySet<string> implementers, string member, string interfaceMember, Func<string, bool> inTraversal)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT assembly, fqn, parent_fqn FROM symbol
            WHERE short_name = $member AND parent_fqn IS NOT NULL
              AND kind NOT IN ('Class', 'Struct', 'Interface', 'Enum', 'Delegate');
            """;
        command.Parameters.AddWithValue("$member", member);

        using var reader = command.ExecuteReader();
        var nodes = new List<RelationNode>();

        while (reader.Read())
        {
            var assembly = reader.GetString(0);

            if (inTraversal(assembly) && implementers.Contains(GraphKeys.FromSymbol(reader.GetString(2))))
            {
                nodes.Add(new RelationNode(GraphKeys.FromSymbol(reader.GetString(1)), assembly, EdgeKinds.Implements, 1, interfaceMember, false));
            }
        }

        return nodes;
    }

    /// <summary>
    /// 廣度優先展開。<paramref name="forward"/> 為 true 時沿 src→dst（被呼叫者、祖先），否則反向（呼叫端、子型別）。
    /// 每個節點只出現一次，保留最淺的那一層。
    /// </summary>
    private static Walk Expand(
        SqliteConnection connection,
        IEnumerable<string> start,
        int maxDepth,
        bool forward,
        IReadOnlyCollection<string> kinds,
        Func<string, bool> inTraversal)
    {
        var frontier = start.ToList();
        var visited = new HashSet<string>(frontier, StringComparer.Ordinal);
        var nodes = new List<RelationNode>();
        var capReached = false;

        for (var level = 1; level <= maxDepth && frontier.Count > 0; level++)
        {
            var edges = (forward
                    ? CodeEdgeRepository.BySource(connection, frontier, kinds)
                    : CodeEdgeRepository.ByTarget(connection, frontier, kinds))
                .Where(e => inTraversal(e.Assembly));

            var next = new List<string>();

            foreach (var edge in edges)
            {
                var (node, via) = forward ? (edge.Target, edge.Source) : (edge.Source, edge.Target);
                nodes.Add(new RelationNode(node, edge.Assembly, edge.Kind, level, via, false));

                if (visited.Add(node))
                {
                    next.Add(node);
                }
            }

            if (visited.Count >= NodeCap)
            {
                capReached = true;
                break;
            }

            frontier = next;
        }

        return new Walk(Dedupe(nodes), capReached);
    }

    /// <summary>同一節點經不同邊種類多次出現時各留一筆（呼叫與讀欄位是不同資訊），同種類只留最淺的。</summary>
    private static List<RelationNode> Dedupe(IEnumerable<RelationNode> nodes)
        => [.. nodes
            .GroupBy(n => (n.Fqn, n.Kind, n.Assembly))
            .Select(g => g.OrderBy(n => n.Depth).ThenBy(n => n.ViaBase).First())];
}
