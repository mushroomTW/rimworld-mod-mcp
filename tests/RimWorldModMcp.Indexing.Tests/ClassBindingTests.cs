using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Indexing.Model;
using RimWorldModMcp.Indexing.Query;
using RimWorldModMcp.Indexing.Semantics;
using RimWorldModMcp.Indexing.Storage;

namespace RimWorldModMcp.Indexing.Tests;

/// <summary>Def XML → C# 類別綁定：擷取、名稱解析與 ParentName 繼承規則。</summary>
public sealed class ClassBindingTests : IDisposable
{
    private static readonly string[] Defs =
    [
        """
        <ThingDef Name="BaseWeapon" Abstract="True">
          <thingClass>ThingWithComps</thingClass>
          <comps><li Class="CompProperties_Forbiddable" /></comps>
          <inspectorTabs><li>ITab_Art</li></inspectorTabs>
          <thingCategories><li>Weapons</li></thingCategories>
        </ThingDef>
        """,
        """
        <ThingDef ParentName="BaseWeapon">
          <defName>Gun_Revolver</defName>
          <comps><li Class="CompProperties_Refuelable" /></comps>
        </ThingDef>
        """,
        """
        <ThingDef ParentName="BaseWeapon">
          <defName>Gun_Custom</defName>
          <thingClass>Pawn</thingClass>
          <comps Inherit="False"><li Class="CompProperties_Refuelable" /></comps>
        </ThingDef>
        """,
        """
        <ThingDef>
          <defName>Gun_Mod</defName>
          <thingClass>MyMod.Unknown</thingClass>
        </ThingDef>
        """,
    ];

    private readonly string _root;
    private readonly SqliteConnection _connection;

    public ClassBindingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "rwmm-bind-" + Guid.NewGuid().ToString("n")[..12]);
        var store = new StoreDirectories(Path.Combine(_root, "data"), Path.Combine(_root, "cache"));
        _connection = new IndexDatabase(store).Open();

        DefRepository.Insert(_connection, Defs.Select(ToRecord));

        var token = 1;
        SymbolRepository.Insert(_connection,
        [
            Type("Verse", "ThingWithComps", token++),
            Type("Verse", "Pawn", token++),
            Type("RimWorld", "CompProperties_Forbiddable", token++),
            Type("RimWorld", "CompProperties_Refuelable", token++),
            Type("RimWorld", "ITab_Art", token),
        ]);

        DefClassBindingAnalyzer.ResolveStored(_connection);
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

    private static DefRecord ToRecord(string xml)
    {
        var node = XElement.Parse(xml, LoadOptions.SetLineInfo);
        var defName = node.Element("defName")?.Value;

        return new DefRecord(
            "Core", "ThingDef", defName, node.Attribute("Name")?.Value, node.Attribute("ParentName")?.Value,
            node.Attribute("Abstract") is not null, "", "", $"Core/Defs/{defName ?? "Base"}.xml", xml,
            DefClassBindingAnalyzer.Collect(node));
    }

    private static SymbolRecord Type(string ns, string name, int token) => new()
    {
        Assembly = "Assembly-CSharp",
        Fqn = $"{ns}.{name}",
        ShortName = name,
        Kind = SymbolKind.Class,
        ParentFqn = ns,
        MetadataToken = token,
        Signature = $"class {ns}.{name}",
        Accessibility = "public",
        IsStatic = false,
    };

    [Test]
    public void CollectFindsClassTagsClassAttributesAndListItems()
    {
        var bindings = DefClassBindingAnalyzer.Collect(XElement.Parse(Defs[0]));

        Assert.Contains(new DefClassBinding("thingClass", "ThingWithComps", 0), bindings.Select(b => b with { Line = 0 }));
        Assert.Contains(new DefClassBinding("comps/li@Class", "CompProperties_Forbiddable", 0), bindings.Select(b => b with { Line = 0 }));
        Assert.Contains(new DefClassBinding("inspectorTabs/li", "ITab_Art", 0), bindings.Select(b => b with { Line = 0 }));
    }

    [Test]
    public void UnresolvedListItemsAreDroppedButExplicitClassFieldsAreKept()
    {
        Assert.Empty(ClassBindingQueryService.DefsUsingClass(_connection, "Weapons", includeInherited: false).Rows);

        var unknown = Assert.Single(ClassBindingQueryService.DefsUsingClass(_connection, "MyMod.Unknown", includeInherited: false).Rows);
        Assert.Equal("Gun_Mod", unknown.Def);
        Assert.Null(unknown.ClassFqn);
    }

    [Test]
    public void ShortNamesResolveThroughRimWorldNamespaces()
    {
        var row = Assert.Single(ClassBindingQueryService.DefsUsingClass(_connection, "Verse.Pawn", includeInherited: false).Rows);
        Assert.Equal("Gun_Custom", row.Def);
        Assert.Equal("Verse.Pawn", row.ClassFqn);
    }

    [Test]
    public void ReverseLookupFollowsInheritanceUnlessTheChildResetsTheList()
    {
        var direct = ClassBindingQueryService.DefsUsingClass(_connection, "CompProperties_Forbiddable", includeInherited: false).Rows;
        Assert.Equal(["BaseWeapon"], direct.Select(r => r.Def).ToArray());

        var all = ClassBindingQueryService.DefsUsingClass(_connection, "CompProperties_Forbiddable", includeInherited: true).Rows;
        var inherited = Assert.Single(all, r => r.InheritedFrom is not null);
        Assert.Equal("Gun_Revolver", inherited.Def);
        Assert.Equal("BaseWeapon", inherited.InheritedFrom);
    }

    [Test]
    public void ForwardLookupMergesScalarsAndUnionsLists()
    {
        var rows = ClassBindingQueryService.ClassesOfDef(_connection, "Gun_Revolver", includeInherited: true).Rows;

        var thingClass = Assert.Single(rows, r => r.Field == "thingClass");
        Assert.Equal("Verse.ThingWithComps", thingClass.ClassFqn);
        Assert.Equal("BaseWeapon", thingClass.InheritedFrom);

        Assert.Equal(
            ["CompProperties_Forbiddable", "CompProperties_Refuelable"],
            rows.Where(r => r.Field == "comps/li@Class").Select(r => r.ClassName).Order().ToArray());
        Assert.Contains(rows, r => r.ClassName == "ITab_Art");
        Assert.DoesNotContain(rows, r => r.ClassName == "Weapons");
    }

    [Test]
    public void ForwardLookupHonoursOverridesAndInheritFalse()
    {
        var rows = ClassBindingQueryService.ClassesOfDef(_connection, "Gun_Custom", includeInherited: true).Rows;

        Assert.Equal("Verse.Pawn", Assert.Single(rows, r => r.Field == "thingClass").ClassFqn);
        Assert.Equal(["CompProperties_Refuelable"], rows.Where(r => r.Field == "comps/li@Class").Select(r => r.ClassName).ToArray());
    }

    [Test]
    public void ForwardLookupWithoutInheritanceShowsOnlyOwnBindings()
    {
        var rows = ClassBindingQueryService.ClassesOfDef(_connection, "Gun_Revolver", includeInherited: false).Rows;

        var only = Assert.Single(rows);
        Assert.Equal("CompProperties_Refuelable", only.ClassName);
        Assert.Null(only.InheritedFrom);
    }
}
