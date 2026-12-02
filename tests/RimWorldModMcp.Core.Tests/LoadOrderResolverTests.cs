using RimWorldModMcp.Core.Mods;

namespace RimWorldModMcp.Core.Tests;

public sealed class LoadOrderResolverTests
{
    private static ModInfo Mod(
        string packageId,
        IReadOnlyList<string>? loadAfter = null,
        IReadOnlyList<string>? loadBefore = null,
        IReadOnlyList<string>? dependencies = null,
        IReadOnlyList<string>? forceLoadAfter = null,
        IReadOnlyList<string>? forceLoadBefore = null,
        string source = "local") => new()
    {
        PackageId = packageId,
        Name = packageId,
        Path = "/mods/" + packageId,
        Source = source,
        LoadAfter = loadAfter ?? [],
        LoadBefore = loadBefore ?? [],
        Dependencies = dependencies ?? [],
        ForceLoadAfter = forceLoadAfter ?? [],
        ForceLoadBefore = forceLoadBefore ?? [],
    };

    /// <summary>1.6 的 Data/ 內 DLC 實際宣告的排序（Core 省略）。</summary>
    private static ModInfo[] Expansions() =>
    [
        Mod("ludeon.rimworld.anomaly", source: ModInfo.ExpansionSource,
            forceLoadAfter: ["ludeon.rimworld", "ludeon.rimworld.royalty", "ludeon.rimworld.ideology", "ludeon.rimworld.biotech"],
            forceLoadBefore: ["ludeon.rimworld.odyssey"]),
        Mod("ludeon.rimworld.biotech", source: ModInfo.ExpansionSource,
            forceLoadAfter: ["ludeon.rimworld", "ludeon.rimworld.royalty", "ludeon.rimworld.ideology"],
            forceLoadBefore: ["ludeon.rimworld.anomaly", "ludeon.rimworld.odyssey"]),
        Mod("ludeon.rimworld.ideology", source: ModInfo.ExpansionSource,
            forceLoadAfter: ["ludeon.rimworld", "ludeon.rimworld.royalty"],
            forceLoadBefore: ["ludeon.rimworld.biotech", "ludeon.rimworld.anomaly", "ludeon.rimworld.odyssey"]),
        Mod("ludeon.rimworld.odyssey", source: ModInfo.ExpansionSource,
            forceLoadAfter: ["ludeon.rimworld", "ludeon.rimworld.royalty", "ludeon.rimworld.ideology", "ludeon.rimworld.biotech", "ludeon.rimworld.anomaly"]),
        Mod("ludeon.rimworld.royalty", source: ModInfo.ExpansionSource,
            forceLoadAfter: ["ludeon.rimworld"],
            forceLoadBefore: ["ludeon.rimworld.ideology", "ludeon.rimworld.biotech", "ludeon.rimworld.anomaly", "ludeon.rimworld.odyssey"]),
    ];

    /// <summary>
    /// 回報的 bug：DLC 照字母序排，Odyssey 落在 Royalty 前面，Odyssey 的 Def 找不到 Royalty 的父節點。
    /// 也不能排在一般 Mod 之後——Mod 常不宣告 loadAfter 就 patch DLC 的 Def。
    /// </summary>
    [Test]
    public void ExpansionsFollowCoreInForcedOrderBeforeOtherMods()
    {
        var mod = Mod("a.mod");
        ModInfo[] available = [mod, .. Expansions()];

        var order = LoadOrderResolver.Resolve(available, available);

        Assert.Equal(
            ["ludeon.rimworld", "ludeon.rimworld.royalty", "ludeon.rimworld.ideology", "ludeon.rimworld.biotech",
             "ludeon.rimworld.anomaly", "ludeon.rimworld.odyssey", "a.mod"],
            order.Active);
    }

    /// <summary>只宣告 forceLoadBefore（目標方沒有對應的 forceLoadAfter）也必須生效。</summary>
    [Test]
    public void ForceLoadBeforePlacesTheDeclaringModFirst()
    {
        // 取 "z" 開頭讓字母序排它最後：沒有 forceLoadBefore 的反向邊時它一定排錯。
        var early = Mod("z.mustcomefirst", forceLoadBefore: ["a.target"]);
        var target = Mod("a.target");

        var order = LoadOrderResolver.Resolve([target, early], [target, early]);

        Assert.Equal(["ludeon.rimworld", "z.mustcomefirst", "a.target"], order.Active);
    }

    /// <summary>forceLoad 目標沒啟用（例如只開 Odyssey）是正常組合，不該被當成略過的軟排序回報。</summary>
    [Test]
    public void ForceLoadTargetsOutsideTheSelectionAreNotReported()
    {
        var odyssey = Expansions().Single(m => m.PackageId == "ludeon.rimworld.odyssey");

        var order = LoadOrderResolver.Resolve([odyssey], Expansions());

        Assert.Equal(["ludeon.rimworld", "ludeon.rimworld.odyssey"], order.Active);
        Assert.Empty(order.SkippedLoadAfter);
    }

    /// <summary>
    /// loadBefore 是 loadAfter 的反向邊，必須被納入排序——否則宣告了
    /// loadBefore 的相伴 Mod 會被排錯，錯誤只會在遊戲內以難懂的形式浮現。
    /// </summary>
    [Test]
    public void LoadBeforePlacesTheDeclaringModFirst()
    {
        // 取 "z" 開頭讓字母序排它最後：沒有 loadBefore 處理時它一定排錯。
        var early = Mod("z.mustcomefirst", loadBefore: ["a.target"]);
        var target = Mod("a.target");

        var order = LoadOrderResolver.Resolve([target, early], [target, early]);

        var indexOfEarly = order.Active.ToList().IndexOf("z.mustcomefirst");
        var indexOfTarget = order.Active.ToList().IndexOf("a.target");

        Assert.True(indexOfEarly >= 0 && indexOfTarget >= 0);
        Assert.True(indexOfEarly < indexOfTarget, "宣告 loadBefore 的 Mod 必須排在目標之前");
    }

    [Test]
    public void LoadAfterOrdersDependenciesFirst()
    {
        var late = Mod("a.late", loadAfter: ["b.early"]);
        var earlyMod = Mod("b.early");

        var order = LoadOrderResolver.Resolve([late, earlyMod], [late, earlyMod]);

        var active = order.Active.ToList();
        Assert.True(active.IndexOf("b.early") < active.IndexOf("a.late"));
    }

    [Test]
    public void CoreIsAlwaysFirst()
    {
        var mod = Mod("a.solo");
        var order = LoadOrderResolver.Resolve([mod], [mod]);

        Assert.Equal("ludeon.rimworld", order.Active[0]);
    }

    /// <summary>
    /// 回報的 bug：Harmony 宣告 loadBefore Core，卻被排在 Core 之後，
    /// 遊戲模組清單以紅字標示順序錯誤，組件搜尋順序也和玩家實際的清單不同。
    /// </summary>
    [Test]
    public void LoadBeforeCorePlacesTheModBeforeCore()
    {
        var harmony = Mod("brrainz.harmony", loadBefore: ["ludeon.rimworld"]);
        var mod = Mod("a.mod", dependencies: ["brrainz.harmony"]);
        ModInfo[] available = [mod, harmony, .. Expansions()];

        var order = LoadOrderResolver.Resolve(available, available);

        Assert.Equal(
            ["brrainz.harmony", "ludeon.rimworld", "ludeon.rimworld.royalty", "ludeon.rimworld.ideology",
             "ludeon.rimworld.biotech", "ludeon.rimworld.anomaly", "ludeon.rimworld.odyssey", "a.mod"],
            order.Active);
        Assert.Empty(order.LoadBeforeCoreConflicts);
    }

    [Test]
    public void ForceLoadBeforeCorePlacesTheModBeforeCore()
    {
        var early = Mod("z.early", forceLoadBefore: ["ludeon.rimworld"]);

        var order = LoadOrderResolver.Resolve([early], [early]);

        Assert.Equal(["z.early", "ludeon.rimworld"], order.Active);
    }

    /// <summary>排在 Core 前面的 Mod，它的硬相依也必須跟著排在前面。</summary>
    [Test]
    public void HardDependenciesOfAModBeforeCoreAlsoComeBeforeCore()
    {
        var early = Mod("a.early", loadBefore: ["ludeon.rimworld"], dependencies: ["z.lib"]);
        var lib = Mod("z.lib");

        var order = LoadOrderResolver.Resolve([early], [early, lib]);

        Assert.Equal(["z.lib", "a.early", "ludeon.rimworld"], order.Active);
    }

    /// <summary>
    /// 宣告 loadBefore Core，卻硬相依於 loadAfter Core 的 Mod：兩個條件無法同時滿足。
    /// 維持排在 Core 之後，並回報出來讓使用者知道，而不是默默挑一邊。
    /// </summary>
    [Test]
    public void LoadBeforeCoreThatMustFollowCoreIsReportedAsConflict()
    {
        var early = Mod("a.early", loadBefore: ["ludeon.rimworld"], dependencies: ["z.lib"]);
        var lib = Mod("z.lib", loadAfter: ["ludeon.rimworld"]);

        var order = LoadOrderResolver.Resolve([early], [early, lib]);

        Assert.Equal(["ludeon.rimworld", "z.lib", "a.early"], order.Active);
        Assert.Equal(["a.early"], order.LoadBeforeCoreConflicts);
    }

    /// <summary>幾乎每個 Mod 都 loadAfter Core；Core 永遠啟用，不是「被略過的軟排序」。</summary>
    [Test]
    public void LoadAfterCoreIsNotReportedAsSkipped()
    {
        var mod = Mod("a.solo", loadAfter: ["ludeon.rimworld", "ludeon.rimworld.royalty"]);
        var order = LoadOrderResolver.Resolve([mod], [mod]);

        Assert.Equal(["ludeon.rimworld.royalty"], order.SkippedLoadAfter);
    }

    [Test]
    public void MissingHardDependencyIsReported()
    {
        var mod = Mod("a.needy", dependencies: ["b.absent"]);
        var order = LoadOrderResolver.Resolve([mod], [mod]);

        Assert.Contains("b.absent", order.Missing);
    }

    /// <summary>互相矛盾的排序規則不能默默產生違反規則的順序。</summary>
    [TestCase("dependencies")]
    [TestCase("loadAfter")]
    [TestCase("loadBefore")]
    [TestCase("forceLoadAfter")]
    [TestCase("forceLoadBefore")]
    public void CyclicOrderingRulesAreRejected(string rule)
    {
        ModInfo WithRule(string id, string target) => rule switch
        {
            "dependencies" => Mod(id, dependencies: [target]),
            "loadAfter" => Mod(id, loadAfter: [target]),
            "loadBefore" => Mod(id, loadBefore: [target]),
            "forceLoadAfter" => Mod(id, forceLoadAfter: [target]),
            "forceLoadBefore" => Mod(id, forceLoadBefore: [target]),
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };
        ModInfo[] mods = [WithRule("a.mod", "b.mod"), WithRule("b.mod", "a.mod")];

        var error = Assert.Throws<InvalidOperationException>(() => LoadOrderResolver.Resolve(mods, mods));

        Assert.Contains("a.mod -> b.mod -> a.mod", error.Message);
    }

    /// <summary>混合硬相依與軟排序形成的間接循環也必須回報。</summary>
    [Test]
    public void MixedIndirectCycleBeforeCoreIsRejected()
    {
        ModInfo[] mods =
        [
            Mod("a.mod", loadAfter: ["b.mod"], loadBefore: ["ludeon.rimworld"]),
            Mod("b.mod", loadAfter: ["c.mod"]),
            Mod("c.mod", forceLoadAfter: ["a.mod"]),
        ];

        var error = Assert.Throws<InvalidOperationException>(() => LoadOrderResolver.Resolve(mods, mods));

        Assert.Contains("a.mod -> b.mod -> c.mod -> a.mod", error.Message);
    }

    /// <summary>
    /// 回報的 bug：A 硬相依 B 且 A loadBefore B，遊戲允許這種組合（modDependencies 不要求順序），
    /// 不能被誤判成循環。明確的 loadBefore 勝出，相依順序被捨棄並回報。
    /// </summary>
    [Test]
    public void DependencyOrderConflictingWithLoadBeforeIsDroppedNotRejected()
    {
        ModInfo[] mods =
        [
            Mod("a.tests", dependencies: ["b.target"], loadBefore: ["b.target"]),
            Mod("b.target"),
        ];

        var order = LoadOrderResolver.Resolve([mods[0], mods[1]], mods);

        Assert.Equal(["ludeon.rimworld", "a.tests", "b.target"], order.Active);
        Assert.Equal(["a.tests -> b.target"], order.DroppedDependencyOrder);
    }

    [Test]
    public void SelfDependencyIsRejected()
    {
        var mod = Mod("a.mod", dependencies: ["a.mod"]);

        var error = Assert.Throws<InvalidOperationException>(() => LoadOrderResolver.Resolve([mod], [mod]));

        Assert.Contains("a.mod -> a.mod", error.Message);
    }

    /// <summary>多條路徑共用前驅不構成循環，且仍須維持全部排序關係。</summary>
    [Test]
    public void SharedPredecessorIsNotACycle()
    {
        ModInfo[] mods =
        [
            Mod("a.mod", dependencies: ["b.mod", "c.mod"]),
            Mod("b.mod", dependencies: ["d.mod"]),
            Mod("c.mod", loadAfter: ["d.mod"]),
            Mod("d.mod"),
        ];

        var order = LoadOrderResolver.Resolve(mods, mods);

        Assert.Equal(["ludeon.rimworld", "d.mod", "b.mod", "c.mod", "a.mod"], order.Active);
    }

    /// <summary>多跳相依鏈與明確 loadAfter 形成混合循環時，應捨棄與明確規則衝突的相依排序邊而非拋錯。</summary>
    [Test]
    public void MultiHopMixedCycleDropsConflictingDependencyOrder()
    {
        ModInfo[] mods =
        [
            Mod("a.mod", dependencies: ["b.mod"]),
            Mod("b.mod", dependencies: ["c.mod"]),
            Mod("c.mod", loadAfter: ["a.mod"]),
        ];

        var order = LoadOrderResolver.Resolve(mods, mods);

        Assert.True(order.DroppedDependencyOrder.Count > 0);
        Assert.True(
            Array.IndexOf(order.Active.ToArray(), "a.mod") < Array.IndexOf(order.Active.ToArray(), "c.mod"),
            "明確 loadAfter 規則（c.mod 在 a.mod 之後）應被保留。");
    }
}
