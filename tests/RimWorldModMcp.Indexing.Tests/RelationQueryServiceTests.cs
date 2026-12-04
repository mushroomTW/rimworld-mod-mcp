using Microsoft.Data.Sqlite;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Indexing.Metadata;
using RimWorldModMcp.Indexing.Query;
using RimWorldModMcp.Indexing.Storage;

namespace RimWorldModMcp.Indexing.Tests;

/// <summary>關係圖查詢：基底呼叫的動態分派、遞移子類別、覆寫、Mod 範圍與名稱歧義。</summary>
public sealed class RelationQueryServiceTests : IDisposable
{
    private const string GameSource = """
        using System.Collections.Generic;

        namespace Verse
        {
            public abstract class Need { public abstract void NeedInterval(); }
            public class Need_Food : Need { public override void NeedInterval() { } }
            public class Need_Rest : Need { public override void NeedInterval() { } }
            public class Need_Deep : Need_Food { public override void NeedInterval() { } }

            public class Pawn_NeedsTracker
            {
                private List<Need> needs = new List<Need>();
                public void NeedsTrackerTickInterval() { foreach (var need in needs) need.NeedInterval(); }
            }

            public class Pawn
            {
                public Pawn_NeedsTracker needs = new Pawn_NeedsTracker();
                public void TickInterval() => needs.NeedsTrackerTickInterval();
            }

            public class Caravan { public void Tick() { new Need_Food().NeedInterval(); } }

            public abstract class Thing
            {
                public virtual void Kill() { }
                public static void Notify() { }
            }

            public class Corpse : Thing
            {
                public override void Kill() { Strip(); base.Kill(); }
                public void Strip() { }
                public static new void Notify() { }
            }

            public class Killer
            {
                public void Execute(Thing thing) => thing.Kill();
                public void Announce() => Thing.Notify();
            }

            public interface IExposable { void ExposeData(); }
            public class Map : IExposable { public void ExposeData() { } }
            public class Saver { public void Save(IExposable target) => target.ExposeData(); }
        }
        """;

    private const string ModSource = """
        namespace MyMod
        {
            public class Need_Mod : Verse.Need_Food { public override void NeedInterval() { } }
            public static class Patch { public static void Run(Verse.Pawn pawn) => pawn.TickInterval(); }
        }
        """;

    private const string ModPrefix = "mod:my.mod:";

    private readonly string _root;
    private readonly SqliteConnection _connection;

    public RelationQueryServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "rwmm-rel-" + Guid.NewGuid().ToString("n")[..12]);
        var store = new StoreDirectories(Path.Combine(_root, "data"), Path.Combine(_root, "cache"));
        _connection = new IndexDatabase(store).Open();

        var game = SyntheticAssembly.Emit(GameSource, "Assembly-CSharp", _root);
        var mod = SyntheticAssembly.Emit(ModSource, "MyMod", Path.Combine(_root, "mod"), game);
        var reader = new AssemblySymbolReader();

        SymbolRepository.Insert(_connection, reader.Read(game));
        SymbolRepository.Insert(_connection, reader.Read(mod).Select(s => s with { Assembly = ModPrefix + "MyMod.dll" }));
        CodeEdgeRepository.Insert(_connection, "Assembly-CSharp", IlEdgeReader.Read(game));
        CodeEdgeRepository.Insert(_connection, ModPrefix + "MyMod.dll", IlEdgeReader.Read(mod));
    }

    public void Dispose()
    {
        _connection.Dispose();
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private RelationResult Find(string symbol, string relation, int depth = 1, string? mod = null)
        => RelationQueryService.Find(_connection, symbol, relation, depth, null, mod);

    [Test]
    public void CallersOfAnOverrideIncludeCallersOfTheBaseMethod()
    {
        var result = Find("Verse.Need_Food.NeedInterval", RelationKinds.Callers);

        // C# 編譯器對覆寫方法的呼叫一律指向最初的宣告（Need.NeedInterval），
        // 連 new Need_Food().NeedInterval() 也是，所以兩個呼叫端都只能經由基底找到。
        Assert.Equal(
            ["Verse.Caravan.Tick", "Verse.Pawn_NeedsTracker.NeedsTrackerTickInterval"],
            result.Nodes.Select(n => n.Fqn).ToArray());
        Assert.All(result.Nodes, n => Assert.True(n.ViaBase));
        Assert.All(result.Nodes, n => Assert.Equal("Verse.Need.NeedInterval", n.Via));
    }

    [Test]
    public void DeeperCallersFollowTheCallChain()
    {
        var result = Find("Verse.Pawn_NeedsTracker.NeedsTrackerTickInterval", RelationKinds.Callers, depth: 2);

        Assert.Contains(result.Nodes, n => n.Fqn == "Verse.Pawn.TickInterval" && n.Depth == 1);
        // 第 2 層的 Mod 呼叫端不在遊戲範圍內。
        Assert.DoesNotContain(result.Nodes, n => n.Fqn.StartsWith("MyMod.", StringComparison.Ordinal));
    }

    [Test]
    public void ModScopeTraversesGameEdgesButReturnsOnlyModNodes()
    {
        var result = Find("Verse.Pawn_NeedsTracker.NeedsTrackerTickInterval", RelationKinds.Callers, depth: 2, mod: ModPrefix);

        var node = Assert.Single(result.Nodes);
        Assert.Equal("MyMod.Patch.Run", node.Fqn);
        Assert.Equal(2, node.Depth);
    }

    [Test]
    public void DeeperCallersAlsoFollowCallsThroughTheBaseMethod()
    {
        // 第 1 層的 Corpse.Kill 是覆寫方法，它的呼叫端在 IL 裡只指向 Thing.Kill。
        var result = Find("Verse.Corpse.Strip", RelationKinds.Callers, depth: 2);

        Assert.Contains(result.Nodes, n => n.Fqn == "Verse.Corpse.Kill" && n.Depth == 1 && !n.ViaBase);
        Assert.Contains(result.Nodes, n => n.Fqn == "Verse.Killer.Execute" && n.Depth == 2 && n.ViaBase);
    }

    [Test]
    public void BaseCallsInsideAnOverrideAreNotItsOwnCallers()
    {
        var result = Find("Verse.Corpse.Kill", RelationKinds.Callers);

        Assert.DoesNotContain(result.Nodes, n => n.Fqn == "Verse.Corpse.Kill");
        Assert.Contains(result.Nodes, n => n.Fqn == "Verse.Killer.Execute" && n.ViaBase);
    }

    [Test]
    public void SameNamedNonVirtualBaseMembersAreNotDispatchTargets()
    {
        Assert.Empty(Find("Verse.Corpse.Notify", RelationKinds.Callers).Nodes);
    }

    [Test]
    public void InterfaceMembersReachTheirImplementations()
    {
        var implementation = Assert.Single(Find("Verse.IExposable.ExposeData", RelationKinds.Overrides).Nodes);
        Assert.Equal("Verse.Map.ExposeData", implementation.Fqn);
        Assert.Equal(EdgeKinds.Implements, implementation.Kind);

        var caller = Assert.Single(Find("Verse.Map.ExposeData", RelationKinds.Callers).Nodes);
        Assert.Equal("Verse.Saver.Save", caller.Fqn);
        Assert.True(caller.ViaBase);
    }

    [Test]
    public void SubtypesAreTransitiveWithDepth()
    {
        Assert.Equal(
            ["Verse.Need_Food", "Verse.Need_Rest"],
            Find("Verse.Need", RelationKinds.Subtypes).Nodes.Select(n => n.Fqn).ToArray());
        Assert.Contains(Find("Verse.Need", RelationKinds.Subtypes, depth: 2).Nodes, n => n.Fqn == "Verse.Need_Deep" && n.Depth == 2);
    }

    [Test]
    public void OverridesIncludeIndirectSubclasses()
    {
        Assert.Equal(
            ["Verse.Need_Deep.NeedInterval", "Verse.Need_Food.NeedInterval", "Verse.Need_Rest.NeedInterval"],
            Find("Verse.Need.NeedInterval", RelationKinds.Overrides).Nodes.Select(n => n.Fqn).ToArray());
        Assert.Equal(
            ["MyMod.Need_Mod.NeedInterval"],
            Find("Verse.Need.NeedInterval", RelationKinds.Overrides, mod: ModPrefix).Nodes.Select(n => n.Fqn).ToArray());
    }

    [Test]
    public void CallersOfATypeAreTheConstructionSites()
    {
        Assert.Equal(["Verse.Caravan.Tick"], Find("Verse.Need_Food", RelationKinds.Callers).Nodes.Select(n => n.Fqn).ToArray());
    }

    [Test]
    public void CalleesListWhatAMethodUses()
    {
        var nodes = Find("Verse.Pawn.TickInterval", RelationKinds.Callees).Nodes;

        Assert.Contains(nodes, n => n.Fqn == "Verse.Pawn_NeedsTracker.NeedsTrackerTickInterval" && n.Kind == "call");
        Assert.Contains(nodes, n => n.Fqn == "Verse.Pawn.needs" && n.Kind == "field_read");
    }

    [Test]
    public void AmbiguousOrUnknownNamesReturnCandidates()
    {
        var ambiguous = Find("NeedInterval", RelationKinds.Callers);
        Assert.Null(ambiguous.Symbol);
        Assert.Contains("Verse.Need_Food.NeedInterval", ambiguous.Candidates);

        Assert.Null(Find("NoSuchThing", RelationKinds.Callers).Symbol);

        // 型別短名同時命中它的建構子時，取型別本身而不是當成歧義。
        Assert.Equal("Verse.Need_Food", Find("Need_Food", RelationKinds.Subtypes).Symbol);

        // 只有子字串相符時不能直接當成答案，只能當建議。
        var partial = Find("Verse.Corpse.Kil", RelationKinds.Callers);
        Assert.Null(partial.Symbol);
        Assert.Contains("Verse.Corpse.Kill", partial.Candidates);
    }

    [Test]
    public void TypeOnlyRelationsRejectMembersAndViceVersa()
    {
        Assert.Throws<ArgumentException>(() => Find("Verse.Pawn", RelationKinds.Callees));
        Assert.Throws<ArgumentException>(() => Find("Verse.Pawn", RelationKinds.Overrides));
    }
}
