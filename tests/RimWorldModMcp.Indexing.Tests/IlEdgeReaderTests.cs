using RimWorldModMcp.Indexing.Metadata;

namespace RimWorldModMcp.Indexing.Tests;

/// <summary>
/// IL 邊擷取對真實編譯產物的行為。重點是文字解析做不到的情境：
/// 經索引子取出元素再呼叫、lambda 與 iterator 裡的呼叫、透過基底型別的虛擬呼叫。
/// </summary>
public sealed class IlEdgeReaderTests : IDisposable
{
    private const string GameSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq;

        namespace Verse
        {
            public abstract class Need
            {
                public float curLevel;
                public abstract void NeedInterval();
                public virtual string GetTipString() => "";
            }

            public class Need_Food : Need
            {
                public override void NeedInterval() { curLevel = Starving(); }
                public float Starving() => 0f;
            }

            public class Pawn_NeedsTracker
            {
                private List<Need> needs = new List<Need>();

                public Pawn_NeedsTracker() { needs.Add(new Need_Food()); }

                public void NeedsTrackerTickInterval()
                {
                    for (var i = 0; i < needs.Count; i++)
                    {
                        needs[i].NeedInterval();
                    }
                }

                public int Count => Compute();

                private int Compute() => needs.Count;

                public void ForEachNeed() => needs.ForEach(n => n.GetTipString());

                public IEnumerable<string> GetGizmos()
                {
                    yield return Label();
                }

                private string Label() => "";

                // 連續 case 會編成 IL 的 switch 指令（運算元長度可變），之後的呼叫必須仍讀得到。
                public void Dispatch(int x)
                {
                    switch (x)
                    {
                        case 0: Label(); break;
                        case 1: Compute(); break;
                        case 2: Helper(); break;
                    }

                    ForEachNeed();
                }

                public Action Callback() => Helper;

                private static void Helper() { }
            }

            public class ThingOwner<T>
            {
                public bool TryAdd(T item) => true;
            }

            public class Pawn
            {
                public Pawn_NeedsTracker needs;

                public void TickInterval()
                {
                    needs.NeedsTrackerTickInterval();
                    var total = needs.Count;
                    new ThingOwner<Pawn>().TryAdd(this);
                }
            }
        }
        """;

    private const string ModSource = """
        namespace MyMod
        {
            public class Need_Custom : Verse.Need
            {
                public override void NeedInterval() { }
            }

            public static class Patch
            {
                public static void Run(Verse.Pawn pawn) => pawn.TickInterval();
            }
        }
        """;

    private readonly string _root;
    private readonly IReadOnlyCollection<CodeEdge> _game;
    private readonly IReadOnlyCollection<CodeEdge> _mod;

    public IlEdgeReaderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "rwmm-edge-" + Guid.NewGuid().ToString("n")[..12]);
        var game = SyntheticAssembly.Emit(GameSource, "Assembly-CSharp", _root);
        var mod = SyntheticAssembly.Emit(ModSource, "MyMod", Path.Combine(_root, "mod"), game);

        _game = IlEdgeReader.Read(game);
        _mod = IlEdgeReader.Read(mod);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private bool HasGame(string source, string kind, string target) => _game.Contains(new CodeEdge(source, kind, target));

    [Test]
    public void DirectCallIsRecorded()
    {
        Assert.True(HasGame("Verse.Pawn.TickInterval", EdgeKinds.Call, "Verse.Pawn_NeedsTracker.NeedsTrackerTickInterval"));
    }

    [Test]
    public void VirtualCallThroughListIndexerTargetsTheBaseMethod()
    {
        Assert.True(HasGame("Verse.Pawn_NeedsTracker.NeedsTrackerTickInterval", EdgeKinds.Call, "Verse.Need.NeedInterval"));
    }

    [Test]
    public void InstructionsAfterASwitchAreStillDecoded()
    {
        Assert.True(HasGame("Verse.Pawn_NeedsTracker.Dispatch", EdgeKinds.Call, "Verse.Pawn_NeedsTracker.Helper"));
        Assert.True(HasGame("Verse.Pawn_NeedsTracker.Dispatch", EdgeKinds.Call, "Verse.Pawn_NeedsTracker.ForEachNeed"));
    }

    [Test]
    public void SystemTargetsAreDropped()
    {
        Assert.DoesNotContain(_game, e => e.Target.StartsWith("System.", StringComparison.Ordinal));
    }

    [Test]
    public void LambdaCallsBelongToTheOwningMethod()
    {
        Assert.True(HasGame("Verse.Pawn_NeedsTracker.ForEachNeed", EdgeKinds.Call, "Verse.Need.GetTipString"));
        Assert.DoesNotContain(_game, e => e.Source.Contains('<') || e.Target.Contains('<'));
    }

    [Test]
    public void IteratorCallsBelongToTheOwningMethod()
    {
        Assert.True(HasGame("Verse.Pawn_NeedsTracker.GetGizmos", EdgeKinds.Call, "Verse.Pawn_NeedsTracker.Label"));
    }

    [Test]
    public void PropertyAccessorsAreNamedAfterTheProperty()
    {
        Assert.True(HasGame("Verse.Pawn_NeedsTracker.Count", EdgeKinds.Call, "Verse.Pawn_NeedsTracker.Compute"));
        Assert.True(HasGame("Verse.Pawn.TickInterval", EdgeKinds.Call, "Verse.Pawn_NeedsTracker.Count"));
    }

    [Test]
    public void ConstructionTargetsTheTypeAndConstructorsAreNamedAfterTheType()
    {
        Assert.True(HasGame("Verse.Pawn_NeedsTracker.Pawn_NeedsTracker", EdgeKinds.NewObj, "Verse.Need_Food"));
    }

    [Test]
    public void FieldReadsAndWritesAreRecorded()
    {
        Assert.True(HasGame("Verse.Need_Food.NeedInterval", EdgeKinds.FieldWrite, "Verse.Need.curLevel"));
        Assert.True(HasGame("Verse.Pawn.TickInterval", EdgeKinds.FieldRead, "Verse.Pawn.needs"));
    }

    [Test]
    public void MethodGroupConversionIsRecorded()
    {
        Assert.True(HasGame("Verse.Pawn_NeedsTracker.Callback", EdgeKinds.Ldftn, "Verse.Pawn_NeedsTracker.Helper"));
    }

    [Test]
    public void InheritanceAndOverridesAreRecorded()
    {
        Assert.True(HasGame("Verse.Need_Food", EdgeKinds.Extends, "Verse.Need"));
        Assert.True(HasGame("Verse.Need_Food.NeedInterval", EdgeKinds.Overrides, "Verse.Need.NeedInterval"));
        Assert.DoesNotContain(_game, e => e.Kind == EdgeKinds.Extends && e.Source == "Verse.Need");
    }

    [Test]
    public void GenericMembersUseKeysWithoutTypeArguments()
    {
        Assert.True(HasGame("Verse.Pawn.TickInterval", EdgeKinds.Call, "Verse.ThingOwner.TryAdd"));
        Assert.True(HasGame("Verse.Pawn.TickInterval", EdgeKinds.NewObj, "Verse.ThingOwner"));
        Assert.Equal("Verse.ThingOwner.TryAdd", GraphKeys.FromSymbol("Verse.ThingOwner<T>.TryAdd"));
    }

    [Test]
    public void ModEdgesReferenceGameMembersByName()
    {
        Assert.Contains(new CodeEdge("MyMod.Patch.Run", EdgeKinds.Call, "Verse.Pawn.TickInterval"), _mod);
        Assert.Contains(new CodeEdge("MyMod.Need_Custom", EdgeKinds.Extends, "Verse.Need"), _mod);
        Assert.Contains(new CodeEdge("MyMod.Need_Custom.NeedInterval", EdgeKinds.Overrides, "Verse.Need.NeedInterval"), _mod);
    }
}
