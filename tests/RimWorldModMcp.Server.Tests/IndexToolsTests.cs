using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RimWorldModMcp.Indexing.Model;
using RimWorldModMcp.Indexing.Semantics;
using RimWorldModMcp.Indexing.Storage;

namespace RimWorldModMcp.Server.Tests;

public sealed class IndexToolsTests
{
    private McpServerFixture _server = null!;

    [SetUp]
    public async Task SetUp()
    {
        _server = await McpServerFixture.StartAsync();
        SeedDatabase();
    }

    [TearDown]
    public async Task TearDown() => await _server.DisposeAsync();

    private void SeedDatabase()
    {
        var database = _server.Services.GetRequiredService<IndexDatabase>();
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();

        DefRepository.Insert(connection,
        [
            new DefRecord(
                "Core",
                "ThingDef",
                "Apparel_ShieldBelt",
                null,
                "ApparelBase",
                false,
                "shield belt",
                "A projectile-repulsion device.",
                "Core/Defs/ShieldBelt.xml",
                "<ThingDef ParentName=\"ApparelBase\"><defName>Apparel_ShieldBelt</defName></ThingDef>"),
            new DefRecord(
                "Core",
                "ThingDef",
                "Gun_AssaultRifle",
                null,
                null,
                false,
                "assault rifle",
                "A military assault rifle.",
                "Core/Defs/AssaultRifle.xml",
                "<ThingDef><defName>Gun_AssaultRifle</defName></ThingDef>"),
            new DefRecord(
                "Core",
                "ThingDef",
                null,
                "ApparelBase",
                null,
                true,
                "base apparel",
                "Base apparel description.",
                "Core/Defs/ApparelBase.xml",
                "<ThingDef Name=\"ApparelBase\" Abstract=\"True\"></ThingDef>"),
            new DefRecord(
                "Core",
                "ThingDef",
                "Plasteel",
                null,
                null,
                false,
                "plasteel",
                new string('p', 300),
                "Core/Defs/Plasteel.xml",
                "<ThingDef><defName>Plasteel</defName></ThingDef>")
        ]);
        DefRepository.RebuildFts(connection);

        SymbolRepository.Insert(connection,
        [
            new SymbolRecord
            {
                Assembly = "Assembly-CSharp",
                Fqn = "Verse.ThingDef",
                ShortName = "ThingDef",
                Kind = SymbolKind.Class,
                ParentFqn = "Verse",
                MetadataToken = 100,
                Signature = "public class ThingDef : Def",
                BaseChain = "Verse.Def",
                Interfaces = null,
                Accessibility = "Public",
                IsStatic = false,
            },
            new SymbolRecord
            {
                Assembly = "Assembly-CSharp",
                Fqn = "Verse.ShieldBelt",
                ShortName = "ShieldBelt",
                Kind = SymbolKind.Class,
                ParentFqn = "Verse",
                MetadataToken = 101,
                Signature = "public class ShieldBelt : ThingDef",
                BaseChain = "Verse.ThingDef",
                Interfaces = null,
                Accessibility = "Public",
                IsStatic = false,
            },
            new SymbolRecord
            {
                Assembly = "Assembly-CSharp",
                Fqn = "Verse.ThingDef.ResolveReferences()",
                ShortName = "ResolveReferences",
                Kind = SymbolKind.Method,
                ParentFqn = "Verse.ThingDef",
                MetadataToken = 102,
                Signature = "public void ResolveReferences()",
                BaseChain = null,
                Interfaces = null,
                Accessibility = "Public",
                IsStatic = false,
            },
            new SymbolRecord
            {
                Assembly = "RimWorldModMcp.Server",
                AssemblyPath = typeof(Tools.IndexTools).Assembly.Location,
                Fqn = typeof(Tools.IndexTools).FullName!,
                ShortName = nameof(Tools.IndexTools),
                Kind = SymbolKind.Class,
                ParentFqn = typeof(Tools.IndexTools).Namespace,
                MetadataToken = typeof(Tools.IndexTools).MetadataToken,
                Signature = "public sealed class IndexTools",
                BaseChain = null,
                Interfaces = null,
                Accessibility = "Public",
                IsStatic = false,
            },
            new SymbolRecord
            {
                Assembly = "StaleAssembly",
                AssemblyPath = typeof(Tools.IndexTools).Assembly.Location,
                Fqn = "RimWorldModMcp.Server.StaleClass",
                ShortName = "StaleClass",
                Kind = SymbolKind.Class,
                ParentFqn = "RimWorldModMcp.Server",
                MetadataToken = typeof(Tools.IndexTools).MetadataToken,
                Signature = "public class StaleClass",
                BaseChain = null,
                Interfaces = null,
                Accessibility = "Public",
                IsStatic = false,
            },
            new SymbolRecord
            {
                Assembly = "RimWorldModMcp.Server",
                AssemblyPath = typeof(Tools.IndexTools).Assembly.Location,
                Fqn = "RimWorldModMcp.Server.NullMember",
                ShortName = "NullMember",
                Kind = SymbolKind.Method,
                ParentFqn = "RimWorldModMcp.Server",
                MetadataToken = 0x06FFFFFF,
                Signature = "public void NullMember()",
                BaseChain = null,
                Interfaces = null,
                Accessibility = "Public",
                IsStatic = false,
            },
            new SymbolRecord
            {
                Assembly = "MissingAssembly",
                AssemblyPath = Path.Combine(Path.GetTempPath(), "rwmm-nonexistent-assembly.dll"),
                Fqn = "Missing.Class",
                ShortName = "Class",
                Kind = SymbolKind.Class,
                ParentFqn = "Missing",
                MetadataToken = 1,
                Signature = "public class Class",
                BaseChain = null,
                Interfaces = null,
                Accessibility = "Public",
                IsStatic = false,
            }
        ]);

        SourceFileRepository.Insert(connection, "Assembly-CSharp", "Verse/ThingDef.cs",
            "using System;\nnamespace Verse;\npublic class ThingDef : Def\n{\n    public string defName;\n    public void ResolveReferences() {}\n}\n");

        // 多版本 Mod 以外，命中橫跨多個組件的情境：驗證各檔案群組自帶 assembly。
        SourceFileRepository.Insert(connection, "Assembly-CSharp", "Verse/Shared.cs", "class A { int sharedToken; }\n");
        SourceFileRepository.Insert(connection, "Assembly-CSharp-firstpass", "Verse/Shared.cs", "class B { int sharedToken; }\n");

        // find_def_usages 的 C# 使用處：只有第 3 行是 Steel，SteelSlag 只是前綴相同。
        SourceFileRepository.Insert(connection, "Assembly-CSharp", "RimWorld/Smelter.cs",
            "class Smelter\n{\n    Thing a = ThingMaker.MakeThing(ThingDefOf.Steel);\n    Thing b = ThingMaker.MakeThing(ThingDefOf.SteelSlag);\n}\n");

        DefReferenceRepository.Insert(connection,
        [
            new DefReference("Gun_AssaultRifle", "Core/Defs/Guns.xml", 7, DefReferenceSource.DefXml, "ThingDef/comps", DefReferenceConfidence.Heuristic),
        ]);

        using (var candidates = new DefReferenceCandidateWriter(connection))
        {
            candidates.Write(new DefReferenceCandidate("Apparel_ShieldBelt", "Core/Defs/Recipe.xml", 45, "xml"));
        }
        DefReferenceRepository.ResolveCandidates(connection);

        transaction.Commit();
        connection.Close();
    }

    [Test]
    public async Task RimWorldStatusReturnsDetectionPayload()
    {
        var result = await _server.CallAsync("rimworld_status");
        Assert.True(result.TryGetProperty("detected", out _));
        Assert.True(result.TryGetProperty("index", out var index));
        Assert.True(index.TryGetProperty("fresh", out _));
    }

    [Test]
    public async Task SearchDefsAndReadDefReturnExpectedResults()
    {
        var searchResult = await _server.CallAsync("search_defs", new Dictionary<string, object?>
        {
            ["query"] = "shield",
            ["limit"] = 10
        });

        Assert.True(searchResult.TryGetProperty("count", out var count) && count.GetInt32() > 0);
        Assert.True(searchResult.TryGetProperty("results", out var results) && results.GetArrayLength() > 0);

        var readResult = await _server.CallAsync("read_def", new Dictionary<string, object?>
        {
            ["def_name"] = "Apparel_ShieldBelt",
            ["def_type"] = "ThingDef"
        });

        Assert.True(readResult.TryGetProperty("count", out var readCount) && readCount.GetInt32() > 0);
    }

    /// <summary>
    /// 預設 encoder 會把 XML 的 &lt; &gt; " 跳脫成 \uXXXX 形式，回傳膨脹三到四成。
    /// 檢查的是 client 實際拿到的 text，不是 structuredContent。
    /// </summary>
    [Test]
    public async Task ReadDefTextDoesNotUnicodeEscapeXml()
    {
        var result = await _server.Client.CallToolAsync("read_def", new Dictionary<string, object?>
        {
            ["def_name"] = "Apparel_ShieldBelt",
        });

        var text = Assert.Single(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>()).Text;

        Assert.Contains("<defName>Apparel_ShieldBelt</defName>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u003C", text, StringComparison.OrdinalIgnoreCase);
    }

    [Test]
    public async Task ReadSymbolAndSuggestions()
    {
        var readResult = await _server.CallAsync("read_symbol", new Dictionary<string, object?>
        {
            ["name"] = "Verse.ThingDef",
            ["include_body"] = false
        });

        Assert.True(readResult.TryGetProperty("count", out var count) && count.GetInt32() == 1);

        var missResult = await _server.CallAsync("read_symbol", new Dictionary<string, object?>
        {
            ["name"] = "ThingDefZzz",
            ["include_body"] = false
        });

        Assert.True(missResult.TryGetProperty("count", out var missCount) && missCount.GetInt32() == 0);
        Assert.True(missResult.TryGetProperty("suggestions", out _));
    }

    /// <summary>base_chain 寫入索引後要原樣經 read_symbol 回到呼叫端。</summary>
    [Test]
    public async Task ReadSymbolReturnsTheStoredBaseChain()
    {
        foreach (var (name, expected) in new[] { ("Verse.ThingDef", "Verse.Def"), ("Verse.ShieldBelt", "Verse.ThingDef") })
        {
            var result = await _server.CallAsync("read_symbol", new Dictionary<string, object?>
            {
                ["name"] = name,
                ["include_body"] = false
            });

            var chain = Assert.Single(result.GetProperty("results").EnumerateArray()).GetProperty("base_chain");
            Assert.Equal([expected], chain.EnumerateArray().Select(e => e.GetString()));
        }
    }

    /// <summary>Mod 組件不會被自動重建碰到：提示要指出重新索引該 Mod 的方法，而不是「稍後重試」。</summary>
    [Test]
    public void StaleBodyNoteTellsHowToReindexAMod()
    {
        Assert.Contains("search_source with package_id=cj.rimtalk", Tools.IndexTools.StaleBodyNote("mod:cj.rimtalk:1.6/Assemblies/RimTalk.dll"), StringComparison.Ordinal);
        Assert.Contains("rebuilt automatically", Tools.IndexTools.StaleBodyNote("Assembly-CSharp"), StringComparison.Ordinal);
    }

    [TestCase("CanBeTrained", "Method", "public bool CanBeTrained(TrainableDef td) { }", true)]
    [TestCase("CanBeTrained", "Method", "public bool GetWanted(TrainableDef td) { return wantedTrainables[td]; }", false)]
    [TestCase("Comp<T>", "Class", "public class Comp<T> { }", true)]
    [TestCase("Item", "Property", "public int this[int i] { get; }", true)]
    [TestCase("op_Addition", "Method", "public static Foo operator +(Foo a, Foo b) { }", true)]
    public void BodyMatchesSymbol(string shortName, string kind, string source, bool expected)
    {
        var hit = new SymbolHit
        {
            Assembly = "Assembly-CSharp",
            Fqn = "N." + shortName,
            ShortName = shortName,
            Kind = kind,
            MetadataToken = 1,
            Signature = "",
            BaseChain = [],
            Interfaces = [],
            Accessibility = "public",
            IsStatic = false,
        };

        Assert.That(Tools.IndexTools.BodyMatchesSymbol(source, hit), Is.EqualTo(expected));
    }

    [Test]
    public async Task ReadSymbolWithIncludeBody()
    {
        // 1. 成功反編譯且符號名稱相符
        var matchResult = await _server.CallAsync("read_symbol", new Dictionary<string, object?>
        {
            ["name"] = typeof(Tools.IndexTools).FullName,
            ["include_body"] = true,
            ["max_bytes"] = 300
        });

        var matchItems = matchResult.GetProperty("results");
        Assert.Equal(1, matchItems.GetArrayLength());
        var first = matchItems[0];
        Assert.NotNull(first.GetProperty("body").GetString());
        Assert.True(first.GetProperty("body_truncated").GetBoolean());
        Assert.False(first.TryGetProperty("body_note", out _));

        // 2. 索引過期（反編譯結果未包含符號名稱）
        var staleResult = await _server.CallAsync("read_symbol", new Dictionary<string, object?>
        {
            ["name"] = "RimWorldModMcp.Server.StaleClass",
            ["include_body"] = true
        });

        var staleItems = staleResult.GetProperty("results");
        Assert.Equal(1, staleItems.GetArrayLength());
        var stale = staleItems[0];
        Assert.False(stale.TryGetProperty("body", out _));
        Assert.True(stale.TryGetProperty("body_note", out var note) && note.GetString()!.Contains("stale", StringComparison.Ordinal));

        // 3. 反編譯失敗（token 無效回傳 null）
        var nullResult = await _server.CallAsync("read_symbol", new Dictionary<string, object?>
        {
            ["name"] = "RimWorldModMcp.Server.NullMember",
            ["include_body"] = true
        });

        var nullItems = nullResult.GetProperty("results");
        Assert.Equal(1, nullItems.GetArrayLength());
        var nullItem = nullItems[0];
        Assert.False(nullItem.TryGetProperty("body", out _));
        Assert.False(nullItem.TryGetProperty("body_note", out _));

        // 4. 組件檔案不存在
        var missingResult = await _server.CallAsync("read_symbol", new Dictionary<string, object?>
        {
            ["name"] = "Missing.Class",
            ["include_body"] = true
        });

        var missingItems = missingResult.GetProperty("results");
        Assert.Equal(1, missingItems.GetArrayLength());
        var missingItem = missingItems[0];
        Assert.False(missingItem.TryGetProperty("body", out _));
    }

    [Test]
    public async Task ListSymbolsBrowsesNamespacesAndTypes()
    {
        var listResult = await _server.CallAsync("list_symbols", new Dictionary<string, object?>
        {
            ["parent"] = "Verse",
            ["limit"] = 10
        });

        Assert.True(listResult.TryGetProperty("count", out var count) && count.GetInt32() > 0);

        var listMembers = await _server.CallAsync("list_symbols", new Dictionary<string, object?>
        {
            ["parent"] = "Verse.ThingDef",
            ["limit"] = 10
        });

        Assert.True(listMembers.TryGetProperty("count", out _));
    }

    /// <summary>
    /// 型別的 signature 已含 kind 與完整名稱，name／kind 再列一次只是重複付 token；
    /// 成員的 kind 從 signature 的形狀（括號、get/set、event）就看得出來。
    /// </summary>
    [Test]
    public async Task SymbolBriefsCarryNoFieldsRedundantWithSignature()
    {
        var types = await _server.CallAsync("list_symbols", new Dictionary<string, object?>
        {
            ["parent"] = "Verse",
        });

        var type = Assert.Single(types.GetProperty("results").EnumerateArray(),
            t => t.GetProperty("signature").GetString() == "public class ShieldBelt : ThingDef");
        Assert.False(type.TryGetProperty("name", out _));
        Assert.False(type.TryGetProperty("kind", out _));

        var members = await _server.CallAsync("list_symbols", new Dictionary<string, object?>
        {
            ["parent"] = "Verse.ThingDef",
        });

        var member = Assert.Single(members.GetProperty("results").EnumerateArray());
        Assert.Equal("ResolveReferences()", member.GetProperty("name").GetString());
        Assert.False(member.TryGetProperty("kind", out _));
    }

    /// <summary>組件全部相同時提到結果層，命中依檔案分組：每列重複 assembly 與 file 是最大宗的浪費。</summary>
    [Test]
    public async Task SearchSourceGroupsHitsByFile()
    {
        var result = await _server.CallAsync("search_source", new Dictionary<string, object?>
        {
            ["pattern"] = "defName|ResolveReferences",
        });

        Assert.Equal(2, result.GetProperty("count").GetInt32());
        Assert.Equal("Assembly-CSharp", result.GetProperty("assembly").GetString());

        var file = Assert.Single(result.GetProperty("results").EnumerateArray());
        Assert.Equal("Verse/ThingDef.cs", file.GetProperty("file").GetString());
        Assert.False(file.TryGetProperty("assembly", out _));
        Assert.Equal([5, 6], file.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("line").GetInt32()));
    }

    /// <summary>C# 裡以 XxxDefOf.＜defName＞ 使用 Def 的地方，單一組件時 assembly 提到結果層。</summary>
    [Test]
    public async Task FindDefUsagesFindsDefOfUsagesInCSharp()
    {
        var result = await _server.CallAsync("find_def_usages", new Dictionary<string, object?>
        {
            ["def_name"] = "Steel",
            ["source_kind"] = "csharp",
        });

        Assert.Equal("Assembly-CSharp", result.GetProperty("assembly").GetString());

        var file = Assert.Single(result.GetProperty("results").EnumerateArray());
        Assert.Equal("RimWorld/Smelter.cs", file.GetProperty("file_path").GetString());
        Assert.Equal("csharp", file.GetProperty("source_kind").GetString());
        Assert.False(file.TryGetProperty("assembly", out _));

        var hit = Assert.Single(file.GetProperty("hits").EnumerateArray());
        Assert.Equal(3, hit.GetProperty("line").GetInt32());
        Assert.Contains("ThingDefOf.Steel", hit.GetProperty("context").GetString()!, StringComparison.Ordinal);
        Assert.True(result.TryGetProperty("source_indexed", out _));
    }

    /// <summary>依檔案分組；confidence 只在不是 exact 時出現。</summary>
    [Test]
    public async Task FindDefUsagesGroupsHitsByFile()
    {
        var result = await _server.CallAsync("find_def_usages", new Dictionary<string, object?>
        {
            ["def_name"] = "Apparel_ShieldBelt",
        });

        var file = Assert.Single(result.GetProperty("results").EnumerateArray());
        Assert.Equal("Core/Defs/Recipe.xml", file.GetProperty("file_path").GetString());
        Assert.Equal("def_xml", file.GetProperty("source_kind").GetString());

        var hit = Assert.Single(file.GetProperty("hits").EnumerateArray());
        Assert.Equal(45, hit.GetProperty("line").GetInt32());
        Assert.False(hit.TryGetProperty("confidence", out _));
    }

    /// <summary>命中橫跨多個組件時結果層 assembly 為 null，各檔案群組必須自帶，否則無法接 read_source_file。</summary>
    [Test]
    public async Task SearchSourceGroupsCarryAssemblyWhenHitsSpanAssemblies()
    {
        var result = await _server.CallAsync("search_source", new Dictionary<string, object?>
        {
            ["pattern"] = "sharedToken",
        });

        Assert.True(!result.TryGetProperty("assembly", out var shared) || shared.ValueKind == JsonValueKind.Null);
        Assert.Equal(
            ["Assembly-CSharp", "Assembly-CSharp-firstpass"],
            result.GetProperty("results").EnumerateArray().Select(f => f.GetProperty("assembly").GetString()).Order());
    }

    [Test]
    public async Task FindDefUsagesKeepsHeuristicConfidence()
    {
        var result = await _server.CallAsync("find_def_usages", new Dictionary<string, object?>
        {
            ["def_name"] = "Gun_AssaultRifle",
        });

        var file = Assert.Single(result.GetProperty("results").EnumerateArray());
        var hit = Assert.Single(file.GetProperty("hits").EnumerateArray());
        Assert.Equal("heuristic", hit.GetProperty("confidence").GetString());
    }

    [Test]
    public async Task SearchDefsTruncatesDescriptionTo80Chars()
    {
        var result = await _server.CallAsync("search_defs", new Dictionary<string, object?>
        {
            ["query"] = "Plasteel",
        });

        var def = Assert.Single(result.GetProperty("results").EnumerateArray());
        Assert.Equal(new string('p', 80) + "…", def.GetProperty("description").GetString());
    }

    [Test]
    public async Task SearchSourceAndReadSourceFile()
    {
        var searchResult = await _server.CallAsync("search_source", new Dictionary<string, object?>
        {
            ["pattern"] = "ResolveReferences",
            ["limit"] = 10
        });

        Assert.True(searchResult.TryGetProperty("count", out var count) && count.GetInt32() == 1);

        var readResult = await _server.CallAsync("read_source_file", new Dictionary<string, object?>
        {
            ["assembly"] = "Assembly-CSharp",
            ["file"] = "Verse/ThingDef.cs"
        });

        Assert.True(readResult.TryGetProperty("text", out var text) && !string.IsNullOrEmpty(text.GetString()));

        var pagedResult = await _server.CallAsync("read_source_file", new Dictionary<string, object?>
        {
            ["assembly"] = "Assembly-CSharp",
            ["file"] = "Verse/ThingDef.cs",
            ["start_line"] = 2
        });

        Assert.True(pagedResult.TryGetProperty("text", out _));
    }

    [Test]
    public async Task FindDefUsagesReturnsResolvedUsages()
    {
        var usagesResult = await _server.CallAsync("find_def_usages", new Dictionary<string, object?>
        {
            ["def_name"] = "Apparel_ShieldBelt",
            ["limit"] = 10
        });

        Assert.True(usagesResult.TryGetProperty("count", out var count) && count.GetInt32() == 1);
    }

    /// <summary>預設查詢省略 null 與空陣列欄位，避免高頻列表重複送出無資訊的 key。</summary>
    [Test]
    public async Task ResponsesOmitNullAndEmptyOptionalFields()
    {
        var defs = await _server.CallAsync("search_defs", new Dictionary<string, object?>
        {
            ["query"] = "Plasteel",
        });
        var def = Assert.Single(defs.GetProperty("results").EnumerateArray());
        Assert.False(def.TryGetProperty("xml", out _));
        Assert.False(def.TryGetProperty("xml_truncated", out _));
        Assert.False(def.TryGetProperty("inherit_name", out _));

        var members = await _server.CallAsync("list_symbols", new Dictionary<string, object?>
        {
            ["parent"] = "Verse.ThingDef",
        });
        Assert.False(members.TryGetProperty("child_namespaces", out _));
    }
}
